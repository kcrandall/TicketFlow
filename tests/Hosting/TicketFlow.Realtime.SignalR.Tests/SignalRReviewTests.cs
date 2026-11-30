using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Channels;
using TicketFlow.Channels.LiveChat;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Realtime;
using TicketFlow.Workspaces;
using static TicketFlow.Realtime.SignalR.Tests.SignalRHost;

namespace TicketFlow.Realtime.SignalR.Tests;

[TestClass]
public sealed class SignalRReviewTests
{
    [TestMethod]
    public async Task TypingIsThrottledPerConnectionAndConversation()
    {
        await using var host = await CreateAsync();
        var visitor = host.Hub(VisitorPath);
        await visitor.StartAsync();
        Ok(await visitor.InvokeAsync<JsonElement>("Connect", WidgetKey, null));
        var conversation = Ok(await visitor.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null)).GetProperty("conversation").GetString()!;
        var agent = host.Hub(AgentPath, "agent");
        var agentEvents = SignalRHost.Events(agent);
        await agent.StartAsync();
        Ok(await agent.InvokeAsync<JsonElement>("Subscribe", "conversation", conversation));

        for (var index = 0; index < 5; index++)
            Ok(await visitor.InvokeAsync<JsonElement>("Typing", conversation, true));
        Ok(await visitor.InvokeAsync<JsonElement>("Typing", conversation, false));
        Ok(await visitor.InvokeAsync<JsonElement>("Typing", conversation, false));
        await host.Service<RealtimeSubscriptionRegistry>().IdleAsync();
        await Task.Delay(200);
        var typing = new List<bool>();
        while (agentEvents.Reader.TryRead(out var payload))
            if (string.Equals(payload.GetProperty("type").GetString(), "typing", StringComparison.Ordinal))
                typing.Add(payload.GetProperty("data").GetProperty("typing").GetBoolean());
        CollectionAssert.AreEqual(new[] { true, false }, typing, "Repeats within the interval are dropped; one stop after a start passes.");
    }

    [TestMethod]
    public async Task AgentHubRejectsForeignOriginsWhenConfigured()
    {
        await using var host = await CreateAsync(options => options.AgentAllowedOrigins.Add("https://console.example.com"));
        var allowed = host.Hub(AgentPath, "agent", origin: "https://console.example.com");
        await allowed.StartAsync();
        Ok(await allowed.InvokeAsync<JsonElement>("Subscribe", "agent", null));

        var foreign = host.Hub(AgentPath, "agent", origin: "https://evil.example");
        await AssertClosedAsync(foreign);
        Assert.IsTrue(AgentRealtimeHub.OriginAllowed(null, new TicketFlowSignalROptions()), "Non-browser clients without Origin are accepted by default.");
        Assert.IsFalse(AgentRealtimeHub.OriginAllowed(null, new TicketFlowSignalROptions { RequireAgentOrigin = true }));
    }

    [TestMethod]
    public async Task EndedAndRevokedSessionsLoseTheirConnectionsAndCalls()
    {
        await using var host = await CreateAsync();
        var tabA = host.Hub(VisitorPath);
        await tabA.StartAsync();
        var token = Ok(await tabA.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;
        Ok(await tabA.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null));
        var tabB = host.Hub(VisitorPath);
        var tabBEvents = SignalRHost.Events(tabB);
        var tabBClosed = new TaskCompletionSource();
        tabB.Closed += _ =>
        {
            tabBClosed.TrySetResult();
            return Task.CompletedTask;
        };
        await tabB.StartAsync();
        Ok(await tabB.InvokeAsync<JsonElement>("Connect", WidgetKey, token));

        Ok(await tabA.InvokeAsync<JsonElement>("EndSession"));
        Assert.AreEqual("unauthenticated", Error(await tabA.InvokeAsync<JsonElement>("SendMessage", "c2", "after end", null)));
        Assert.AreEqual("revoked", (await NextAsync(tabBEvents, "session.ended")).GetProperty("data").GetProperty("reason").GetString());
        await tabBClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var again = host.Hub(VisitorPath);
        await again.StartAsync();
        Assert.AreEqual("unauthenticated", Error(await again.InvokeAsync<JsonElement>("Connect", WidgetKey, token)));

        // Revocation by an administrator (store write, no event) is caught by the per-call liveness check.
        var tabC = host.Hub(VisitorPath);
        await tabC.StartAsync();
        Ok(await tabC.InvokeAsync<JsonElement>("Connect", WidgetKey, null));
        var sessions = host.Service<ILiveChatSessionStore>();
        var topic = (VisitorSessionTopic)host.Service<IRealtimeSubscriptions>().Topics(tabC.ConnectionId!).Single();
        var session = (await sessions.GetAsync(AccessPartition.From(host.Scope), topic.Session))!;
        Assert.IsInstanceOfType<StoreApplied<StoredVisitorSession>>((await sessions.UpdateAsync(host.Scope, session.Session.With(revoked: true), session.Revision)).Value);
        Assert.AreEqual("unauthenticated", Error(await tabC.InvokeAsync<JsonElement>("SendMessage", "c1", "after revoke", null)));
    }

    [TestMethod]
    public async Task AgentHubEnforcesScopeClaimPinningAndServiceAccountStatus()
    {
        TicketScope? capturedScope = null;
        await using var host = await CreateAsync(
            configure: options =>
            {
                options.ResolvePrincipal = (_, http) =>
                {
                    if (http?.Request.Headers["X-Test-Client"].ToString() is { Length: > 0 } clientId)
                        return ValueTask.FromResult<PrincipalRef?>(new ApiClientPrincipal(capturedScope!, new ApiClientId(clientId)));
                    return ValueTask.FromResult(http?.Request.Headers["X-Test-User"].ToString() is { Length: > 0 } user
                        ? (PrincipalRef?)new UserPrincipal(capturedScope!, new UserId(user))
                        : null);
                };
            },
            onRequest: http =>
            {
                if (http.Request.Headers["X-Test-Claim-Workspace"].ToString() is { Length: > 0 } claimedWs)
                    http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        [new System.Security.Claims.Claim("workspace_id", claimedWs)], "test"));
            });
        capturedScope = host.Scope;

        var saStore = host.Service<IServiceAccountStore>();
        var grants = host.Service<IAccessGrantStore>();
        var partition = AccessPartition.From(host.Scope);

        var activeId = new ApiClientId("hub-sa-active");
        await saStore.CreateAsync(new ServiceAccount(activeId, partition, new WorkspaceGrantScope(host.Scope.WorkspaceId), "Active"), "seed");
        await grants.CreateAsync(new AccessGrant(new GrantId("g-hub-active"), partition, activeId, BuiltInRoles.Agent.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId)));

        var disabledId = new ApiClientId("hub-sa-disabled");
        await saStore.CreateAsync(new ServiceAccount(disabledId, partition, new WorkspaceGrantScope(host.Scope.WorkspaceId), "Disabled"), "seed");
        await saStore.SetEnabledAsync(partition, disabledId, isEnabled: false, actorPrincipalId: "seed", expectedVersion: 1);
        await grants.CreateAsync(new AccessGrant(new GrantId("g-hub-disabled"), partition, disabledId, BuiltInRoles.Owner.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId)));

        var otherWsId = new ApiClientId("hub-sa-other-ws");
        await saStore.CreateAsync(new ServiceAccount(otherWsId, partition, new WorkspaceGrantScope(new WorkspaceId("other-ws")), "Other WS"), "seed");
        await grants.CreateAsync(new AccessGrant(new GrantId("g-hub-other"), partition, otherWsId, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));

        HubConnection ConnectWithHeaders(Action<IDictionary<string, string>> addHeaders) =>
            new HubConnectionBuilder()
                .WithUrl(new Uri(host.Server.BaseAddress, AgentPath), options =>
                {
                    options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                    options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                    options.Headers["Origin"] = Origin;
                    addHeaders(options.Headers);
                })
                .Build();

        // Mismatched workspace_id claim is aborted
        await using var mismatched = ConnectWithHeaders(h =>
        {
            h["X-Test-User"] = "agent";
            h["X-Test-Claim-Workspace"] = "other-ws";
        });
        await AssertClosedAsync(mismatched);

        // Disabled service account is aborted
        await using var disabled = ConnectWithHeaders(h => h["X-Test-Client"] = "hub-sa-disabled");
        await AssertClosedAsync(disabled);

        // Out-of-scope workspace service account is aborted
        await using var otherWs = ConnectWithHeaders(h => h["X-Test-Client"] = "hub-sa-other-ws");
        await AssertClosedAsync(otherWs);

        // Active in-scope service account connects and can subscribe to queue
        await using var active = ConnectWithHeaders(h => h["X-Test-Client"] = "hub-sa-active");
        await active.StartAsync();
        Ok(await active.InvokeAsync<JsonElement>("Subscribe", "queue", "chat-inbox"));
    }

    [TestMethod]
    public async Task VisitorConnectRejectsMismatchedWidgetKeyForExistingToken()
    {
        await using var host = await CreateAsync();
        Assert.IsInstanceOfType<StoreApplied<StoredInbox>>((await host.Service<IInboxStore>().CreateAsync(host.Scope,
            new Inbox(new InboxId("chat-inbox-b"), "Chat B", new ChannelBinding(new ChannelKind("livechat"), "cfg-chat-b")))).Value);
        Assert.IsInstanceOfType<StoreApplied<StoredChannelEndpoint>>((await host.Service<IChannelEndpointStore>().CreateAsync(host.Scope,
            new ChannelEndpoint(new ChannelKind("livechat"), "cfg-chat-b", new InboxId("chat-inbox-b"), "wk_other"))).Value);
        Assert.IsInstanceOfType<StoreApplied<StoredLiveChatWidget>>((await host.Service<ILiveChatWidgetStore>().CreateAsync(host.Scope,
            new LiveChatWidget("cfg-chat-b", new InboxId("chat-inbox-b"), [Origin]))).Value);

        var tabA = host.Hub(VisitorPath);
        await tabA.StartAsync();
        var tokenA = Ok(await tabA.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;

        var tabB = host.Hub(VisitorPath);
        await tabB.StartAsync();
        Assert.AreEqual("unauthenticated", Error(await tabB.InvokeAsync<JsonElement>("Connect", "wk_other", tokenA)));
        Assert.AreEqual("unauthenticated", Error(await tabB.InvokeAsync<JsonElement>("Connect", "wk_missing", tokenA)));
        Assert.AreEqual("unauthenticated", Error(await tabB.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null)));
        Ok(await tabB.InvokeAsync<JsonElement>("Connect", WidgetKey, tokenA));
    }

    [TestMethod]
    public async Task VisitorConnectCleansUpRegistrationWhenSubscribeFails()
    {
        var tracker = new FailingSubscribeSubscriptions();
        await using var host = await CreateAsync(configureServices: services => services.AddSingleton<IRealtimeSubscriptions>(tracker));
        var visitor = host.Hub(VisitorPath);
        await visitor.StartAsync();

        Assert.AreEqual("limit-reached", Error(await visitor.InvokeAsync<JsonElement>("Connect", WidgetKey, null)));
        Assert.IsEmpty(tracker.ActiveConnections, "Subscribe failure must disconnect the hub registration.");
        Assert.AreEqual("unauthenticated", Error(await visitor.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null)));
    }

    [TestMethod]
    public async Task AttachmentUploadEnforcesMaximumUploadBytesForChunkedRequestsWithoutOrphanAttachments()
    {
        var store = new CountingAttachmentStore();
        long? observedContentLength = -1;
        await using var host = await CreateAsync(
            configure: options => options.MaximumUploadBytes = 16,
            onRequest: http =>
            {
                if (http.Request.Path == "/ticketflow/livechat/attachments")
                    observedContentLength = http.Request.ContentLength;
            },
            configureServices: services => services.AddSingleton<IAttachmentStore>(store));

        var visitor = host.Hub(VisitorPath);
        await visitor.StartAsync();
        var token = Ok(await visitor.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;
        var client = host.Server.CreateClient();

        HttpRequestMessage ChunkedUpload(byte[] payload)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/ticketflow/livechat/attachments") { Content = new ChunkedBytesContent(payload) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            request.Headers.Add("Origin", Origin);
            request.Headers.Add(TicketFlowSignalRExtensions.FileNameHeader, "photo.png");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }

        // Exact limit succeeds when Content-Length is absent (chunked transfer).
        var exact = await client.SendAsync(ChunkedUpload(new byte[16]));
        Assert.IsNull(observedContentLength, "Chunked request must omit Content-Length.");
        Assert.AreEqual(HttpStatusCode.OK, exact.StatusCode);
        Assert.AreEqual(16, JsonElement.Parse(await exact.Content.ReadAsStringAsync()).GetProperty("sizeBytes").GetInt64());
        Assert.AreEqual(1, store.StoredCount);

        // One byte over MaximumUploadBytes with no Content-Length returns 413, surfaces AttachmentTooLargeException to the store, and leaves no orphan attachment.
        var oneOver = await client.SendAsync(ChunkedUpload(new byte[17]));
        Assert.IsNull(observedContentLength);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, oneOver.StatusCode);
        Assert.AreEqual(1, store.StoredCount, "Exceeded chunked upload must not leave an orphan attachment.");
        Assert.AreEqual(1, store.AttachmentTooLargeCount, "Store must observe the documented AttachmentTooLargeException when MaximumUploadBytes trips first.");
        Assert.AreEqual(0, store.UnexpectedExceptionCount);

        // Larger chunked payload also returns 413 with AttachmentTooLargeException and without storing.
        var large = await client.SendAsync(ChunkedUpload(new byte[1024]));
        Assert.IsNull(observedContentLength);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        Assert.AreEqual(1, store.StoredCount);
        Assert.AreEqual(2, store.AttachmentTooLargeCount);
        Assert.AreEqual(0, store.UnexpectedExceptionCount);

        // Fixed Content-Length fast-path still returns 413.
        var fixedOver = new HttpRequestMessage(HttpMethod.Post, "/ticketflow/livechat/attachments") { Content = new ByteArrayContent(new byte[17]) };
        fixedOver.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        fixedOver.Headers.Add("Origin", Origin);
        fixedOver.Headers.Add(TicketFlowSignalRExtensions.FileNameHeader, "photo.png");
        fixedOver.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(fixedOver)).StatusCode);
        Assert.AreEqual(1, store.StoredCount);
    }

    [TestMethod]
    public async Task VisitorIdentifyRotatesTokenAndDisconnectsPreElevationConnections()
    {
        var secret = Encoding.UTF8.GetBytes("an-inbox-secret-of-at-least-32-bytes!!");
        await using var host = await CreateAsync(configureServices: services =>
            services.AddSingleton<ILiveChatIdentitySecretResolver>(new FixedIdentitySecretResolver(secret)));

        // Attacker pre-seeds / shares an anonymous visitor session token and stays connected on the hub.
        var victimTab = host.Hub(VisitorPath);
        var victimEvents = SignalRHost.Events(victimTab);
        await victimTab.StartAsync();
        var preAuthToken = Ok(await victimTab.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;

        var attackerTab = host.Hub(VisitorPath);
        var attackerEvents = SignalRHost.Events(attackerTab);
        var attackerClosed = new TaskCompletionSource();
        attackerTab.Closed += _ =>
        {
            attackerClosed.TrySetResult();
            return Task.CompletedTask;
        };
        await attackerTab.StartAsync();
        Ok(await attackerTab.InvokeAsync<JsonElement>("Connect", WidgetKey, preAuthToken));

        // Rejected identification keeps the victim's connection alive and subscribed.
        Assert.AreEqual("identity-rejected", Error(await victimTab.InvokeAsync<JsonElement>("Identify", "hmac", "user-42", new string('0', 64), "Ada")));
        Assert.IsFalse(attackerClosed.Task.IsCompleted);

        // Legitimate identification rotates the token, keeps victimTab alive, and disconnects attackerTab.
        var sig = VisitorIdentityHmac.Compute(secret, "user-42");
        var identified = Ok(await victimTab.InvokeAsync<JsonElement>("Identify", "hmac", "user-42", sig, "Ada"));
        Assert.IsTrue(identified.GetProperty("verified").GetBoolean());
        var rotatedToken = identified.GetProperty("token").GetString();
        Assert.IsNotNull(rotatedToken);
        Assert.AreNotEqual(preAuthToken, rotatedToken);

        Assert.AreEqual("rotated", (await NextAsync(attackerEvents, "session.ended")).GetProperty("data").GetProperty("reason").GetString());
        await attackerClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(HubConnectionState.Disconnected, attackerTab.State);

        // Victim continues chatting on the elevated connection and receives agent replies; attacker receives nothing.
        var sent = Ok(await victimTab.InvokeAsync<JsonElement>("SendMessage", "c1", "Private billing question", null));
        var conversation = sent.GetProperty("conversation").GetString()!;
        Assert.AreEqual("Private billing question", (await NextAsync(victimEvents, "message")).GetProperty("data").GetProperty("body").GetString());
        Assert.IsInstanceOfType<ConversationApplied>((await host.ReplyAsync(conversation, "Your private balance is $100")).Value);
        await host.DispatchAsync();
        Assert.AreEqual("Your private balance is $100", (await NextAsync(victimEvents, "message")).GetProperty("data").GetProperty("body").GetString());
        Assert.IsFalse(attackerEvents.Reader.TryRead(out _), "Disconnected attacker must receive no post-elevation events.");

        // Reconnecting or uploading with the pre-elevation anonymous token is rejected immediately.
        var attackerRetry = host.Hub(VisitorPath);
        await attackerRetry.StartAsync();
        Assert.AreEqual("unauthenticated", Error(await attackerRetry.InvokeAsync<JsonElement>("Connect", WidgetKey, preAuthToken)));

        var client = host.Server.CreateClient();
        HttpRequestMessage Upload(string bearer)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/ticketflow/livechat/attachments") { Content = new ByteArrayContent([1, 2, 3]) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            request.Headers.Add("Origin", Origin);
            request.Headers.Add(TicketFlowSignalRExtensions.FileNameHeader, "receipt.png");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return request;
        }
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(Upload(preAuthToken))).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.SendAsync(Upload(rotatedToken))).StatusCode);

        // Reconnecting with the rotated token works and sees the verified session.
        var victimSecondTab = host.Hub(VisitorPath);
        await victimSecondTab.StartAsync();
        var resumed = Ok(await victimSecondTab.InvokeAsync<JsonElement>("Connect", WidgetKey, rotatedToken));
        Assert.IsTrue(resumed.GetProperty("verified").GetBoolean());
        Assert.AreEqual(conversation, resumed.GetProperty("conversations")[0].GetProperty("conversation").GetString());
    }

    [TestMethod]
    public async Task VisitorIdentifyReturnsTheRotatedTokenWhenItsRealtimeSlotIsTakenDuringIdentification()
    {
        var secret = Encoding.UTF8.GetBytes("an-inbox-secret-of-at-least-32-bytes!!");
        var stealNextConnect = 0;
        await using var host = await CreateAsync(configureServices: services =>
        {
            services.AddSingleton<ILiveChatIdentitySecretResolver>(new FixedIdentitySecretResolver(secret));
            services.AddSingleton<IRealtimeSubscriptions>(sp => new SlotStealingSubscriptions(
                sp.GetRequiredService<RealtimeSubscriptionRegistry>(), () => Interlocked.CompareExchange(ref stealNextConnect, 0, 1) == 1));
        });

        var tab = host.Hub(VisitorPath);
        await tab.StartAsync();
        var preAuthToken = Ok(await tab.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;

        // Identify detaches this connection's slot; another connection takes it before the elevated session re-attaches.
        Volatile.Write(ref stealNextConnect, 1);
        var sig = VisitorIdentityHmac.Compute(secret, "user-slot");
        var identified = Ok(await tab.InvokeAsync<JsonElement>("Identify", "hmac", "user-slot", sig, "Ada"));
        Assert.IsTrue(identified.GetProperty("verified").GetBoolean());
        Assert.IsTrue(identified.GetProperty("reconnectRequired").GetBoolean());
        Assert.AreEqual("limit-reached", identified.GetProperty("realtime").GetString());
        var rotatedToken = identified.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(rotatedToken), "the committed rotated token must reach the client even when re-attaching failed");
        Assert.AreNotEqual(preAuthToken, rotatedToken);
        Assert.AreEqual("unauthenticated", Error(await tab.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null)), "the connection holds no session until it reconnects");

        // The pre-elevation token is dead; the returned token resumes the verified session.
        var other = host.Hub(VisitorPath);
        await other.StartAsync();
        Assert.AreEqual("unauthenticated", Error(await other.InvokeAsync<JsonElement>("Connect", WidgetKey, preAuthToken)));
        var resumed = Ok(await tab.InvokeAsync<JsonElement>("Connect", WidgetKey, rotatedToken));
        Assert.IsTrue(resumed.GetProperty("verified").GetBoolean());
        Ok(await tab.InvokeAsync<JsonElement>("SendMessage", "c1", "hi", null));
    }

    /// <summary>Refuses the next transport registration with <see cref="RealtimeRefusal.LimitReached"/> when <paramref name="steal"/> says so.</summary>
    private sealed class SlotStealingSubscriptions(IRealtimeSubscriptions inner, Func<bool> steal) : IRealtimeSubscriptions
    {
        public RealtimeConnectResult Connect(IRealtimeConnection connection) =>
            steal() ? new RealtimeSubscriptionRefused(RealtimeRefusal.LimitReached) : inner.Connect(connection);

        public Task<RealtimeSubscribeResult> SubscribeAsync(string connectionId, RealtimeTopic topic, CancellationToken cancellationToken = default) =>
            inner.SubscribeAsync(connectionId, topic, cancellationToken);

        public bool Unsubscribe(string connectionId, RealtimeTopic topic) => inner.Unsubscribe(connectionId, topic);

        public void Disconnect(string connectionId) => inner.Disconnect(connectionId);

        public IReadOnlyList<RealtimeTopic> Topics(string connectionId) => inner.Topics(connectionId);
    }

    [TestMethod]
    public async Task VisitorConnectRacingWithIdentifyDetachesStaleSubscriptionAndReceivesNoPostElevationEvents()
    {
        var secret = Encoding.UTF8.GetBytes("an-inbox-secret-of-at-least-32-bytes!!");
        var attackerReachedSubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttackerSubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextSubscribe = 0;

        await using var host = await CreateAsync(configureServices: services =>
        {
            services.AddSingleton<ILiveChatIdentitySecretResolver>(new FixedIdentitySecretResolver(secret));
            services.AddSingleton<IRealtimeSubscriptions>(sp => new PausingSubscribeSubscriptions(
                sp.GetRequiredService<RealtimeSubscriptionRegistry>(),
                () => Interlocked.CompareExchange(ref pauseNextSubscribe, 0, 1) == 1,
                attackerReachedSubscribe,
                releaseAttackerSubscribe));
        });

        var victimTab = host.Hub(VisitorPath);
        var victimEvents = SignalRHost.Events(victimTab);
        await victimTab.StartAsync();
        var preAuthToken = Ok(await victimTab.InvokeAsync<JsonElement>("Connect", WidgetKey, null)).GetProperty("token").GetString()!;

        // Pause the attacker's Connect right before subscribing (after AuthenticateForWidgetAsync already verified preAuthToken).
        var attackerTab = host.Hub(VisitorPath);
        var attackerEvents = SignalRHost.Events(attackerTab);
        await attackerTab.StartAsync();
        Volatile.Write(ref pauseNextSubscribe, 1);
        var attackerConnectTask = attackerTab.InvokeAsync<JsonElement>("Connect", WidgetKey, preAuthToken);
        await attackerReachedSubscribe.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Victim elevates and rotates the token while the attacker is not yet subscribed (so the attacker misses VisitorSessionEndedEvent).
        var sig = VisitorIdentityHmac.Compute(secret, "user-race");
        var identified = Ok(await victimTab.InvokeAsync<JsonElement>("Identify", "hmac", "user-race", sig, "Grace"));
        Assert.IsTrue(identified.GetProperty("verified").GetBoolean());

        // Release the attacker's subscription; post-subscribe liveness verification must reject Connect and detach the subscription.
        releaseAttackerSubscribe.TrySetResult();
        var attackerConnectResult = await attackerConnectTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("unauthenticated", Error(attackerConnectResult));
        Assert.AreEqual("unauthenticated", Error(await attackerTab.InvokeAsync<JsonElement>("SendMessage", "a1", "hijack", null)));

        // Post-elevation messages and agent replies reach only the victim, never the detached attacker.
        var sent = Ok(await victimTab.InvokeAsync<JsonElement>("SendMessage", "v1", "Secret inquiry", null));
        var conversation = sent.GetProperty("conversation").GetString()!;
        Assert.AreEqual("Secret inquiry", (await NextAsync(victimEvents, "message")).GetProperty("data").GetProperty("body").GetString());
        Assert.IsInstanceOfType<ConversationApplied>((await host.ReplyAsync(conversation, "Confidential answer")).Value);
        await host.DispatchAsync();
        Assert.AreEqual("Confidential answer", (await NextAsync(victimEvents, "message")).GetProperty("data").GetProperty("body").GetString());
        Assert.IsFalse(attackerEvents.Reader.TryRead(out _), "Detached pre-elevation attacker must not receive post-elevation messages.");
    }

    private sealed class ChunkedBytesContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CountingAttachmentStore : IAttachmentStore
    {
        private readonly InMemoryAttachmentStore inner = new();
        private int stored;
        private int attachmentTooLarge;
        private int unexpectedExceptions;

        public int StoredCount => Volatile.Read(ref stored);
        public int AttachmentTooLargeCount => Volatile.Read(ref attachmentTooLarge);
        public int UnexpectedExceptionCount => Volatile.Read(ref unexpectedExceptions);

        public async Task<StoredAttachment> StoreAsync(AttachmentUpload upload, CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await inner.StoreAsync(upload, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref stored);
                return result;
            }
            catch (AttachmentTooLargeException)
            {
                Interlocked.Increment(ref attachmentTooLarge);
                throw;
            }
            catch
            {
                Interlocked.Increment(ref unexpectedExceptions);
                throw;
            }
        }

        public Task<AttachmentRef?> FindAsync(TicketScope scope, VisitorSessionId session, string storageRef, CancellationToken cancellationToken = default) =>
            inner.FindAsync(scope, session, storageRef, cancellationToken);
    }

    private sealed class PausingSubscribeSubscriptions(IRealtimeSubscriptions inner, Func<bool> shouldPause,
        TaskCompletionSource reached, TaskCompletionSource release) : IRealtimeSubscriptions
    {
        public RealtimeConnectResult Connect(IRealtimeConnection connection) => inner.Connect(connection);

        public async Task<RealtimeSubscribeResult> SubscribeAsync(string connectionId, RealtimeTopic topic, CancellationToken cancellationToken = default)
        {
            if (shouldPause())
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return await inner.SubscribeAsync(connectionId, topic, cancellationToken).ConfigureAwait(false);
        }

        public bool Unsubscribe(string connectionId, RealtimeTopic topic) => inner.Unsubscribe(connectionId, topic);

        public void Disconnect(string connectionId) => inner.Disconnect(connectionId);

        public IReadOnlyList<RealtimeTopic> Topics(string connectionId) => inner.Topics(connectionId);
    }

    private sealed class FixedIdentitySecretResolver(byte[] secret) : ILiveChatIdentitySecretResolver
    {
        public Task<ReadOnlyMemory<byte>?> ResolveAsync(TicketScope scope, string configurationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(secret);
    }

    private sealed class FailingSubscribeSubscriptions : IRealtimeSubscriptions
    {
        private readonly HashSet<string> active = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> ActiveConnections => active;

        public RealtimeConnectResult Connect(IRealtimeConnection connection)
        {
            active.Add(connection.Id);
            return new RealtimeConnected(connection.Id);
        }

        public Task<RealtimeSubscribeResult> SubscribeAsync(string connectionId, RealtimeTopic topic, CancellationToken cancellationToken = default) =>
            Task.FromResult<RealtimeSubscribeResult>(new RealtimeSubscriptionRefused(RealtimeRefusal.LimitReached));

        public bool Unsubscribe(string connectionId, RealtimeTopic topic) => false;

        public void Disconnect(string connectionId) => active.Remove(connectionId);

        public IReadOnlyList<RealtimeTopic> Topics(string connectionId) => [];
    }

    private static async Task AssertClosedAsync(HubConnection connection)
    {
        var closed = new TaskCompletionSource();
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        try
        {
            await connection.StartAsync();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is not AssertFailedException)
        {
            // The server aborted the connection while it was starting.
        }
        Assert.AreEqual(HubConnectionState.Disconnected, connection.State);
    }

    private static JsonElement Ok(JsonElement result)
    {
        Assert.IsTrue(result.GetProperty("ok").GetBoolean(), result.ToString());
        return result.GetProperty("data");
    }

    private static string? Error(JsonElement result)
    {
        Assert.IsFalse(result.GetProperty("ok").GetBoolean(), result.ToString());
        return result.GetProperty("error").GetString();
    }
}

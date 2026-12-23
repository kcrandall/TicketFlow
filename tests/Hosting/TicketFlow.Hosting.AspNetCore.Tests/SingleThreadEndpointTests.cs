using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Channels;
using TicketFlow.Contacts;
using TicketFlow.Core;
using TicketFlow.Workspaces;
using static TicketFlow.Hosting.AspNetCore.Tests.EndpointHost;

namespace TicketFlow.Hosting.AspNetCore.Tests;

[TestClass]
public sealed class SingleThreadEndpointTests
{
    private sealed class WhatsApp : ITicketChannel
    {
        public ChannelKind Kind { get; } = new("whatsapp");
        public ChannelCapabilities Capabilities { get; } = new(ChannelFeatures.SingleThread | ChannelFeatures.ReplyWindow, TimeSpan.FromHours(24));
        public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.WhatsApp];
        public Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default) => Task.FromResult<ChannelSendResult>(new ChannelSendAccepted("x"));
    }

    [TestMethod]
    public async Task InboxThreadSettingsRoundTripAndSurviveUpdatesThatOmitThem()
    {
        await using var host = await CreateAsync();
        var owner = host.Client();
        var channel = new { kind = "whatsapp", configurationId = "cfg-wa" };
        var created = await owner.SendAsync(Request(HttpMethod.Post, $"{Api}/inboxes", new { id = "wa", name = "WhatsApp", channel, lockToSingleConversation = false, resolvedGraceSeconds = 3600, carryOver = new[] { "assignee", "team" } }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var updated = await JsonAsync(await owner.SendAsync(Request(HttpMethod.Put, $"{Api}/inboxes/wa", new { name = "Renamed", channel }, ifMatch: 1)));
        Assert.IsFalse(updated.GetProperty("lockToSingleConversation").GetBoolean());
        Assert.AreEqual(3600, updated.GetProperty("resolvedGraceSeconds").GetInt64());
        CollectionAssert.AreEqual(new[] { "assignee", "team" }, updated.GetProperty("carryOver").EnumerateArray().Select(item => item.GetString()).ToArray());
        var locked = await JsonAsync(await owner.SendAsync(Request(HttpMethod.Put, $"{Api}/inboxes/wa", new { name = "Renamed", channel, lockToSingleConversation = true, carryOver = Array.Empty<string>() }, ifMatch: 2)));
        Assert.IsTrue(locked.GetProperty("lockToSingleConversation").GetBoolean());
        Assert.AreEqual(3600, locked.GetProperty("resolvedGraceSeconds").GetInt64());
        Assert.AreEqual(0, locked.GetProperty("carryOver").GetArrayLength());
        Assert.IsTrue((await JsonAsync(await owner.GetAsync($"{Api}/inboxes/support"))).GetProperty("lockToSingleConversation").GetBoolean(), "The default.");
        foreach (var invalid in new object[] { new { name = "x", channel, resolvedGraceSeconds = -1 }, new { name = "x", channel, resolvedGraceSeconds = long.MaxValue }, new { name = "x", channel, carryOver = new[] { "everything" } } })
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await owner.SendAsync(Request(HttpMethod.Put, $"{Api}/inboxes/wa", invalid, ifMatch: 3))).StatusCode);
    }

    [TestMethod]
    public async Task ThreadHistoryReplyWindowAndSplit()
    {
        await using var host = await CreateAsync(services: services => services.AddSingleton<ITicketChannel, WhatsApp>());
        var owner = host.Client();
        Assert.AreEqual(HttpStatusCode.Created, (await owner.SendAsync(Request(HttpMethod.Post, $"{Api}/inboxes", new { id = "wa", name = "WhatsApp", channel = new { kind = "whatsapp", configurationId = "cfg-wa" } }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await owner.SendAsync(Request(HttpMethod.Post, $"{Api}/contacts", new { id = "c1", profile = new { displayName = "Ada" } }))).StatusCode);
        using (var scope = host.App.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TicketFlow.Conversations.IConversationService>().StartAsync(new UserPrincipal(host.Scope, new UserId("owner")),
                new(new InboxId("wa"), new ContactId("c1"), new TicketFlow.Conversations.ChannelThreadRef("whatsapp", "+1555"), Id: new ConversationId("one")));

        Assert.AreEqual("closed", (await JsonAsync(await owner.GetAsync($"{Api}/conversations/one/reply-window"))).GetProperty("state").GetString());
        var agent = host.Client("agent");
        var late = await agent.SendAsync(Request(HttpMethod.Post, $"{Api}/conversations/one/replies", new { body = "Too late" }));
        Assert.AreEqual(HttpStatusCode.Conflict, late.StatusCode);
        Assert.AreEqual("reply-window-closed", (await JsonAsync(late)).GetProperty("code").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client("stranger").SendAsync(Request(HttpMethod.Post, $"{Api}/conversations/one/split", new { requestId = "r1" }))).StatusCode);
        var split = await agent.SendAsync(Request(HttpMethod.Post, $"{Api}/conversations/one/split", new { requestId = "r1", assigneeId = "agent" }));
        Assert.AreEqual(HttpStatusCode.OK, split.StatusCode, await split.Content.ReadAsStringAsync());
        var body = await JsonAsync(split);
        var replay = await JsonAsync(await agent.SendAsync(Request(HttpMethod.Post, $"{Api}/conversations/one/split", new { requestId = "r1", assigneeId = "agent" })));
        Assert.IsFalse(body.GetProperty("replayed").GetBoolean());
        Assert.IsTrue(replay.GetProperty("replayed").GetBoolean());
        var created = replay.EnumerateObject().Single(property => property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() != "one").Value.GetString();
        var thread = await JsonAsync(await agent.GetAsync($"{Api}/conversations/one/thread"));
        CollectionAssert.AreEquivalent(new[] { "one", created }, thread.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client("stranger").GetAsync($"{Api}/conversations/one/thread")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await agent.GetAsync($"{Api}/conversations/missing/thread")).StatusCode);

        // A split link names the other conversation only to readers of it.
        async Task<JsonElement> LinkAsync(string user) => (await JsonAsync(await host.Client(user).GetAsync($"{Api}/conversations/one/timeline"))).GetProperty("events").EnumerateArray()
            .Select(item => item.TryGetProperty("extension", out var extension) && extension.ValueKind == JsonValueKind.Object ? extension : default)
            .Single(extension => extension.ValueKind == JsonValueKind.Object && extension.GetProperty("kind").GetString() == IConversationSplitService.TimelineKind).GetProperty("payload").GetProperty("to").Clone();
        using (var scope = host.App.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<TicketFlow.Conversations.IConversationService>().AssignAsync(new UserPrincipal(host.Scope, new UserId("owner")), new ConversationId("one"), new UserId("solo"));
            Assert.IsInstanceOfType<StoreApplied<StoredAccessGrant>>((await scope.ServiceProvider.GetRequiredService<IAccessGrantStore>().CreateAsync(new AccessGrant(new GrantId("solo"), AccessPartition.From(host.Scope),
                new UserId("solo"), BuiltInRoles.Agent.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId), GrantEffect.Allow, new AssigneeIsSelfCondition()))).Value);
        }
        Assert.AreEqual(created, (await LinkAsync("agent")).GetString());
        Assert.AreEqual(JsonValueKind.Null, (await LinkAsync("solo")).ValueKind);

        Assert.AreEqual(HttpStatusCode.OK, (await agent.SendAsync(Request(HttpMethod.Put, $"{Api}/conversations/one/status", new { status = "resolved" }))).StatusCode);
        var superseded = await agent.SendAsync(Request(HttpMethod.Post, $"{Api}/conversations/one/replies", new { body = "Wrong place" }));
        Assert.AreEqual(HttpStatusCode.Conflict, superseded.StatusCode);
        var problem = await JsonAsync(superseded);
        Assert.AreEqual("conversation-superseded", problem.GetProperty("code").GetString());
        Assert.AreEqual(created, problem.GetProperty("currentConversationId").GetString());
    }
}

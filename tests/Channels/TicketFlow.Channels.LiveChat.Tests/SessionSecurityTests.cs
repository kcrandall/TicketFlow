using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Realtime;
using TicketFlow.Workspaces;
using static TicketFlow.Channels.LiveChat.Tests.LiveChatHost;

namespace TicketFlow.Channels.LiveChat.Tests;

[TestClass]
public sealed class SessionSecurityTests
{
    [TestMethod]
    public void TokensAreRandomParseableAndOnlyHashedAtRest()
    {
        var id = new VisitorSessionId("vs_abc");
        var first = VisitorSessionTokens.Issue(id);
        var second = VisitorSessionTokens.Issue(id);
        Assert.AreNotEqual(first.Token, second.Token);
        Assert.StartsWith("tfvs1.vs_abc.", first.Token, StringComparison.Ordinal);
        var secret = first.Token["tfvs1.vs_abc.".Length..];
        Assert.AreEqual(52, secret.Length, "256-bit secrets in base32.");
        CollectionAssert.AreEqual(SHA256.HashData(Encoding.ASCII.GetBytes(secret)), first.Hash.ToArray());
        Assert.IsFalse(first.Hash.ToArray().AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(first.Token).AsSpan(0, 32)));
        Assert.AreEqual(id, VisitorSessionTokens.Parse(first.Token)!.Value.Session);
        CollectionAssert.AreEqual(first.Hash.ToArray(), VisitorSessionTokens.Parse(first.Token)!.Value.SecretHash);

        foreach (var malformed in new[] { "", "tfvs1.", "tfvs2.vs_abc." + secret, "tfvs1.vs_abc", "tfvs1..x", $"tfvs1.vs_abc.{secret}!", $"tfvs1.vs_abc.{secret.ToUpperInvariant()}",
            $"tfvs1.vs_abc.{secret[..^1]}", new string('a', 500) })
            Assert.IsNull(VisitorSessionTokens.Parse(malformed), malformed);
        Assert.Contains("redacted", first.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AuthenticationRejectsTamperedExpiredRevokedAndForeignTokens()
    {
        await using var host = await CreateAsync();
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        var stored = grant.Context.Session.Session;
        Assert.IsFalse(stored.TokenHash.ToArray().AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(grant.Token)), "The token itself is never stored.");
        Assert.AreEqual(stored.Id, Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)).Session.Session.Id);

        var tampered = grant.Token[..^1] + (grant.Token[^1] == 'a' ? 'b' : 'a');
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, tampered, Origin)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token.Replace(stored.Id.Value, "vs_other"), Origin)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(new TicketFlow.Access.AccessPartition("other", "project", "test", "app"), grant.Token, Origin)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, "garbage", Origin)));

        host.Host.Clock.Advance(TimeSpan.FromDays(30));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)), "Expired sessions fail.");
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.ListConversationsAsync(grant.Context)), "Existing contexts re-check expiry.");

        var other = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        Assert.IsTrue(Value(await host.Visitors.EndSessionAsync(other.Context)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, other.Token, Origin)), "Revoked sessions fail.");
    }

    [TestMethod]
    public async Task RotationKeepsThePreviousTokenOnlyForTheGraceWindow()
    {
        await using var host = await CreateAsync(options: options => { options.TokenRotationInterval = TimeSpan.FromHours(1); options.TokenRotationGrace = TimeSpan.FromMinutes(2); });
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        host.Host.Clock.Advance(TimeSpan.FromHours(2));
        var context = Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin));
        Assert.IsTrue(context.RotationRecommended);

        var rotated = Value(await host.Visitors.RotateTokenAsync(context));
        Assert.AreNotEqual(grant.Token, rotated.Token);
        Assert.AreEqual(host.Host.Clock.GetUtcNow() + TimeSpan.FromDays(30), rotated.Context.Session.Session.ExpiresAt, "Rotation extends the session.");
        Assert.IsFalse(Value(await host.Visitors.AuthenticateAsync(host.Partition, rotated.Token!, Origin)).RotationRecommended);
        Assert.IsNotNull(Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)), "The previous token works during the grace window.");
        host.Host.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)));
        Assert.IsNotNull(Value(await host.Visitors.AuthenticateAsync(host.Partition, rotated.Token!, Origin)));
    }

    [TestMethod]
    public async Task ARotatedOutTokenConnectionStopsReceivingPrivateRepliesOnceItsGraceWindowEnds()
    {
        await using var host = await CreateAsync(options: options => { options.TokenRotationInterval = TimeSpan.FromHours(1); options.TokenRotationGrace = TimeSpan.FromMinutes(2); });
        var grant = await host.StartAsync();
        var accepted = Value(await host.Visitors.SendMessageAsync(grant.Context, new VisitorMessageDraft("c1", "Where is my order?")));
        var conversation = accepted.Conversation;
        var oldTab = await host.ConnectVisitorAsync(grant.Context, "old-tab");

        host.Host.Clock.Advance(TimeSpan.FromHours(2));
        var rotated = Value(await host.Visitors.RotateTokenAsync(Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin))));
        Assert.IsNotNull(rotated.Token);
        var newTab = await host.ConnectVisitorAsync(rotated.Context, "new-tab");
        oldTab.Clear();

        // Inside the grace window the rotated-out token is still accepted, so both connections get the reply.
        Assert.IsInstanceOfType<ConversationApplied>((await host.Host.Replies.ReplyAsync(host.Host.Agent, conversation, new OutgoingMessageDraft("Ships today"))).Value);
        await host.Host.DispatchAsync();
        Assert.AreEqual("Ships today", oldTab.Events<VisitorMessageEvent>().Single().Body);
        Assert.AreEqual("Ships today", newTab.Events<VisitorMessageEvent>().Single().Body);
        Assert.IsFalse(oldTab.ClosedByServer);
        oldTab.Clear();
        newTab.Clear();

        // The session stays live under the new token, but the old connection's credential expired with the grace window.
        host.Host.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.IsInstanceOfType<ConversationApplied>((await host.Host.Replies.ReplyAsync(host.Host.Agent, conversation, new OutgoingMessageDraft("Tracking: secret-link"))).Value);
        await host.Host.DispatchAsync();
        Assert.IsEmpty(oldTab.Received, "A connection whose token was rotated out past its grace window receives no private replies.");
        Assert.IsTrue(oldTab.ClosedByServer, "The expired connection is closed.");
        Assert.IsEmpty(host.Registry.Topics("old-tab"), "The expired connection is unsubscribed.");
        Assert.AreEqual("Tracking: secret-link", newTab.Events<VisitorMessageEvent>().Single().Body, "The current token's connection keeps receiving replies.");
        Assert.IsFalse(newTab.ClosedByServer);
        Assert.HasCount(1, host.Registry.Topics("new-tab"));

        // Typing and other visitor-facing events follow the same rule for the surviving connection.
        Assert.IsInstanceOfType<RealtimeActionApplied>((await host.Host.Services.GetRequiredService<IRealtimeAgentActions>().SetTypingAsync(host.Host.Agent, conversation, true)).Value);
        Assert.HasCount(1, newTab.Events<TypingEvent>());
        Assert.IsEmpty(oldTab.Received);
    }

    [TestMethod]
    public async Task TheCredentialValidatorAcceptsOnlyALiveSessionsAcceptedTokenInItsExactScope()
    {
        await using var host = await CreateAsync();
        var grant = await host.StartAsync();
        var accepted = Value(await host.Visitors.SendMessageAsync(grant.Context, new VisitorMessageDraft("c1", "Hello")));
        var tab = await host.ConnectVisitorAsync(grant.Context, "tab");
        tab.Clear();
        var store = (InMemoryLiveChatStore)host.Host.Services.GetRequiredService<ILiveChatSessionStore>();
        var validator = new LiveChatVisitorCredentialValidator(store, host.Host.Clock);
        Assert.IsTrue(await validator.IsAcceptedAsync(grant.Context.ToSubscriber()));
        Assert.IsTrue(await validator.IsAcceptedAsync(new VisitorSubscriber(host.Scope, grant.Context.Session.Session.Id)), "Unbound subscribers are not checked.");
        Assert.IsFalse(await validator.IsAcceptedAsync(new VisitorSubscriber(host.Scope, grant.Context.Session.Session.Id, credential: new byte[32])), "An unknown token is not accepted.");
        var otherScope = TicketFlow.Testing.TestScopes.Create(workspaceId: "other-workspace");
        Assert.IsFalse(await validator.IsAcceptedAsync(new VisitorSubscriber(otherScope, grant.Context.Session.Session.Id, credential: grant.Context.ToSubscriber().Credential)),
            "A session is only accepted in its exact scope.");
        Assert.IsInstanceOfType<ConversationApplied>((await host.Host.Replies.ReplyAsync(host.Host.Agent, accepted.Conversation, new OutgoingMessageDraft("Hi"))).Value);
        await host.Host.DispatchAsync();
        Assert.AreEqual("Hi", tab.Events<VisitorMessageEvent>().Single().Body);
    }

    [TestMethod]
    public async Task AGraceWindowPreviousTokenCanStillChatButNeverRotateOrElevateTheSession()
    {
        await using var host = await CreateAsync(options: options => { options.TokenRotationInterval = TimeSpan.FromHours(1); options.TokenRotationGrace = TimeSpan.FromMinutes(5); });
        var grant = await host.StartAsync();
        host.Host.Clock.Advance(TimeSpan.FromHours(2));
        var rotated = Value(await host.Visitors.RotateTokenAsync(Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin))));
        Assert.IsNotNull(rotated.Token);

        // The superseded token still authenticates during the grace window for ordinary reads and messages.
        var stale = Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin));
        Assert.IsFalse(stale.RotationRecommended);
        var accepted = Value(await host.Visitors.SendMessageAsync(stale, new VisitorMessageDraft("c1", "still here")));
        Assert.IsNotNull(Value(await host.Visitors.ReadMessagesAsync(stale, accepted.Conversation)));

        // ...but it can never rotate the session (minting a token for itself) or elevate its identity, even once rotation is due again.
        var before = rotated.Context.Session.Revision;
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.RotateTokenAsync(stale)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.IdentifyAsync(stale,
            new HmacVisitorIdentification("user-42", VisitorIdentityHmac.Compute(Secret, "user-42")))));
        host.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.RotateTokenAsync(Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)))));

        // The current holder is never locked out.
        var current = Value(await host.Visitors.AuthenticateAsync(host.Partition, rotated.Token, Origin));
        Assert.AreEqual(before, current.Session.Revision, "Refused rotations write nothing.");
        Assert.IsTrue(VisitorSessionTokens.VerifyCurrent(current.Session.Session, VisitorSessionTokens.Parse(rotated.Token)!.Value.SecretHash));
        Assert.IsFalse(VisitorSessionTokens.VerifyCurrent(current.Session.Session, VisitorSessionTokens.Parse(grant.Token)!.Value.SecretHash),
            "The grace-window previous token is never the current token.");
    }

    [TestMethod]
    public async Task ConcurrentTabsDoNotRotateTwice()
    {
        await using var host = await CreateAsync(options: options => options.TokenRotationInterval = TimeSpan.FromHours(1));
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        host.Host.Clock.Advance(TimeSpan.FromHours(2));
        var firstTab = Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin));
        var secondTab = Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin));
        Assert.IsTrue(firstTab.RotationRecommended && secondTab.RotationRecommended);

        var rotated = Value(await host.Visitors.RotateTokenAsync(firstTab));
        Assert.IsNotNull(rotated.Token);
        var skipped = Value(await host.Visitors.RotateTokenAsync(secondTab));
        Assert.IsNull(skipped.Token, "The reloaded session was rotated moments ago by the other tab.");
        Assert.AreEqual(rotated.Context.Session.Revision, skipped.Context.Session.Revision, "Skipping writes nothing.");
        Assert.IsNotNull(Value(await host.Visitors.AuthenticateAsync(host.Partition, rotated.Token, Origin)));
    }

    [TestMethod]
    public void VerificationIsConstantTimeOverBothHashes()
    {
        var token = VisitorSessionTokens.Issue(new VisitorSessionId("vs_x"));
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var session = new VisitorSession(new VisitorSessionId("vs_x"), "cfg", new InboxId("i"), "v", token.Hash, now, now, now.AddDays(1));
        var hash = VisitorSessionTokens.Parse(token.Token)!.Value.SecretHash;
        Assert.IsTrue(VisitorSessionTokens.Verify(session, hash, now));
        Assert.IsFalse(VisitorSessionTokens.Verify(session, new byte[32], now));
        Assert.IsFalse(VisitorSessionTokens.Verify(session, hash.AsSpan(0, 31), now), "Length mismatches fail.");
        var next = VisitorSessionTokens.Issue(new VisitorSessionId("vs_x"));
        var rotated = session.With(tokenHash: next.Hash, previous: (token.Hash, now.AddMinutes(1)));
        Assert.IsTrue(VisitorSessionTokens.Verify(rotated, hash, now));
        Assert.IsFalse(VisitorSessionTokens.Verify(rotated, hash, now.AddMinutes(1)), "The grace window is half-open.");
    }

    [TestMethod]
    public void OriginsNormalizeAndMatchExactly()
    {
        Assert.AreEqual("https://shop.example.com", LiveChatOrigin.Normalize("https://Shop.Example.com:443"));
        Assert.AreEqual("https://shop.example.com", LiveChatOrigin.Normalize("https://shop.example.com/"));
        Assert.AreEqual("http://localhost:5173", LiveChatOrigin.Normalize("http://localhost:5173"));
        Assert.AreEqual("https://xn--bcher-kva.example", LiveChatOrigin.Normalize("https://bücher.example"));
        foreach (var invalid in new[] { null, "", "shop.example.com", "ftp://shop.example.com", "https://user@shop.example.com", "https://shop.example.com/path",
            "https://shop.example.com?x=1", "https://shop.example.com#f", "javascript:alert(1)", "null" })
            Assert.IsNull(LiveChatOrigin.Normalize(invalid), invalid);

        var widget = StoreContracts.LiveChatStoreContract.Widget();
        Assert.IsTrue(LiveChatOrigin.IsAllowed(widget, "https://SHOP.example.com"));
        Assert.IsFalse(LiveChatOrigin.IsAllowed(widget, "http://shop.example.com"), "Scheme must match.");
        Assert.IsFalse(LiveChatOrigin.IsAllowed(widget, "https://shop.example.com:8443"), "Port must match.");
        Assert.IsFalse(LiveChatOrigin.IsAllowed(widget, "https://evil-shop.example.com"));
        Assert.IsFalse(LiveChatOrigin.IsAllowed(widget, "https://shop.example.com.evil.example"));
        Assert.IsFalse(LiveChatOrigin.IsAllowed(widget, null));
    }

    [TestMethod]
    public async Task OriginChecksGuardWidgetSessionAndAuthentication()
    {
        await using var host = await CreateAsync();
        Assert.AreEqual(LiveChatRefusal.OriginNotAllowed, Refusal(await host.Visitors.GetWidgetAsync(host.Partition, WidgetKey, "https://evil.example")));
        Assert.AreEqual(LiveChatRefusal.OriginNotAllowed, Refusal(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, "https://evil.example")));
        Assert.AreEqual(LiveChatRefusal.OriginNotAllowed, Refusal(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, null)), "Missing origins are refused by default.");
        Assert.AreEqual(LiveChatRefusal.NotFound, Refusal(await host.Visitors.StartSessionAsync(host.Partition, "wk_unknown", Origin)));
        Assert.AreEqual(LiveChatRefusal.NotFound, Refusal(await host.Visitors.StartSessionAsync(new TicketFlow.Access.AccessPartition("other", "project", "test", "app"), WidgetKey, Origin)));
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, "http://localhost:5173"));
        Assert.AreEqual(LiveChatRefusal.OriginNotAllowed, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, "https://evil.example")));
        Assert.IsNotNull(Value(await host.Visitors.AuthenticateAsync(host.Partition, grant.Token, Origin)));

        await using var lenient = await CreateAsync(options: options => options.AllowMissingOrigin = true);
        Assert.IsNotNull(Value(await lenient.Visitors.StartSessionAsync(lenient.Partition, WidgetKey, null)));
    }

    [TestMethod]
    public void HmacSignaturesVerifyInConstantTime()
    {
        var signature = VisitorIdentityHmac.Compute(Secret, "user-42");
        CollectionAssert.AreEqual(HMACSHA256.HashData(Secret, Encoding.UTF8.GetBytes("user-42")), Convert.FromHexString(signature));
        Assert.IsTrue(VisitorIdentityHmac.Verify(Secret, "user-42", signature));
        Assert.IsTrue(VisitorIdentityHmac.Verify(Secret, "user-42", signature.ToUpperInvariant()));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Secret, "user-43", signature));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Secret, "user-42", signature[..^2] + "00"));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Secret, "user-42", signature[..62]));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Secret, "user-42", new string('z', 64)));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Secret, "user-42", null));
        Assert.IsFalse(VisitorIdentityHmac.Verify(Encoding.UTF8.GetBytes("another-secret-of-at-least-32-bytes!!!"), "user-42", signature));
        Assert.Throws<ArgumentException>(() => VisitorIdentityHmac.Compute(new byte[16], "user-42"));
    }

    [TestMethod]
    public async Task VerifiedVisitorsBecomeVerifiedExternalUserContacts()
    {
        await using var host = await CreateAsync();
        var grant = await host.StartAsync();
        Assert.AreEqual(LiveChatRefusal.IdentityRejected, Refusal(await host.Visitors.IdentifyAsync(grant.Context, new HmacVisitorIdentification("user-42", new string('0', 64)))));
        Assert.AreEqual(LiveChatRefusal.IdentityRejected, Refusal(await host.Visitors.IdentifyAsync(grant.Context, new SignedTokenVisitorIdentification("good-token"))),
            "The widget disables signed tokens.");
        var identified = Value(await host.Visitors.IdentifyAsync(grant.Context, new HmacVisitorIdentification("user-42", VisitorIdentityHmac.Compute(Secret, "user-42"))));
        var context = identified.Context;
        Assert.IsNotNull(identified.Token);
        Assert.AreNotEqual(grant.Token, identified.Token);
        Assert.AreEqual(new VerifiedVisitorIdentity("shop", "user-42", VisitorVerificationMethod.Hmac, host.Host.Clock.GetUtcNow()), context.Session.Session.Identity);
        Assert.AreEqual(LiveChatRefusal.Invalid, Refusal(await host.Visitors.IdentifyAsync(context, new HmacVisitorIdentification("user-7", VisitorIdentityHmac.Compute(Secret, "user-7")))));

        var accepted = Value(await host.Visitors.SendMessageAsync(context, new VisitorMessageDraft("c1", "Hello")));
        var conversation = (await host.Host.Services.GetRequiredService<TicketFlow.Conversations.IConversationStore>().GetAsync(host.Scope, accepted.Conversation))!;
        var contact = (await host.Host.Services.GetRequiredService<IContactStore>().GetAsync(host.Scope, conversation.Conversation.Contact))!;
        var identity = contact.Contact.Identities.Single();
        Assert.AreEqual(ContactIdentityKind.ExternalUser, identity.Address.Kind);
        Assert.AreEqual("shop", identity.Address.Namespace);
        Assert.IsTrue(identity.Verification.IsVerified);
    }

    [TestMethod]
    public async Task SignedTokensUseTheValidatorAndAnonymousVisitorsAreClaimed()
    {
        var widget = new LiveChatWidget("cfg-chat", new InboxId("chat-inbox"), [Origin], identity: new LiveChatIdentityPolicy("app", allowHmac: false, allowSignedToken: true));
        await using var host = await CreateAsync(widget);
        var anonymous = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        var accepted = Value(await host.Visitors.SendMessageAsync(anonymous.Context, new VisitorMessageDraft("c1", "Hi")));
        var conversation = (await host.Host.Services.GetRequiredService<TicketFlow.Conversations.IConversationStore>().GetAsync(host.Scope, accepted.Conversation))!;
        var claimed = (await host.Host.Services.GetRequiredService<IContactStore>().GetAsync(host.Scope, conversation.Conversation.Contact))!.Contact.Identities.Single();
        Assert.AreEqual(ContactIdentityKind.WidgetVisitor, claimed.Address.Kind);
        Assert.IsFalse(claimed.Verification.IsVerified);

        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        Assert.AreEqual(LiveChatRefusal.IdentityRejected, Refusal(await host.Visitors.IdentifyAsync(grant.Context, new HmacVisitorIdentification("u", VisitorIdentityHmac.Compute(Secret, "u")))));
        Assert.AreEqual(LiveChatRefusal.IdentityRejected, Refusal(await host.Visitors.IdentifyAsync(grant.Context, new SignedTokenVisitorIdentification("bad-token"))));
        var verified = Value(await host.Visitors.IdentifyAsync(grant.Context, new SignedTokenVisitorIdentification("good-token"))).Context;
        Assert.AreEqual("idf", verified.Session.Session.Identity!.Namespace);
        Assert.AreEqual("subject-7", verified.Session.Session.Identity.Value);
        Assert.AreEqual("Grace", verified.Session.Session.DisplayName);
    }

    [TestMethod]
    public async Task RequiredVerificationBlocksAnonymousMessages()
    {
        var widget = new LiveChatWidget("cfg-chat", new InboxId("chat-inbox"), [Origin], identity: new LiveChatIdentityPolicy("shop", requireVerified: true));
        await using var host = await CreateAsync(widget);
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));
        Assert.IsTrue(grant.Widget.RequireVerifiedIdentity);
        Assert.AreEqual(LiveChatRefusal.IdentityRequired, Refusal(await host.Visitors.SendMessageAsync(grant.Context, new VisitorMessageDraft("c1", "Hi"))));
        var context = Value(await host.Visitors.IdentifyAsync(grant.Context, new HmacVisitorIdentification("user-1", VisitorIdentityHmac.Compute(Secret, "user-1")))).Context;
        Assert.IsNotNull(Value(await host.Visitors.SendMessageAsync(context, new VisitorMessageDraft("c1", "Hi"))));
    }

    [TestMethod]
    public async Task UploadAttachmentEnforcesRequireVerifiedAndEnabledInbox()
    {
        var widget = new LiveChatWidget("cfg-chat", new InboxId("chat-inbox"), [Origin],
            attachments: new LiveChatAttachmentPolicy(1024, ["image/png"]),
            identity: new LiveChatIdentityPolicy("shop", requireVerified: true));
        await using var host = await CreateAsync(widget);
        var grant = Value(await host.Visitors.StartSessionAsync(host.Partition, WidgetKey, Origin));

        // Unverified visitor cannot upload attachments when RequireVerified is enabled; stream is never consumed.
        using var unverifiedStream = new MemoryStream([1, 2, 3, 4]);
        Assert.AreEqual(LiveChatRefusal.IdentityRequired, Refusal(await host.Visitors.UploadAttachmentAsync(grant.Context, "a.png", "image/png", unverifiedStream)));
        Assert.AreEqual(0L, unverifiedStream.Position);

        // Once verified, uploading succeeds.
        var verified = Value(await host.Visitors.IdentifyAsync(grant.Context, new HmacVisitorIdentification("user-1", VisitorIdentityHmac.Compute(Secret, "user-1")))).Context;
        var uploaded = Value(await host.Visitors.UploadAttachmentAsync(verified, "a.png", "image/png", new MemoryStream([1, 2, 3, 4])));
        Assert.AreEqual(4, uploaded.SizeBytes);

        // Disabling the inbox refuses subsequent uploads without reading the stream.
        var inboxes = host.Host.Services.GetRequiredService<IInboxStore>();
        Assert.IsInstanceOfType<StoreApplied<StoredInbox>>((await inboxes.UpdateAsync(host.Scope,
            new Inbox(new InboxId("chat-inbox"), "Chat", new ChannelBinding(new ChannelKind("livechat"), "cfg-chat"), enabled: false), 1)).Value);
        using var disabledStream = new MemoryStream([5, 6, 7, 8]);
        Assert.AreEqual(LiveChatRefusal.Unavailable, Refusal(await host.Visitors.UploadAttachmentAsync(verified, "b.png", "image/png", disabledStream)));
        Assert.AreEqual(0L, disabledStream.Position);
    }

    [TestMethod]
    public async Task IdentifyRotatesSessionTokenWithoutGraceWindowAndInvalidatesPreElevationAccess()
    {
        await using var host = await CreateAsync(options: options =>
        {
            options.TokenRotationInterval = TimeSpan.FromHours(1);
            options.TokenRotationGrace = TimeSpan.FromMinutes(10);
        });
        var grant = await host.StartAsync();
        var initialToken = grant.Token;

        // Perform a routine anonymous rotation so PreviousTokenHash is populated before elevation.
        host.Host.Clock.Advance(TimeSpan.FromHours(2));
        var beforeRotate = Value(await host.Visitors.AuthenticateAsync(host.Partition, initialToken, Origin));
        var anonRotated = Value(await host.Visitors.RotateTokenAsync(beforeRotate));
        var preElevationToken = anonRotated.Token!;
        var preElevationContext = anonRotated.Context;
        Assert.IsNotNull(preElevationContext.Session.Session.PreviousTokenHash);

        // Attacker holds a live pre-elevation context and realtime connection.
        var attackerContext = Value(await host.Visitors.AuthenticateAsync(host.Partition, preElevationToken, Origin));
        var attackerConnection = await host.ConnectVisitorAsync(attackerContext, "attacker-conn");

        // Victim elevates the session to a verified identity.
        var identified = Value(await host.Visitors.IdentifyAsync(preElevationContext, new HmacVisitorIdentification("user-42", VisitorIdentityHmac.Compute(Secret, "user-42"))));
        Assert.IsNotNull(identified.Token, "Elevating an anonymous session must issue a fresh token.");
        Assert.AreNotEqual(preElevationToken, identified.Token);
        Assert.AreNotEqual(initialToken, identified.Token);
        Assert.IsNull(identified.Context.Session.Session.PreviousTokenHash, "Pre-elevation tokens must not receive a grace window.");
        Assert.IsNull(identified.Context.Session.Session.PreviousTokenValidUntil);
        Assert.IsFalse(identified.Context.RotationRecommended);

        // Pre-elevation tokens (both current-before-identify and prior grace token) are immediately rejected.
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, preElevationToken, Origin)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.AuthenticateAsync(host.Partition, initialToken, Origin)));

        // Pre-elevation realtime connection is ended and closed by the server.
        var ended = attackerConnection.Events<VisitorSessionEndedEvent>().SingleOrDefault();
        Assert.IsNotNull(ended);
        Assert.AreEqual(VisitorSessionEnd.Rotated, ended.Reason);
        Assert.AreEqual(identified.Context.Session.Revision, ended.BeforeRevision);
        Assert.IsTrue(attackerConnection.ClosedByServer);
        Assert.IsEmpty(host.Registry.Topics("attacker-conn"));

        // Pre-elevation contexts cannot read, write, upload, rotate, or revoke the elevated session.
        var elevatedContext = identified.Context;
        var accepted = Value(await host.Visitors.SendMessageAsync(elevatedContext, new VisitorMessageDraft("c1", "Secret authenticated message")));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.SendMessageAsync(attackerContext, new VisitorMessageDraft("c2", "forged"))));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.ReadMessagesAsync(attackerContext, accepted.Conversation)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.ListConversationsAsync(attackerContext)));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.UploadAttachmentAsync(attackerContext, "a.png", "image/png", new MemoryStream([1, 2]))));
        Assert.AreEqual(LiveChatRefusal.Unauthenticated, Refusal(await host.Visitors.EndSessionAsync(attackerContext)));

        // The rotated token authenticates cleanly and accesses the verified session.
        var reauthenticated = Value(await host.Visitors.AuthenticateAsync(host.Partition, identified.Token!, Origin));
        Assert.AreEqual("user-42", reauthenticated.Session.Session.Identity!.Value);
        Assert.HasCount(1, Value(await host.Visitors.ReadMessagesAsync(reauthenticated, accepted.Conversation)).Messages);

        // Idempotent re-identify with the same identity does not rotate again.
        var reidentified = Value(await host.Visitors.IdentifyAsync(reauthenticated, new HmacVisitorIdentification("user-42", VisitorIdentityHmac.Compute(Secret, "user-42"))));
        Assert.IsNull(reidentified.Token);
        Assert.IsNotNull(Value(await host.Visitors.AuthenticateAsync(host.Partition, identified.Token!, Origin)));
    }
}

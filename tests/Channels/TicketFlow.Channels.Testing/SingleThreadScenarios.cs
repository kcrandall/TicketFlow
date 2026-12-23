using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels.Testing;

/// <summary>End-to-end behavior of single-thread channels, run against every store set. Each scenario needs its own host.</summary>
public static class SingleThreadScenarios
{
    private static readonly InboxId WhatsAppInbox = new("wa-inbox");
    private const string Customer = "+15550001111";

    public static FakeChannel Channel() => new(new ChannelKind("whatsapp"),
        new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.ReplyWindow | ChannelFeatures.Templates | ChannelFeatures.Attachments, TimeSpan.FromHours(24),
            maximumAttachments: 1, maximumCaptionLength: 20), ContactIdentityKind.WhatsApp, ContactIdentityKind.ExternalUser);

    private const string UserId = "US.13491208655302741918";

    private static ChannelSenderEvidence Number(string number = Customer) => new(ContactIdentityKind.WhatsApp, number, verified: true);
    private static ChannelSenderEvidence User(string id = UserId) => new(ContactIdentityKind.ExternalUser, id, verified: true, "whatsapp-user");

    private static async Task<InboundResult> SendAsync(ChannelHost host, string id, ChannelSenderEvidence sender, ChannelSenderEvidence? alternate = null, ChannelGroup? group = null, ChannelEntryPoint? entry = null,
        string? name = null, ChannelSenderEvidence? second = null) =>
        await host.Pipeline.ReceiveAsync(host.Worker, new InboundChannelMessage(host.Scope, new ChannelKind("whatsapp"), "cfg-wa", id, sender, host.Clock.GetUtcNow(), bodyText: "Hi " + id,
            externalThreadId: group?.Identity.Value ?? sender.Value, senderDisplayName: name)
        {
            AlternateSenders = [.. new[] { alternate, second }.OfType<ChannelSenderEvidence>()], Group = group, EntryPoint = entry, ThreadFollowsContact = true, CustomerNamespace = "whatsapp-user",
        });

    private static async Task<InboundRecorded> RecordAsync(ChannelHost host, string id, ChannelSenderEvidence sender, ChannelSenderEvidence? alternate = null, ChannelGroup? group = null, ChannelEntryPoint? entry = null,
        string? name = null) => ChannelHost.Is<InboundRecorded>((await SendAsync(host, id, sender, alternate, group, entry, name)).Value);

    private static async Task AllowLinkingAsync(ChannelHost host)
    {
        var role = new AccessRole(new RoleId("linker"), "Linker", [ContactPermissions.Update]);
        Assert.IsInstanceOfType<StoreApplied<StoredAccessRole>>((await host.Services.GetRequiredService<IAccessRoleStore>().CreateAsync(host.Scope, role)).Value);
        await host.GrantAsync(new ApiClientId("channels"), role);
    }

    private static async Task<ContactView> ContactAsync(ChannelHost host, ConversationId id) =>
        ChannelHost.Is<TicketValue<ContactView>>((await host.Contacts.GetAsync(host.Owner, (await ViewAsync(host, id)).Contact)).Value).Value;

    /// <summary>A customer whose number disappears, or appears, stays in the same conversation, and replies use the latest address.</summary>
    public static async Task HiddenNumberAsync(ChannelHost host, FakeChannel channel)
    {
        await AllowLinkingAsync(host);
        var first = await RecordAsync(host, "wamid.1", Number(), alternate: User());
        Assert.HasCount(2, (await ContactAsync(host, first.Conversation)).Identities);
        var hidden = await RecordAsync(host, "wamid.2", User());
        Assert.AreEqual(first.Conversation, hidden.Conversation, "The number is hidden from now on.");
        Assert.IsTrue((await RecordAsync(host, "wamid.2", User())).Replayed);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, first.Conversation)).Value);
        await host.DispatchAsync();
        Assert.AreEqual(UserId, channel.Requests.Single().Recipient.Value);
        Assert.AreEqual(first.Conversation, (await RecordAsync(host, "wamid.3", Number(), alternate: User())).Conversation, "The number is back.");
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, first.Conversation)).Value);
        await host.DispatchAsync();
        Assert.AreEqual(Customer, channel.Requests[^1].Recipient.Value);

        var other = await RecordAsync(host, "wamid.4", User("US.2"));
        Assert.AreNotEqual(first.Conversation, other.Conversation);
        Assert.AreEqual(other.Conversation, (await RecordAsync(host, "wamid.5", Number("+15550002222"), alternate: User("US.2"))).Conversation, "A hidden number revealed later.");
        Assert.AreNotEqual(other.Conversation, (await RecordAsync(host, "wamid.6", Number("+15550003333"), alternate: User("US.2"))).Conversation, "Two numbers of one contact are two chats.");

        await RecordAsync(host, "wamid.7", User());
        Assert.AreNotEqual(first.Conversation, (await RecordAsync(host, "wamid.8", Number("+15550004444"), alternate: User())).Conversation, "Also right after the first number was hidden.");
    }

    private static async Task BlockAsync(ChannelHost host, ContactView contact) =>
        ChannelHost.Is<TicketValue<ContactView>>((await host.Contacts.UpdateAsync(host.Owner, contact.Id, contact.Revision, [new SetContactBlocked(true)])).Value);

    /// <summary>Hiding the number, or pairing it with another contact's, does not lift a block.</summary>
    public static async Task BlockedAddressesAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        async Task RefusedAsync(string id, ChannelSenderEvidence sender, ChannelSenderEvidence? alternate = null) =>
            Assert.AreEqual(InboundRejection.ContactBlocked, ChannelHost.Is<InboundRejected>((await SendAsync(host, id, sender, alternate)).Value).Reason);
        await BlockAsync(host, await ContactAsync(host, (await RecordAsync(host, "wamid.1", Number())).Conversation));
        await RefusedAsync("wamid.2", Number(), alternate: User());
        await RefusedAsync("wamid.3", User());
        await RecordAsync(host, "wamid.4", Number("+15550002222"));
        await RefusedAsync("wamid.5", Number("+15550002222"), alternate: User());
        await RecordAsync(host, "wamid.6", Number("+15550002222"));
    }

    /// <summary>A match that rests on an unproven address never proves another one.</summary>
    public static async Task ClaimedMatchAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        var claimed = new ChannelSenderEvidence(ContactIdentityKind.WhatsApp, Customer, verified: false);
        var known = await RecordAsync(host, "wamid.1", claimed);
        await RecordAsync(host, "wamid.2", Number(), alternate: User());
        Assert.HasCount(1, (await ContactAsync(host, known.Conversation)).Identities);

        var owner = await RecordAsync(host, "wamid.3", Number("+15550002222"));
        await RecordAsync(host, "wamid.4", User("US.2"), alternate: new ChannelSenderEvidence(ContactIdentityKind.WhatsApp, "+15550002222", verified: false));
        Assert.HasCount(1, (await ContactAsync(host, owner.Conversation)).Identities, "An unproven address does not add a proven one.");
    }

    /// <summary>An identifier of another messenger is neither a recorded nor a fallback recipient.</summary>
    public static async Task ForeignNamespaceAsync(ChannelHost host, FakeChannel channel)
    {
        channel.ExternalNamespace = "whatsapp-user";
        ChannelSenderEvidence Telegram(string id) => new(ContactIdentityKind.ExternalUser, id, verified: true, "telegram");
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, (await RecordAsync(host, "wamid.1", Telegram("42"))).Conversation)).Value);
        await host.DispatchAsync();
        Assert.IsEmpty(channel.Requests);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, (await RecordAsync(host, "wamid.2", Telegram("43"), alternate: User())).Conversation)).Value);
        await host.DispatchAsync();
        Assert.AreEqual(UserId, channel.Requests.Single().Recipient.Value);
    }

    /// <summary>Without <c>contact:update</c>, or when two contacts own the addresses, the message is still recorded for the main address.</summary>
    public static async Task ConflictingAddressesAsync(ChannelHost host)
    {
        var known = await RecordAsync(host, "wamid.1", Number(), alternate: User());
        Assert.HasCount(2, (await ContactAsync(host, known.Conversation)).Identities);
        var number = await RecordAsync(host, "wamid.2", Number("+15550002222"));
        Assert.AreEqual(number.Conversation, (await RecordAsync(host, "wamid.3", Number("+15550002222"), alternate: User("US.2"))).Conversation);
        Assert.HasCount(1, (await ContactAsync(host, number.Conversation)).Identities, "The worker may not change contacts.");
        await AllowLinkingAsync(host);
        Assert.AreEqual(number.Conversation, (await RecordAsync(host, "wamid.4", Number("+15550002222"), alternate: User())).Conversation, "The number decides when both addresses are taken.");
        Assert.HasCount(1, (await ContactAsync(host, number.Conversation)).Identities);
    }

    /// <summary>A group is one conversation with the group; its members are the authors, and a blocked member is silenced alone.</summary>
    public static async Task GroupAsync(ChannelHost host, FakeChannel channel)
    {
        var group = new ChannelGroup(new ChannelSenderEvidence(ContactIdentityKind.ExternalUser, "group-1", verified: true, "whatsapp-group"), "Order 42");
        var direct = await RecordAsync(host, "wamid.0", Number(), name: "Ada");
        var first = await RecordAsync(host, "wamid.1", Number(), group: group, name: "Ada");
        var second = await RecordAsync(host, "wamid.2", Number("+15550002222"), group: group, name: "Grace");
        Assert.AreEqual(first.Conversation, second.Conversation);
        Assert.AreNotEqual(direct.Conversation, first.Conversation, "A member's own chat stays private.");
        Assert.AreEqual("Order 42", (await ContactAsync(host, first.Conversation)).Profile.DisplayName);
        var page = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, first.Conversation)).Value);
        var authors = page.Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>().Select(message => ((ContactParty)message.Sender.Value!).Contact).ToList();
        var ada = (await ContactAsync(host, direct.Conversation)).Id;
        Assert.AreEqual(ada, authors[0]);
        Assert.AreNotEqual(ada, authors[1]);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, first.Conversation)).Value);
        await host.DispatchAsync();
        Assert.AreEqual("group-1", channel.Requests.Single().Recipient.Value);

        await BlockAsync(host, await ContactAsync(host, direct.Conversation));
        Assert.AreEqual(InboundRejection.ContactBlocked, ChannelHost.Is<InboundRejected>((await SendAsync(host, "wamid.3", Number(), group: group)).Value).Reason);
        Assert.AreEqual(first.Conversation, (await RecordAsync(host, "wamid.4", Number("+15550002222"), group: group)).Conversation);
    }

    /// <summary>
    /// A number that arrives with another provider identifier has a new owner: they get their own contact, unless the previous owner was
    /// blocked. Identifiers of a contact without conversations here, or of another form, prove nothing.
    /// </summary>
    public static async Task NumberChangesHandsAsync(ChannelHost host, FakeChannel channel, bool blocked)
    {
        await AllowLinkingAsync(host);
        var before = await RecordAsync(host, "wamid.1", Number(), alternate: User());
        Assert.AreEqual(before.Conversation, (await RecordAsync(host, "wamid.2", Number(), alternate: User("US.ENT.9"))).Conversation, "Another form of identifier for the same customer.");
        if (blocked)
        {
            await BlockAsync(host, await ContactAsync(host, before.Conversation));
            Assert.AreEqual(InboundRejection.ContactBlocked, ChannelHost.Is<InboundRejected>((await SendAsync(host, "wamid.3", Number(), alternate: User("US.2"))).Value).Reason);
            return;
        }
        host.Clock.Advance(TimeSpan.FromHours(30));
        var after = ChannelHost.Is<InboundRecorded>((await SendAsync(host, "wamid.3", Number(), alternate: User("US.2"), second: User("US.ENT.2"))).Value);
        ChannelHost.Is<ReplyWindowClosed>((await ReplyAsync(host, before.Conversation)).Value);
        // The new owner answers a conversation an agent started for them; redelivery must not count for the number either.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var started = new ConversationId("agent-started");
        ChannelHost.Is<ConversationApplied>((await host.Conversations.StartAsync(host.Agent, new StartConversationRequest(WhatsAppInbox, (await ViewAsync(host, after.Conversation)).Contact, Id: started))).Value);
        for (var delivery = 0; delivery < 2; delivery++)
            Assert.AreEqual(started, (await RecordAsync(host, "wamid.answer", Number(), alternate: User("US.2"))).Conversation);
        ChannelHost.Is<ReplyWindowClosed>((await ReplyAsync(host, before.Conversation)).Value);
        await StatusAsync(host, started, ConversationStatus.Closed);
        channel.Then(new ChannelSendRejected("rate_limited", true));
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, after.Conversation)).Value);
        for (var run = 0; run < 2; run++)
        {
            await host.DispatchAsync();
            host.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.HasCount(2, channel.Requests, "The refused reply is sent again.");
        Assert.IsTrue(channel.Requests.All(request => request.Recipient.Value == "US.2"));
        Assert.AreNotEqual(before.Conversation, after.Conversation);
        var previous = await ContactAsync(host, before.Conversation);
        var owner = await ContactAsync(host, after.Conversation);
        Assert.AreNotEqual(previous.Id, owner.Id);
        Assert.IsFalse(previous.Identities.Any(identity => identity.Value == "US.2"), "The new owner is not added to the previous one.");
        Assert.AreEqual(after.Conversation, (await RecordAsync(host, "wamid.4", Number(), alternate: User("US.2"))).Conversation);
        Assert.AreEqual(after.Conversation, (await RecordAsync(host, "wamid.5", User("US.2"))).Conversation, "The number is hidden later.");
        Assert.AreEqual(before.Conversation, (await RecordAsync(host, "wamid.6", User())).Conversation, "The previous owner is still themselves.");
    }

    /// <summary>A contact known by one form of identifier contradicts a sender who brings both.</summary>
    public static async Task NumberChangesHandsBothFormsAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        var before = await RecordAsync(host, "wamid.1", Number(), alternate: User());
        var after = ChannelHost.Is<InboundRecorded>((await SendAsync(host, "wamid.2", Number(), alternate: User("US.2"), second: User("US.ENT.2"))).Value);
        Assert.AreNotEqual(before.Conversation, after.Conversation);
        Assert.HasCount(2, (await ContactAsync(host, before.Conversation)).Identities);
    }

    /// <summary>A redelivery repairs a state that was never written, with the new owner's identifier.</summary>
    public static async Task NumberChangesHandsLostStateAsync(ChannelHost host, LosingStates states)
    {
        await AllowLinkingAsync(host);
        await RecordAsync(host, "wamid.1", Number(), alternate: User());
        states.Lose = true;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => SendAsync(host, "wamid.2", Number(), alternate: User("US.2")));
        states.Lose = false;
        var repaired = await RecordAsync(host, "wamid.2", Number(), alternate: User("US.2"));
        Assert.IsTrue(repaired.Replayed);
        var state = (await host.States.GetAsync(host.Scope, repaired.Conversation))!.State;
        Assert.AreEqual("US.2", state.Recipient.Value);
        Assert.AreEqual("US.2", state.ExternalThreadId);
    }

    public sealed class LosingStates(IChannelConversationStateStore inner) : IChannelConversationStateStore
    {
        public bool Lose { get; set; }
        public Task<IReadOnlyList<ConversationId>> FindByThreadAsync(TicketScope scope, InboxId inbox, ChannelKind channel, string externalThreadId, ContactId contact, CancellationToken cancellationToken = default) =>
            inner.FindByThreadAsync(scope, inbox, channel, externalThreadId, contact, cancellationToken);
        public Task<bool> DeleteAsync(TicketScope scope, ConversationId conversation, CancellationToken cancellationToken = default) => inner.DeleteAsync(scope, conversation, cancellationToken);
        public Task<StoredChannelConversationState?> GetAsync(TicketScope scope, ConversationId conversation, CancellationToken cancellationToken = default) => inner.GetAsync(scope, conversation, cancellationToken);
        public Task<StoreWriteResult<StoredChannelConversationState, ChannelWriteRejection>> WriteAsync(TicketScope scope, ChannelConversationState state, long? expectedRevision, CancellationToken cancellationToken = default) =>
            Lose ? throw new InvalidOperationException("The worker stopped.") : inner.WriteAsync(scope, state, expectedRevision, cancellationToken);
    }

    /// <summary>A contact without conversations in this inbox was learned from another business account, whose identifiers differ.</summary>
    public static async Task KnownElsewhereAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        var verified = new IdentityVerified("whatsapp", host.Clock.GetUtcNow());
        var known = ChannelHost.Is<ContactCreated>((await host.Contacts.ResolveAsync(host.Worker, new ContactResolveRequest(
            [new((ContactIdentityAddress)ContactIdentityAddress.Normalize(ContactIdentityKind.WhatsApp, Customer).Value!, verified), new((ContactIdentityAddress)ContactIdentityAddress.Normalize(ContactIdentityKind.ExternalUser, UserId, "whatsapp-user").Value!, verified)]))).Value).Contact;
        var contact = await ContactAsync(host, (await RecordAsync(host, "wamid.1", Number(), alternate: User("US.2"))).Conversation);
        Assert.AreEqual(known.Id, contact.Id);
        Assert.HasCount(3, contact.Identities);
    }

    /// <summary>A contact merged from a group and a member keeps the private chat out of the group conversation.</summary>
    public static async Task MergedGroupAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        var group = new ChannelGroup(new ChannelSenderEvidence(ContactIdentityKind.ExternalUser, "group-1", verified: true, "whatsapp-group"), "Order 42");
        var together = await RecordAsync(host, "wamid.1", Number("+15550002222"), group: group);
        var author = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, together.Conversation)).Value).Events
            .Select(item => item.Event.Event.Value).OfType<MessageEvent>().Select(message => ((ContactParty)message.Sender.Value!).Contact).Single();
        var target = await ContactAsync(host, together.Conversation);
        var source = ChannelHost.Is<TicketValue<ContactView>>((await host.Contacts.GetAsync(host.Owner, author)).Value).Value;
        ChannelHost.Is<TicketValue<ContactMergeOutcome>>((await host.Contacts.MergeAsync(host.Owner, new ContactMergeRequest(target.Id, target.Revision, source.Id, source.Revision))).Value);
        await host.DispatchAsync();
        var direct = await RecordAsync(host, "wamid.2", Number("+15550002222"));
        Assert.AreEqual(target.Id, (await ViewAsync(host, direct.Conversation)).Contact);
        Assert.AreNotEqual(together.Conversation, direct.Conversation, "Otherwise the private message is answered in the group.");
        var started = new ConversationId("agent-started");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        ChannelHost.Is<ConversationApplied>((await host.Conversations.StartAsync(host.Agent, new StartConversationRequest(WhatsAppInbox, target.Id, Id: started))).Value);
        Assert.AreEqual(together.Conversation, (await RecordAsync(host, "wamid.3", Number("+15550003333"), group: group)).Conversation, "A group never joins a conversation started with one person.");
    }

    /// <summary>The customer's answer reaches the conversation an agent started without a thread, on that phone number only.</summary>
    public static async Task AgentStartedAsync(ChannelHost host)
    {
        await AllowLinkingAsync(host);
        var first = await RecordAsync(host, "wamid.1", Number());
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var contact = (await ViewAsync(host, first.Conversation)).Contact;
        var started = new ConversationId("agent-started");
        ChannelHost.Is<ConversationApplied>((await host.Conversations.StartAsync(host.Agent, new StartConversationRequest(WhatsAppInbox, contact, Id: started))).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(started, (await RecordAsync(host, "wamid.2", Number())).Conversation, "Active wins over the resolved one.");
        Assert.AreEqual(started, (await RecordAsync(host, "wamid.3", Number())).Conversation);
        Assert.IsTrue((await RecordAsync(host, "wamid.2", Number())).Replayed);
        Assert.AreEqual(started, ChannelHost.Is<ConversationSuperseded>((await ReplyAsync(host, first.Conversation)).Value).Current, "The customer continues in the one the agent started.");
        await RecordAsync(host, "wamid.link", Number(), alternate: User());
        Assert.AreEqual(started, (await RecordAsync(host, "wamid.hidden", User())).Conversation, "The number is hidden from now on.");
        var second = await RecordAsync(host, "wamid.second", Number("+15550002222"), alternate: User());
        Assert.AreEqual(contact, (await ViewAsync(host, second.Conversation)).Contact);
        Assert.AreNotEqual(started, second.Conversation, "Another number is another chat.");
        await StatusAsync(host, started, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(started, (await RecordAsync(host, "wamid.4", Number())).Conversation, "Resolved last, and the inbox is locked.");
        await StatusAsync(host, started, ConversationStatus.Resolved);
        await StatusAsync(host, first.Conversation, ConversationStatus.Open);
        Assert.AreEqual(first.Conversation, ChannelHost.Is<ConversationSuperseded>((await ReplyAsync(host, started)).Value).Current);
        await StatusAsync(host, started, ConversationStatus.Closed);
        Assert.AreEqual(first.Conversation, (await RecordAsync(host, "wamid.5", Number())).Conversation);
    }

    /// <summary>A new conversation inherits from the latest one, also when an agent had started that one.</summary>
    public static async Task CarryOverFromAgentStartedAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, carryOver: InboxCarryOver.Assignee));
        var first = (await ReceiveAsync(host, "wamid.1")).Conversation;
        ChannelHost.Is<ConversationApplied>((await host.Conversations.AssignAsync(host.Owner, first, new UserId("viewer"))).Value);
        await StatusAsync(host, first, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var started = new ConversationId("agent-started");
        ChannelHost.Is<ConversationApplied>((await host.Conversations.StartAsync(host.Agent, new StartConversationRequest(WhatsAppInbox, (await ViewAsync(host, first)).Contact, Assignee: new UserId("agent"), Id: started))).Value);
        Assert.AreEqual(started, (await ReceiveAsync(host, "wamid.2")).Conversation);
        await StatusAsync(host, started, ConversationStatus.Closed);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(new UserId("agent"), (await ViewAsync(host, (await ReceiveAsync(host, "wamid.3")).Conversation)).Assignee);
    }

    /// <summary>Of two resolved conversations the one an agent wrote in last takes the answer.</summary>
    public static async Task ResolvedOrderAsync(ChannelHost host)
    {
        var splits = host.Services.GetRequiredService<IConversationSplitService>();
        var old = (await ReceiveAsync(host, "wamid.1")).Conversation;
        var newer = ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, old, new("r1"))).Value).Created;
        foreach (var id in new[] { old, newer })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await StatusAsync(host, id, ConversationStatus.Resolved);
        }
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, old)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(old, (await ReceiveAsync(host, "wamid.2")).Conversation);
    }

    /// <summary>A deleted team is dropped when it was only carried over, refused when asked for, and never blocks the repeat of a finished split.</summary>
    public static async Task SplitWithDeletedTeamAsync(ChannelHost host)
    {
        var splits = host.Services.GetRequiredService<IConversationSplitService>();
        var teams = host.Services.GetRequiredService<ITeamStore>();
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, carryOver: InboxCarryOver.Team));
        var team = new TeamId("tier-1");
        Assert.IsInstanceOfType<StoreApplied<StoredTeam>>((await teams.CreateAsync(host.Scope, new Team(team, "Tier 1"))).Value);
        var source = (await ReceiveAsync(host, "wamid.1")).Conversation;
        ChannelHost.Is<ConversationApplied>((await host.Conversations.SetTeamAsync(host.Owner, source, team)).Value);
        var finished = ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, source, new("r1") { Team = team })).Value);
        Assert.IsInstanceOfType<StoreApplied<StoredTeam>>((await teams.DeleteAsync(host.Scope, team, 1)).Value);
        var replay = ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, source, new("r1") { Team = team })).Value);
        Assert.AreEqual(finished.Created, replay.Created);
        Assert.IsTrue(replay.Replayed);
        Assert.AreEqual(ConversationRefusal.Invalid, ChannelHost.Is<ConversationRefused>((await splits.SplitAsync(host.Agent, source, new("r2") { Team = team })).Value).Reason);
        Assert.IsNull((await ViewAsync(host, ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, source, new("r3"))).Value).Created)).Team);
    }

    /// <summary>Entry hints become attributes of a new conversation when the workspace defined them; otherwise they cost nothing.</summary>
    public static async Task EntryPointAsync(ChannelHost host)
    {
        var entry = new ChannelEntryPoint("billing", "vip");
        Assert.IsEmpty((await ViewAsync(host, (await RecordAsync(host, "wamid.1", Number(), entry: entry)).Conversation)).Attributes);
        var definitions = host.Services.GetRequiredService<IConversationAttributeDefinitionStore>();
        Assert.IsInstanceOfType<ConversationAttributeDefinitionApplied>((await definitions.CreateAsync(host.Scope, new ConversationAttributeDefinition("channel_intent", ConversationAttributeType.Text))).Value);
        Assert.IsInstanceOfType<ConversationAttributeDefinitionApplied>((await definitions.CreateAsync(host.Scope, new ConversationAttributeDefinition("channel_group", ConversationAttributeType.Number))).Value);
        async Task<string> AttributesAsync(string id, string number) => string.Join(' ', (await ViewAsync(host, (await RecordAsync(host, id, Number(number), entry: entry)).Conversation)).Attributes
            .Select(attribute => $"{attribute.Key}={((ConversationTextValue)attribute.Value!.Value.Value!).Value}"));
        Assert.AreEqual("channel_intent=billing", await AttributesAsync("wamid.2", "+15550002222"), "The group attribute has another type.");
        Assert.IsInstanceOfType<ConversationAttributeDefinitionApplied>((await definitions.DeleteAsync(host.Scope, "channel_group", 1)).Value);
        Assert.IsInstanceOfType<ConversationAttributeDefinitionApplied>((await definitions.CreateAsync(host.Scope, new ConversationAttributeDefinition("channel_group", ConversationAttributeType.Text))).Value);
        Assert.AreEqual("channel_group=vip channel_intent=billing", await AttributesAsync("wamid.3", "+15550003333"));
    }

    /// <summary>Attachment and caption limits are refused before anything is recorded; the file reaches the channel.</summary>
    public static async Task AttachmentLimitsAsync(ChannelHost host, FakeChannel channel)
    {
        var id = (await ReceiveAsync(host, "wamid.1")).Conversation;
        AttachmentRef File(string name) => new("files/" + name, name, "image/png", 10);
        async Task<ConversationRefusal> RefusedAsync(OutgoingMessageDraft draft) => ChannelHost.Is<ConversationRefused>((await host.Replies.ReplyAsync(host.Agent, id, draft)).Value).Reason;
        Assert.AreEqual(ConversationRefusal.Invalid, await RefusedAsync(new("Two", Attachments: [File("a"), File("b")])));
        Assert.AreEqual(ConversationRefusal.Invalid, await RefusedAsync(new(new string('x', 21), Attachments: [File("a")])));
        ChannelHost.Is<ConversationApplied>((await host.Replies.ReplyAsync(host.Agent, id, new(new string('x', 21)))).Value);
        ChannelHost.Is<ConversationApplied>((await host.Replies.ReplyAsync(host.Agent, id, new("", Attachments: [File("a")]))).Value);
        await host.DispatchAsync();
        Assert.AreEqual("files/a", channel.Requests[^1].Attachments.Single().StorageRef);
    }

    public static async Task ConfigureAsync(ChannelHost host, InboxThreadSettings settings)
    {
        var inboxes = host.Services.GetRequiredService<IInboxStore>();
        var stored = (await inboxes.GetAsync(host.Scope, WhatsAppInbox))!;
        Assert.IsInstanceOfType<StoreApplied<StoredInbox>>((await inboxes.UpdateAsync(host.Scope,
            new Inbox(stored.Inbox.Id, stored.Inbox.Name, stored.Inbox.Channel, threading: settings), stored.Revision)).Value);
    }

    public static async Task<InboundRecorded> ReceiveAsync(ChannelHost host, string id, string? quoted = null, DateTimeOffset? receivedAt = null) =>
        ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, new InboundChannelMessage(host.Scope, new ChannelKind("whatsapp"), "cfg-wa", id,
            new ChannelSenderEvidence(ContactIdentityKind.WhatsApp, Customer, verified: true), receivedAt ?? host.Clock.GetUtcNow(), bodyText: "Hi " + id, externalThreadId: Customer, inReplyTo: quoted))).Value);

    public static async Task StatusAsync(ChannelHost host, ConversationId id, ConversationStatus status) =>
        ChannelHost.Is<ConversationApplied>((await host.Conversations.ChangeStatusAsync(host.Agent, id, status)).Value);

    public static async Task<ConversationView> ViewAsync(ChannelHost host, ConversationId id) =>
        ChannelHost.Is<ConversationView>((await host.Conversations.GetAsync(host.Owner, id)).Value);

    public static Task<ChannelReplyResult> ReplyAsync(ChannelHost host, ConversationId id, PrincipalRef? actor = null) =>
        host.Replies.ReplyAsync(actor ?? host.Agent, id, new OutgoingMessageDraft("On it"));

    /// <summary>Locked inboxes reopen the resolved conversation however old it is; closed conversations never reopen.</summary>
    public static async Task LockedAsync(ChannelHost host)
    {
        var first = await ReceiveAsync(host, "wamid.1");
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromDays(90));
        var second = await ReceiveAsync(host, "wamid.2");
        Assert.AreEqual(first.Conversation, second.Conversation);
        var view = await ViewAsync(host, first.Conversation);
        Assert.AreEqual(ConversationStatusKind.Open, view.Status.Kind);
        Assert.IsNull(view.ResolvedAt);
        await StatusAsync(host, first.Conversation, ConversationStatus.Closed);
        Assert.AreNotEqual(first.Conversation, (await ReceiveAsync(host, "wamid.3")).Conversation);
    }

    /// <summary>Unlocked inboxes start a new conversation after resolution, except inside the grace period, which agent replies extend.</summary>
    public static async Task UnlockedAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, TimeSpan.FromMinutes(30)));
        var first = await ReceiveAsync(host, "wamid.1");
        Assert.AreEqual(first.Conversation, (await ReceiveAsync(host, "wamid.2")).Conversation, "An active conversation keeps the thread.");
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.AreEqual(first.Conversation, (await ReceiveAsync(host, "wamid.3")).Conversation, "Inside the grace period.");
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(30));
        var second = await ReceiveAsync(host, "wamid.4");
        Assert.AreNotEqual(first.Conversation, second.Conversation, "The grace period ends at its exact length.");
        Assert.IsTrue(second.StartedConversation);
        Assert.AreEqual(ConversationStatusKind.Resolved, (await ViewAsync(host, first.Conversation)).Status.Kind);
        var replay = await ReceiveAsync(host, "wamid.4");
        Assert.AreEqual(second.Conversation, replay.Conversation);
        Assert.IsTrue(replay.Replayed);
        Assert.IsTrue((await ReceiveAsync(host, "wamid.1")).Replayed, "A redelivered old message never starts a conversation.");
    }

    /// <summary>The grace period starts at resolution or the last agent message, on the server's clock; notes do not move it.</summary>
    public static async Task GraceBoundariesAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, TimeSpan.FromMinutes(30)));
        var first = (await ReceiveAsync(host, "wamid.1")).Conversation;
        await StatusAsync(host, first, ConversationStatus.Resolved);
        Assert.AreEqual(host.Clock.GetUtcNow(), (await ViewAsync(host, first)).ResolvedAt);
        host.Clock.Advance(TimeSpan.FromMinutes(20));
        ChannelHost.Is<ConversationApplied>((await host.Conversations.AddNoteAsync(host.Agent, first, new NoteDraft("Internal"))).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        var second = (await ReceiveAsync(host, "wamid.2", receivedAt: host.Clock.GetUtcNow().AddMinutes(-10))).Conversation;
        Assert.AreNotEqual(first, second, "Neither the note nor the provider's earlier time extends the period.");

        await StatusAsync(host, second, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(20));
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, second)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.AreEqual(second, (await ReceiveAsync(host, "wamid.3")).Conversation, "An answer to the agent's follow-up belongs to it.");
        await StatusAsync(host, second, ConversationStatus.Resolved);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, second)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.AreNotEqual(second, (await ReceiveAsync(host, "wamid.4")).Conversation);

        await StatusAsync(host, second, ConversationStatus.Closed);
        Assert.IsNotNull((await ViewAsync(host, second)).ResolvedAt, "Closing keeps the time.");
    }

    /// <summary>Quoting an agent's message returns to its conversation; the quoted id is never claimed for another one.</summary>
    public static async Task QuotedReplyAsync(ChannelHost host, FakeChannel channel)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var old = (await ReceiveAsync(host, "wamid.1")).Conversation;
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, old)).Value);
        await host.DispatchAsync();
        var page = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, old)).Value);
        var sent = page.Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>().Single(message => message.Direction == MessageDirection.Outgoing).ExternalId!;
        await StatusAsync(host, old, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = (await ReceiveAsync(host, "wamid.2")).Conversation;
        Assert.AreNotEqual(old, current);
        Assert.AreEqual(current, (await ReceiveAsync(host, "wamid.3", quoted: sent)).Conversation, "Resolved: the quote does not reopen it.");
        await StatusAsync(host, old, ConversationStatus.Open);
        Assert.AreEqual(current, (await ReceiveAsync(host, "wamid.4")).Conversation, "The default without a quote.");
        Assert.AreEqual(old, (await ReceiveAsync(host, "wamid.5", quoted: sent)).Conversation);
        Assert.HasCount(1, channel.Requests);
    }

    /// <summary>A quote selects its conversation while that conversation accepts messages, even when another one is active.</summary>
    public static async Task QuotedAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var old = await ReceiveAsync(host, "wamid.old");
        await StatusAsync(host, old.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = await ReceiveAsync(host, "wamid.current");
        Assert.AreNotEqual(old.Conversation, current.Conversation);
        Assert.AreEqual(current.Conversation, (await ReceiveAsync(host, "wamid.q1", quoted: "wamid.old")).Conversation, "Resolved without a grace period: the quote does not reopen it.");
        await StatusAsync(host, old.Conversation, ConversationStatus.Open);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(old.Conversation, (await ReceiveAsync(host, "wamid.q2", quoted: "wamid.old")).Conversation);
    }

    /// <summary>Messages racing after a resolution join one new conversation.</summary>
    public static async Task ConcurrentAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var first = await ReceiveAsync(host, "wamid.0");
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(index => Task.Run(async () =>
        {
            await using var scope = host.Provider.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<IInboundChannelPipeline>().ReceiveAsync(host.Worker, host.WhatsApp($"wamid.{index}"))).Value;
        })));
        var recorded = results.OfType<InboundRecorded>().ToList();
        Assert.HasCount(8, recorded, string.Join(",", results.Select(result => result is InboundRejected rejected ? rejected.Reason.ToString() : "ok")));
        Assert.HasCount(1, recorded.Select(result => result.Conversation).Distinct().ToList());
        Assert.AreNotEqual(first.Conversation, recorded[0].Conversation);
        Assert.AreEqual(1, recorded.Count(result => result.StartedConversation));
    }

    /// <summary>The inbox chooses what a new conversation inherits; a team deleted since is dropped, not the message or the rest.</summary>
    public static async Task CarryOverAsync(ChannelHost host, bool teamDeleted)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, carryOver: InboxCarryOver.Assignee | InboxCarryOver.Team));
        var teams = host.Services.GetRequiredService<ITeamStore>();
        var team = new TeamId("tier-1");
        Assert.IsInstanceOfType<StoreApplied<StoredTeam>>((await teams.CreateAsync(host.Scope, new Team(team, "Tier 1"))).Value);
        var first = await ReceiveAsync(host, "wamid.1");
        ChannelHost.Is<ConversationApplied>((await host.Conversations.SetTeamAsync(host.Owner, first.Conversation, team)).Value);
        ChannelHost.Is<ConversationApplied>((await host.Conversations.AssignAsync(host.Owner, first.Conversation, new UserId("agent"))).Value);
        ChannelHost.Is<ConversationApplied>((await host.Conversations.SetPriorityAsync(host.Owner, first.Conversation, ConversationPriority.High)).Value);
        await StatusAsync(host, first.Conversation, ConversationStatus.Resolved);
        if (teamDeleted)
            Assert.IsInstanceOfType<StoreApplied<StoredTeam>>((await teams.DeleteAsync(host.Scope, team, 1)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await ViewAsync(host, (await ReceiveAsync(host, "wamid.2")).Conversation);
        Assert.AreNotEqual(first.Conversation, next.Id);
        Assert.AreEqual(new UserId("agent"), next.Assignee);
        Assert.AreEqual(teamDeleted ? null : team, next.Team);
        Assert.AreEqual(ConversationPriority.None, next.Priority, "Not chosen for this inbox.");
    }

    /// <summary>Carry-over copies from the latest conversation, also when it was closed and an older one is only resolved.</summary>
    public static async Task CarryOverFromClosedAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false, carryOver: InboxCarryOver.Assignee));
        foreach (var (assignee, status) in new[] { ("viewer", ConversationStatus.Resolved), ("agent", ConversationStatus.Closed) })
        {
            var id = (await ReceiveAsync(host, "wamid." + assignee)).Conversation;
            ChannelHost.Is<ConversationApplied>((await host.Conversations.AssignAsync(host.Owner, id, new UserId(assignee))).Value);
            await StatusAsync(host, id, status);
            host.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.AreEqual(new UserId("agent"), (await ViewAsync(host, (await ReceiveAsync(host, "wamid.next")).Conversation)).Assignee);
    }

    /// <summary>The 24-hour window belongs to the customer's thread, not to one conversation.</summary>
    public static async Task SharedWindowAsync(ChannelHost host, FakeChannel channel)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var old = await ReceiveAsync(host, "wamid.1");
        await StatusAsync(host, old.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromHours(30));
        var current = await ReceiveAsync(host, "wamid.2");
        await StatusAsync(host, old.Conversation, ConversationStatus.Open);
        var open = ChannelHost.Is<ReplyWindowOpen>((await host.Replies.GetReplyWindowAsync(host.Agent, old.Conversation)).Value);
        Assert.AreEqual(host.Clock.GetUtcNow().AddHours(24), open.Until);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, old.Conversation)).Value);
        await host.DispatchAsync();
        Assert.AreEqual(host.Clock.GetUtcNow(), channel.Requests.Single().LastIncomingAt);
        Assert.AreNotEqual(old.Conversation, current.Conversation);
    }

    /// <summary>After the customer blocks the business nothing is sent, including queued replies, until they write again.</summary>
    public static async Task CustomerLeftAsync(ChannelHost host, FakeChannel channel)
    {
        var inbound = await ReceiveAsync(host, "wamid.1");
        var queued = ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, inbound.Conversation)).Value)
            .Events.Select(item => item.Event.Value).OfType<MessageEvent>().Single().Id;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var departures = host.Services.GetRequiredService<IChannelDepartureIngestor>();
        var departure = new ChannelDeparture(host.Scope, new ChannelKind("whatsapp"), "cfg-wa", Customer, host.Clock.GetUtcNow());
        Assert.AreEqual(ChannelDepartureRejection.Forbidden, ChannelHost.Is<ChannelDepartureRejected>((await departures.RecordAsync(host.Agent, departure)).Value).Reason);
        Assert.AreEqual(ChannelDepartureRejection.EndpointNotFound, ChannelHost.Is<ChannelDepartureRejected>((await departures.RecordAsync(host.Worker,
            new ChannelDeparture(host.Scope, new ChannelKind("whatsapp"), "cfg-none", Customer, host.Clock.GetUtcNow()))).Value).Reason);
        ChannelHost.Is<ChannelDepartureRecorded>((await departures.RecordAsync(host.Worker, departure)).Value);

        ChannelHost.Is<ChannelCustomerLeft>((await ReplyAsync(host, inbound.Conversation)).Value);
        ChannelHost.Is<ChannelCustomerLeft>((await host.Replies.GetReplyWindowAsync(host.Agent, inbound.Conversation)).Value);
        await host.DispatchAsync();
        Assert.IsEmpty(channel.Requests);
        var page = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, inbound.Conversation)).Value);
        var failed = page.Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>().Single(message => message.Id == queued);
        Assert.AreEqual(ChannelCustomerLeft.FailureCode, failed.Delivery.FailureCode);

        // A late redelivery of an older message is not a return; a new one is.
        await ReceiveAsync(host, "wamid.late", receivedAt: host.Clock.GetUtcNow().AddMinutes(-5));
        ChannelHost.Is<ChannelCustomerLeft>((await ReplyAsync(host, inbound.Conversation)).Value);
        // Nor is the redelivery of a known one stamped with the current time, as providers without message times cause.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue((await ReceiveAsync(host, "wamid.1")).Replayed);
        ChannelHost.Is<ChannelCustomerLeft>((await ReplyAsync(host, inbound.Conversation)).Value);
        await ReceiveAsync(host, "wamid.back");
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, inbound.Conversation)).Value);
    }

    /// <summary>A split takes over the thread, replays by request identifier, and needs reply and create grants on a single-thread channel.</summary>
    public static async Task SplitAsync(ChannelHost host)
    {
        var splits = host.Services.GetRequiredService<IConversationSplitService>();
        var source = await ReceiveAsync(host, "wamid.1");
        Assert.AreEqual(ConversationRefusal.Forbidden, ChannelHost.Is<ConversationRefused>((await splits.SplitAsync(host.Viewer, source.Conversation, new("r1"))).Value).Reason);
        ChannelHost.Is<ConversationNotFound>((await splits.SplitAsync(host.Agent, new ConversationId("missing"), new("r1"))).Value);
        Assert.AreEqual(ConversationRefusal.Invalid, ChannelHost.Is<ConversationRefused>((await splits.SplitAsync(host.Agent, source.Conversation, new(" "))).Value).Reason);
        var role = new AccessRole(new RoleId("replier"), "Replier", [ConversationPermissions.Read, ConversationPermissions.Reply]);
        Assert.IsInstanceOfType<StoreApplied<StoredAccessRole>>((await host.Services.GetRequiredService<IAccessRoleStore>().CreateAsync(host.Scope, role)).Value);
        await host.GrantAsync(new UserId("replier"), role);
        Assert.AreEqual(ConversationRefusal.Forbidden, ChannelHost.Is<ConversationRefused>((await splits.SplitAsync(new UserPrincipal(host.Scope, new UserId("replier")), source.Conversation, new("r1"))).Value).Reason,
            "Replying is not enough to start a conversation.");

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var split = ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, source.Conversation, new("r1"))).Value);
        Assert.IsFalse(split.Replayed);
        var again = ChannelHost.Is<ConversationSplit>((await splits.SplitAsync(host.Agent, source.Conversation, new("r1"))).Value);
        Assert.AreEqual(split.Created, again.Created);
        Assert.IsTrue(again.Replayed);
        foreach (var id in new[] { source.Conversation, split.Created })
        {
            var timeline = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, id)).Value);
            Assert.AreEqual(1, timeline.Events.Select(item => item.Event.Event.Value).OfType<ExtensionEvent>().Count(item => item.Kind == IConversationSplitService.TimelineKind), "Links are written once.");
        }
        Assert.AreEqual(split.Created, (await ReceiveAsync(host, "wamid.2")).Conversation, "The next message goes to the new topic.");
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, split.Created)).Value);

        // Until an agent speaks in the old one again.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, source.Conversation)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(source.Conversation, (await ReceiveAsync(host, "wamid.3")).Conversation);

        // An active conversation wins over a resolved one that could reopen (this inbox is locked).
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, split.Created)).Value);
        await StatusAsync(host, split.Created, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(source.Conversation, (await ReceiveAsync(host, "wamid.4")).Conversation);
        Assert.AreEqual(ConversationStatusKind.Resolved, (await ViewAsync(host, split.Created)).Status.Kind);

        var email = ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<m@x>"))).Value);
        Assert.AreEqual(ConversationRefusal.Invalid, ChannelHost.Is<ConversationRefused>((await splits.SplitAsync(host.Owner, email.Conversation, new("r1"))).Value).Reason);
    }

    /// <summary>Replies to a finished conversation are redirected; the target is named only to principals who may read it.</summary>
    public static async Task SupersededAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var old = await ReceiveAsync(host, "wamid.1");
        await StatusAsync(host, old.Conversation, ConversationStatus.Resolved);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var current = await ReceiveAsync(host, "wamid.2");
        Assert.AreEqual(current.Conversation, ChannelHost.Is<ConversationSuperseded>((await ReplyAsync(host, old.Conversation)).Value).Current);
        var replyOnly = new AccessRole(new RoleId("reply-only"), "Reply only", [AccessPermissions.ConversationReply]);
        Assert.IsInstanceOfType<StoreApplied<StoredAccessRole>>((await host.Services.GetRequiredService<IAccessRoleStore>().CreateAsync(host.Scope, replyOnly)).Value);
        await host.GrantAsync(new UserId("blind"), replyOnly);
        Assert.IsNull(ChannelHost.Is<ConversationSuperseded>((await ReplyAsync(host, old.Conversation, new UserPrincipal(host.Scope, new UserId("blind")))).Value).Current);
        await StatusAsync(host, current.Conversation, ConversationStatus.Resolved);
        ChannelHost.Is<ConversationApplied>((await ReplyAsync(host, old.Conversation)).Value);
    }

    /// <summary>Thread history lists only conversations of the thread the principal may read.</summary>
    public static async Task HistoryAsync(ChannelHost host)
    {
        await ConfigureAsync(host, new InboxThreadSettings(lockToSingleConversation: false));
        var ids = new List<ConversationId>();
        for (var index = 0; index < 3; index++)
        {
            var recorded = await ReceiveAsync(host, $"wamid.{index}");
            ids.Add(recorded.Conversation);
            await StatusAsync(host, recorded.Conversation, ConversationStatus.Resolved);
            host.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.WhatsApp("wamid.other", "+15550002222"))).Value);
        ids.Reverse();
        var first = ChannelHost.Is<ConversationListPage>((await host.Conversations.ListThreadAsync(host.Agent, ids[1], 2)).Value);
        CollectionAssert.AreEqual(ids.Take(2).ToArray(), first.Conversations.Select(item => item.Id).ToArray());
        var rest = ChannelHost.Is<ConversationListPage>((await host.Conversations.ListThreadAsync(host.Agent, ids[1], 2, first.NextCursor)).Value);
        CollectionAssert.AreEqual(ids.Skip(2).ToArray(), rest.Conversations.Select(item => item.Id).ToArray());
        Assert.IsNotInstanceOfType<ConversationListPage>((await host.Conversations.ListThreadAsync(host.Agent, ids[0], 2, first.NextCursor)).Value, "A cursor belongs to the conversation it was asked for.");
        Assert.AreEqual(ConversationRefusal.Invalid, ChannelHost.Is<ConversationRefused>((await host.Conversations.ListAsync(host.Owner,
            new ConversationListQuery(WhatsAppInbox, thread: new ChannelThreadRef("whatsapp", Customer)))).Value).Reason, "Would confirm a masked number.");
        Assert.IsNotInstanceOfType<ConversationListPage>((await host.Conversations.ListThreadAsync(new UserPrincipal(host.Scope, new UserId("stranger")), ids[0])).Value);

        // A principal granted one conversation's assignment sees that one only.
        ChannelHost.Is<ConversationApplied>((await host.Conversations.AssignAsync(host.Owner, ids[2], new UserId("solo"))).Value);
        var grant = new AccessGrant(new GrantId("solo"), AccessPartition.From(host.Scope), new UserId("solo"), BuiltInRoles.Agent.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId), GrantEffect.Allow,
            new AssigneeIsSelfCondition());
        Assert.IsInstanceOfType<StoreApplied<StoredAccessGrant>>((await host.Services.GetRequiredService<IAccessGrantStore>().CreateAsync(grant)).Value);
        var solo = ChannelHost.Is<ConversationListPage>((await host.Conversations.ListThreadAsync(new UserPrincipal(host.Scope, new UserId("solo")), ids[2])).Value);
        CollectionAssert.AreEqual(new[] { ids[2] }, solo.Conversations.Select(item => item.Id).ToArray());
    }
}

using EnvelopeFlow.Chat;
using EnvelopeFlow.Inbound;
using EnvelopeFlow.WhatsApp;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Channels;
using TicketFlow.Channels.Testing;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Integrations.EnvelopeFlow.Tests;

/// <summary>WhatsApp, Telegram and Apple Messages over several interchangeable providers.</summary>
[TestClass]
public sealed class MessengerProviderTests
{
    private const string Customer = "+15550001111";

    private sealed class RecordingWhatsApp(string prefix) : IWhatsAppTransport
    {
        public List<WhatsAppSendRequest> Sent { get; } = [];
        public void Validate(WhatsAppSendRequest request)
        {
            request.Validate();
            if (request.Message.ReplyToMessageId is not null && prefix == "SM")
                throw new ArgumentException("Quotes are not supported.", nameof(request));
        }

        public Task<WhatsAppSubmissionResult> SendAsync(WhatsAppSendRequest request, CancellationToken cancellationToken = default)
        {
            Validate(request);
            Sent.Add(request);
            return Task.FromResult<WhatsAppSubmissionResult>(new WhatsAppAccepted($"{prefix}{Sent.Count}"));
        }
    }

    private sealed class RecordingChat(string prefix) : IChatTransport
    {
        public List<ChatSendRequest> Sent { get; } = [];
        public void Validate(ChatSendRequest request) => request.Validate();
        public Task<ChatSubmissionResult> SendAsync(ChatSendRequest request, CancellationToken cancellationToken = default)
        {
            Validate(request);
            Sent.Add(request);
            return Task.FromResult(new ChatSubmissionResult(new ChatAccepted($"{prefix}{Sent.Count}")));
        }
    }

    private sealed class Directory(Func<string, string?> choose) : IEnvelopeFlowProviderDirectory
    {
        public ValueTask<string?> GetProviderKeyAsync(TicketScope scope, ChannelKind kind, string configurationId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(choose(configurationId));
    }

    private sealed class Setup : IAsyncDisposable
    {
        public ChannelHost Host { get; private set; } = null!;
        public RecordingWhatsApp Meta { get; } = new("wamid.out");
        public RecordingWhatsApp Twilio { get; } = new("SM");
        public RecordingChat Telegram { get; } = new("42:");
        public RecordingChat Apple { get; } = new("amb_");

        public static async Task<Setup> CreateAsync(Action<TicketFlowBuilder, Setup>? providers = null, Action<EnvelopeFlowIntegrationOptions>? options = null)
        {
            var setup = new Setup();
            setup.Host = await ChannelHost.CreateAsync(services =>
            {
                var builder = services.AddTicketFlow().AddEnvelopeFlowIntegration(options)
                    .AddEnvelopeFlowWhatsAppChannel().AddEnvelopeFlowTelegramChannel().AddEnvelopeFlowAppleMessagesChannel();
                if (providers is not null)
                    providers(builder, setup);
                else
                    builder.AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppMeta, _ => setup.Meta)
                        .AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppTwilio, _ => setup.Twilio)
                        .AddEnvelopeFlowChatProvider(EnvelopeFlowProviderNames.Telegram, _ => setup.Telegram)
                        .AddEnvelopeFlowChatProvider(EnvelopeFlowProviderNames.AppleMessagesBird, _ => setup.Apple);
            });
            await setup.AddressAsync("whatsapp", "cfg-wa", "whatsapp-meta:100:200");
            await setup.InboxAsync("whatsapp", "cfg-wa2", "whatsapp-twilio:AC1");
            await setup.InboxAsync("telegram", "cfg-tg", "telegram:4242");
            await setup.InboxAsync("apple-messages", "cfg-apple", "apple-messages-bird:ws_1:abz_1");
            return setup;
        }

        public async Task InboxAsync(string kind, string configuration, string address)
        {
            var inbox = new InboxId("i-" + configuration);
            await Host.Services.GetRequiredService<IInboxStore>().CreateAsync(Host.Scope, new Inbox(inbox, inbox.Value, new ChannelBinding(new ChannelKind(kind), configuration),
                threading: new InboxThreadSettings(lockToSingleConversation: false)));
            ChannelHost.Is<TicketValue<StoredChannelEndpoint>>((await Host.Endpoints.CreateAsync(Host.Owner, new ChannelEndpoint(new ChannelKind(kind), configuration, inbox, address))).Value);
        }

        public async Task AddressAsync(string kind, string configuration, string address)
        {
            var current = ChannelHost.Is<TicketValue<StoredChannelEndpoint>>((await Host.Endpoints.GetAsync(Host.Owner, new ChannelKind(kind), configuration)).Value).Value;
            ChannelHost.Is<TicketValue<StoredChannelEndpoint>>((await Host.Endpoints.UpdateAsync(Host.Owner,
                new ChannelEndpoint(current.Endpoint.Kind, configuration, current.Endpoint.Inbox, address), current.Revision)).Value);
        }

        public Task HandleAsync(InboundEvent inbound) => Host.Services.GetRequiredService<IInboundEventHandler>().HandleAsync(inbound);

        public InboundEvent Event(string provider, string account, string id, string from, string? text = "Hello", string? inReplyTo = null, int media = 0, InboundEventKind kind = InboundEventKind.Message, DateTimeOffset? at = null) => new()
        {
            Scope = EnvelopeFlowScopes.ToEnvelopeScope(Host.Scope), Provider = provider, ProviderAccountId = account, EventId = id, ProviderMessageId = id, Kind = kind,
            ObservedAt = at ?? Host.Clock.GetUtcNow(), From = kind == InboundEventKind.Message ? from : null, To = kind == InboundEventKind.Message ? null : from,
            Text = kind == InboundEventKind.Message ? text : null, InReplyTo = inReplyTo, MediaCount = media,
            FeedbackKind = kind == InboundEventKind.Feedback ? InboundFeedbackKind.Unsubscribe : null,
        };

        public async Task<IReadOnlyList<ConversationView>> ListAsync(string inbox) =>
            ChannelHost.Is<ConversationListPage>((await Host.Conversations.ListAsync(Host.Owner, new ConversationListQuery(inbox: new InboxId(inbox)))).Value).Conversations;

        public async Task<IReadOnlyList<MessageEvent>> MessagesAsync(ConversationId id) =>
            [.. ChannelHost.Is<TimelinePage>((await Host.Conversations.ReadTimelineAsync(Host.Owner, id)).Value).Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>()];

        public async Task<MessageId> ReplyAsync(ConversationId id)
        {
            var applied = ChannelHost.Is<ConversationApplied>((await Host.Replies.ReplyAsync(Host.Agent, id, new OutgoingMessageDraft("On it"))).Value);
            await Host.DispatchAsync();
            return applied.Events.Select(item => item.Event.Value).OfType<MessageEvent>().Single().Id;
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    [TestMethod]
    public async Task EachWhatsAppInboxSendsThroughTheProviderInItsAddress()
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC1", "SMin", Customer));
        await setup.ReplyAsync((await setup.ListAsync("wa-inbox")).Single().Id);
        Assert.HasCount(1, setup.Meta.Sent);
        Assert.IsEmpty(setup.Twilio.Sent);
        await setup.ReplyAsync((await setup.ListAsync("i-cfg-wa2")).Single().Id);
        Assert.HasCount(1, setup.Meta.Sent);
        Assert.HasCount(1, setup.Twilio.Sent);
    }

    [TestMethod]
    public async Task SwitchingProviderKeepsTheCustomersConversation()
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        await setup.AddressAsync("whatsapp", "cfg-wa", "whatsapp-twilio:AC9");
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC9", "SMin", Customer));
        var conversation = (await setup.ListAsync("wa-inbox")).Single();
        Assert.HasCount(2, await setup.MessagesAsync(conversation.Id));
        await setup.ReplyAsync(conversation.Id);
        Assert.IsEmpty(setup.Meta.Sent);
        Assert.HasCount(1, setup.Twilio.Sent);
    }

    [TestMethod]
    [DataRow("unregistered-directory-key")]
    [DataRow("unregistered-address")]
    public async Task AMissingProviderNeverFallsBackToAnotherAccount(string mode)
    {
        var fallback = new RecordingWhatsApp("wamid.fallback");
        await using var setup = await Setup.CreateAsync((builder, shell) =>
        {
            builder.Services.AddSingleton<IWhatsAppTransport>(fallback);
            builder.AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppTwilio, _ => shell.Twilio);
            if (mode == "unregistered-directory-key")
                builder.Services.AddSingleton<IEnvelopeFlowProviderDirectory>(new Directory(_ => "not-registered"));
        });
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        var conversation = (await setup.ListAsync("wa-inbox")).Single().Id;
        var reply = await setup.ReplyAsync(conversation);
        Assert.IsEmpty(fallback.Sent);
        Assert.IsEmpty(setup.Twilio.Sent);
        Assert.AreEqual("provider-missing", (await setup.MessagesAsync(conversation)).Single(message => message.Id == reply).Delivery.FailureCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAddressNamingAnotherKnownProviderStopsThere(bool keyedByKind)
    {
        var meta = new RecordingWhatsApp("wamid.only");
        await using var setup = await Setup.CreateAsync((builder, _) =>
        {
            if (keyedByKind)
                builder.AddEnvelopeFlowWhatsAppProvider("whatsapp", _ => meta);
            else
                builder.Services.AddSingleton<IWhatsAppTransport>(meta);
        });
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        await setup.ReplyAsync((await setup.ListAsync("wa-inbox")).Single().Id);
        Assert.HasCount(1, meta.Sent, "Hosts that registered Meta before other providers existed keep working.");
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC1", "SMin", Customer));
        await setup.ReplyAsync((await setup.ListAsync("i-cfg-wa2")).Single().Id);
        Assert.HasCount(1, meta.Sent);
    }

    [TestMethod]
    [DataRow("whatsapp-twilio", "AC1", "i-cfg-wa2", Customer)]
    [DataRow("telegram", "4242", "i-cfg-tg", "777")]
    [DataRow("apple-messages-bird", "ws_1:abz_1", "i-cfg-apple", "urn:mbid:AAA")]
    public async Task BuiltInMessengersFollowTheInboxThreadSettings(string provider, string account, string inbox, string customer)
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event(provider, account, "m-1", customer));
        var first = (await setup.ListAsync(inbox)).Single();
        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, first.Id, ConversationStatus.Resolved)).Value);
        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        await setup.HandleAsync(setup.Event(provider, account, "m-2", customer));
        Assert.HasCount(2, await setup.ListAsync(inbox));
    }

    [TestMethod]
    public async Task RedeliveringAMessageWithoutATimeDoesNotReopenTheWindow()
    {
        await using var setup = await Setup.CreateAsync();
        var inbound = setup.Event("whatsapp-twilio", "AC1", "SM1", Customer, at: DateTimeOffset.UnixEpoch);
        await setup.HandleAsync(inbound);
        setup.Host.Clock.Advance(TimeSpan.FromHours(25));
        await setup.HandleAsync(inbound);
        ChannelHost.Is<ReplyWindowClosed>((await setup.Host.Replies.GetReplyWindowAsync(setup.Host.Agent, (await setup.ListAsync("i-cfg-wa2")).Single().Id)).Value);
    }

    [TestMethod]
    public async Task ADirectoryChoosesTheProviderPerConfiguration()
    {
        await using var setup = await Setup.CreateAsync((builder, shell) =>
        {
            builder.AddEnvelopeFlowWhatsAppProvider("backup", _ => shell.Twilio).AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppMeta, _ => shell.Meta);
            builder.Services.AddSingleton<IEnvelopeFlowProviderDirectory>(new Directory(configuration => configuration == "cfg-wa" ? "backup" : null));
        });
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        await setup.ReplyAsync((await setup.ListAsync("wa-inbox")).Single().Id);
        Assert.HasCount(1, setup.Twilio.Sent);
        Assert.IsEmpty(setup.Meta.Sent);
    }

    [TestMethod]
    [DataRow("telegram", "4242", "i-cfg-tg", "777", "telegram")]
    [DataRow("apple-messages-bird", "ws_1:abz_1", "i-cfg-apple", "urn:mbid:AAA", "apple-messages")]
    public async Task ExternalUserMessengersKeepOneThreadPerCustomerAndStopWhenTheyLeave(string provider, string account, string inbox, string customer, string identityNamespace)
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event(provider, account, "m-1", customer));
        await setup.HandleAsync(setup.Event(provider, account, "m-2", customer, "Again"));
        var conversation = (await setup.ListAsync(inbox)).Single();
        Assert.AreEqual(customer, conversation.ChannelThread!.ExternalThreadId);
        var contact = ChannelHost.Is<TicketValue<ContactView>>((await setup.Host.Contacts.GetAsync(setup.Host.Owner, conversation.Contact)).Value).Value;
        Assert.AreEqual(identityNamespace, contact.Identities.Single().Namespace);
        Assert.IsTrue(contact.Identities.Single().Verification.IsVerified);
        await setup.ReplyAsync(conversation.Id);
        var sent = (provider == "telegram" ? setup.Telegram : setup.Apple).Sent.Single();
        Assert.IsNull(sent.Message.ThreadId);

        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        await setup.HandleAsync(setup.Event(provider, account, "left-1", customer, kind: InboundEventKind.Feedback));
        ChannelHost.Is<ChannelCustomerLeft>((await setup.Host.Replies.ReplyAsync(setup.Host.Agent, conversation.Id, new OutgoingMessageDraft("Hello?"))).Value);

        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, conversation.Id, ConversationStatus.Resolved)).Value);
        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        await setup.HandleAsync(setup.Event(provider, account, "m-3", customer));
        Assert.HasCount(2, await setup.ListAsync(inbox));
    }

    [TestMethod]
    public async Task QuotesSelectTheConversationAndMediaWithoutReferencesIsMarked()
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event("telegram", "4242", "777:1", "777"));
        var first = (await setup.ListAsync("i-cfg-tg")).Single().Id;
        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, first, ConversationStatus.Resolved)).Value);
        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        await setup.HandleAsync(setup.Event("telegram", "4242", "777:2", "777", text: null, media: 1));
        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, first, ConversationStatus.Open)).Value);
        await setup.HandleAsync(setup.Event("telegram", "4242", "777:3", "777", "About this", inReplyTo: "777:1", media: 1));
        var second = (await setup.ListAsync("i-cfg-tg")).Single(item => item.Id != first).Id;
        Assert.AreEqual("[Attachment]", (await setup.MessagesAsync(second)).Single().Body);
        Assert.AreEqual("[Attachment]\nAbout this", (await setup.MessagesAsync(first))[^1].Body);
    }

    [TestMethod]
    public async Task TheDestinationResolverUsesTheWholeThreadsLastMessage()
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC1", "SM1", Customer));
        var old = (await setup.ListAsync("i-cfg-wa2")).Single().Id;
        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, old, ConversationStatus.Resolved)).Value);
        setup.Host.Clock.Advance(TimeSpan.FromHours(30));
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC1", "SM2", Customer));
        ChannelHost.Is<ConversationApplied>((await setup.Host.Conversations.ChangeStatusAsync(setup.Host.Agent, old, ConversationStatus.Open)).Value);
        await setup.ReplyAsync(old);
        var destination = setup.Twilio.Sent.Single().Destination;
        var context = await setup.Host.Services.GetRequiredService<EnvelopeFlowDestinationContextResolver>().ResolveAsync(destination.Owner, destination.DestinationId);
        Assert.AreEqual(setup.Host.Clock.GetUtcNow(), context!.LastIncomingAt);
        Assert.AreEqual(old, context.Conversation);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ABirdGroupReceiptWithoutASenderReachesTheReply(bool accountInbox)
    {
        var bird = new RecordingWhatsApp("wam_out");
        await using var setup = await Setup.CreateAsync((builder, _) => builder.AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppBird, _ => bird), options => options.QuoteWhatsAppReplies = true);
        foreach (var index in new[] { 1, 2, 3 })
            await setup.InboxAsync("whatsapp", $"cfg-bird{index}", $"whatsapp-bird:ws_1:+1999555000{index}");
        await setup.InboxAsync("whatsapp", "cfg-narrow", "whatsapp-twilio:ws_1:+19995550009");
        InboundEvent Bird(string id, string account = "ws_1", InboundDeliveryState? state = null) => new()
        {
            Scope = EnvelopeFlowScopes.ToEnvelopeScope(setup.Host.Scope), Provider = "whatsapp-bird", ProviderAccountId = account, EventId = "evt_" + id, ProviderMessageId = id, ObservedAt = setup.Host.Clock.GetUtcNow(),
            Kind = state is null ? InboundEventKind.Message : InboundEventKind.DeliveryReceipt, From = state is null ? Customer : null, To = state is null ? "+19995550002" : "wag_1", GroupId = state is null ? "wag_1" : null,
            Text = state is null ? "Hello" : null, DeliveryState = state,
        };
        if (accountInbox)
            await setup.InboxAsync("whatsapp", "cfg-bird", "whatsapp-bird:ws_1");
        await setup.HandleAsync(Bird("wam_in"));
        var conversation = (await setup.ListAsync("i-cfg-bird2")).Single().Id;
        var reply = await setup.ReplyAsync(conversation);
        Assert.AreEqual("wam_in", bird.Sent.Single().Message.ReplyToMessageId);
        await setup.HandleAsync(Bird("wam_out1", state: InboundDeliveryState.Delivered));
        Assert.AreEqual(MessageDeliveryState.Delivered, (await setup.MessagesAsync(conversation)).Single(message => message.Id == reply).Delivery.State);
        await Assert.ThrowsExactlyAsync<EnvelopeFlowReceiptPendingException>(() => setup.HandleAsync(Bird("wam_unknown", state: InboundDeliveryState.Delivered)));
        await setup.HandleAsync(Bird("wam_other", "ws_2", InboundDeliveryState.Delivered));
        // Other providers name the sender when it matters; mail or codes the application sends itself must not be searched for and retried.
        await setup.HandleAsync(new InboundEvent
        {
            Scope = EnvelopeFlowScopes.ToEnvelopeScope(setup.Host.Scope), Provider = "whatsapp-twilio", ProviderAccountId = "ws_1", EventId = "evt_t", ProviderMessageId = "SMother", ObservedAt = setup.Host.Clock.GetUtcNow(),
            Kind = InboundEventKind.DeliveryReceipt, To = Customer, DeliveryState = InboundDeliveryState.Delivered,
        });
    }

    [TestMethod]
    public async Task QuotesAreDroppedForAProviderThatCannotCarryThem()
    {
        await using var setup = await Setup.CreateAsync(options: options => options.QuoteWhatsAppReplies = true);
        await setup.HandleAsync(setup.Event("whatsapp-meta", "100:200", "wamid.1", Customer));
        var conversation = (await setup.ListAsync("wa-inbox")).Single().Id;
        await setup.ReplyAsync(conversation);
        Assert.AreEqual("wamid.1", setup.Meta.Sent.Single().Message.ReplyToMessageId);
        await setup.AddressAsync("whatsapp", "cfg-wa", "whatsapp-twilio:AC9");
        await setup.ReplyAsync(conversation);
        Assert.IsNull(setup.Twilio.Sent.Single().Message.ReplyToMessageId);
    }

    [TestMethod]
    public async Task ProvidersWithoutTimestampsStillOpenTheReplyWindow()
    {
        await using var setup = await Setup.CreateAsync();
        await setup.HandleAsync(setup.Event("whatsapp-twilio", "AC1", "SM1", Customer, at: DateTimeOffset.UnixEpoch));
        await setup.ReplyAsync((await setup.ListAsync("i-cfg-wa2")).Single().Id);
        Assert.HasCount(1, setup.Twilio.Sent);
    }

    [TestMethod]
    public void OptionsValidateBoundsAndTwilioLengthIsConfigurable()
    {
        static EnvelopeFlowWhatsAppChannel Channel(int length) => new(new RecordingWhatsApp("x"), Microsoft.Extensions.Options.Options.Create(new EnvelopeFlowIntegrationOptions { WhatsAppMaximumBodyLength = length }));
        Assert.AreEqual(1600, Channel(1600).Capabilities.MaximumBodyLength);
        foreach (var invalid in new Action<EnvelopeFlowIntegrationOptions>[] { options => options.WhatsAppGroupName = " ", options => options.WhatsAppGroupName = "a\nb", options => options.WhatsAppGroupName = new string('x', 201),
            options => options.MaximumEmailAttachmentBytes = 0, options => options.MaximumEmailAttachmentBytes = 25 * 1024 * 1024 + 1 })
        {
            var options = new EnvelopeFlowIntegrationOptions();
            invalid(options);
            Assert.ThrowsExactly<InvalidOperationException>(() => new EnvelopeFlowWhatsAppChannel(new RecordingWhatsApp("x"), Microsoft.Extensions.Options.Options.Create(options)));
        }
        Assert.ThrowsExactly<InvalidOperationException>(() => Channel(5000));
    }
}

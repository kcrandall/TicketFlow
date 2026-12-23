using EnvelopeFlow.Chat;
using EnvelopeFlow.Email;
using EnvelopeFlow.Sms;
using EnvelopeFlow.WhatsApp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TicketFlow.Channels;
using TicketFlow.Channels.Testing;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Integrations.EnvelopeFlow.Tests;

/// <summary>Files on email and SMS replies, and WhatsApp customers known only by an identifier.</summary>
[TestClass]
public sealed class AttachmentAndHiddenNumberTests
{
    private static readonly TicketScope Scope = TicketFlow.Testing.TestScopes.Create();

    private sealed class Source(Func<AttachmentRef, Uri?>? link = null, Func<AttachmentRef, int, byte[]?>? read = null) : IChannelAttachmentSource
    {
        public ValueTask<Uri?> GetLinkAsync(TicketScope scope, ConversationId conversation, AttachmentRef attachment, CancellationToken cancellationToken = default) => ValueTask.FromResult(link!(attachment));

        public ValueTask<ReadOnlyMemory<byte>?> ReadAsync(TicketScope scope, ConversationId conversation, AttachmentRef attachment, int maximumBytes, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(read!(attachment, maximumBytes) is { } content ? (ReadOnlyMemory<byte>?)content : null);
    }

    private sealed class MediaSms(bool media) : ISmsTransport
    {
        public List<SmsMessage> Sent { get; } = [];
        public SmsCapabilities Capabilities { get; } = new(true, media, true, false, false);
        public Task<SmsSubmissionResult> SendAsync(SmsMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.FromResult<SmsSubmissionResult>(new SmsAccepted("SM1"));
        }
    }

    private static AttachmentRef File(string name, long size = 0) => new("files/" + name, name, "text/plain", size);

    private static OutboundChannelMessage Message(string kind, ContactIdentityKind identity, string to, params AttachmentRef[] attachments) =>
        new(Scope, new InboxId("inbox"), new ChannelBinding(new ChannelKind(kind), "cfg-" + kind), new ConversationId("c1"), new MessageId("m1"), new ContactId("ada"), new ChannelRecipient(identity, to), "See the file",
            MessageContentType.PlainText, "key-1", attachments);

    private static EnvelopeFlowEmailChannel Email(FakeEmailTransport transport, IChannelAttachmentSource? source, int maximumBytes = 10) =>
        new(transport, new Senders(), Options.Create(new EnvelopeFlowIntegrationOptions { MaximumEmailAttachmentBytes = maximumBytes }), source);

    [TestMethod]
    public async Task EmailCarriesFilesWithinTheTotalLimit()
    {
        var transport = new FakeEmailTransport();
        var limits = new List<int>();
        var channel = Email(transport, new Source(read: (attachment, maximum) =>
        {
            limits.Add(maximum);
            return attachment.FileName == "missing" ? null : new byte[6];
        }));
        Assert.IsTrue(channel.Capabilities.Has(ChannelFeatures.Attachments));
        ChannelHost.Is<ChannelSendAccepted>((await channel.SendAsync(Message("email", ContactIdentityKind.Email, "ada@example.com", File("a.txt")))).Value);
        var sent = transport.Sent.Single().Attachments.Single();
        Assert.AreEqual(("a.txt", "text/plain", 6), (sent.FileName, sent.ContentType, sent.Content.Length));

        async Task<string> RefusedAsync(params AttachmentRef[] files) =>
            ChannelHost.Is<ChannelSendRejected>((await channel.SendAsync(Message("email", ContactIdentityKind.Email, "ada@example.com", files))).Value) is { Retryable: false } refused ? refused.Code! : "retryable";
        limits.Clear();
        Assert.AreEqual("attachments-too-large", await RefusedAsync(File("a.txt"), File("b.txt")));
        CollectionAssert.AreEqual(new[] { 10, 4 }, limits, "The second file gets what the first left.");
        limits.Clear();
        Assert.AreEqual("attachments-too-large", await RefusedAsync(File("a.txt", 11)));
        Assert.IsEmpty(limits, "A declared size over the limit is not read.");
        Assert.AreEqual("attachment-unavailable", await RefusedAsync(File("missing")));
        Assert.HasCount(1, transport.Sent);
    }

    [TestMethod]
    public async Task ChannelsWithoutASourceOfferNoAttachments()
    {
        var email = Email(new FakeEmailTransport(), null);
        Assert.AreEqual(0, email.Capabilities.MaximumAttachments);
        Assert.AreEqual("attachments-unsupported", ChannelHost.Is<ChannelSendRejected>((await email.SendAsync(Message("email", ContactIdentityKind.Email, "ada@example.com", File("a")))).Value).Code);
        var sms = new EnvelopeFlowSmsChannel(new MediaSms(media: false), new Senders(), new Source(_ => new Uri("https://files.example/a")));
        Assert.AreEqual(0, sms.Capabilities.MaximumAttachments);
        Assert.AreEqual("attachments-unsupported", ChannelHost.Is<ChannelSendRejected>((await sms.SendAsync(Message("sms", ContactIdentityKind.Phone, "+15550001111", File("a")))).Value).Code);
    }

    [TestMethod]
    [DataRow("https://files.example/a?sig=1", true)]
    [DataRow("http://files.example/a", false)]
    [DataRow("https://user:secret@files.example/a", false)]
    [DataRow(null, false)]
    public async Task SmsSendsOnlySafeLinks(string? link, bool sent)
    {
        var transport = new MediaSms(media: true);
        var channel = new EnvelopeFlowSmsChannel(transport, new Senders(), new Source(_ => link is null ? null : new Uri(link)));
        Assert.AreEqual(10, channel.Capabilities.MaximumAttachments);
        var result = await channel.SendAsync(Message("sms", ContactIdentityKind.Phone, "+15550001111", File("a")));
        if (sent)
            Assert.AreEqual(link, transport.Sent.Single().Media.Single().AbsoluteUri);
        else
        {
            Assert.AreEqual("attachment-unavailable", ChannelHost.Is<ChannelSendRejected>(result.Value).Code);
            Assert.IsEmpty(transport.Sent);
        }
    }

    [TestMethod]
    public async Task ARegisteredSourceTurnsAttachmentsOn()
    {
        await using var provider = new ServiceCollection().AddSingleton<IEmailTransport, FakeEmailTransport>().AddSingleton<IEnvelopeFlowSenderDirectory, Senders>()
            .AddSingleton<IChannelAttachmentSource>(new Source()).AddTicketFlow().AddEnvelopeFlowEmailChannel().Services.BuildServiceProvider();
        Assert.IsTrue(provider.GetRequiredService<ITicketChannel>().Capabilities.Has(ChannelFeatures.Attachments));
    }

    [TestMethod]
    [DataRow("US.13491208655302741918")]
    [DataRow("US.ENT.11815799212886844830")]
    public async Task AWhatsAppCustomerWithoutANumberGetsReplies(string user)
    {
        await using var fixture = await EnvelopeFlowFixture.CreateAsync();
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.1", user));
        var conversation = await fixture.SingleConversationAsync("wa-inbox");
        var contact = ChannelHost.Is<ConversationView>((await fixture.Host.Conversations.GetAsync(fixture.Host.Owner, conversation)).Value).Contact;
        var identity = ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.GetAsync(fixture.Host.Owner, contact)).Value).Value.Identities.Single();
        Assert.AreEqual((ContactIdentityKind.ExternalUser, EnvelopeFlowIdentityNamespaces.WhatsAppUser, user), (identity.Kind, identity.Namespace, identity.Value));
        await fixture.ReplyAsync(conversation);
        await fixture.Host.DispatchAsync();
        Assert.AreEqual(user, fixture.WhatsApp.Sent.Single().Context.Recipient.Value);

        var view = ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.GetAsync(fixture.Host.Owner, contact)).Value).Value;
        var number = (ContactIdentityAddress)ContactIdentityAddress.Normalize(ContactIdentityKind.WhatsApp, "+15550001111").Value!;
        ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.UpdateAsync(fixture.Host.Owner, contact, view.Revision,
            [new AddContactIdentity(new ContactIdentity(number, new IdentityVerified("test", fixture.Host.Clock.GetUtcNow())))])).Value);
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.2", "+15550001111"));
        Assert.HasCount(3, await fixture.MessagesAsync(conversation), "The customer shows their number and stays in the conversation.");
    }

    [TestMethod]
    public async Task ANumberAndAnIdentifierBelongToOneCustomer()
    {
        const string user = "US.ENT.13491208655302741918", number = "+15550001111";
        await using var fixture = await EnvelopeFlowFixture.CreateAsync();
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.1", number, userId: user, name: " Ada  Lovelace "));
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.2", user, userId: user));
        var conversation = await fixture.SingleConversationAsync("wa-inbox");
        Assert.HasCount(2, await fixture.MessagesAsync(conversation));
        var id = ChannelHost.Is<ConversationView>((await fixture.Host.Conversations.GetAsync(fixture.Host.Owner, conversation)).Value).Contact;
        var contact = ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.GetAsync(fixture.Host.Owner, id)).Value).Value;
        Assert.AreEqual("Ada Lovelace", contact.Profile.DisplayName);
        CollectionAssert.AreEquivalent(new[] { user, number }, contact.Identities.Select(identity => identity.Value).ToArray());
    }

    [TestMethod]
    public async Task GroupMessagesShareAConversationAndRepliesGoToTheGroup()
    {
        const string Group = "HBgLMTY1MDU1NTEyMzQVAgARGBI5QTNDQTVCM0Q0Q0Q2RTY3RTcA";
        await using var fixture = await EnvelopeFlowFixture.CreateAsync();
        foreach (var (index, member) in new[] { "+15550001111", "+15550002222" }.Index())
            await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", $"wamid.{index}", member, groupId: Group));
        var conversation = await fixture.SingleConversationAsync("wa-inbox");
        var messages = await fixture.MessagesAsync(conversation);
        Assert.HasCount(2, messages.Select(message => message.Sender).Distinct());
        await fixture.ReplyAsync(conversation);
        await fixture.Host.DispatchAsync();
        Assert.AreEqual((EnvelopeFlowIdentityNamespaces.WhatsAppGroup, Group), (fixture.WhatsApp.Sent.Single().Context.Recipient.Namespace, fixture.WhatsApp.Sent.Single().Context.Recipient.Value));

        async Task<ContactView> ContactAsync(ContactId id) => ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.GetAsync(fixture.Host.Owner, id)).Value).Value;
        Assert.AreEqual("WhatsApp group", (await ContactAsync(ChannelHost.Is<ConversationView>((await fixture.Host.Conversations.GetAsync(fixture.Host.Owner, conversation)).Value).Contact)).Profile.DisplayName);
        var blocked = await ContactAsync(((ContactParty)messages[0].Sender.Value!).Contact);
        ChannelHost.Is<TicketValue<ContactView>>((await fixture.Host.Contacts.UpdateAsync(fixture.Host.Owner, blocked.Id, blocked.Revision, [new SetContactBlocked(true)])).Value);
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.blocked", "+15550001111", groupId: Group));
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.other", "+15550002222", groupId: Group));
        Assert.HasCount(4, await fixture.MessagesAsync(conversation), "Only the blocked member is silenced.");

        await fixture.Handler.HandleAsync(fixture.Message("twilio", "AC1", "SM1", "+15550001111", to: "+19995550000", groupId: "group-x"));
        Assert.IsEmpty(ChannelHost.Is<ConversationListPage>((await fixture.Host.Conversations.ListAsync(fixture.Host.Owner, new ConversationListQuery(inbox: new InboxId("sms-inbox")))).Value).Conversations,
            "An unsupported group is not mistaken for a private chat.");
    }

    [TestMethod]
    public async Task ANumbersNewOwnerWhoFirstWritesInAGroupIsNotMergedWithThePreviousOne()
    {
        const string number = "+15550001111";
        await using var fixture = await EnvelopeFlowFixture.CreateAsync();
        var linker = new TicketFlow.Access.AccessRole(new TicketFlow.Access.RoleId("linker"), "Linker", [ContactPermissions.Update]);
        await fixture.Host.Services.GetRequiredService<TicketFlow.Access.IAccessRoleStore>().CreateAsync(fixture.Host.Scope, linker);
        await fixture.Host.GrantAsync(new ApiClientId("channels"), linker);
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.1", number, userId: "US.1"));
        var before = await fixture.SingleConversationAsync("wa-inbox");
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.2", number, userId: "US.2", groupId: "group-1"));
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.3", number, userId: "US.2"));
        Assert.HasCount(1, await fixture.MessagesAsync(before));
        Assert.HasCount(3, ChannelHost.Is<ConversationListPage>((await fixture.Host.Conversations.ListAsync(fixture.Host.Owner, new ConversationListQuery(inbox: new InboxId("wa-inbox")))).Value).Conversations);
    }

    [TestMethod]
    public async Task EntryPointsReachTheConversation()
    {
        await using var fixture = await EnvelopeFlowFixture.CreateAsync();
        var definitions = fixture.Host.Services.GetRequiredService<IConversationAttributeDefinitionStore>();
        foreach (var key in new[] { "channel_intent", "channel_group" })
            await definitions.CreateAsync(fixture.Host.Scope, new ConversationAttributeDefinition(key, ConversationAttributeType.Text));
        await fixture.Handler.HandleAsync(fixture.Message("whatsapp-meta", "waba-1", "wamid.1", "+15550001111", entry: new("billing", "vip")));
        var view = ChannelHost.Is<ConversationView>((await fixture.Host.Conversations.GetAsync(fixture.Host.Owner, await fixture.SingleConversationAsync("wa-inbox"))).Value);
        string? Value(string key) => (view.Attributes.Single(attribute => attribute.Key == key).Value!.Value.Value as ConversationTextValue)?.Value;
        Assert.AreEqual("billing", Value("channel_intent"));
        Assert.AreEqual("vip", Value("channel_group"));
    }

    private sealed class SendingWhatsApp(bool quotes = true, bool names = true, bool captions = true) : IWhatsAppTransport
    {
        public List<WhatsAppMessage> Sent { get; } = [];
        public void Validate(WhatsAppSendRequest request)
        {
            request.Validate();
            if (!quotes && request.Message.ReplyToMessageId is not null || !names && request.Message.Media?.FileName is not null
                || !captions && request.Message.Media is { Caption: not null, Kind: not WhatsAppMediaKind.Image })
                throw new ArgumentException("Not supported by this provider.", nameof(request));
        }

        public Task<WhatsAppSubmissionResult> SendAsync(WhatsAppSendRequest request, CancellationToken cancellationToken = default)
        {
            Validate(request);
            Sent.Add(request.Message);
            return Task.FromResult<WhatsAppSubmissionResult>(new WhatsAppAccepted("wamid.out"));
        }
    }

    private static OutboundChannelMessage Whats(string mediaType, string body, string name = "file.bin", ChannelTemplate? template = null, ChannelThreadContext? thread = null) =>
        new(Scope, new InboxId("inbox"), new ChannelBinding(EnvelopeFlowChannelKinds.WhatsApp, "cfg-wa"), new ConversationId("c1"), new MessageId("m1"), new ContactId("ada"),
            new ChannelRecipient(ContactIdentityKind.WhatsApp, "+15550001111"), body, MessageContentType.PlainText, "key-1", [new AttachmentRef("files/a", name, mediaType, 1)], thread, template: template);

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task QuotesAndDocumentNamesAreLeftOutOnlyWhereRefused(bool quotes, bool names)
    {
        var transport = new SendingWhatsApp(quotes, names);
        var channel = new EnvelopeFlowWhatsAppChannel(transport, Options.Create(new EnvelopeFlowIntegrationOptions { QuoteWhatsAppReplies = true }), new Source(_ => new Uri("https://files.example/a")));
        ChannelHost.Is<ChannelSendAccepted>((await channel.SendAsync(Whats("application/pdf", "Invoice", "a.pdf", thread: new ChannelThreadContext(null, "wamid.in", [], null)))).Value);
        var sent = transport.Sent.Single();
        Assert.AreEqual((quotes ? "wamid.in" : null, names ? "a.pdf" : null, "Invoice"), (sent.ReplyToMessageId, sent.Media!.FileName, sent.Media.Caption));
    }

    [TestMethod]
    [DataRow("image/png", "Look", WhatsAppMediaKind.Image)]
    [DataRow("video/mp4", "Look", WhatsAppMediaKind.Video)]
    [DataRow("audio/ogg", "", WhatsAppMediaKind.Audio)]
    [DataRow("audio/ogg", "Listen", WhatsAppMediaKind.Document)]
    [DataRow("application/pdf", "", WhatsAppMediaKind.Document)]
    public async Task WhatsAppSendsOneFileAsALink(string mediaType, string body, WhatsAppMediaKind kind)
    {
        var transport = new SendingWhatsApp();
        var channel = new EnvelopeFlowWhatsAppChannel(transport, Options.Create(new EnvelopeFlowIntegrationOptions()), new Source(_ => new Uri("https://files.example/a?sig=1")));
        Assert.AreEqual((1, 1024), (channel.Capabilities.MaximumAttachments, channel.Capabilities.MaximumCaptionLength));
        ChannelHost.Is<ChannelSendAccepted>((await channel.SendAsync(Whats(mediaType, body, new string('x', 120) + "/a.pdf"))).Value);
        var sent = transport.Sent.Single();
        Assert.IsNull(sent.Text);
        Assert.AreEqual((kind, body.Length == 0 ? null : body, "https://files.example/a?sig=1"), (sent.Media!.Kind, sent.Media.Caption, sent.Media.Link!.AbsoluteUri));
        if (kind == WhatsAppMediaKind.Document)
            StringAssert.EndsWith(sent.Media.FileName, "x_a.pdf", StringComparison.Ordinal);
        Assert.AreEqual("attachments-unsupported", ChannelHost.Is<ChannelSendRejected>((await channel.SendAsync(Whats(mediaType, body, template: new ChannelTemplate("t", "en")))).Value).Code, "A template cannot carry it.");
    }

    [TestMethod]
    [DataRow("image/png", "Look", null)]
    [DataRow("application/pdf", "", null)]
    [DataRow("application/pdf", "Invoice", "caption-unsupported")]
    [DataRow("video/mp4", "Look", "caption-unsupported")]
    public async Task ATextTheProviderCannotSendWithTheFileIsReportedNotDropped(string mediaType, string body, string? code)
    {
        var transport = new SendingWhatsApp(quotes: false, names: false, captions: false);
        var channel = new EnvelopeFlowWhatsAppChannel(transport, Options.Create(new EnvelopeFlowIntegrationOptions { QuoteWhatsAppReplies = true }), new Source(_ => new Uri("https://files.example/a")));
        var result = await channel.SendAsync(Whats(mediaType, body, thread: new ChannelThreadContext(null, "wamid.in", [], null)));
        Assert.AreEqual(code, (result.Value as ChannelSendRejected)?.Code);
        Assert.HasCount(code is null ? 1 : 0, transport.Sent);
    }

    private sealed class Refusing : IWhatsAppTransport, IChatTransport
    {
        public int Sent { get; private set; }
        public void Validate(WhatsAppSendRequest request) => throw new ArgumentException("Refused.", nameof(request));
        public void Validate(ChatSendRequest request) => throw new ArgumentException("Refused.", nameof(request));
        public Task<WhatsAppSubmissionResult> SendAsync(WhatsAppSendRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException($"Sent {++Sent}.");
        public Task<ChatSubmissionResult> SendAsync(ChatSendRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException($"Sent {++Sent}.");
    }

    [TestMethod]
    public async Task ShapesTheProviderRefusesFailOnceWithoutBeingSent()
    {
        var transport = new Refusing();
        var source = new Source(_ => new Uri("https://files.example/a"));
        var capabilities = new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.Attachments, maximumAttachments: 1, maximumBodyLength: 4000);
        foreach (var result in new[]
        {
            await new EnvelopeFlowWhatsAppChannel(transport, Options.Create(new EnvelopeFlowIntegrationOptions()), source).SendAsync(Whats("application/pdf", "Invoice", "a.pdf")),
            await new EnvelopeFlowChatChannel(transport, EnvelopeFlowChannelKinds.Telegram, capabilities, "telegram", source).SendAsync(Message("telegram", ContactIdentityKind.ExternalUser, "42", File("a.txt"))),
        })
        {
            var refused = ChannelHost.Is<ChannelSendRejected>(result.Value);
            Assert.AreEqual(("invalid-message", false), (refused.Code, refused.Retryable));
        }
        Assert.AreEqual(0, transport.Sent);
    }

    [TestMethod]
    public async Task MessengersSendFilesOnlyWithASource()
    {
        var telegram = new FakeChatTransport();
        static ServiceProvider Build(FakeChatTransport transport, bool source)
        {
            var services = new ServiceCollection();
            if (source)
                services.AddSingleton<IChannelAttachmentSource>(new Source(attachment => new Uri("https://files.example/" + attachment.FileName)));
            return services.AddTicketFlow().AddEnvelopeFlowTelegramChannel().AddEnvelopeFlowAppleMessagesChannel().Services.BuildServiceProvider();
        }

        await using (var without = Build(telegram, source: false))
            Assert.IsTrue(without.GetServices<ITicketChannel>().All(channel => channel.Capabilities.MaximumAttachments == 0));
        await using (var slack = new ServiceCollection().AddSingleton<IChatTransport, FakeChatTransport>().AddSingleton<IChannelAttachmentSource>(new Source()).AddTicketFlow().AddEnvelopeFlowSlackChannel().Services.BuildServiceProvider())
            Assert.AreEqual(0, slack.GetRequiredService<ITicketChannel>().Capabilities.MaximumAttachments);
        await using var with = Build(telegram, source: true);
        CollectionAssert.AreEquivalent(new[] { (1, 1024), (10, 4000) }, with.GetServices<ITicketChannel>().Select(channel => (channel.Capabilities.MaximumAttachments, channel.Capabilities.MaximumCaptionLength)).ToArray());

        var capabilities = new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.Attachments, maximumAttachments: 2, maximumBodyLength: 4000);
        Assert.ThrowsExactly<ArgumentException>(() => new EnvelopeFlowChatChannel(telegram, EnvelopeFlowChannelKinds.Telegram, capabilities));
        var chat = new EnvelopeFlowChatChannel(telegram, new ChannelKind("custom"), capabilities, "custom", new Source(attachment => new Uri("https://files.example/" + attachment.FileName)));
        ChannelHost.Is<ChannelSendAccepted>((await chat.SendAsync(Message("custom", ContactIdentityKind.ExternalUser, "42", File("a.txt"), File("b.txt")))).Value);
        CollectionAssert.AreEqual(new[] { "https://files.example/a.txt", "https://files.example/b.txt" }, telegram.Sent.Single().Message.Attachments!.Select(file => file.Link.AbsoluteUri).ToArray());
    }

    [TestMethod]
    public void ChannelsKeepExternalUsersOfOtherMessengersApart()
    {
        ChannelRecipient User(string @namespace) => new(ContactIdentityKind.ExternalUser, "42", @namespace);
        var options = Options.Create(new EnvelopeFlowIntegrationOptions());
        ITicketChannel whatsApp = new EnvelopeFlowWhatsAppChannel(new FakeWhatsAppTransport((_, _) => throw new NotSupportedException(), TimeProvider.System), options);
        Assert.IsTrue(whatsApp.DeliversTo(User("whatsapp-user")));
        Assert.IsTrue(whatsApp.DeliversTo(User("whatsapp-group")));
        Assert.IsTrue(whatsApp.DeliversTo(new ChannelRecipient(ContactIdentityKind.Phone, "+15550001111")));
        Assert.IsFalse(whatsApp.DeliversTo(User("telegram")));
        Assert.IsFalse(whatsApp.DeliversTo(new ChannelRecipient(ContactIdentityKind.Email, "ada@example.com")));
        using var provider = new ServiceCollection().AddSingleton<IChatTransport, FakeChatTransport>().AddTicketFlow().AddEnvelopeFlowTelegramChannel().AddEnvelopeFlowSlackChannel().Services.BuildServiceProvider();
        foreach (var channel in provider.GetServices<ITicketChannel>())
            foreach (var other in new[] { "telegram", "slack", "whatsapp-user" })
                Assert.AreEqual(string.Equals(other, channel.Kind.Value, StringComparison.Ordinal), channel.DeliversTo(User(other)), $"{channel.Kind} {other}");
    }
}

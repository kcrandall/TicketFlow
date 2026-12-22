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
    public void ChannelsKeepExternalUsersOfOtherMessengersApart()
    {
        ChannelRecipient User(string @namespace) => new(ContactIdentityKind.ExternalUser, "42", @namespace);
        var options = Options.Create(new EnvelopeFlowIntegrationOptions());
        ITicketChannel whatsApp = new EnvelopeFlowWhatsAppChannel(new FakeWhatsAppTransport((_, _) => throw new NotSupportedException(), TimeProvider.System), options);
        Assert.IsTrue(whatsApp.DeliversTo(User("whatsapp-user")));
        Assert.IsTrue(whatsApp.DeliversTo(new ChannelRecipient(ContactIdentityKind.Phone, "+15550001111")));
        Assert.IsFalse(whatsApp.DeliversTo(User("telegram")));
        Assert.IsFalse(whatsApp.DeliversTo(new ChannelRecipient(ContactIdentityKind.Email, "ada@example.com")));
        using var provider = new ServiceCollection().AddSingleton<IChatTransport, FakeChatTransport>().AddTicketFlow().AddEnvelopeFlowTelegramChannel().AddEnvelopeFlowSlackChannel().Services.BuildServiceProvider();
        foreach (var channel in provider.GetServices<ITicketChannel>())
            foreach (var other in new[] { "telegram", "slack", "whatsapp-user" })
                Assert.AreEqual(string.Equals(other, channel.Kind.Value, StringComparison.Ordinal), channel.DeliversTo(User(other)), $"{channel.Kind} {other}");
    }
}

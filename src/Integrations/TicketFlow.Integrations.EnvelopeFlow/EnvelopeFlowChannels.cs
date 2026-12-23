using System.Text.RegularExpressions;
using EnvelopeFlow.Chat;
using EnvelopeFlow.Email;
using EnvelopeFlow.Sms;
using EnvelopeFlow.WhatsApp;
using Microsoft.Extensions.Options;
using TicketFlow.Channels;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Integrations.EnvelopeFlow;

/// <summary>The sending identity of an email channel configuration. Addresses are personal/business data: never logged.</summary>
public sealed record EnvelopeFlowEmailSender(string FromAddress, string? FromDisplayName = null, string? ReplyToAddress = null)
{
    public override string ToString() => "EnvelopeFlowEmailSender { <redacted> }";
}

/// <summary>The sending identity of an SMS channel configuration: a sender number or a messaging service id.</summary>
public sealed record EnvelopeFlowSmsSender(string? From = null, string? MessagingServiceId = null)
{
    public override string ToString() => "EnvelopeFlowSmsSender { <redacted> }";
}

/// <summary>Application-owned sender settings per channel configuration (credentials stay in EnvelopeFlow provider configuration).</summary>
public interface IEnvelopeFlowSenderDirectory
{
    ValueTask<EnvelopeFlowEmailSender?> GetEmailSenderAsync(TicketScope scope, string configurationId, CancellationToken cancellationToken = default);

    ValueTask<EnvelopeFlowSmsSender?> GetSmsSenderAsync(TicketScope scope, string configurationId, CancellationToken cancellationToken = default);
}

/// <summary>Marker for channels implemented over EnvelopeFlow transports.</summary>
public interface IEnvelopeFlowChannel : ITicketChannel;

/// <summary>
/// Email over <see cref="IEmailTransport"/>. Replies carry <c>In-Reply-To</c> (the customer's last Message-Id) and <c>References</c>
/// (the conversation's chain, root first), a <c>Re:</c> subject and a stable <see cref="EmailSubmissionContext"/>. The provider id
/// is the delivery correlation id; when it is an RFC 5322 Message-Id (SMTP, Mailgun) it is also recorded as the thread reference so
/// customer replies thread. Attachments are sent when the host registers an <see cref="IChannelAttachmentSource"/>.
/// </summary>
public sealed class EnvelopeFlowEmailChannel(IEmailTransport transport, IEnvelopeFlowSenderDirectory senders, IOptions<EnvelopeFlowIntegrationOptions> options,
    IChannelAttachmentSource? attachments = null) : IEnvelopeFlowChannel
{
    private readonly IEmailTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IEnvelopeFlowSenderDirectory senders = senders ?? throw new ArgumentNullException(nameof(senders));
    private readonly EnvelopeFlowIntegrationOptions options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public ChannelKind Kind => EnvelopeFlowChannelKinds.Email;
    public ChannelCapabilities Capabilities { get; } = new(ChannelFeatures.RichContent | ChannelFeatures.Threading | ChannelFeatures.DeliveryReceipts
        | (attachments is null ? ChannelFeatures.None : ChannelFeatures.Attachments), maximumAttachments: attachments is null ? 0 : ConversationMessageLimits.MaximumAttachments);
    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.Email];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var sender = await senders.GetEmailSenderAsync(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false);
        if (sender is null)
            return new ChannelSendRejected("sender-missing", retryable: false);
        var (files, rejection) = await EnvelopeFlowAttachments.FilesAsync(attachments, message, options.MaximumEmailAttachmentBytes, cancellationToken).ConfigureAwait(false);
        if (rejection is not null)
            return rejection;
        var headers = new List<EmailHeader>();
        if (message.Thread.InReplyTo is { } inReplyTo)
            headers.Add(new EmailHeader("In-Reply-To", Bracket(inReplyTo)));
        var references = message.Thread.References.Append(message.Thread.InReplyTo).OfType<string>().Distinct(StringComparer.Ordinal).Select(Bracket).ToList();
        if (references.Count > 0)
            headers.Add(new EmailHeader("References", string.Join(' ', references)));
        if (options.IncludeTicketTagInEmailSubject)
            headers.Add(new EmailHeader(ChannelTicketTag.ConversationHeaderName, message.Conversation.Value));
        var subject = options.IncludeTicketTagInEmailSubject
            ? ChannelTicketTag.FormatSubject(message.Thread.Subject, message.Conversation, includeReplyPrefix: true, fallbackSubject: options.DefaultEmailSubject)
            : "Re: " + (message.Thread.Subject ?? options.DefaultEmailSubject);
        EmailMessage email;
        try
        {
            email = new EmailMessage
            {
                From = new EmailAddress(sender.FromAddress, sender.FromDisplayName),
                To = [new EmailAddress(message.Recipient.Value)],
                ReplyTo = sender.ReplyToAddress is null ? [] : [new EmailAddress(sender.ReplyToAddress)],
                Subject = subject,
                TextBody = message.ContentType == MessageContentType.Html ? null : message.Body,
                HtmlBody = message.ContentType == MessageContentType.Html ? message.Body : null,
                Headers = headers,
                Attachments = files,
                SubmissionContext = new EmailSubmissionContext(message.IdempotencyKey),
            };
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(email, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            EmailAccepted accepted => new ChannelSendAccepted(accepted.ProviderMessageId, accepted.ProviderMessageId is { } id && id.Contains('@') ? id : null),
            EmailRejected rejected => new ChannelSendRejected(ChannelText.FailureCode(rejected.FailureCode.ToString().ToLowerInvariant()),
                rejected.RetryAdvice == EmailRetryAdvice.Retry, Clamp(rejected.RetryAfter)),
            EmailUnknown => new ChannelSendUnknown(),
            null => new ChannelSendUnknown(),
        };
    }

    private static string Bracket(string reference) => reference.StartsWith('<') ? reference : $"<{reference}>";

    internal static TimeSpan? Clamp(TimeSpan? delay) => delay is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, TimeSpan.FromDays(1).Ticks)) : null;
}

/// <summary>
/// SMS over <see cref="ISmsTransport"/> (no threading; replies go to the recorded sender number). Attachments are sent as MMS links
/// when the transport supports media and the host registers an <see cref="IChannelAttachmentSource"/>.
/// </summary>
public sealed class EnvelopeFlowSmsChannel(ISmsTransport transport, IEnvelopeFlowSenderDirectory senders, IChannelAttachmentSource? attachments = null) : IEnvelopeFlowChannel
{
    private const int MaximumMedia = 10;
    private readonly IChannelAttachmentSource? attachments = transport.Capabilities.Media ? attachments : null;
    private readonly ISmsTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IEnvelopeFlowSenderDirectory senders = senders ?? throw new ArgumentNullException(nameof(senders));

    public ChannelKind Kind => EnvelopeFlowChannelKinds.Sms;

    public ChannelCapabilities Capabilities { get; } = new((transport.Capabilities.DeliveryReceipts ? ChannelFeatures.DeliveryReceipts : ChannelFeatures.None)
        | (transport.Capabilities.ReadReceipts ? ChannelFeatures.ReadReceipts : ChannelFeatures.None) | ChannelFeatures.SingleThread
        | (transport.Capabilities.Media && attachments is not null ? ChannelFeatures.Attachments : ChannelFeatures.None),
        maximumAttachments: transport.Capabilities.Media && attachments is not null ? MaximumMedia : 0, maximumBodyLength: 1600);

    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.Phone];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var sender = await senders.GetSmsSenderAsync(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false);
        if (sender is null || sender.From is null && sender.MessagingServiceId is null)
            return new ChannelSendRejected("sender-missing", retryable: false);
        var (links, rejection) = await EnvelopeFlowAttachments.LinksAsync(attachments, message, cancellationToken).ConfigureAwait(false);
        if (rejection is not null)
            return rejection;
        var result = await transport.SendAsync(new SmsMessage { To = message.Recipient.Value, From = sender.From, MessagingServiceId = sender.MessagingServiceId, Text = message.Body, Media = links },
            cancellationToken).ConfigureAwait(false);
        return result switch
        {
            SmsAccepted accepted => new ChannelSendAccepted(accepted.ProviderMessageId),
            SmsRejected rejected => new ChannelSendRejected(ChannelText.FailureCode(rejected.FailureCode, "rejected"), rejected.RetryAdvice == SmsRetryAdvice.Retry,
                EnvelopeFlowEmailChannel.Clamp(rejected.RetryAfter)),
            SmsUnknown => new ChannelSendUnknown(),
            null => new ChannelSendUnknown(),
        };
    }
}

/// <summary>
/// WhatsApp over <see cref="IWhatsAppTransport"/>. Destinations are encoded with <see cref="EnvelopeFlowDestinations"/>; the provider
/// re-resolves the binding (and enforces the 24-hour window from TicketFlow's last customer message time). A
/// <see cref="ChannelTemplate"/> is sent as an approved template; otherwise free text, optionally quoting the customer's last message.
/// A customer has one endless thread, so the inbox's thread settings apply.
/// </summary>
public sealed class EnvelopeFlowWhatsAppChannel : IEnvelopeFlowChannel
{
    private readonly Func<TicketScope, string, CancellationToken, ValueTask<IWhatsAppTransport?>> select;
    private readonly EnvelopeFlowIntegrationOptions options;
    private readonly IChannelAttachmentSource? attachments;

    /// <summary>Sends every configuration through one transport.</summary>
    public EnvelopeFlowWhatsAppChannel(IWhatsAppTransport transport, IOptions<EnvelopeFlowIntegrationOptions> options, IChannelAttachmentSource? attachments = null)
        : this(Fixed(transport), options, attachments) { }

    internal EnvelopeFlowWhatsAppChannel(Func<TicketScope, string, CancellationToken, ValueTask<IWhatsAppTransport?>> select, IOptions<EnvelopeFlowIntegrationOptions> options, IChannelAttachmentSource? attachments)
    {
        this.select = select;
        this.attachments = attachments;
        this.options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        this.options.Validate();
        Capabilities = new(ChannelFeatures.ReplyWindow | ChannelFeatures.Templates | ChannelFeatures.DeliveryReceipts | ChannelFeatures.ReadReceipts | ChannelFeatures.SingleThread
            | (attachments is null ? ChannelFeatures.None : ChannelFeatures.Attachments), TimeSpan.FromHours(24), attachments is null ? 0 : 1, this.options.WhatsAppMaximumBodyLength,
            attachments is null ? null : Math.Min(EnvelopeFlowAttachments.MaximumCaptionLength, this.options.WhatsAppMaximumBodyLength));
    }

    private static Func<TicketScope, string, CancellationToken, ValueTask<IWhatsAppTransport?>> Fixed(IWhatsAppTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        return (_, _, _) => ValueTask.FromResult<IWhatsAppTransport?>(transport);
    }

    public ChannelKind Kind => EnvelopeFlowChannelKinds.WhatsApp;

    public ChannelCapabilities Capabilities { get; }

    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.WhatsApp, ContactIdentityKind.Phone, ContactIdentityKind.ExternalUser];

    /// <summary>Phone numbers, groups, and customers who hide their number: WhatsApp names those by a user identifier.</summary>
    public bool DeliversTo(ChannelRecipient recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        return recipient.Kind is ContactIdentityKind.WhatsApp or ContactIdentityKind.Phone
            || recipient.Kind == ContactIdentityKind.ExternalUser && recipient.Namespace is EnvelopeFlowIdentityNamespaces.WhatsAppUser or EnvelopeFlowIdentityNamespaces.WhatsAppGroup;
    }

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > 1 || message.Attachments.Count > 0 && message.Template is not null)
            return new ChannelSendRejected(EnvelopeFlowAttachments.Unsupported, retryable: false);
        if (EnvelopeFlowDestinations.Encode(message.Scope, message.Binding.ConfigurationId, message.Conversation) is not { } destinationId)
            return new ChannelSendRejected("destination-too-long", retryable: false);
        if (await select(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false) is not { } transport)
            return new ChannelSendRejected("provider-missing", retryable: false);
        var (links, rejection) = await EnvelopeFlowAttachments.LinksAsync(attachments, message, cancellationToken).ConfigureAwait(false);
        if (rejection is not null)
            return rejection;
        WhatsAppSendRequest request;
        // Quotes only exist at the provider that issued the id: Twilio and Bird refuse Meta's, for example after an inbox switched provider.
        var quote = message.Template is null && options.QuoteWhatsAppReplies && message.Thread.InReplyTo is { } quoted
            && (quoted.StartsWith("wamid.", StringComparison.Ordinal) || quoted.StartsWith("wam_", StringComparison.Ordinal)) ? quoted : null;
        try
        {
            var content = message.Template is { } template
                ? new WhatsAppMessage(Template: new WhatsAppTemplate(template.Name, template.Locale,
                    template.Parameters.Count == 0 ? [] : [new WhatsAppTextComponent(WhatsAppComponentKind.Body, template.Parameters)]))
                : new WhatsAppMessage(Text: links.Count == 0 ? message.Body : null)
                {
                    Media = links.Count == 0 ? null : EnvelopeFlowAttachments.Media(message.Attachments[0], links[0], message.Body),
                    ReplyToMessageId = quote,
                };
            request = new WhatsAppSendRequest(new WhatsAppDestination(EnvelopeFlowDestinations.Owner(message.Scope, message.Contact), destinationId, 1), content);
            request.Validate();
            // Not every provider takes a quote or a document name (Twilio takes neither): the reply matters more than either.
            WhatsAppMessage[] simpler = [content with { ReplyToMessageId = null }, content with { Media = WithoutName(content.Media) },
                content with { ReplyToMessageId = null, Media = WithoutName(content.Media) }];
            var accepted = Accepts(transport, request);
            for (var i = 0; i < simpler.Length && !accepted; i++)
                if (simpler[i] != content)
                    accepted = Accepts(transport, request = request with { Message = simpler[i] });
            // Text is never dropped: Twilio takes it only with images.
            if (!accepted)
                return new ChannelSendRejected(content.Media is { Caption: not null } media && Accepts(transport, request with { Message = new WhatsAppMessage() { Media = WithoutName(media)! with { Caption = null } } })
                    ? "caption-unsupported" : "invalid-message", retryable: false);
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            WhatsAppAccepted submitted => new ChannelSendAccepted(submitted.ProviderMessageId),
            WhatsAppRejected rejected => new ChannelSendRejected(ChannelText.FailureCode(rejected.FailureCode, "rejected"), EnvelopeFlowFailures.IsRateLimit(rejected.FailureCode),
                EnvelopeFlowEmailChannel.Clamp(rejected.RetryAfter)),
            WhatsAppUnknown => new ChannelSendUnknown(),
            null => new ChannelSendUnknown(),
        };
    }

    private static WhatsAppMedia? WithoutName(WhatsAppMedia? media) => media is null ? null : media with { FileName = null };

    private static bool Accepts(IWhatsAppTransport transport, WhatsAppSendRequest request)
    {
        try
        {
            transport.Validate(request);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// Slack, Telegram, Apple Messages (or Teams, unthreaded) over <see cref="IChatTransport"/>. Slack replies are threaded under the
/// conversation's root <c>ts</c> (the last segment of the channel thread key <c>{channel}:{ts}</c>); the others send no thread id.
/// Destinations are encoded with <see cref="EnvelopeFlowDestinations"/>.
/// </summary>
public sealed partial class EnvelopeFlowChatChannel : IEnvelopeFlowChannel
{
    private const int MaximumBodyLength = 4000;
    private readonly Func<TicketScope, string, CancellationToken, ValueTask<IChatTransport?>> select;
    private readonly bool threaded;
    private readonly string? identityNamespace;
    private readonly IChannelAttachmentSource? attachments;

    public EnvelopeFlowChatChannel(IChatTransport transport, ChannelKind kind, bool threaded, string? identityNamespace = null)
        : this(transport, kind, new ChannelCapabilities(threaded ? ChannelFeatures.Threading : ChannelFeatures.None, maximumBodyLength: MaximumBodyLength), identityNamespace) { }

    /// <summary>
    /// A chat channel with chosen capabilities, for example <see cref="ChannelFeatures.SingleThread"/> for one endless thread per customer.
    /// It delivers only to users of <paramref name="identityNamespace"/>; without one, to any external user. Capabilities that include
    /// <see cref="ChannelFeatures.Attachments"/> need <paramref name="attachments"/>.
    /// </summary>
    public EnvelopeFlowChatChannel(IChatTransport transport, ChannelKind kind, ChannelCapabilities capabilities, string? identityNamespace = null, IChannelAttachmentSource? attachments = null)
        : this(Fixed(transport), kind, capabilities, identityNamespace, attachments) { }

    internal EnvelopeFlowChatChannel(Func<TicketScope, string, CancellationToken, ValueTask<IChatTransport?>> select, ChannelKind kind, ChannelCapabilities capabilities, string? identityNamespace,
        IChannelAttachmentSource? attachments)
    {
        this.attachments = attachments;
        this.identityNamespace = identityNamespace;
        if (!kind.IsInitialized)
            throw new ArgumentException("A channel kind is required.", nameof(kind));
        this.select = select;
        Kind = kind;
        Capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        if (capabilities.Has(ChannelFeatures.Attachments) && attachments is null)
            throw new ArgumentException("A channel with attachments needs an attachment source.", nameof(attachments));
        threaded = capabilities.Has(ChannelFeatures.Threading);
    }

    private static Func<TicketScope, string, CancellationToken, ValueTask<IChatTransport?>> Fixed(IChatTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        return (_, _, _) => ValueTask.FromResult<IChatTransport?>(transport);
    }

    public ChannelKind Kind { get; }
    public ChannelCapabilities Capabilities { get; }
    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.ExternalUser];

    public bool DeliversTo(ChannelRecipient recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        return recipient.Kind == ContactIdentityKind.ExternalUser && (identityNamespace is null || string.Equals(recipient.Namespace, identityNamespace, StringComparison.Ordinal));
    }

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > Capabilities.MaximumAttachments)
            return new ChannelSendRejected(EnvelopeFlowAttachments.Unsupported, retryable: false);
        if (EnvelopeFlowDestinations.Encode(message.Scope, message.Binding.ConfigurationId, message.Conversation) is not { } destinationId)
            return new ChannelSendRejected("destination-too-long", retryable: false);
        if (await select(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false) is not { } transport)
            return new ChannelSendRejected("provider-missing", retryable: false);
        var (links, rejection) = await EnvelopeFlowAttachments.LinksAsync(attachments, message, cancellationToken).ConfigureAwait(false);
        if (rejection is not null)
            return rejection;
        string? threadId = null;
        if (threaded && message.Thread.ExternalThreadId is { } thread)
        {
            var ts = thread[(thread.LastIndexOf(':') + 1)..];
            threadId = SlackTs().IsMatch(ts) ? ts : null;
        }
        ChatSendRequest request;
        try
        {
            request = new ChatSendRequest(new ChatDestination(EnvelopeFlowDestinations.Owner(message.Scope, message.Contact), destinationId, 1), new ChatMessage(message.Body, threadId)
            {
                Attachments = links.Count == 0 ? null
                    : [.. message.Attachments.Zip(links, (attachment, link) => new ChatAttachment(link, attachment.MediaType, EnvelopeFlowAttachments.FileName(attachment.FileName, 255)))],
            });
            request.Validate();
            transport.Validate(request);
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            ChatAccepted accepted => new ChannelSendAccepted(accepted.ProviderMessageId),
            ChatRejected rejected => new ChannelSendRejected(ChannelText.FailureCode(rejected.FailureCode, "rejected"), EnvelopeFlowFailures.IsRateLimit(rejected.FailureCode),
                EnvelopeFlowEmailChannel.Clamp(rejected.RetryAfter)),
            ChatUnknown => new ChannelSendUnknown(),
            null => new ChannelSendUnknown(),
        };
    }

    [GeneratedRegex(@"^\d+\.\d+\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SlackTs();
}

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
/// customer replies thread. Attachments are not sent (TicketFlow stores references only).
/// </summary>
public sealed class EnvelopeFlowEmailChannel(IEmailTransport transport, IEnvelopeFlowSenderDirectory senders, IOptions<EnvelopeFlowIntegrationOptions> options) : IEnvelopeFlowChannel
{
    private readonly IEmailTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IEnvelopeFlowSenderDirectory senders = senders ?? throw new ArgumentNullException(nameof(senders));
    private readonly EnvelopeFlowIntegrationOptions options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public ChannelKind Kind => EnvelopeFlowChannelKinds.Email;
    public ChannelCapabilities Capabilities { get; } = new(ChannelFeatures.RichContent | ChannelFeatures.Threading | ChannelFeatures.DeliveryReceipts);
    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.Email];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > 0)
            return new ChannelSendRejected("attachments-unsupported", retryable: false);
        var sender = await senders.GetEmailSenderAsync(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false);
        if (sender is null)
            return new ChannelSendRejected("sender-missing", retryable: false);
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
                SubmissionContext = new EmailSubmissionContext(message.IdempotencyKey),
            };
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(email, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            EmailSubmissionStatus.Accepted => new ChannelSendAccepted(result.ProviderMessageId, result.ProviderMessageId is { } id && id.Contains('@') ? id : null),
            EmailSubmissionStatus.Rejected => new ChannelSendRejected(ChannelText.FailureCode(result.FailureCode.ToString().ToLowerInvariant()),
                result.RetryAdvice == EmailRetryAdvice.Retry, Clamp(result.RetryAfter)),
            EmailSubmissionStatus.Unknown => new ChannelSendUnknown(),
            _ => new ChannelSendUnknown(),
        };
    }

    private static string Bracket(string reference) => reference.StartsWith('<') ? reference : $"<{reference}>";

    internal static TimeSpan? Clamp(TimeSpan? delay) => delay is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, TimeSpan.FromDays(1).Ticks)) : null;
}

/// <summary>SMS over <see cref="ISmsTransport"/> (no threading; replies go to the recorded sender number).</summary>
public sealed class EnvelopeFlowSmsChannel(ISmsTransport transport, IEnvelopeFlowSenderDirectory senders) : IEnvelopeFlowChannel
{
    private readonly ISmsTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IEnvelopeFlowSenderDirectory senders = senders ?? throw new ArgumentNullException(nameof(senders));

    public ChannelKind Kind => EnvelopeFlowChannelKinds.Sms;

    public ChannelCapabilities Capabilities { get; } = new((transport.Capabilities.DeliveryReceipts ? ChannelFeatures.DeliveryReceipts : ChannelFeatures.None)
        | (transport.Capabilities.ReadReceipts ? ChannelFeatures.ReadReceipts : ChannelFeatures.None) | ChannelFeatures.SingleThread, maximumBodyLength: 1600);

    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.Phone];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > 0)
            return new ChannelSendRejected("attachments-unsupported", retryable: false);
        var sender = await senders.GetSmsSenderAsync(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false);
        if (sender is null || sender.From is null && sender.MessagingServiceId is null)
            return new ChannelSendRejected("sender-missing", retryable: false);
        var result = await transport.SendAsync(new SmsMessage { To = message.Recipient.Value, From = sender.From, MessagingServiceId = sender.MessagingServiceId, Text = message.Body },
            cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            SmsSubmissionStatus.Accepted => new ChannelSendAccepted(result.ProviderMessageId),
            SmsSubmissionStatus.Rejected => new ChannelSendRejected(ChannelText.FailureCode(result.FailureCode, "rejected"), result.RetryAdvice == SmsRetryAdvice.Retry,
                EnvelopeFlowEmailChannel.Clamp(result.RetryAfter)),
            SmsSubmissionStatus.Unknown => new ChannelSendUnknown(),
            _ => new ChannelSendUnknown(),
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

    /// <summary>Sends every configuration through one transport.</summary>
    public EnvelopeFlowWhatsAppChannel(IWhatsAppTransport transport, IOptions<EnvelopeFlowIntegrationOptions> options)
        : this(Fixed(transport), options) { }

    internal EnvelopeFlowWhatsAppChannel(Func<TicketScope, string, CancellationToken, ValueTask<IWhatsAppTransport?>> select, IOptions<EnvelopeFlowIntegrationOptions> options)
    {
        this.select = select;
        this.options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        this.options.Validate();
        Capabilities = new(ChannelFeatures.ReplyWindow | ChannelFeatures.Templates | ChannelFeatures.DeliveryReceipts | ChannelFeatures.ReadReceipts | ChannelFeatures.SingleThread,
            TimeSpan.FromHours(24), maximumBodyLength: this.options.WhatsAppMaximumBodyLength);
    }

    private static Func<TicketScope, string, CancellationToken, ValueTask<IWhatsAppTransport?>> Fixed(IWhatsAppTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        return (_, _, _) => ValueTask.FromResult<IWhatsAppTransport?>(transport);
    }

    public ChannelKind Kind => EnvelopeFlowChannelKinds.WhatsApp;

    public ChannelCapabilities Capabilities { get; }

    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.WhatsApp, ContactIdentityKind.Phone];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > 0)
            return new ChannelSendRejected("attachments-unsupported", retryable: false);
        if (EnvelopeFlowDestinations.Encode(message.Scope, message.Binding.ConfigurationId, message.Conversation) is not { } destinationId)
            return new ChannelSendRejected("destination-too-long", retryable: false);
        if (await select(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false) is not { } transport)
            return new ChannelSendRejected("provider-missing", retryable: false);
        WhatsAppSendRequest request;
        // Quotes only exist at the provider that issued the id: Twilio and Bird refuse Meta's, for example after an inbox switched provider.
        var quote = message.Template is null && options.QuoteWhatsAppReplies && message.Thread.InReplyTo is { } quoted && quoted.StartsWith("wamid.", StringComparison.Ordinal) ? quoted : null;
        try
        {
            var content = message.Template is { } template
                ? new WhatsAppMessage(Template: new WhatsAppTemplate(template.Name, template.Locale,
                    template.Parameters.Count == 0 ? [] : [new WhatsAppTextComponent(WhatsAppComponentKind.Body, template.Parameters)]))
                : new WhatsAppMessage(Text: message.Body)
                {
                    ReplyToMessageId = quote,
                };
            request = new WhatsAppSendRequest(new WhatsAppDestination(EnvelopeFlowDestinations.Owner(message.Scope, message.Contact), destinationId, 1), content);
            request.Validate();
            try
            {
                transport.Validate(request);
            }
            catch (ArgumentException) when (quote is not null)
            {
                request = request with { Message = content with { ReplyToMessageId = null } };
                transport.Validate(request);
            }
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            WhatsAppSubmissionStatus.Accepted => new ChannelSendAccepted(result.ProviderMessageId),
            WhatsAppSubmissionStatus.Rejected => new ChannelSendRejected(ChannelText.FailureCode(result.FailureCode, "rejected"), result.RetryAfter is not null,
                EnvelopeFlowEmailChannel.Clamp(result.RetryAfter)),
            WhatsAppSubmissionStatus.Unknown => new ChannelSendUnknown(),
            _ => new ChannelSendUnknown(),
        };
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

    public EnvelopeFlowChatChannel(IChatTransport transport, ChannelKind kind, bool threaded)
        : this(transport, kind, new ChannelCapabilities(threaded ? ChannelFeatures.Threading : ChannelFeatures.None, maximumBodyLength: MaximumBodyLength)) { }

    /// <summary>A chat channel with chosen capabilities, for example <see cref="ChannelFeatures.SingleThread"/> for one endless thread per customer.</summary>
    public EnvelopeFlowChatChannel(IChatTransport transport, ChannelKind kind, ChannelCapabilities capabilities)
        : this(Fixed(transport), kind, capabilities) { }

    internal EnvelopeFlowChatChannel(Func<TicketScope, string, CancellationToken, ValueTask<IChatTransport?>> select, ChannelKind kind, ChannelCapabilities capabilities)
    {
        if (!kind.IsInitialized)
            throw new ArgumentException("A channel kind is required.", nameof(kind));
        this.select = select;
        Kind = kind;
        Capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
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

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Attachments.Count > 0)
            return new ChannelSendRejected("attachments-unsupported", retryable: false);
        if (EnvelopeFlowDestinations.Encode(message.Scope, message.Binding.ConfigurationId, message.Conversation) is not { } destinationId)
            return new ChannelSendRejected("destination-too-long", retryable: false);
        if (await select(message.Scope, message.Binding.ConfigurationId, cancellationToken).ConfigureAwait(false) is not { } transport)
            return new ChannelSendRejected("provider-missing", retryable: false);
        string? threadId = null;
        if (threaded && message.Thread.ExternalThreadId is { } thread)
        {
            var ts = thread[(thread.LastIndexOf(':') + 1)..];
            threadId = SlackTs().IsMatch(ts) ? ts : null;
        }
        ChatSendRequest request;
        try
        {
            request = new ChatSendRequest(new ChatDestination(EnvelopeFlowDestinations.Owner(message.Scope, message.Contact), destinationId, 1), new ChatMessage(message.Body, threadId));
            request.Validate();
            transport.Validate(request);
        }
        catch (ArgumentException)
        {
            return new ChannelSendRejected("invalid-message", retryable: false);
        }
        var result = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            ChatSubmissionStatus.Accepted => new ChannelSendAccepted(result.ProviderMessageId),
            ChatSubmissionStatus.Rejected => new ChannelSendRejected(ChannelText.FailureCode(result.FailureCode, "rejected"), result.RetryAfter is not null,
                EnvelopeFlowEmailChannel.Clamp(result.RetryAfter)),
            ChatSubmissionStatus.Unknown => new ChannelSendUnknown(),
            _ => new ChannelSendUnknown(),
        };
    }

    [GeneratedRegex(@"^\d+\.\d+\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SlackTs();
}

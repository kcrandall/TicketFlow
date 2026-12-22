using EnvelopeFlow.Core;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Integrations.EnvelopeFlow;

/// <summary>Channel kinds served by the EnvelopeFlow adapter.</summary>
public static class EnvelopeFlowChannelKinds
{
    public static ChannelKind Email { get; } = new("email");
    public static ChannelKind Sms { get; } = new("sms");
    public static ChannelKind WhatsApp { get; } = new("whatsapp");
    public static ChannelKind Slack { get; } = new("slack");
    public static ChannelKind Teams { get; } = new("teams");
    public static ChannelKind Telegram { get; } = new("telegram");
    public static ChannelKind AppleMessages { get; } = new("apple-messages");
}

/// <summary>Namespaces of <see cref="Contacts.ContactIdentityKind.ExternalUser"/> identities the adapter records.</summary>
public static class EnvelopeFlowIdentityNamespaces
{
    public const string Slack = "slack";
    public const string Telegram = "telegram";
    public const string AppleMessages = "apple-messages";

    /// <summary>A customer who hides their phone number: WhatsApp's business-scoped user identifier, such as <c>US.13491208655302741918</c>.</summary>
    public const string WhatsAppUser = "whatsapp-user";

    /// <summary>A WhatsApp group chat, by the provider's group identifier.</summary>
    public const string WhatsAppGroup = "whatsapp-group";
}

public sealed class EnvelopeFlowIntegrationOptions
{
    /// <summary>EnvelopeFlow provider names mapped to TicketFlow channel kinds (defaults cover the published providers).</summary>
    public IDictionary<string, ChannelKind> ProviderKinds { get; } = new Dictionary<string, ChannelKind>(StringComparer.Ordinal)
    {
        ["mailgun"] = EnvelopeFlowChannelKinds.Email,
        ["ses"] = EnvelopeFlowChannelKinds.Email,
        ["sendgrid"] = EnvelopeFlowChannelKinds.Email,
        ["postmark"] = EnvelopeFlowChannelKinds.Email,
        ["resend"] = EnvelopeFlowChannelKinds.Email,
        ["azure-email"] = EnvelopeFlowChannelKinds.Email,
        ["twilio"] = EnvelopeFlowChannelKinds.Sms,
        ["telnyx"] = EnvelopeFlowChannelKinds.Sms,
        ["azure-sms"] = EnvelopeFlowChannelKinds.Sms,
        [EnvelopeFlowProviderNames.WhatsAppMeta] = EnvelopeFlowChannelKinds.WhatsApp,
        [EnvelopeFlowProviderNames.WhatsAppTwilio] = EnvelopeFlowChannelKinds.WhatsApp,
        [EnvelopeFlowProviderNames.WhatsAppBird] = EnvelopeFlowChannelKinds.WhatsApp,
        [EnvelopeFlowProviderNames.AppleMessagesBird] = EnvelopeFlowChannelKinds.AppleMessages,
        [EnvelopeFlowProviderNames.Telegram] = EnvelopeFlowChannelKinds.Telegram,
        ["slack"] = EnvelopeFlowChannelKinds.Slack,
    };

    /// <summary>
    /// Kinds whose sender address the provider authenticates strongly enough to record as a verified identity (default WhatsApp,
    /// Slack, Telegram and Apple Messages). Email senders and SMS numbers can be spoofed and are recorded as claimed.
    /// </summary>
    public ISet<ChannelKind> VerifiedSenderKinds { get; } = new HashSet<ChannelKind>
    {
        EnvelopeFlowChannelKinds.WhatsApp, EnvelopeFlowChannelKinds.Slack, EnvelopeFlowChannelKinds.Telegram, EnvelopeFlowChannelKinds.AppleMessages,
    };

    /// <summary>
    /// Kinds whose senders are opaque provider users with one thread each, mapped to the contact identity namespace they are recorded
    /// under (default Telegram and Apple Messages). Add an entry with <see cref="ProviderKinds"/> to support another messenger.
    /// </summary>
    public IDictionary<ChannelKind, string> ExternalUserKinds { get; } = new Dictionary<ChannelKind, string>
    {
        [EnvelopeFlowChannelKinds.Telegram] = EnvelopeFlowIdentityNamespaces.Telegram,
        [EnvelopeFlowChannelKinds.AppleMessages] = EnvelopeFlowIdentityNamespaces.AppleMessages,
    };

    /// <summary>
    /// Kinds whose provider reports a customer blocking or closing the thread as an unsubscribe (default WhatsApp, Telegram and Apple
    /// Messages). Replies are then refused until the customer writes again. SMS is left out because STOP handling belongs to the
    /// carrier or provider.
    /// </summary>
    public ISet<ChannelKind> DepartureKinds { get; } = new HashSet<ChannelKind>
    {
        EnvelopeFlowChannelKinds.WhatsApp, EnvelopeFlowChannelKinds.Telegram, EnvelopeFlowChannelKinds.AppleMessages,
    };

    /// <summary>Longest WhatsApp free-text reply (1-4096, default 4096). Set 1600 when any WhatsApp inbox sends through Twilio.</summary>
    public int WhatsAppMaximumBodyLength { get; set; } = 4096;

    /// <summary>
    /// Text recorded for media the provider counted but gave no reference to, so a photo is not lost silently (default
    /// <c>[Attachment]</c>; <see langword="null"/> disables it). Does not apply to email.
    /// </summary>
    public string? MediaPlaceholder { get; set; } = "[Attachment]";

    /// <summary>How long a delivery receipt for a not-yet-correlated message is retried (default 10 minutes from its first unmatched reception by TicketFlow).</summary>
    public TimeSpan ReceiptCorrelationGrace { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long past <see cref="ReceiptCorrelationGrace"/> an unmatched receipt's first-reception record is kept before it is pruned
    /// (default 1 hour, at most 7 days). Recording a new unmatched receipt, or dropping one, prunes the scope's expired records.
    /// </summary>
    public TimeSpan ReceiptRetentionMargin { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Email subject used when the conversation has none (a <c>Re: </c> prefix is added).</summary>
    public string DefaultEmailSubject { get; set; } = "Your conversation";

    /// <summary>Appends <c>[Ticket #&lt;conversationId&gt;]</c> to outbound email subjects and emits <c>X-TicketFlow-Conversation</c> (default true).</summary>
    public bool IncludeTicketTagInEmailSubject { get; set; } = true;

    /// <summary>The name given to the contact of a new WhatsApp group (default "WhatsApp group"): messages do not carry the group's own.</summary>
    public string WhatsAppGroupName { get; set; } = "WhatsApp group";

    /// <summary>
    /// Largest total size of an email reply's attachments (default 10 MiB, at most 25 MiB). Files are held in memory while sending and
    /// grow by a third in transit, so stay well below the provider's message limit.
    /// </summary>
    public int MaximumEmailAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Quote the customer's last WhatsApp message in replies (default false).</summary>
    public bool QuoteWhatsAppReplies { get; set; }

    internal void Validate()
    {
        if (ReceiptCorrelationGrace < TimeSpan.Zero || ReceiptCorrelationGrace > TimeSpan.FromDays(1)
            || ReceiptRetentionMargin < TimeSpan.Zero || ReceiptRetentionMargin > TimeSpan.FromDays(7) || string.IsNullOrWhiteSpace(DefaultEmailSubject)
            || DefaultEmailSubject.Length > 900 || DefaultEmailSubject.Any(char.IsControl) || ProviderKinds.Values.Any(kind => !kind.IsInitialized)
            || string.IsNullOrWhiteSpace(WhatsAppGroupName) || WhatsAppGroupName.Length > 200 || WhatsAppGroupName.Any(char.IsControl)
            || MaximumEmailAttachmentBytes is < 1 or > 25 * 1024 * 1024 || WhatsAppMaximumBodyLength is < 1 or > 4096 || MediaPlaceholder is { } placeholder && (string.IsNullOrWhiteSpace(placeholder) || placeholder.Length > 200)
            || ExternalUserKinds.Any(pair => !pair.Key.IsInitialized || string.IsNullOrWhiteSpace(pair.Value)))
            throw new InvalidOperationException("EnvelopeFlow integration options are invalid.");
    }
}

/// <summary>Scope mapping between TicketFlow and EnvelopeFlow (EnvelopeFlow scopes have no workspace).</summary>
public static class EnvelopeFlowScopes
{
    public static EnvelopeScope ToEnvelopeScope(TicketScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new EnvelopeScope(scope.TenantId, scope.ProjectId, scope.EnvironmentId, scope.AppId);
    }

    public static Access.AccessPartition ToPartition(EnvelopeScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new Access.AccessPartition(scope.TenantId, scope.ProjectId, scope.Environment, scope.AppName);
    }
}

/// <summary>
/// Endpoint address conventions (<see cref="Channels.ChannelEndpoint.Address"/>) used to find an endpoint from EnvelopeFlow routing
/// data: <c>{provider}:{providerAccountId}</c>, optionally narrowed to one business number or channel as
/// <c>{provider}:{providerAccountId}:{local}</c> (the event's <c>To</c> for messages). The narrow form is tried first.
/// </summary>
public static class EnvelopeFlowEndpointAddresses
{
    public static string Account(string provider, string providerAccountId) => $"{Require(provider)}:{Require(providerAccountId)}";

    public static string Local(string provider, string providerAccountId, string local) => $"{Account(provider, providerAccountId)}:{Require(local)}";

    private static string Require(string value) => EnvelopeScope.RequireIdentifier(value, nameof(value));
}

using TicketFlow.Access;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// What a policy decides over: the message, the inbox (with its <see cref="Inbox.Threading"/> settings) and the conversations it
/// could join. All candidates belong to the same inbox and contact and none is closed. <see cref="Quoted"/> is the conversation of
/// the message the customer quoted, when the provider reports quotes. Message content is untrusted; do not log it.
/// </summary>
public sealed record SingleThreadContext(TicketScope Scope, Inbox Inbox, ContactId Contact, InboundChannelMessage Message,
    StoredConversation? Active, StoredConversation? Resolved, StoredConversation? Quoted, DateTimeOffset Now)
{
    public override string ToString() => $"SingleThreadContext {{ Inbox = {Inbox.Id} }}";
}

/// <summary>Append to <see cref="Conversation"/> (one of the context's candidates), reopening it when needed.</summary>
public sealed record ReuseConversation(ConversationId Conversation);

/// <summary>Start a new conversation on the thread. <see cref="CarryOver"/> overrides the inbox setting when supplied.</summary>
public sealed record StartNewConversation(InboxCarryOver? CarryOver = null);

/// <summary>Where a message on a single-thread channel goes. Switch over every case without a discard arm.</summary>
public union SingleThreadDecision(ReuseConversation, StartNewConversation);

/// <summary>
/// Replaceable rule for single-thread channels. Register an implementation before <c>AddChannels</c> to use business hours, message
/// content or an external system instead of the inbox settings. It can run several times for one message when writers race, so it
/// must not have side effects.
/// </summary>
public interface ISingleThreadPolicy
{
    ValueTask<SingleThreadDecision> DecideAsync(SingleThreadContext context, CancellationToken cancellationToken = default);
}

/// <summary>Newest customer activity on a channel thread, across every conversation on it.</summary>
public sealed record ChannelThreadActivity(DateTimeOffset? LastIncomingAt, DateTimeOffset? LeftAt)
{
    /// <summary>The customer blocked, unsubscribed or closed the thread and has not written since.</summary>
    public bool CustomerLeft => LeftAt is { } left && (LastIncomingAt is not { } incoming || left > incoming);
}

/// <summary>
/// Durable per-thread activity: both instants only move forward, whatever order events arrive in, so records are safe to repeat.
/// Thread identifiers may contain addresses: never logged.
/// </summary>
public interface IChannelThreadActivityStore
{
    Task RecordIncomingAsync(TicketScope scope, InboxId inbox, ChannelKind channel, string externalThreadId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default);

    Task RecordDepartureAsync(TicketScope scope, InboxId inbox, ChannelKind channel, string externalThreadId, DateTimeOffset leftAt, CancellationToken cancellationToken = default);

    Task<ChannelThreadActivity?> GetActivityAsync(TicketScope scope, InboxId inbox, ChannelKind channel, string externalThreadId, CancellationToken cancellationToken = default);
}

/// <summary>A verified provider report that the customer blocked, unsubscribed from or closed the thread.</summary>
public sealed record ChannelDeparture
{
    public ChannelDeparture(TicketScope scope, ChannelKind channel, string configurationId, string externalThreadId, DateTimeOffset leftAt)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        if (!channel.IsInitialized)
            throw new ArgumentException("A channel kind is required.", nameof(channel));
        Channel = channel;
        ConfigurationId = TicketScope.RequireIdentifier(configurationId, nameof(configurationId));
        ExternalThreadId = ChannelText.RequireText(externalThreadId, ChannelThreadRef.MaximumThreadIdLength, nameof(externalThreadId));
        LeftAt = leftAt;
    }

    public TicketScope Scope { get; }
    public ChannelKind Channel { get; }
    public string ConfigurationId { get; }
    public string ExternalThreadId { get; }
    public DateTimeOffset LeftAt { get; }

    public override string ToString() => $"ChannelDeparture {{ Channel = {Channel} }}";
}

public sealed record ChannelDepartureRecorded(InboxId Inbox);

public enum ChannelDepartureRejection
{
    /// <summary>No endpoint matches the channel binding in the scope.</summary>
    EndpointNotFound = 1,

    Forbidden = 2,

    /// <summary>No thread activity store is registered.</summary>
    Unsupported = 3,
}

public sealed record ChannelDepartureRejected(ChannelDepartureRejection Reason);

/// <summary>Outcome of a departure report. Switch over every case without a discard arm.</summary>
public union ChannelDepartureResult(ChannelDepartureRecorded, ChannelDepartureRejected);

/// <summary>Records departures (<c>conversation:ingest</c> on the inbox). Replies are refused until the customer writes again.</summary>
public interface IChannelDepartureIngestor
{
    Task<ChannelDepartureResult> RecordAsync(PrincipalRef actor, ChannelDeparture departure, CancellationToken cancellationToken = default);
}

/// <summary>The customer blocked, unsubscribed or closed the thread; nothing can be sent until they write again.</summary>
public sealed record ChannelCustomerLeft(DateTimeOffset LeftAt)
{
    public const string FailureCode = "customer-left";
}

/// <summary>
/// The conversation is finished and the customer's thread continued in a newer one, where replies belong.
/// <see cref="Current"/> is <see langword="null"/> when the principal may not read it.
/// </summary>
public sealed record ConversationSuperseded(ConversationId? Current);

public static class ChannelReplyResultExtensions
{
    /// <summary>The result as a plain conversation command, with channel refusals as <see cref="ConversationRefusal.Invalid"/> and a readable reason.</summary>
    public static ConversationCommandResult ToCommandResult(this ChannelReplyResult result) => result switch
    {
        ConversationApplied applied => applied,
        ConversationNotFound missing => missing,
        ConversationConflict conflict => conflict,
        ConversationRefused refused => refused,
        ReplyWindowClosed => ConversationRefused.Invalid("The reply window is closed. Replies cannot be delivered until the customer writes again."),
        ChannelCustomerLeft => ConversationRefused.Invalid("The customer left this chat. Replies cannot be delivered until they write again."),
        ConversationSuperseded => ConversationRefused.Invalid("The customer continued in a newer conversation. Reply there."),
    };
}

/// <summary>
/// Splits a new topic out of a single-thread conversation. <see cref="RequestId"/> (1-128 characters) makes a repeated request
/// return the same conversation.
/// </summary>
public sealed record SplitConversationRequest(string RequestId, InboxCarryOver CarryOver = InboxCarryOver.None, UserId? Assignee = null, TeamId? Team = null)
{
    public const int MaximumRequestIdLength = 128;
}

/// <summary>The thread now continues in <see cref="Created"/>; <see cref="Replayed"/> when an earlier identical request created it.</summary>
public sealed record ConversationSplit(ConversationId Source, ConversationId Created, bool Replayed);

/// <summary>Outcome of a split. Switch over every case without a discard arm.</summary>
public union SplitConversationResult(ConversationSplit, ConversationNotFound, ConversationRefused);

/// <summary>
/// Starts a second conversation on the same channel thread. Requires <c>conversation:reply</c> on the source and
/// <c>conversation:create</c> on the new conversation; refused on channels that are not single-thread. The customer's next message
/// goes to the new conversation until an agent replies from the old one. When the principal also holds <c>conversation:manage</c>,
/// both timelines get a <see cref="TimelineKind"/> link.
/// </summary>
public interface IConversationSplitService
{
    public const string TimelineKind = "channels.conversation-split";

    Task<SplitConversationResult> SplitAsync(PrincipalRef actor, ConversationId source, SplitConversationRequest request, CancellationToken cancellationToken = default);
}

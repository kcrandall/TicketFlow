using TicketFlow.Conversations;

namespace TicketFlow.Channels;

/// <summary>
/// Default <see cref="ISingleThreadPolicy"/> over <see cref="Workspaces.Inbox.Threading"/>. In order: the quoted conversation, the active one,
/// then the resolved one, each only while it accepts messages; otherwise a new conversation. A resolved conversation accepts
/// messages when the inbox is locked to a single conversation, or within the grace period after it was resolved or an agent last
/// replied, whichever is later.
/// </summary>
public sealed class InboxSingleThreadPolicy : ISingleThreadPolicy
{
    public ValueTask<SingleThreadDecision> DecideAsync(SingleThreadContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var candidate in (ReadOnlySpan<StoredConversation?>)[context.Quoted, context.Active, context.Resolved])
            if (candidate is not null && Accepts(candidate.Conversation, context))
                return new(new ReuseConversation(candidate.Id));
        return new(new StartNewConversation());
    }

    private static bool Accepts(Conversation conversation, SingleThreadContext context)
    {
        if (conversation.Status.Kind is not (ConversationStatusKind.Resolved or ConversationStatusKind.Closed))
            return true;
        if (conversation.Status.Kind == ConversationStatusKind.Closed)
            return false;
        var settings = context.Inbox.Threading;
        if (settings.LockToSingleConversation)
            return true;
        var from = conversation.ResolvedAt ?? conversation.LastActivityAt;
        if (conversation.LastOutgoingAt is { } outgoing && outgoing > from)
            from = outgoing;
        return context.Now < from + settings.ResolvedGracePeriod;
    }
}

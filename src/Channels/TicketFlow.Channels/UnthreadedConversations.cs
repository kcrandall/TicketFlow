using TicketFlow.Access;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// Conversations an agent started have no thread, yet take part in the customer's thread. The pipeline chooses, and the reply service
/// redirects, by this one rule. Trusted reads, as for <see cref="IConversationStore.GetThreadAsync"/>: callers authorize what follows.
/// </summary>
internal static class UnthreadedConversations
{
    private const int Maximum = 10;

    /// <summary>
    /// The snapshot with the contact's recent unthreaded conversations added in the same order (who spoke last), and the newest of those
    /// in any status. Once the customer answered, a conversation belongs to that thread: another phone number is another chat. Before
    /// that, <paramref name="unanswered"/> decides; a group never takes over a conversation started with one person.
    /// </summary>
    public static async Task<(StoredConversation? Active, StoredConversation? Resolved, StoredConversation? Latest)> AddAsync(IConversationStore store, IChannelConversationStateStore states, TicketScope scope,
        InboxId inbox, ContactId contact, ChannelThreadRef thread, ConversationThreadSnapshot snapshot, bool unanswered, CancellationToken cancellationToken)
    {
        var (active, resolved) = snapshot;
        StoredConversation? latest = null;
        var recent = await store.ListAsync(scope, new ConversationListQuery(inbox, contact: contact, limit: Maximum), AllowAllFilter.Instance, cancellationToken).ConfigureAwait(false);
        foreach (var candidate in recent.Conversations)
        {
            if (candidate.Conversation.ChannelThread is not null)
                continue;
            var status = candidate.Conversation.Status.Kind;
            var current = status == ConversationStatusKind.Resolved ? resolved : active;
            var joins = status != ConversationStatusKind.Closed && (current is null || LastSpoke(candidate) > LastSpoke(current));
            if (!joins && latest is not null)
                continue;
            var used = (await states.GetAsync(scope, candidate.Id, cancellationToken).ConfigureAwait(false))?.State.ExternalThreadId;
            if (used is null ? !unanswered : !string.Equals(used, thread.ExternalThreadId, StringComparison.Ordinal))
                continue;
            latest ??= candidate;
            if (joins && status == ConversationStatusKind.Resolved)
                resolved = candidate;
            else if (joins)
                active = candidate;
        }
        return (active, resolved, latest);

        static DateTimeOffset LastSpoke(StoredConversation item)
        {
            var from = item.Conversation.Status.Kind == ConversationStatusKind.Resolved ? item.Conversation.ResolvedAt ?? item.Conversation.LastActivityAt : item.Conversation.CreatedAt;
            return item.Conversation.LastOutgoingAt is { } outgoing && outgoing > from ? outgoing : from;
        }
    }
}

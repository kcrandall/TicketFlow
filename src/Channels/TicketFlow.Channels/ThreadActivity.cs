using TicketFlow.Conversations;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>Thread-wide activity for reply rules: after a split, a message in one conversation also opens the window of the others.</summary>
internal static class ThreadActivity
{
    public static async Task<ChannelThreadActivity?> LoadAsync(IChannelThreadActivityStore? store, StoredConversation stored, ChannelKind kind, ChannelConversationState? state, CancellationToken cancellationToken) =>
        store is not null && (state?.ExternalThreadId ?? stored.Conversation.ChannelThread?.ExternalThreadId) is { } thread
            ? await store.GetActivityAsync(stored.Scope, stored.Conversation.Inbox, kind, thread, cancellationToken).ConfigureAwait(false)
            : null;

    public static DateTimeOffset? LastIncoming(StoredConversation stored, ChannelConversationState? state, ChannelThreadActivity? recent)
    {
        var own = state?.LastIncomingAt ?? stored.Conversation.LastIncomingAt;
        return recent?.LastIncomingAt is { } wide && (own is null || wide > own) ? wide : own;
    }
}

using Microsoft.Extensions.Options;
using TicketFlow.Access;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Realtime;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels.LiveChat;

/// <summary>
/// The live-chat <see cref="ITicketChannel"/>. Dispatched agent replies are pushed as <see cref="VisitorMessageEvent"/>s to every
/// session linked to the conversation and stay fetchable through <see cref="ILiveChatVisitorService.ReadMessagesAsync"/>, so the
/// submission is accepted even when no visitor is connected (store-and-forward). Notifications without a conversation message are
/// rejected (not supported). Never logs bodies.
/// </summary>
public sealed class LiveChatChannel : ITicketChannel
{
    public const int MaximumAttachments = 10;

    private readonly ILiveChatSessionStore sessions;
    private readonly IConversationStore conversations;
    private readonly IRealtimePublisher publisher;
    private readonly TimeProvider time;

    public LiveChatChannel(ILiveChatSessionStore sessions, IConversationStore conversations, IRealtimePublisher publisher, IOptions<LiveChatOptions> options, TimeProvider time)
    {
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        this.publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        ArgumentNullException.ThrowIfNull(options);
        options.Value.Validate();
        Kind = new ChannelKind(options.Value.Kind);
        this.time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public ChannelKind Kind { get; }

    public ChannelCapabilities Capabilities { get; } = new(ChannelFeatures.Attachments | ChannelFeatures.Typing | ChannelFeatures.ReadReceipts, maximumAttachments: MaximumAttachments);

    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = [ContactIdentityKind.WidgetVisitor, ContactIdentityKind.ExternalUser];

    public async Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Message is not { } messageId)
            return new ChannelSendRejected("unsupported", retryable: false);
        var row = await conversations.GetMessageAsync(message.Scope, message.Conversation, messageId, cancellationToken).ConfigureAwait(false);
        if (row is null)
            return new ChannelSendRejected("message-not-found", retryable: false);
        var linked = await LiveChatSessionDirectory.LiveSessionsAsync(sessions, message.Scope, message.Conversation, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (linked.Count == 1)
            await PublishBestEffortAsync(message, messageId, row.Sequence, linked[0], cancellationToken).ConfigureAwait(false);
        else if (linked.Count > 1)
        {
            var tasks = new Task[linked.Count];
            for (var i = 0; i < linked.Count; i++)
                tasks[i] = PublishBestEffortAsync(message, messageId, row.Sequence, linked[i], cancellationToken);
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        return new ChannelSendAccepted($"livechat:{messageId.Value}");
    }

    private async Task PublishBestEffortAsync(OutboundChannelMessage message, MessageId messageId, long sequence, VisitorSessionId session, CancellationToken cancellationToken)
    {
        var push = new VisitorMessageEvent(message.Scope, session, message.Conversation, messageId, sequence, MessageDirection.Outgoing, message.Body,
            message.ContentType, message.Attachments, time.GetUtcNow());
        try
        {
            await publisher.PublishAsync(new RealtimePublication(new VisitorSessionTopic(message.Scope, session), push), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Best effort: the visitor fetches the stored reply on reconnect.
        }
    }
}

/// <summary><see cref="IVisitorSessionDirectory"/> over the live-chat session links; revoked and expired sessions are skipped.</summary>
public sealed class LiveChatSessionDirectory(ILiveChatSessionStore sessions, TimeProvider time) : IVisitorSessionDirectory
{
    private readonly ILiveChatSessionStore sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));

    public Task<IReadOnlyList<VisitorSessionId>> ListSessionsAsync(TicketFlow.Core.TicketScope scope, TicketFlow.Core.ConversationId conversation, CancellationToken cancellationToken = default) =>
        LiveSessionsAsync(sessions, scope, conversation, time.GetUtcNow(), cancellationToken);

    /// <summary>Linked sessions that are still live (not revoked, not expired) at <paramref name="now"/>.</summary>
    internal static Task<IReadOnlyList<VisitorSessionId>> LiveSessionsAsync(ILiveChatSessionStore sessions, TicketFlow.Core.TicketScope scope,
        TicketFlow.Core.ConversationId conversation, DateTimeOffset now, CancellationToken cancellationToken) =>
        sessions.FindLiveSessionsAsync(scope, conversation, now, IVisitorSessionDirectory.MaximumSessions, cancellationToken);
}

/// <summary>
/// <see cref="IVisitorCredentialValidator"/> over the live-chat session store: a bound visitor connection keeps receiving events only
/// while its session exists in the subscriber's exact scope, is live (not revoked or expired) and its authenticating token is still
/// accepted at the current instant — the current token, or a rotated-out token strictly inside its rotation grace window.
/// </summary>
public sealed class LiveChatVisitorCredentialValidator(ILiveChatSessionStore sessions, TimeProvider time) : IVisitorCredentialValidator
{
    private readonly ILiveChatSessionStore sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));

    public async ValueTask<bool> IsAcceptedAsync(VisitorSubscriber subscriber, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        if (subscriber.Credential is not { } credential)
            return true;
        var stored = await sessions.GetAsync(AccessPartition.From(subscriber.Scope), subscriber.Session, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return stored is not null && stored.Scope == subscriber.Scope && stored.Session.IsLive(now) && VisitorSessionTokens.Verify(stored.Session, credential.Span, now);
    }
}

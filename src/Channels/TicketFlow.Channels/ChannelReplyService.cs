using Microsoft.Extensions.Options;
using TicketFlow.Access;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// Default <see cref="IChannelReplyService"/>: existence, then <c>conversation:reply</c> authorization, then channel rules (reply
/// window measured from the channel's last incoming time, falling back to the conversation's; attachment support), then
/// <see cref="IConversationService.ReplyAsync"/>. Conversations whose inbox kind has no registered channel only follow the
/// single-thread rules, when <see cref="ChannelsOptions.SingleThreadKinds"/> names the kind (another component delivers them).
/// </summary>
public sealed class ChannelReplyService : IChannelReplyService
{
    private readonly IConversationService conversations;
    private readonly IConversationStore conversationStore;
    private readonly IChannelConversationStateStore states;
    private readonly IInboxStore inboxes;
    private readonly IChannelRegistry registry;
    private readonly IAccessEvaluator evaluator;
    private readonly TimeProvider time;
    private readonly IChannelThreadActivityStore? activity;
    private readonly ChannelsOptions? options;

    public ChannelReplyService(IConversationService conversations, IConversationStore conversationStore, IChannelConversationStateStore states, IInboxStore inboxes,
        IChannelRegistry registry, IAccessEvaluator evaluator, TimeProvider time, IChannelThreadActivityStore? activity = null, IOptions<ChannelsOptions>? options = null)
    {
        this.activity = activity;
        this.options = options?.Value;
        this.conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        this.conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        this.states = states ?? throw new ArgumentNullException(nameof(states));
        this.inboxes = inboxes ?? throw new ArgumentNullException(nameof(inboxes));
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public async Task<ChannelReplyResult> ReplyAsync(PrincipalRef actor, ConversationId conversation, OutgoingMessageDraft message, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        // The revision is fenced by the write itself.
        if (await RefusalAsync(actor, conversation, message.Body?.Length ?? 0, message.Attachments?.Count ?? 0, null, cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        return await conversations.ReplyAsync(actor, conversation, message, expectedRevision, cancellationToken).ConfigureAwait(false) switch
        {
            ConversationApplied applied => applied,
            ConversationNotFound notFound => notFound,
            ConversationConflict conflict => conflict,
            ConversationRefused refusal => refusal,
        };
    }

    public Task<ChannelReplyResult?> CheckReplyAsync(PrincipalRef actor, ConversationId conversation, int bodyLength, int attachments, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        RefusalAsync(actor, conversation, bodyLength, attachments, expectedRevision, cancellationToken);

    private async Task<ChannelReplyResult?> RefusalAsync(PrincipalRef actor, ConversationId conversation, int bodyLength, int attachments, long? expectedRevision, CancellationToken cancellationToken)
    {
        var (stored, refusal) = await AuthorizeAsync(actor, conversation, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return refusal is null ? ConversationNotFound.Instance : refusal;
        if (expectedRevision is { } expected && expected != stored.Revision)
            return new ConversationConflict(stored.Revision);
        var (kind, channel) = await ChannelAsync(stored, cancellationToken).ConfigureAwait(false);
        if (channel is not null)
        {
            if (attachments > channel.Capabilities.MaximumAttachments)
                return ConversationRefused.Invalid(channel.Capabilities.Has(ChannelFeatures.Attachments)
                    ? $"The channel sends at most {channel.Capabilities.MaximumAttachments} attachments."
                    : "The channel cannot send attachments.");
            if (bodyLength > channel.Capabilities.MaximumBodyLength)
                return ConversationRefused.Invalid($"The channel accepts bodies of at most {channel.Capabilities.MaximumBodyLength} characters.");
            if (attachments > 0 && bodyLength > channel.Capabilities.MaximumCaptionLength)
                return ConversationRefused.Invalid($"The channel accepts at most {channel.Capabilities.MaximumCaptionLength} characters with an attachment.");
        }
        if (IsSingleThread(kind, channel) && await SupersededAsync(actor, stored, kind, cancellationToken).ConfigureAwait(false) is { } superseded)
            return superseded;
        if (stored.Conversation.Status.Kind == ConversationStatusKind.Closed)
            return ConversationRefused.Closed;
        return await WindowAsync(stored, kind, channel, cancellationToken).ConfigureAwait(false) switch
        {
            ReplyWindowClosed closed => closed,
            ChannelCustomerLeft left => left,
            ReplyWindowOpen => null,
            ConversationNotFound missing => missing,
            ConversationRefused refused => refused,
        };
    }

    public async Task<ReplyWindowResult> GetReplyWindowAsync(PrincipalRef actor, ConversationId conversation, CancellationToken cancellationToken = default)
    {
        var (stored, refusal) = await AuthorizeAsync(actor, conversation, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return refusal is null ? ConversationNotFound.Instance : refusal;
        var (kind, channel) = await ChannelAsync(stored, cancellationToken).ConfigureAwait(false);
        return await WindowAsync(stored, kind, channel, cancellationToken).ConfigureAwait(false);
    }

    private bool IsSingleThread(ChannelKind kind, ITicketChannel? channel) =>
        kind.IsInitialized && (options?.IsSingleThread(registry, kind) ?? channel?.Capabilities.Has(ChannelFeatures.SingleThread) == true);

    /// <summary>A resolved or closed conversation whose customer already continues in another one; its identifier needs <c>conversation:read</c>.</summary>
    private async Task<ConversationSuperseded?> SupersededAsync(PrincipalRef actor, StoredConversation stored, ChannelKind kind, CancellationToken cancellationToken)
    {
        var conversation = stored.Conversation;
        if (conversation.Status.Kind is not (ConversationStatusKind.Resolved or ConversationStatusKind.Closed))
            return null;
        var thread = conversation.ChannelThread;
        if (thread is null && await states.GetAsync(stored.Scope, stored.Id, cancellationToken).ConfigureAwait(false) is { State.ExternalThreadId: { } used })
            thread = new ChannelThreadRef(kind.Value, used);
        if (thread is null)
            return null;
        var snapshot = await conversationStore.GetThreadAsync(stored.Scope, conversation.Inbox, conversation.Contact, thread, cancellationToken).ConfigureAwait(false);
        // The customer has to have moved on: one an agent merely started elsewhere does not end this one.
        if ((await UnthreadedConversations.AddAsync(conversationStore, states, stored.Scope, conversation.Inbox, conversation.Contact, thread, snapshot, unanswered: false, cancellationToken).ConfigureAwait(false)).Active is not { } active)
            return null;
        return new(await evaluator.PermittedAsync(actor, ConversationPermissions.Read, ConversationAccess.Resource(active), cancellationToken).ConfigureAwait(false) ? active.Id : null);
    }

    private async Task<(StoredConversation? Stored, ConversationRefused? Refusal)> AuthorizeAsync(PrincipalRef actor, ConversationId conversation, CancellationToken cancellationToken)
    {
        if (actor is null)
            throw new ArgumentException("A principal is required.", nameof(actor));
        if (conversation == default)
            throw new ArgumentException("A conversation identifier is required.", nameof(conversation));
        var stored = await conversationStore.GetAsync(actor.Scope, conversation, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return (null, null);
        if (!await evaluator.PermittedAsync(actor, ConversationPermissions.Reply, ConversationAccess.Resource(stored), cancellationToken).ConfigureAwait(false))
            return (null, ConversationRefused.Forbidden);
        return (stored, null);
    }

    private async Task<(ChannelKind Kind, ITicketChannel? Channel)> ChannelAsync(StoredConversation stored, CancellationToken cancellationToken)
    {
        var inbox = await inboxes.GetAsync(stored.Scope, stored.Conversation.Inbox, cancellationToken).ConfigureAwait(false);
        return inbox is null ? default : (inbox.Inbox.Channel.Kind, registry.Find(inbox.Inbox.Channel.Kind));
    }

    private async Task<ReplyWindowResult> WindowAsync(StoredConversation stored, ChannelKind kind, ITicketChannel? channel, CancellationToken cancellationToken)
    {
        var singleThread = IsSingleThread(kind, channel);
        if (channel?.Capabilities.ReplyWindow is null && !singleThread)
            return new ReplyWindowOpen(null);
        var state = await states.GetAsync(stored.Scope, stored.Id, cancellationToken).ConfigureAwait(false);
        var recent = singleThread ? await ThreadActivity.LoadAsync(activity, stored, kind, state?.State, cancellationToken).ConfigureAwait(false) : null;
        if (recent is { CustomerLeft: true, LeftAt: { } leftAt })
            return new ChannelCustomerLeft(leftAt);
        if (channel is null)
            return new ReplyWindowOpen(null);
        return ChannelReplyWindow.Evaluate(channel.Capabilities, ThreadActivity.LastIncoming(stored, state?.State, recent), time.GetUtcNow()) switch
        {
            ReplyWindowOpen open => open,
            ReplyWindowClosed closed => closed,
        };
    }
}

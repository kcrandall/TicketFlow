using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TicketFlow.Access;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// Default <see cref="IConversationSplitService"/>. The new identifier is derived from the source and request identifiers, so a retry
/// after a crash finds the conversation it already created and completes the remaining steps.
/// </summary>
public sealed class ConversationSplitService(IConversationService conversations, IConversationStore conversationStore, IChannelConversationStateStore states,
    IInboxStore inboxes, IChannelRegistry registry, IAccessEvaluator evaluator, IOptions<ChannelsOptions> options) : IConversationSplitService
{
    private readonly ChannelsOptions options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public async Task<SplitConversationResult> SplitAsync(PrincipalRef actor, ConversationId source, SplitConversationRequest request, CancellationToken cancellationToken = default)
    {
        if (actor is null)
            throw new ArgumentException("A principal is required.", nameof(actor));
        if (source == default)
            throw new ArgumentException("A conversation identifier is required.", nameof(source));
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > SplitConversationRequest.MaximumRequestIdLength)
            return ConversationRefused.Invalid($"A request identifier of 1-{SplitConversationRequest.MaximumRequestIdLength} characters is required.");
        var scope = actor.Scope;
        var stored = await conversationStore.GetAsync(scope, source, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return ConversationNotFound.Instance;
        if (!await evaluator.PermittedAsync(actor, ConversationPermissions.Reply, ConversationAccess.Resource(stored), cancellationToken).ConfigureAwait(false))
            return ConversationRefused.Forbidden;
        var original = stored.Conversation;
        var inbox = await inboxes.GetAsync(scope, original.Inbox, cancellationToken).ConfigureAwait(false);
        if (inbox is null || original.ChannelThread is null || !options.IsSingleThread(registry, inbox.Inbox.Channel.Kind))
            return ConversationRefused.Invalid("Only conversations on a single-thread channel can be split.");

        var id = new ConversationId("split-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Value + '\u001F' + request.RequestId)))[..40]);
        var start = SingleThreadStart.Request(original.Inbox, original.Contact, original.ChannelThread, original, request.CarryOver) with
        {
            Id = id,
        };
        if (request.Assignee is not null)
            start = start with { Assignee = request.Assignee };
        if (request.Team is not null)
            start = start with { Team = request.Team };
        var replayed = false;
        var result = await conversations.StartAsync(actor, start, cancellationToken).ConfigureAwait(false);
        // The team may be gone: a finished split is still returned, and a carried team is dropped. A team the caller asked for is not.
        if (result is ConversationRefused { Reason: ConversationRefusal.Invalid } && start.Team is not null)
        {
            if (await conversationStore.GetAsync(scope, id, cancellationToken).ConfigureAwait(false) is { } finished)
                result = new ConversationConflict(finished.Revision);
            else if (request.Team is null)
                result = await conversations.StartAsync(actor, start with { Team = null }, cancellationToken).ConfigureAwait(false);
        }
        switch (result)
        {
            case ConversationApplied:
                break;
            case ConversationNotFound missing:
                return missing;
            case ConversationConflict:
                if (await conversationStore.GetAsync(scope, id, cancellationToken).ConfigureAwait(false) is not { } created
                    || created.Conversation.Inbox != original.Inbox || !Equals(created.Conversation.ChannelThread, original.ChannelThread))
                    return ConversationRefused.Invalid("The request identifier is already used.");
                replayed = true;
                break;
            case ConversationRefused refused:
                return refused;
        }

        if (await states.GetAsync(scope, source, cancellationToken).ConfigureAwait(false) is { State: var state }
            && await states.GetAsync(scope, id, cancellationToken).ConfigureAwait(false) is null)
            await states.WriteAsync(scope, new ChannelConversationState(id, state.Inbox, state.Channel, state.Recipient, state.ExternalThreadId, state.Subject,
                state.LastIncomingAt, state.LastIncomingExternalId, state.Contact), null, cancellationToken).ConfigureAwait(false);

        // The links need conversation:manage; a principal without it still gets the split.
        await LinkAsync(actor, source, "to", id, id, cancellationToken).ConfigureAwait(false);
        await LinkAsync(actor, id, "from", source, id, cancellationToken).ConfigureAwait(false);
        return new ConversationSplit(source, id, replayed);
    }

    private async Task LinkAsync(PrincipalRef actor, ConversationId conversation, string direction, ConversationId other, ConversationId split, CancellationToken cancellationToken) =>
        await conversations.WithMutationKey("channels.split." + split.Value).AppendExtensionAsync(actor, conversation,
            new ExtensionEvent(IConversationSplitService.TimelineKind, 1, JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal) { [direction] = other.Value })),
            cancellationToken: cancellationToken).ConfigureAwait(false);
}

/// <summary>Builds the start request of a further conversation on a thread.</summary>
internal static class SingleThreadStart
{
    public static StartConversationRequest Request(InboxId inbox, ContactId contact, ChannelThreadRef thread, Conversation? previous, InboxCarryOver carry) =>
        previous is null
            ? new(inbox, contact, thread)
            : new(inbox, contact, thread,
                carry.HasFlag(InboxCarryOver.Priority) ? previous.Priority : ConversationPriority.None,
                carry.HasFlag(InboxCarryOver.Labels) ? previous.Labels : null,
                Team: carry.HasFlag(InboxCarryOver.Team) ? previous.Team : null,
                Assignee: carry.HasFlag(InboxCarryOver.Assignee) ? previous.Assignee : null);
}

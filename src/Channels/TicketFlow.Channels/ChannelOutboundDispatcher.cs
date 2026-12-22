using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// A retryable channel rejection (or a retry that is not due yet); the outbox dispatcher releases the entry no earlier than
/// <see cref="ConversationOutboxRetryException.RetryAfter"/>.
/// </summary>
public sealed class ChannelDispatchRetryException(string code, TimeSpan? retryAfter = null)
    : ConversationOutboxRetryException("The channel asked to retry the submission later.", retryAfter)
{
    public string Code { get; } = code;
}

/// <summary>
/// Dispatches outgoing replies from the conversation outbox (consumer <see cref="ChannelsOptions.DispatchConsumer"/>). For every
/// outgoing message of a change it keeps a <see cref="ChannelDispatch"/> record: <c>Sending</c> is written before the channel is
/// called. An interrupted or uncertain submission fails closed unless the original and current channel opt into
/// <see cref="IRecoverableTicketChannel"/> with the same submission fingerprint. Only one additional possible submission is allowed.
/// Acceptance is persisted before threading and delivery updates. Definite retryable rejections use the outbox backoff and any
/// provider Retry-After up to <see cref="ChannelsOptions.MaximumSendAttempts"/>.
/// Delivery updates run as <see cref="ChannelsOptions.WorkerPrincipal"/>. Bodies are read through trusted store
/// access and never logged. Messages of inboxes whose kind has no registered channel are left to other dispatchers.
/// </summary>
public sealed partial class ChannelOutboundDispatcher : IConversationOutboxHandler
{
    private readonly IConversationStore conversationStore;
    private readonly IConversationService conversations;
    private readonly IInboxStore inboxes;
    private readonly IContactStore contacts;
    private readonly IChannelRegistry registry;
    private readonly IChannelConversationStateStore states;
    private readonly IChannelThreadStore threads;
    private readonly IChannelDispatchStore dispatches;
    private readonly IChannelWorkerPrincipalResolver workers;
    private readonly ChannelsOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly IChannelThreadActivityStore? activity;

    public ChannelOutboundDispatcher(
        IConversationStore conversationStore,
        IConversationService conversations,
        IInboxStore inboxes,
        IContactStore contacts,
        IChannelRegistry registry,
        IChannelConversationStateStore states,
        IChannelThreadStore threads,
        IChannelDispatchStore dispatches,
        IChannelWorkerPrincipalResolver workers,
        IOptions<ChannelsOptions> options,
        IOptions<ConversationOutboxDispatcherOptions> outboxOptions,
        TimeProvider time,
        ILogger<ChannelOutboundDispatcher>? logger = null,
        IChannelThreadActivityStore? activity = null)
    {
        this.activity = activity;
        this.conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        this.conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        this.inboxes = inboxes ?? throw new ArgumentNullException(nameof(inboxes));
        this.contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.states = states ?? throw new ArgumentNullException(nameof(states));
        this.threads = threads ?? throw new ArgumentNullException(nameof(threads));
        this.dispatches = dispatches ?? throw new ArgumentNullException(nameof(dispatches));
        this.workers = workers ?? throw new ArgumentNullException(nameof(workers));
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        this.options.Validate();
        ArgumentNullException.ThrowIfNull(outboxOptions);
        if (this.options.MaximumSendAttempts >= outboxOptions.Value.MaximumAttempts)
            throw new InvalidOperationException("ChannelsOptions.MaximumSendAttempts must be lower than the outbox dispatcher's MaximumAttempts.");
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.logger = logger ?? NullLogger<ChannelOutboundDispatcher>.Instance;
    }

    public string Consumer => ChannelsOptions.DispatchConsumer;

    public async Task HandleAsync(ConversationOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var change = entry.Change;
        if (change.Kind is not (ConversationChangeKind.Started or ConversationChangeKind.EventsAppended))
            return;
        foreach (var message in change.OutgoingMessages)
            await DispatchAsync(change.Scope, change.Conversation, message, cancellationToken).ConfigureAwait(false);
    }

    private async Task DispatchAsync(TicketScope scope, ConversationId conversationId, MessageId messageId, CancellationToken cancellationToken)
    {
        var rowTask = conversationStore.GetMessageAsync(scope, conversationId, messageId, cancellationToken);
        var storedTask = conversationStore.GetAsync(scope, conversationId, cancellationToken);
        await Task.WhenAll(rowTask, storedTask).ConfigureAwait(false);
        var row = rowTask.Result;
        var stored = storedTask.Result;
        if (row is null || row.Direction != MessageDirection.Outgoing || stored is null)
            return;
        var existing = await dispatches.GetAsync(scope, conversationId, messageId, cancellationToken).ConfigureAwait(false);
        if (await CompleteFromEvidenceAsync(scope, row, existing, cancellationToken).ConfigureAwait(false))
            return;

        var attempts = existing?.Dispatch.Attempts ?? 0;
        var unconfirmed = existing?.Dispatch.UnconfirmedAttempts ?? 0;
        var recovering = existing?.Dispatch.State is ChannelDispatchState.Sending or ChannelDispatchState.RecoveryScheduled || unconfirmed > 0;
        if (recovering && (existing!.Dispatch.RecoveryFingerprint is null || unconfirmed != 1 || attempts >= options.MaximumSendAttempts))
        {
            await AbandonRecoveryAsync(scope, existing, cancellationToken).ConfigureAwait(false);
            return;
        }

        var inbox = await inboxes.GetAsync(scope, stored.Conversation.Inbox, cancellationToken).ConfigureAwait(false);
        if (inbox?.Inbox.Channel is not { } binding || registry.Find(binding.Kind) is not { } channel)
        {
            if (existing is not null)
                await RefuseRetryAsync(scope, existing, recovering, "channel-unavailable", cancellationToken).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        if (existing is { Dispatch: { NextAttemptAt: { } due } scheduled } && due > now)
            throw new ChannelDispatchRetryException(scheduled.Code ?? "retry-scheduled", due - now);
        var supportsThreading = channel.Capabilities.Has(ChannelFeatures.Threading);
        var eventsTask = conversationStore.ReadTimelineAsync(scope, conversationId, row.Sequence - 1, 1, includeNotes: false, cancellationToken);
        var stateTask = states.GetAsync(scope, conversationId, cancellationToken);
        var referencesTask = supportsThreading ? threads.ListAsync(scope, conversationId, cancellationToken) : null;
        if (referencesTask is not null)
            await Task.WhenAll(eventsTask, stateTask, referencesTask).ConfigureAwait(false);
        else
            await Task.WhenAll(eventsTask, stateTask).ConfigureAwait(false);
        var events = await eventsTask.ConfigureAwait(false);
        if (events.Count != 1 || events[0].Event.Value is not MessageEvent { Direction: MessageDirection.Outgoing } outgoing || outgoing.Id != messageId)
        {
            if (existing is not null)
                await RefuseRetryAsync(scope, existing, recovering, "message-unavailable", cancellationToken).ConfigureAwait(false);
            return;
        }

        var state = await stateTask.ConfigureAwait(false);
        var recipient = await RecipientAsync(scope, stored.Conversation, state?.State, channel, existing is not null, cancellationToken).ConfigureAwait(false);
        var recent = options.IsSingleThread(registry, binding.Kind)
            ? await ThreadActivity.LoadAsync(activity, stored, binding.Kind, state?.State, cancellationToken).ConfigureAwait(false)
            : null;
        var lastIncomingAt = ThreadActivity.LastIncoming(stored, state?.State, recent);
        string? refusal = null;
        if (recipient is null)
            refusal = "no-recipient";
        else if (recent is { CustomerLeft: true })
            refusal = ChannelCustomerLeft.FailureCode;
        else if (ChannelReplyWindow.Evaluate(channel.Capabilities, lastIncomingAt, now) is { Value: ReplyWindowClosed })
            refusal = ReplyWindowClosed.FailureCode;
        else if (outgoing.Attachments.Count > channel.Capabilities.MaximumAttachments)
            refusal = "attachments-unsupported";
        if (refusal is not null)
        {
            if (existing is not null)
            {
                await RefuseRetryAsync(scope, existing, recovering, refusal, cancellationToken).ConfigureAwait(false);
                return;
            }
            var refused = new ChannelDispatch(conversationId, messageId, stored.Conversation.Inbox, binding.Kind, ChannelDispatchState.Refused, attempts, now, code: refusal);
            await WriteAndApplyAsync(scope, refused, existing?.Revision, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] chain;
        if (referencesTask is not null)
        {
            var references = await referencesTask.ConfigureAwait(false);
            var maxRefs = options.MaximumReplyReferences;
            if (references.Count == 0)
                chain = [];
            else if (references.Count <= maxRefs)
            {
                var list = new string[references.Count];
                for (var i = 0; i < references.Count; i++)
                    list[i] = references[i].Reference.Reference;
                chain = list;
            }
            else
            {
                var list = new string[maxRefs];
                list[0] = references[0].Reference.Reference;
                var tailStart = references.Count - (maxRefs - 1);
                for (var i = 1; i < maxRefs; i++)
                    list[i] = references[tailStart + i - 1].Reference.Reference;
                chain = list;
            }
        }
        else
            chain = [];
        var inReplyTo = state?.State.LastIncomingExternalId ?? (chain.Length > 0 ? chain[^1] : null);
        var request = new OutboundChannelMessage(scope, stored.Conversation.Inbox, binding, conversationId, messageId, stored.Conversation.Contact, recipient!,
            outgoing.Body, outgoing.ContentType, ChannelAuthorization.IdempotencyKey(scope, binding.Kind.Value, conversationId.Value, messageId.Value),
            outgoing.Attachments, new ChannelThreadContext(state?.State.ExternalThreadId ?? stored.Conversation.ChannelThread?.ExternalThreadId, inReplyTo, chain, state?.State.Subject),
            lastIncomingAt);

        var fingerprint = ChannelAuthorization.RecoveryFingerprint(channel, request);
        if (recovering && !string.Equals(existing!.Dispatch.RecoveryFingerprint, fingerprint, StringComparison.Ordinal))
        {
            await AbandonRecoveryAsync(scope, existing, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Reserve the possible delivery before doing I/O. A process crash must consume that slot too.
        attempts++;
        var sending = new ChannelDispatch(conversationId, messageId, stored.Conversation.Inbox, binding.Kind, ChannelDispatchState.Sending, attempts, now,
            code: existing?.Dispatch.Code) { RecoveryFingerprint = fingerprint, UnconfirmedAttempts = unconfirmed + 1 };
        var claimed = await dispatches.WriteAsync(scope, sending, existing?.Revision, cancellationToken).ConfigureAwait(false);
        if (claimed.Value is not StoreApplied<StoredChannelDispatch> { Value: var current })
            throw new InvalidOperationException("The dispatch record changed concurrently; the entry will be retried.");

        if (existing is not null)
        {
            // Confirmations keyed by message need not touch the dispatch revision. Recheck both
            // sources after reserving a retry, as late receipts can also supersede this claim.
            var latestRow = conversationStore.GetMessageAsync(scope, conversationId, messageId, cancellationToken);
            var latestDispatch = dispatches.GetAsync(scope, conversationId, messageId, cancellationToken);
            var latestRecipient = RecipientAsync(scope, stored.Conversation, state?.State, channel, true, cancellationToken);
            await Task.WhenAll(latestRow, latestDispatch, latestRecipient).ConfigureAwait(false);
            if (latestRow.Result is null || await CompleteFromEvidenceAsync(scope, latestRow.Result, latestDispatch.Result, cancellationToken).ConfigureAwait(false))
                return;
            if (latestDispatch.Result?.Revision != current.Revision)
                throw new InvalidOperationException("The retry reservation changed concurrently.");
            if (latestRecipient.Result != request.Recipient)
            {
                await RefuseRetryAsync(scope, current, recovering, "no-recipient", cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        if (recovering)
            LogResumingAttempt(logger, messageId, conversationId, attempts);

        ChannelSendResult result;
        try
        {
            result = await channel.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Channels throw only when nothing was submitted, so the attempt may be retried.
            result = new ChannelSendRejected("channel-error", retryable: true);
        }

        // The provider may have answered just as the worker stopped. Persist its decision independently
        // of shutdown. The outbox can finish threading and delivery updates after the lease expires.
        using var commit = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        ChannelDispatch? outcome = null;
        switch (result)
        {
            case ChannelSendAccepted accepted:
                var receipt = new ChannelDispatch(conversationId, messageId, sending.Inbox, binding.Kind, ChannelDispatchState.Accepted, attempts,
                    time.GetUtcNow(), externalMessageId: accepted.ExternalMessageId)
                {
                    ThreadReference = ChannelText.NormalizeReference(accepted.ThreadReference
                        ?? (supportsThreading || options.IsSingleThread(registry, binding.Kind) ? accepted.ExternalMessageId : null)),
                };
                outcome = await RecordAcceptanceAsync(scope, current, receipt, commit.Token).ConfigureAwait(false);
                break;
            case ChannelSendRejected { Retryable: true } rejected when attempts < options.MaximumSendAttempts:
                await ScheduleAsync(scope, current, unconfirmed, rejected.Code, rejected.RetryAfter, commit.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new ChannelDispatchRetryException(rejected.Code, rejected.RetryAfter);
            case ChannelSendRejected rejected:
                LogChannelRejected(logger, binding.Kind, messageId, rejected.Code, attempts);
                outcome = await RecordFailureAsync(scope, current, recovering ? ChannelDispatchState.Unknown : ChannelDispatchState.Rejected,
                    recovering ? "outcome-unknown" : rejected.Code, commit.Token).ConfigureAwait(false);
                break;
            case ChannelSendUnknown unknown when fingerprint is not null && unconfirmed == 0 && attempts < options.MaximumSendAttempts:
                await ScheduleAsync(scope, current, sending.UnconfirmedAttempts, unknown.Code, null, commit.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new ChannelDispatchRetryException(unknown.Code);
            case ChannelSendUnknown unknown:
                LogChannelUnknown(logger, binding.Kind, messageId);
                outcome = await RecordFailureAsync(scope, current, ChannelDispatchState.Unknown, unknown.Code, commit.Token).ConfigureAwait(false);
                break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        await ApplyAsync(scope, outcome ?? throw new InvalidOperationException("The channel returned no submission outcome."), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> CompleteFromEvidenceAsync(TicketScope scope, StoredMessage row, StoredChannelDispatch? existing, CancellationToken cancellationToken)
    {
        if (existing is null)
            return row.Delivery.State != MessageDeliveryState.Pending;
        var prior = existing.Dispatch;
        if (prior.State == ChannelDispatchState.Accepted)
            await ApplyAsync(scope, prior, cancellationToken).ConfigureAwait(false);
        else if (row.Delivery.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered or MessageDeliveryState.Read)
        {
            var confirmed = new ChannelDispatch(row.Conversation, row.Message, prior.Inbox, prior.Channel, ChannelDispatchState.Accepted,
                prior.Attempts, time.GetUtcNow(), externalMessageId: row.ExternalId);
            await RecordAcceptanceAsync(scope, existing, confirmed, cancellationToken).ConfigureAwait(false);
        }
        else if (row.Delivery.State == MessageDeliveryState.Failed)
        {
            if (!prior.IsTerminal)
                await RecordFailureAsync(scope, existing, ChannelDispatchState.Unknown, row.Delivery.FailureCode ?? "failed", cancellationToken).ConfigureAwait(false);
        }
        else if (prior.IsTerminal)
            await ApplyAsync(scope, prior, cancellationToken).ConfigureAwait(false);
        else
            return false;
        return true;
    }

    private async Task<ChannelDispatch> RecordAcceptanceAsync(TicketScope scope, StoredChannelDispatch current, ChannelDispatch receipt, CancellationToken cancellationToken)
    {
        // An older worker may receive its acknowledgment after another worker reclaimed the lease.
        // Its receipt supersedes a pending retry only for the same provider, recipient and content.
        var fingerprint = current.Dispatch.RecoveryFingerprint;
        while (true)
        {
            var write = await dispatches.WriteAsync(scope, receipt, current.Revision, cancellationToken).ConfigureAwait(false);
            if (write.Value is StoreApplied<StoredChannelDispatch>)
                return receipt;
            if (write.Value is not StoreConflict || fingerprint is null)
                throw new InvalidOperationException("The dispatch receipt could not be recorded.");
            var latest = await dispatches.GetAsync(scope, receipt.Conversation, receipt.Message, cancellationToken).ConfigureAwait(false);
            if (latest is { Dispatch.State: ChannelDispatchState.Accepted })
                return latest.Dispatch;
            if (latest is null || latest.Revision <= current.Revision || latest.Dispatch.IsTerminal
                || !string.Equals(fingerprint, latest.Dispatch.RecoveryFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("The dispatch changed before the receipt could be recorded.");
            current = latest;
            receipt = new ChannelDispatch(receipt.Conversation, receipt.Message, receipt.Inbox, receipt.Channel, ChannelDispatchState.Accepted,
                latest.Dispatch.Attempts, time.GetUtcNow(), externalMessageId: receipt.ExternalMessageId) { ThreadReference = receipt.ThreadReference };
        }
    }

    private Task ScheduleAsync(TicketScope scope, StoredChannelDispatch current, int unconfirmed, string code, TimeSpan? delay, CancellationToken cancellationToken)
    {
        var send = current.Dispatch;
        var now = time.GetUtcNow();
        var state = unconfirmed > 0 ? ChannelDispatchState.RecoveryScheduled : ChannelDispatchState.RetryScheduled;
        var retry = new ChannelDispatch(send.Conversation, send.Message, send.Inbox, send.Channel, state, send.Attempts,
            now, now + (delay ?? TimeSpan.Zero), code: code)
        {
            RecoveryFingerprint = unconfirmed > 0 ? send.RecoveryFingerprint : null,
            UnconfirmedAttempts = unconfirmed,
        };
        return WriteAsync(scope, retry, current.Revision, cancellationToken);
    }

    private async Task AbandonRecoveryAsync(TicketScope scope, StoredChannelDispatch current, CancellationToken cancellationToken)
    {
        LogPreviousAttemptUnknown(logger, current.Dispatch.Message, current.Dispatch.Conversation);
        await RefuseRetryAsync(scope, current, true, "outcome-unknown", cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseRetryAsync(TicketScope scope, StoredChannelDispatch current, bool uncertain, string code, CancellationToken cancellationToken)
    {
        var outcome = await RecordFailureAsync(scope, current, uncertain ? ChannelDispatchState.Unknown : ChannelDispatchState.Refused,
            uncertain ? "outcome-unknown" : code, cancellationToken).ConfigureAwait(false);
        await ApplyAsync(scope, outcome, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChannelDispatch> RecordFailureAsync(TicketScope scope, StoredChannelDispatch current, ChannelDispatchState state, string code, CancellationToken cancellationToken)
    {
        var send = current.Dispatch;
        var dispatch = new ChannelDispatch(send.Conversation, send.Message, send.Inbox, send.Channel, state, send.Attempts, time.GetUtcNow(), code: code);
        await WriteAsync(scope, dispatch, current.Revision, cancellationToken).ConfigureAwait(false);
        return dispatch;
    }

    private async Task WriteAndApplyAsync(TicketScope scope, ChannelDispatch dispatch, long? expectedRevision, CancellationToken cancellationToken)
    {
        await WriteAsync(scope, dispatch, expectedRevision, cancellationToken).ConfigureAwait(false);
        await ApplyAsync(scope, dispatch, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteAsync(TicketScope scope, ChannelDispatch dispatch, long? expectedRevision, CancellationToken cancellationToken)
    {
        if (await dispatches.WriteAsync(scope, dispatch, expectedRevision, cancellationToken).ConfigureAwait(false) is { Value: not StoreApplied<StoredChannelDispatch> })
            throw new InvalidOperationException("The dispatch record changed concurrently; the entry will be retried.");
    }

    /// <summary>Mirrors a terminal dispatch into the message delivery state (idempotent: E5 replays repeated or stale updates).</summary>
    private async Task ApplyAsync(TicketScope scope, ChannelDispatch dispatch, CancellationToken cancellationToken)
    {
        if (dispatch is { State: ChannelDispatchState.Accepted, ThreadReference: { } reference })
            await threads.AddAsync(scope, dispatch.Inbox, dispatch.Conversation, [new ChannelMessageReference(reference, MessageDirection.Outgoing, dispatch.Message)],
                dispatch.UpdatedAt, cancellationToken).ConfigureAwait(false);
        var worker = workers.Resolve(scope);
        var update = dispatch.State == ChannelDispatchState.Accepted
            ? DeliveryStatusUpdate.ByMessage(dispatch.Conversation, dispatch.Message, MessageDeliveryState.Sent, providerMessageId: dispatch.ExternalMessageId)
            : DeliveryStatusUpdate.ByMessage(dispatch.Conversation, dispatch.Message, MessageDeliveryState.Failed, dispatch.Code ?? "failed") with { OnlyIfPending = true };
        var result = await conversations.UpdateDeliveryStatusAsync(worker, update, cancellationToken).ConfigureAwait(false);
        if (result.Value is ConversationRefused { Reason: ConversationRefusal.Invalid } && update.ProviderMessageId is not null)
            result = await conversations.UpdateDeliveryStatusAsync(worker, DeliveryStatusUpdate.ByMessage(dispatch.Conversation, dispatch.Message, MessageDeliveryState.Sent),
                cancellationToken).ConfigureAwait(false);
        switch (result)
        {
            case ConversationApplied { Replayed: true } when update.OnlyIfPending:
                // A provider confirmation can win the delivery revision while a submission is in flight.
                var row = await conversationStore.GetMessageAsync(scope, dispatch.Conversation, dispatch.Message, cancellationToken).ConfigureAwait(false);
                if (row?.Delivery.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered or MessageDeliveryState.Read)
                {
                    var latest = await dispatches.GetAsync(scope, dispatch.Conversation, dispatch.Message, cancellationToken).ConfigureAwait(false);
                    await CompleteFromEvidenceAsync(scope, row, latest, cancellationToken).ConfigureAwait(false);
                }
                return;
            case ConversationApplied:
            case ConversationNotFound:
                return;
            case ConversationConflict:
                throw new InvalidOperationException("The delivery update conflicted; the entry will be retried.");
            case ConversationRefused { Reason: ConversationRefusal.Forbidden }:
                throw new InvalidOperationException("The channel worker principal lacks conversation:ingest.");
            case ConversationRefused { Reason: ConversationRefusal.Rejected }:
                throw new InvalidOperationException("The delivery update was rejected; the entry will be retried.");
            case ConversationRefused:
                LogDeliveryUpdateRefused(logger, dispatch.Message);
                return;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resuming unconfirmed message {Message} in conversation {Conversation} with its original idempotency key on attempt {Attempt}.")]
    private static partial void LogResumingAttempt(ILogger logger, MessageId message, ConversationId conversation, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A previous send attempt for message {Message} in conversation {Conversation} ended without an outcome; it is not retried.")]
    private static partial void LogPreviousAttemptUnknown(ILogger logger, MessageId message, ConversationId conversation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Channel {Channel} rejected message {Message} with {Code} after {Attempts} attempt(s).")]
    private static partial void LogChannelRejected(ILogger logger, ChannelKind channel, MessageId message, string code, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Channel {Channel} returned an unknown outcome for message {Message}; it is not retried.")]
    private static partial void LogChannelUnknown(ILogger logger, ChannelKind channel, MessageId message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery update for message {Message} was refused as invalid.")]
    private static partial void LogDeliveryUpdateRefused(ILogger logger, MessageId message);

    private async Task<ChannelRecipient?> RecipientAsync(TicketScope scope, Conversation conversation, ChannelConversationState? state, ITicketChannel channel, bool retrying, CancellationToken cancellationToken)
    {
        var contact = await contacts.GetAsync(scope, conversation.Contact, cancellationToken).ConfigureAwait(false);
        if (contact is null || contact.Contact.Blocked || contact.Contact.MergedInto is not null)
            return null;
        if (retrying && state?.Contact is { } original && original != contact.Contact.Id)
            return null;
        if (state is not null && channel.DeliversTo(state.Recipient))
        {
            if (retrying && !contact.Contact.Identities.Any(identity => ChannelRecipient.From(identity.Address) == state.Recipient))
                return null;
            return state.Recipient;
        }
        for (var k = 0; k < channel.RecipientKinds.Count; k++)
        {
            var kind = channel.RecipientKinds[k];
            ContactIdentity? best = null;
            for (var i = 0; i < contact.Contact.Identities.Count; i++)
            {
                var item = contact.Contact.Identities[i];
                if (item.Address.Kind != kind || !channel.DeliversTo(ChannelRecipient.From(item.Address)))
                    continue;
                if (item.Verification.IsVerified)
                    return ChannelRecipient.From(item.Address);
                best ??= item;
            }
            if (best is not null)
                return ChannelRecipient.From(best.Address);
        }
        return null;
    }
}

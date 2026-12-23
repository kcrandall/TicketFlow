using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TicketFlow.Access;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>
/// Default <see cref="IInboundChannelPipeline"/>. Every read and write of support data goes through the Access-checked contact and
/// conversation services as the calling principal; trusted store reads are used only for correlation (endpoint, inbox, reference
/// chain, existing message) and are followed by an authorization check before anything is returned. A reference-chain or thread
/// match is used only when the conversation belongs to the resolved contact and is not closed, so a forged Message-Id cannot inject
/// messages into another contact's conversation. Channel state (recipient, last incoming time, references) is updated after the
/// conversation write and again on replays, so at-least-once redelivery converges. Never logs bodies or addresses.
/// </summary>
public sealed partial class InboundChannelPipeline : IInboundChannelPipeline
{
    private readonly IChannelEndpointStore endpoints;
    private readonly IChannelConversationStateStore states;
    private readonly IChannelThreadStore threads;
    private readonly IInboxStore inboxes;
    private readonly IContactService contacts;
    private readonly IConversationService conversations;
    private readonly IConversationStore conversationStore;
    private readonly IAccessEvaluator evaluator;
    private readonly ChannelsOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly IChannelRegistry? registry;
    private readonly ISingleThreadPolicy policy;
    private readonly IChannelThreadActivityStore? activity;
    private readonly IConversationAttributeDefinitionStore? definitions;

    public InboundChannelPipeline(
        IChannelEndpointStore endpoints,
        IChannelConversationStateStore states,
        IChannelThreadStore threads,
        IInboxStore inboxes,
        IContactService contacts,
        IConversationService conversations,
        IConversationStore conversationStore,
        IAccessEvaluator evaluator,
        IOptions<ChannelsOptions> options,
        TimeProvider time,
        ILogger<InboundChannelPipeline>? logger = null,
        IChannelRegistry? registry = null,
        ISingleThreadPolicy? policy = null,
        IChannelThreadActivityStore? activity = null,
        IConversationAttributeDefinitionStore? definitions = null)
    {
        this.definitions = definitions;
        this.registry = registry;
        this.policy = policy ?? new InboxSingleThreadPolicy();
        this.activity = activity;
        this.endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        this.states = states ?? throw new ArgumentNullException(nameof(states));
        this.threads = threads ?? throw new ArgumentNullException(nameof(threads));
        this.inboxes = inboxes ?? throw new ArgumentNullException(nameof(inboxes));
        this.contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        this.conversations = conversations ?? throw new ArgumentNullException(nameof(conversations));
        this.conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        this.evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        this.options.Validate();
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.logger = logger ?? NullLogger<InboundChannelPipeline>.Instance;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped an inbound message from a blocked contact in inbox {Inbox}.")]
    private static partial void LogDroppedBlockedContact(ILogger logger, InboxId inbox);

    public async Task<InboundResult> ReceiveAsync(PrincipalRef actor, InboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        if (actor is null)
            throw new ArgumentException("A principal is required.", nameof(actor));
        ArgumentNullException.ThrowIfNull(message);
        if (actor.Scope != message.Scope)
            return InboundRejected.Of(InboundRejection.Forbidden, "The principal acts in a different scope.");
        var scope = message.Scope;
        var receivedAt = ReceivedAt(message);

        var endpoint = await endpoints.GetAsync(scope, message.Channel, message.ConfigurationId, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
            return InboundRejected.Of(InboundRejection.InboxNotFound, "No channel endpoint matches the binding.");
        var inbox = await inboxes.GetAsync(scope, endpoint.Endpoint.Inbox, cancellationToken).ConfigureAwait(false);
        if (inbox is null)
            return InboundRejected.Of(InboundRejection.InboxNotFound, "The endpoint's inbox does not exist.");
        if (inbox.Inbox.Channel.Kind != message.Channel || !string.Equals(inbox.Inbox.Channel.ConfigurationId, message.ConfigurationId, StringComparison.Ordinal))
            return InboundRejected.Of(InboundRejection.ChannelMismatch, "The inbox is bound to a different channel configuration.");
        if (!inbox.Inbox.Enabled)
            return InboundRejected.Of(InboundRejection.InboxDisabled, "The inbox is disabled.");
        var inboxId = inbox.Inbox.Id;

        // A group is the conversation's contact and receives the replies; its members are only authors.
        var normalized = Normalize(message.Group?.Identity ?? message.Sender);
        if (normalized is not ContactIdentityAddress address)
            return InboundRejected.Of(InboundRejection.InvalidSender, $"The sender address is invalid ({(normalized.Value as ContactAddressInvalid)?.Error}).");
        var recipient = ChannelRecipient.From(address);

        IncomingMessageDraft draft;
        try
        {
            draft = Draft(message);
        }
        catch (ArgumentException)
        {
            return InboundRejected.Of(InboundRejection.Invalid, "The message is invalid or exceeds message limits.");
        }

        if (await conversationStore.FindMessageByExternalIdAsync(scope, inboxId, message.ExternalMessageId, cancellationToken).ConfigureAwait(false) is { } existing
            && await conversationStore.GetAsync(scope, existing.Conversation, cancellationToken).ConfigureAwait(false) is { } owner)
        {
            if (!await evaluator.PermittedAsync(actor, ConversationPermissions.Ingest, ConversationAccess.Resource(owner), cancellationToken).ConfigureAwait(false))
                return InboundRejected.Of(InboundRejection.Forbidden);
            // Providers without message times report the redelivery's own time: the customer did not write again.
            var recorded = await states.GetAsync(scope, existing.Conversation, cancellationToken).ConfigureAwait(false);
            if (recorded is null && await OwnAddressAsync(actor, owner.Conversation.Contact, address, message, cancellationToken).ConfigureAwait(false) is { } used)
                (recipient, message) = Redirect(used, message);
            if (message.ExternalThreadId is not null && (owner.Conversation.ChannelThread?.ExternalThreadId ?? recorded?.State.ExternalThreadId) is { } known)
                message = message.WithExternalThreadId(known);
            var observedAt = (recorded?.State.LastIncomingAt ?? owner.Conversation.LastIncomingAt) is { } last && last < receivedAt ? last : receivedAt;
            await RecordStateAsync(scope, inboxId, existing.Conversation, existing.Message, message, observedAt, recipient, contact: null, replay: true, cancellationToken).ConfigureAwait(false);
            return new InboundRecorded(existing.Conversation, existing.Message, false, true);
        }

        var (contact, rejection, own) = await ContactAsync(actor, inboxId, address, message, message.Group is not null, receivedAt, cancellationToken).ConfigureAwait(false);
        if (contact is null)
            return rejection!;
        if (own is not null)
            (recipient, message) = Redirect(own, message);
        if (message.Group is not null)
        {
            if (Normalize(message.Sender) is not ContactIdentityAddress member)
                return InboundRejected.Of(InboundRejection.InvalidSender, "The group member's address is invalid.");
            (var author, rejection, _) = await ContactAsync(actor, inboxId, member, message, group: false, receivedAt, cancellationToken).ConfigureAwait(false);
            if (author is null)
                return rejection!;
            draft = draft with { Author = author.Id };
        }

        ChannelThreadRef? thread = null;
        if (message.ExternalThreadId is { } threadId)
        {
            try
            {
                thread = new ChannelThreadRef(message.Channel.Value, threadId);
            }
            catch (ArgumentException)
            {
                thread = null;
            }
        }
        if (thread is not null && options.IsSingleThread(registry, message.Channel))
        {
            ConversationThreadSnapshot? snapshot = null;
            if (message.ThreadFollowsContact && message.Group is null)
            {
                snapshot = await conversationStore.GetThreadAsync(scope, inboxId, contact.Id, thread, cancellationToken).ConfigureAwait(false);
                if (snapshot is { Active: null, Resolved: null } && await FollowAsync(scope, inboxId, contact.Id, thread, recipient, message.CustomerNamespace, cancellationToken).ConfigureAwait(false) is { } followed)
                {
                    thread = followed;
                    message = message.WithExternalThreadId(thread.ExternalThreadId);
                    snapshot = null;
                }
            }
            return await ReceiveSingleThreadAsync(actor, inbox.Inbox, contact.Id, thread, draft, message, receivedAt, recipient, snapshot, cancellationToken).ConfigureAwait(false);
        }

        if (await CorrelateAsync(actor, scope, inboxId, contact.Id, message, cancellationToken).ConfigureAwait(false) is { } conversationId)
        {
            var appended = await conversations.AppendIncomingAsync(actor, conversationId, draft, cancellationToken).ConfigureAwait(false);
            switch (appended)
            {
                case ConversationApplied applied:
                    return await RecordedAsync(scope, inboxId, applied, started: false, message, receivedAt, recipient, contact.Id, cancellationToken).ConfigureAwait(false);
                case ConversationNotFound:
                    break;
                case ConversationConflict:
                    return InboundRejected.Of(InboundRejection.Rejected, "Concurrent writers kept winning; retry.");
                case ConversationRefused { Reason: ConversationRefusal.Closed }:
                    break;
                case ConversationRefused refused:
                    return Rejected(refused);
            }
        }

        var start = await conversations.StartAsync(actor, new StartConversationRequest(inboxId, contact.Id, thread, InitialMessage: draft,
            Attributes: await EntryAttributesAsync(message, cancellationToken).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        return start switch
        {
            ConversationApplied applied => await RecordedAsync(scope, inboxId, applied, started: !applied.Replayed, message, receivedAt, recipient, contact.Id, cancellationToken).ConfigureAwait(false),
            ConversationNotFound => InboundRejected.Of(InboundRejection.Invalid, "The conversation could not be started."),
            ConversationConflict => InboundRejected.Of(InboundRejection.Rejected, "The conversation identifier is already used."),
            ConversationRefused refused => Rejected(refused),
        };
    }

    /// <summary>The number still leads to its previous owner's thread, so the new owner's thread, reply window and replies use their identifier.</summary>
    private static (ChannelRecipient Recipient, InboundChannelMessage Message) Redirect(ContactIdentityAddress own, InboundChannelMessage message)
    {
        var recipient = ChannelRecipient.From(own);
        return (recipient, message.ExternalThreadId is null ? message : message.WithExternalThreadId(recipient.Value));
    }

    /// <summary>For a redelivery whose state was never written: the sender's identifier, when the conversation's contact holds it but not the main address.</summary>
    private async Task<ContactIdentityAddress?> OwnAddressAsync(PrincipalRef actor, ContactId contact, ContactIdentityAddress address, InboundChannelMessage message, CancellationToken cancellationToken)
    {
        if (!message.ThreadFollowsContact || message.Group is not null || message.AlternateSenders.Count == 0)
            return null;
        if (await contacts.GetManyAsync(actor, [contact], cancellationToken).ConfigureAwait(false) is not [var view] || view.Identities.Any(identity => Holds(identity, address)))
            return null;
        foreach (var alternate in message.AlternateSenders)
            if (Normalize(alternate) is ContactIdentityAddress { Kind: ContactIdentityKind.ExternalUser } other && view.Identities.Any(identity => Holds(identity, other)))
                return other;
        return null;
    }

    private ContactAddressNormalization Normalize(ChannelSenderEvidence sender) =>
        ContactIdentityAddress.Normalize(sender.Kind, sender.Value, sender.Namespace, options.DefaultCallingCode);

    /// <summary>
    /// Finds or creates the contact behind an address. The sender's other addresses help, but never cost the message: when together
    /// they match several contacts, the main address decides alone. <c>Own</c> is set when the main address belongs to someone else by
    /// now, and names the sender instead.
    /// </summary>
    private async Task<(ContactView? Contact, InboundRejected? Rejection, ContactIdentityAddress? Own)> ContactAsync(PrincipalRef actor, InboxId inbox, ContactIdentityAddress address, InboundChannelMessage message, bool group,
        DateTimeOffset receivedAt, CancellationToken cancellationToken)
    {
        var source = VerificationSource(message.Channel);
        ContactIdentityEvidence Evidence(ContactIdentityAddress value, bool verified) => new(value, verified ? new IdentityVerified(source, receivedAt) : new IdentityClaimed(source, receivedAt));
        List<ContactIdentityEvidence> evidence = [Evidence(address, group ? message.Group!.Identity.Verified : message.Sender.Verified)];
        if (!group)
            foreach (var alternate in message.AlternateSenders)
                if (Normalize(alternate) is ContactIdentityAddress other && evidence.TrueForAll(item => item.Address != other))
                    evidence.Add(Evidence(other, alternate.Verified));
        var profile = Profile(group ? message.Group!.Name : message.SenderDisplayName);
        var resolved = await contacts.ResolveAsync(actor, new ContactResolveRequest(evidence, profile, options.ClaimedIdentityMatching), cancellationToken).ConfigureAwait(false);
        if (evidence.Count > 1 && resolved is ContactAmbiguous { Candidates: var candidates } && await BlockedOwnerAsync(actor, candidates, evidence, cancellationToken).ConfigureAwait(false))
            return Blocked();
        if (evidence.Count > 1 && resolved is ContactAmbiguous or ContactRefused)
            resolved = await contacts.ResolveAsync(actor, new ContactResolveRequest([evidence[0]], profile, options.ClaimedIdentityMatching), cancellationToken).ConfigureAwait(false);
        ContactView contact;
        var link = false;
        switch (resolved)
        {
            case ContactMatched matched:
                contact = matched.Contact;
                // Verified ownership may only follow from verified evidence on both sides.
                link = evidence.Count > 1 && matched.Strength == ContactMatchStrength.Verified && evidence.TrueForAll(item => item.Verification.IsVerified);
                break;
            case ContactCreated created:
                contact = created.Contact;
                break;
            case ContactAmbiguous:
                return (null, InboundRejected.Of(InboundRejection.ContactAmbiguous, "The sender matches several contacts."), null);
            case ContactRefused refused:
                return (null, refused.Reason == ContactRefusal.Forbidden
                    ? InboundRejected.Of(InboundRejection.Forbidden)
                    : InboundRejected.Of(InboundRejection.Invalid, "The contact could not be resolved."), null);
            default:
                throw new UnreachableException();
        }
        if (link && message.ThreadFollowsContact && OtherOwner(contact, evidence, message.CustomerNamespace) is { Count: > 0 } own
            && (await conversationStore.ListAsync(message.Scope, new ConversationListQuery(inbox, contact: contact.Id, limit: 1), AllowAllFilter.Instance, cancellationToken).ConfigureAwait(false)).Conversations.Count > 0)
        {
            // The known address changed hands: the new owner gets their own contact. A block stays, or getting a new identifier would lift it.
            if (contact.Blocked)
                return Blocked();
            LogAddressChangedOwner(logger, contact.Id);
            switch (await contacts.ResolveAsync(actor, new ContactResolveRequest(own, profile, options.ClaimedIdentityMatching), cancellationToken).ConfigureAwait(false))
            {
                case ContactMatched matched:
                    return matched.Contact.Blocked ? Blocked() : (matched.Contact, null, own[0].Address);
                case ContactCreated created:
                    return (created.Contact, null, own[0].Address);
                case ContactAmbiguous:
                    return (null, InboundRejected.Of(InboundRejection.ContactAmbiguous, "The sender matches several contacts."), null);
                case ContactRefused refused:
                    return (null, refused.Reason == ContactRefusal.Forbidden
                        ? InboundRejected.Of(InboundRejection.Forbidden)
                        : InboundRejected.Of(InboundRejection.Invalid, "The contact could not be resolved."), null);
            }
        }
        // Blocked contacts are linked too, or they would return under the address that is not yet known.
        if (link)
            await LinkAsync(actor, contact, evidence, cancellationToken).ConfigureAwait(false);
        return contact.Blocked ? Blocked() : (contact, null, null);

        (ContactView?, InboundRejected?, ContactIdentityAddress?) Blocked()
        {
            LogDroppedBlockedContact(logger, inbox);
            return (null, InboundRejected.Of(InboundRejection.ContactBlocked, "The contact is blocked."), null);
        }
    }

    /// <summary>
    /// The provider's own identifiers of the sender that contradict the matched contact: it holds none of them, and another
    /// one in place of at least one. Providers issue a new identifier when a phone number changes hands, so the number alone would lead to
    /// its previous owner. The caller also requires that the contact is known in this inbox, because identifiers differ between business accounts.
    /// </summary>
    private static List<ContactIdentityEvidence> OtherOwner(ContactView contact, List<ContactIdentityEvidence> evidence, string? customerNamespace)
    {
        var own = evidence.FindAll(item => item.Address.Kind == ContactIdentityKind.ExternalUser && (customerNamespace is null || string.Equals(item.Address.Namespace, customerNamespace, StringComparison.Ordinal)));
        return own.TrueForAll(item => !contact.Identities.Any(identity => Holds(identity, item.Address)))
            && own.Exists(item => contact.Identities.Any(identity => identity.Kind == item.Address.Kind && identity.Verification.IsVerified && string.Equals(identity.Namespace, item.Address.Namespace, StringComparison.Ordinal)
                && SameForm(identity.Value, item.Address.Value))) ? own : [];

        // WhatsApp has two forms, "US.1" and "US.ENT.1", for the same customer; only identifiers of one form can contradict each other.
        static bool SameForm(string? left, string right) => left is not null && left.AsSpan().Count('.') == right.AsSpan().Count('.');
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "An address of contact {Contact} now belongs to another customer; the message is recorded for that customer.")]
    private static partial void LogAddressChangedOwner(ILogger logger, ContactId contact);

    /// <summary>Whether a blocked contact is the verified owner of one of the sender's verified addresses.</summary>
    private async Task<bool> BlockedOwnerAsync(PrincipalRef actor, IReadOnlyList<ContactId> candidates, List<ContactIdentityEvidence> evidence, CancellationToken cancellationToken) =>
        (await contacts.GetManyAsync(actor, candidates.Take(IContactService.MaximumBatch), cancellationToken).ConfigureAwait(false))
            .Any(contact => contact.Blocked && contact.Identities.Any(identity => identity.Verification.IsVerified && evidence.Exists(item => item.Verification.IsVerified && Holds(identity, item.Address))));

    /// <summary>A masked value counts as held: the caller cannot see otherwise.</summary>
    private static bool Holds(ContactIdentityView identity, ContactIdentityAddress address) => identity.Kind == address.Kind
        && (identity.Masked || string.Equals(identity.Value, address.Value, StringComparison.Ordinal) && string.Equals(identity.Namespace, address.Namespace, StringComparison.Ordinal));

    /// <summary>Adds the addresses the contact lacks. Best effort: without <c>contact:update</c>, or when another contact owns one, the message is still recorded.</summary>
    private async Task LinkAsync(PrincipalRef actor, ContactView contact, List<ContactIdentityEvidence> evidence, CancellationToken cancellationToken)
    {
        List<ContactEdit> missing = [];
        foreach (var item in evidence)
            if (!contact.Identities.Any(identity => Holds(identity, item.Address)))
                missing.Add(new AddContactIdentity(item.ToIdentity()));
        if (missing.Count > 0 && (await contacts.UpdateAsync(actor, contact.Id, contact.Revision, missing, cancellationToken).ConfigureAwait(false)).Value is ContactRefused refused)
            LogIdentityNotLinked(logger, contact.Id, refused.Reason);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A further channel address was not added to contact {Contact}: {Reason}.")]
    private static partial void LogIdentityNotLinked(ILogger logger, ContactId contact, ContactRefusal reason);

    private const int MaximumFollowedConversations = 10;

    /// <summary>
    /// The thread a sender continues when their address changed kind: a known thread stays (<see langword="null"/>); otherwise the
    /// contact's newest thread on this channel that began under, and was last used by, an address of another kind (or was last used by
    /// this same address). Two phone numbers remain two threads. Trusted reads: only the thread key is used, and the conversation
    /// services authorize what follows.
    /// </summary>
    private async Task<ChannelThreadRef?> FollowAsync(TicketScope scope, InboxId inbox, ContactId contact, ChannelThreadRef thread, ChannelRecipient recipient, string? customerNamespace,
        CancellationToken cancellationToken)
    {
        if (await LatestAsync(scope, inbox, contact, thread, cancellationToken).ConfigureAwait(false) is not null)
            return null;
        bool IsNumber(string key) => ContactIdentityAddress.Normalize(ContactIdentityKind.Phone, key, null, options.DefaultCallingCode) is ContactIdentityAddress;
        var number = recipient.Kind != ContactIdentityKind.ExternalUser;
        var recent = await conversationStore.ListAsync(scope, new ConversationListQuery(inbox, contact: contact, limit: MaximumFollowedConversations), AllowAllFilter.Instance, cancellationToken).ConfigureAwait(false);
        foreach (var candidate in recent.Conversations)
            // One an agent started has no thread of its own; the channel state knows where the customer answered.
            if (await states.GetAsync(scope, candidate.Id, cancellationToken).ConfigureAwait(false) is { State: { Recipient: var last } state }
                && (candidate.Conversation.ChannelThread ?? (state.ExternalThreadId is { } used ? new ChannelThreadRef(state.Channel.Value, used) : null)) is { } other
                && string.Equals(other.Channel, thread.Channel, StringComparison.Ordinal) && IsNumber(other.ExternalThreadId) != number
                && (last == recipient || last.Kind != recipient.Kind
                    && (last.Kind != ContactIdentityKind.ExternalUser || customerNamespace is null || string.Equals(last.Namespace, customerNamespace, StringComparison.Ordinal))))
                return other;
        return null;
    }

    /// <summary>Entry-point hints as attributes of a new conversation. Undefined or differently typed attributes are left out rather than refusing the message.</summary>
    private async Task<IReadOnlyDictionary<string, ConversationAttributeValue>?> EntryAttributesAsync(InboundChannelMessage message, CancellationToken cancellationToken)
    {
        if (message.EntryPoint is not { } entry || definitions is null)
            return null;
        Dictionary<string, ConversationAttributeValue>? attributes = null;
        foreach (var (key, text) in ((string?, string?)[])[(options.EntryIntentAttribute, entry.Intent), (options.EntryGroupAttribute, entry.Group)])
        {
            if (key is null || text is null)
                continue;
            ConversationAttributeValue value = new ConversationTextValue(text);
            if (await definitions.GetAsync(message.Scope, key, cancellationToken).ConfigureAwait(false) is { } stored && stored.Definition.Accepts(value))
                (attributes ??= new(StringComparer.Ordinal))[key] = value;
        }
        return attributes;
    }

    private const int MaximumSelectionAttempts = 8;

    /// <summary>
    /// One endless thread per customer: the policy picks a conversation or asks for a new one. Creation is fenced on the active
    /// conversation the policy saw, so messages racing after a resolution join one new conversation instead of each starting one.
    /// </summary>
    private async Task<InboundResult> ReceiveSingleThreadAsync(PrincipalRef actor, Inbox inbox, ContactId contact, ChannelThreadRef thread, IncomingMessageDraft draft,
        InboundChannelMessage message, DateTimeOffset receivedAt, ChannelRecipient recipient, ConversationThreadSnapshot? known, CancellationToken cancellationToken)
    {
        var scope = message.Scope;
        var carryAllowed = ~InboxCarryOver.None;
        IReadOnlyDictionary<string, ConversationAttributeValue>? attributes = null;
        for (var attempt = 0; attempt < MaximumSelectionAttempts; attempt++)
        {
            var snapshot = known ?? await conversationStore.GetThreadAsync(scope, inbox.Id, contact, thread, cancellationToken).ConfigureAwait(false);
            known = null;
            var (active, resolved, latest) = await UnthreadedConversations.AddAsync(conversationStore, states, scope, inbox.Id, contact, thread, snapshot, unanswered: message.Group is null, cancellationToken).ConfigureAwait(false);
            var quoted = await ReferencedAsync(scope, inbox.Id, contact, message, cancellationToken).ConfigureAwait(false);
            var decision = await policy.DecideAsync(new SingleThreadContext(scope, inbox, contact, message, active, resolved, quoted, time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            switch (decision)
            {
                case ReuseConversation reuse:
                    if (reuse.Conversation != active?.Id && reuse.Conversation != resolved?.Id && reuse.Conversation != quoted?.Id)
                        throw new InvalidOperationException("The single-thread policy chose a conversation that was not offered.");
                    switch (await conversations.AppendIncomingAsync(actor, reuse.Conversation, draft, cancellationToken).ConfigureAwait(false))
                    {
                        case ConversationApplied applied:
                            return await RecordedAsync(scope, inbox.Id, applied, started: false, message, receivedAt, recipient, contact, cancellationToken).ConfigureAwait(false);
                        case ConversationConflict:
                            return InboundRejected.Of(InboundRejection.Rejected, "Concurrent writers kept winning; retry.");
                        case ConversationNotFound:
                        case ConversationRefused { Reason: ConversationRefusal.Closed }:
                            continue;
                        case ConversationRefused refused:
                            return Rejected(refused);
                    }
                    break;
                case StartNewConversation start:
                    var carry = (start.CarryOver ?? inbox.Threading.CarryOver) & carryAllowed;
                    var previous = carry == InboxCarryOver.None ? null
                        : active ?? Newer(latest, await LatestAsync(scope, inbox.Id, contact, thread, cancellationToken).ConfigureAwait(false));
                    attributes ??= await EntryAttributesAsync(message, cancellationToken).ConfigureAwait(false);
                    var request = SingleThreadStart.Request(inbox.Id, contact, thread, previous?.Conversation, carry) with
                    {
                        InitialMessage = draft,
                        Attributes = attributes,
                        ThreadFence = new ConversationThreadFence(snapshot.Active?.Id),
                    };
                    switch (await conversations.StartAsync(actor, request, cancellationToken).ConfigureAwait(false))
                    {
                        case ConversationApplied applied:
                            return await RecordedAsync(scope, inbox.Id, applied, started: !applied.Replayed, message, receivedAt, recipient, contact, cancellationToken).ConfigureAwait(false);
                        case ConversationConflict:
                            continue;
                        case ConversationNotFound:
                            return InboundRejected.Of(InboundRejection.Invalid, "The conversation could not be started.");
                        case ConversationRefused when carry != InboxCarryOver.None:
                            // The previous team may be gone, or the channel principal's grants may not cover it: the message matters more.
                            carryAllowed = carry.HasFlag(InboxCarryOver.Team) ? ~InboxCarryOver.Team : InboxCarryOver.None;
                            continue;
                        case ConversationRefused refused:
                            return Rejected(refused);
                    }
                    break;
            }
        }
        return InboundRejected.Of(InboundRejection.Rejected, "The channel thread kept changing; retry.");
    }

    private static StoredConversation? Newer(StoredConversation? left, StoredConversation? right) =>
        left is null || right is not null && right.Conversation.LastActivityAt >= left.Conversation.LastActivityAt ? right : left;

    /// <summary>The thread's latest conversation in any status, closed included. Trusted read: only the inbox's carry-over choices are copied.</summary>
    private async Task<StoredConversation?> LatestAsync(TicketScope scope, InboxId inbox, ContactId contact, ChannelThreadRef thread, CancellationToken cancellationToken) =>
        (await conversationStore.ListAsync(scope, new ConversationListQuery(inbox, contact: contact, limit: 1, thread: thread), AllowAllFilter.Instance, cancellationToken).ConfigureAwait(false))
            .Conversations is [var latest, ..] ? latest : null;

    private static readonly string[] SubjectPrefixes = ["re:", "fw:", "fwd:", "aw:", "sv:"];

    private async Task<InboundResult> RecordedAsync(TicketScope scope, InboxId inbox, ConversationApplied applied, bool started, InboundChannelMessage message,
        DateTimeOffset receivedAt, ChannelRecipient recipient, ContactId contact, CancellationToken cancellationToken)
    {
        MessageEvent? incoming = null;
        for (var i = 0; i < applied.Events.Count; i++)
        {
            if (applied.Events[i].Event.Value is MessageEvent candidate && candidate.Direction == MessageDirection.Incoming)
            {
                incoming = candidate;
                break;
            }
        }
        if (incoming is null)
            throw new InvalidOperationException("The conversation service returned no incoming message event.");
        await RecordStateAsync(scope, inbox, applied.Conversation, incoming.Id, message, receivedAt, recipient, contact, applied.Replayed, cancellationToken).ConfigureAwait(false);
        return new InboundRecorded(applied.Conversation, incoming.Id, started, applied.Replayed);
    }

    /// <summary>The conversation of a referenced message (In-Reply-To, then References newest first); same contact, not closed.</summary>
    private async Task<StoredConversation?> ReferencedAsync(TicketScope scope, InboxId inbox, ContactId contact, InboundChannelMessage message, CancellationToken cancellationToken)
    {
        List<string>? references = null;
        HashSet<string>? seenRefs = null;
        void AddCandidate(string? candidate)
        {
            if (ChannelText.NormalizeReference(candidate) is not { } reference)
                return;
            references ??= new List<string>(Math.Min(message.References.Count + 1, IChannelThreadStore.MaximumReferencesPerCall));
            if (references.Count >= IChannelThreadStore.MaximumReferencesPerCall)
                return;
            if (references.Count >= 4)
            {
                seenRefs ??= new HashSet<string>(references, StringComparer.Ordinal);
                if (!seenRefs.Add(reference))
                    return;
            }
            else if (references.Contains(reference, StringComparer.Ordinal))
                return;
            references.Add(reference);
        }
        AddCandidate(message.InReplyTo);
        for (var i = message.References.Count - 1; i >= 0; i--)
            AddCandidate(message.References[i]);
        return references is { Count: > 0 }
            && await threads.FindConversationAsync(scope, inbox, references, cancellationToken).ConfigureAwait(false) is { } referenced
            && await conversationStore.GetAsync(scope, referenced, cancellationToken).ConfigureAwait(false) is { } stored
            && stored.Conversation.Inbox == inbox && stored.Conversation.Contact == contact && stored.Conversation.Status.Value is not ClosedStatus
            ? stored
            : null;
    }

    /// <summary>Reference chain first, then channel thread, then subject ticket tag; same contact, not closed.</summary>
    private async Task<ConversationId?> CorrelateAsync(PrincipalRef actor, TicketScope scope, InboxId inbox, ContactId contact, InboundChannelMessage message, CancellationToken cancellationToken)
    {
        if (await ReferencedAsync(scope, inbox, contact, message, cancellationToken).ConfigureAwait(false) is { } referenced)
            return referenced.Id;

        if (message.ExternalThreadId is { } threadId)
        {
            ChannelThreadRef thread;
            try
            {
                thread = new ChannelThreadRef(message.Channel.Value, threadId);
            }
            catch (ArgumentException)
            {
                return await CorrelateBySubjectTagAsync(scope, inbox, contact, message, cancellationToken).ConfigureAwait(false);
            }
            // Per-contact lookup first: a shared thread (a Slack thread with several speakers) keeps one conversation per contact.
            var candidates = await states.FindByThreadAsync(scope, inbox, message.Channel, threadId, contact, cancellationToken).ConfigureAwait(false);
            if (candidates.Count > 0)
            {
                StoredConversation? newest = null;
                if (candidates.Count == 1)
                {
                    if (await conversationStore.GetAsync(scope, candidates[0], cancellationToken).ConfigureAwait(false) is { } owned
                        && owned.Conversation.Contact == contact && owned.Conversation.Status.Value is not ClosedStatus)
                        newest = owned;
                }
                else
                {
                    var loaded = await conversationStore.GetManyAsync(scope, candidates, cancellationToken).ConfigureAwait(false);
                    for (var i = 0; i < candidates.Count; i++)
                        if (loaded.TryGetValue(candidates[i], out var owned)
                            && owned.Conversation.Contact == contact && owned.Conversation.Status.Value is not ClosedStatus
                            && (newest is null || owned.Conversation.CreatedAt > newest.Conversation.CreatedAt))
                            newest = owned;
                }
                if (newest is not null)
                    return newest.Id;
            }
            var found = await conversations.FindByThreadAsync(actor, inbox, thread, cancellationToken).ConfigureAwait(false);
            if (found.Value is ConversationView view && view.Contact == contact)
                return view.Id;
        }

        return await CorrelateBySubjectTagAsync(scope, inbox, contact, message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ConversationId?> CorrelateBySubjectTagAsync(TicketScope scope, InboxId inbox, ContactId contact, InboundChannelMessage message, CancellationToken cancellationToken)
    {
        if (!options.EnableSubjectTicketTagCorrelation || !ChannelTicketTag.TryExtract(message.Subject, out var taggedId))
            return null;
        if (await conversationStore.GetAsync(scope, taggedId, cancellationToken).ConfigureAwait(false) is { } tagged
            && tagged.Conversation.Inbox == inbox
            && tagged.Conversation.Contact == contact
            && tagged.Conversation.Status.Value is not ClosedStatus)
            return taggedId;
        return null;
    }

    /// <summary>
    /// Records channel state for a recorded message. A replay (a redelivered external id, whose sender and threading headers are not
    /// trusted to match the original) only creates missing state, never changes an existing recipient, and never adds untrusted
    /// <c>References</c> or <c>In-Reply-To</c> entries to <see cref="IChannelThreadStore"/>.
    /// </summary>
    private async Task RecordStateAsync(TicketScope scope, InboxId inbox, ConversationId conversation, MessageId messageId, InboundChannelMessage message,
        DateTimeOffset receivedAt, ChannelRecipient recipient, ContactId? contact, bool replay, CancellationToken cancellationToken)
    {
        var singleThread = options.IsSingleThread(registry, message.Channel);
        if (activity is not null && singleThread && message.ExternalThreadId is { } activeThread)
            await activity.RecordIncomingAsync(scope, inbox, message.Channel, activeThread, receivedAt, cancellationToken).ConfigureAwait(false);
        var ownReference = ChannelText.NormalizeReference(message.ExternalMessageId);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var current = await states.GetAsync(scope, conversation, cancellationToken).ConfigureAwait(false);
            if (current is not null && (replay || current.State.Inbox != inbox || current.State.Channel != message.Channel))
                break;
            var newer = current?.State.LastIncomingAt is not { } last || receivedAt >= last;
            var next = new ChannelConversationState(conversation, inbox, message.Channel,
                newer ? recipient : current!.State.Recipient,
                current?.State.ExternalThreadId ?? message.ExternalThreadId,
                current?.State.Subject ?? ThreadSubject(message.Subject),
                newer ? receivedAt : current!.State.LastIncomingAt,
                newer ? ownReference : current!.State.LastIncomingExternalId,
                contact ?? current?.State.Contact);
            if (current is not null && Same(current.State, next))
                break;
            var written = await states.WriteAsync(scope, next, current?.Revision, cancellationToken).ConfigureAwait(false);
            if (written.Value is not StoreConflict)
                break;
        }

        // On an endless thread a quote may point at another conversation, so it is never claimed for this one.
        if (replay || singleThread)
        {
            if (ownReference is not null)
                await threads.AddAsync(scope, inbox, conversation, [new ChannelMessageReference(ownReference, MessageDirection.Incoming, messageId)], time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            return;
        }

        var references = new List<ChannelMessageReference>(Math.Min(message.References.Count + 2, IChannelThreadStore.MaximumReferencesPerCall));
        HashSet<string>? seen = null;
        if (ownReference is not null)
            references.Add(new ChannelMessageReference(ownReference, MessageDirection.Incoming, messageId));
        void AddReference(string? candidate)
        {
            if (references.Count >= IChannelThreadStore.MaximumReferencesPerCall || ChannelText.NormalizeReference(candidate) is not { } reference)
                return;
            if (references.Count >= 4)
            {
                if (seen is null)
                {
                    seen = new HashSet<string>(references.Count + 4, StringComparer.Ordinal);
                    for (var j = 0; j < references.Count; j++)
                        seen.Add(references[j].Reference);
                }
                if (!seen.Add(reference))
                    return;
            }
            else
            {
                for (var j = 0; j < references.Count; j++)
                    if (string.Equals(references[j].Reference, reference, StringComparison.Ordinal))
                        return;
            }
            references.Add(new ChannelMessageReference(reference, MessageDirection.Incoming));
        }
        for (var i = 0; i < message.References.Count; i++)
            AddReference(message.References[i]);
        AddReference(message.InReplyTo);
        if (references.Count > 0)
            await threads.AddAsync(scope, inbox, conversation, references, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    }

    private static bool Same(ChannelConversationState left, ChannelConversationState right) =>
        left.Recipient == right.Recipient && left.Contact == right.Contact && string.Equals(left.ExternalThreadId, right.ExternalThreadId, StringComparison.Ordinal) && string.Equals(left.Subject, right.Subject
, StringComparison.Ordinal) && left.LastIncomingAt == right.LastIncomingAt && string.Equals(left.LastIncomingExternalId, right.LastIncomingExternalId, StringComparison.Ordinal);

    /// <summary>Provider receive times later than now plus <see cref="MaximumFutureSkew"/> are clamped, so a skewed or forged timestamp cannot hold a reply window open.</summary>
    private DateTimeOffset ReceivedAt(InboundChannelMessage message)
    {
        var latest = time.GetUtcNow() + MaximumFutureSkew;
        return message.ReceivedAt > latest ? latest : message.ReceivedAt;
    }

    /// <summary>Allowed clock skew for provider receive times (2 minutes).</summary>
    public static readonly TimeSpan MaximumFutureSkew = TimeSpan.FromMinutes(2);

    private static IncomingMessageDraft Draft(InboundChannelMessage message)
    {
        var (raw, type) = !string.IsNullOrWhiteSpace(message.BodyText)
            ? (message.BodyText!, MessageContentType.PlainText)
            : !string.IsNullOrWhiteSpace(message.BodyHtml) ? (message.BodyHtml!, MessageContentType.Html) : (string.Empty, MessageContentType.PlainText);
        var body = ChannelText.SanitizeBody(raw, ConversationMessageLimits.MaximumBodyBytes);
        return new IncomingMessageDraft(body, type, message.Attachments, message.ExternalMessageId);
    }

    private static ContactProfile? Profile(string? displayName)
    {
        if (displayName is null)
            return null;
        try
        {
            return new ContactProfile(displayName: displayName.Trim());
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The thread subject without leading reply/forward prefixes or embedded ticket tags.</summary>
    internal static string? ThreadSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return null;
        var value = ChannelTicketTag.Strip(subject);
        while (true)
        {
            var stripped = false;
            foreach (var prefix in SubjectPrefixes)
                if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[prefix.Length..].TrimStart();
                    stripped = true;
                }
            if (!stripped)
                break;
        }
        return value.Length == 0 || !ChannelText.IsClean(value) ? null : value.Length > InboundChannelMessage.MaximumSubjectLength ? value[..InboundChannelMessage.MaximumSubjectLength] : value;
    }

    private static string VerificationSource(ChannelKind kind)
    {
        var value = kind.Value.Replace('.', '-');
        return value.Length > IdentityVerification.MaximumSourceLength ? value[..IdentityVerification.MaximumSourceLength] : value;
    }

    private static InboundRejected Rejected(ConversationRefused refused) => refused.Reason switch
    {
        ConversationRefusal.Forbidden => InboundRejected.Of(InboundRejection.Forbidden),
        ConversationRefusal.Invalid => new InboundRejected(InboundRejection.Invalid, refused.Errors),
        ConversationRefusal.Closed => InboundRejected.Of(InboundRejection.Invalid, "The conversation is closed."),
        ConversationRefusal.Rejected => new InboundRejected(InboundRejection.Rejected, refused.Errors),
        _ => new InboundRejected(InboundRejection.Rejected, refused.Errors),
    };
}

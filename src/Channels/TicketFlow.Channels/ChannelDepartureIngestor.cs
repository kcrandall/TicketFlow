using TicketFlow.Access;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels;

/// <summary>Default <see cref="IChannelDepartureIngestor"/>: endpoint → inbox, authorization, then the forward-only activity record.</summary>
public sealed class ChannelDepartureIngestor(IChannelEndpointStore endpoints, IAccessEvaluator evaluator, TimeProvider time, IChannelThreadActivityStore? activity = null) : IChannelDepartureIngestor
{
    private readonly IChannelEndpointStore endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
    private readonly IAccessEvaluator evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));

    public async Task<ChannelDepartureResult> RecordAsync(PrincipalRef actor, ChannelDeparture departure, CancellationToken cancellationToken = default)
    {
        if (actor is null)
            throw new ArgumentException("A principal is required.", nameof(actor));
        ArgumentNullException.ThrowIfNull(departure);
        if (actor.Scope != departure.Scope)
            return new ChannelDepartureRejected(ChannelDepartureRejection.Forbidden);
        var scope = departure.Scope;
        if (await endpoints.GetAsync(scope, departure.Channel, departure.ConfigurationId, cancellationToken).ConfigureAwait(false) is not { Endpoint.Inbox: var inbox })
            return new ChannelDepartureRejected(ChannelDepartureRejection.EndpointNotFound);
        if (!await evaluator.PermittedAsync(actor, ConversationPermissions.Ingest, WorkspaceResources.Inbox(scope, inbox), cancellationToken).ConfigureAwait(false))
            return new ChannelDepartureRejected(ChannelDepartureRejection.Forbidden);
        if (activity is null)
            return new ChannelDepartureRejected(ChannelDepartureRejection.Unsupported);
        // A provider clock ahead of ours must not keep the thread blocked after the customer writes again.
        var now = time.GetUtcNow();
        await activity.RecordDepartureAsync(scope, inbox, departure.Channel, departure.ExternalThreadId, departure.LeftAt > now ? now : departure.LeftAt, cancellationToken).ConfigureAwait(false);
        return new ChannelDepartureRecorded(inbox);
    }
}

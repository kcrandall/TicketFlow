using TicketFlow.Access;
using TicketFlow.Core;
using static TicketFlow.Workspaces.WorkspaceGuards;

namespace TicketFlow.Workspaces;

/// <summary>
/// Default <see cref="IInboxService"/>. Every call authorizes through Access before touching the store; lists use the access query
/// planner and push the filter into the store. Inbox agents are inbox-scoped grants written through <see cref="IAccessAdministrator"/>,
/// which authorizes, prevents escalation and audits the change.
/// </summary>
public sealed class InboxService : IInboxService
{
    /// <summary>Grants per <see cref="IAccessAdministrator.CheckCanRevokeAsync"/> call (below its 4,096 limit) and per revoke batch.</summary>
    private const int GrantBatch = 1024;

    /// <summary>Re-list and revoke rounds after a delete, catching grants added or changed concurrently with the delete.</summary>
    private const int MaximumSweepRounds = 8;

    private readonly IInboxStore inboxes;
    private readonly IBusinessCalendarStore calendars;
    private readonly IAccessEvaluator evaluator;
    private readonly IAccessQueryPlanner planner;
    private readonly IAccessAdministrator administrator;
    private readonly IAccessGrantStore grants;

    public InboxService(IInboxStore inboxes, IBusinessCalendarStore calendars, IAccessEvaluator evaluator, IAccessQueryPlanner planner, IAccessAdministrator administrator, IAccessGrantStore grants)
    {
        this.inboxes = inboxes ?? throw new ArgumentNullException(nameof(inboxes));
        this.calendars = calendars ?? throw new ArgumentNullException(nameof(calendars));
        this.evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        this.planner = planner ?? throw new ArgumentNullException(nameof(planner));
        this.administrator = administrator ?? throw new ArgumentNullException(nameof(administrator));
        this.grants = grants ?? throw new ArgumentNullException(nameof(grants));
    }

    public async Task<TicketResult<StoredInbox>> GetAsync(PrincipalRef actor, InboxId id, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        RequireId(id);
        if (await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxRead, WorkspaceResources.Inbox(actor.Scope, id), cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        return await inboxes.GetAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false) is { } inbox
            ? new TicketValue<StoredInbox>(inbox)
            : NotFound;
    }

    public async Task<TicketResult<WorkspacePage<StoredInbox>>> ListAsync(PrincipalRef actor, WorkspacePageRequest? page = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        var filter = await planner.PlanAsync(new AccessQuery(actor, WorkspacePermissions.InboxRead, actor.Scope), cancellationToken).ConfigureAwait(false);
        if (filter is DenyAllFilter)
            return new TicketValue<WorkspacePage<StoredInbox>>(new([], false));
        return new TicketValue<WorkspacePage<StoredInbox>>(await inboxes.ListAsync(actor.Scope, filter, page ?? new(), cancellationToken).ConfigureAwait(false));
    }

    public async Task<TicketResult<StoredInbox>> CreateAsync(PrincipalRef actor, Inbox inbox, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        ArgumentNullException.ThrowIfNull(inbox);
        var refused = await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Workspace(actor.Scope), cancellationToken).ConfigureAwait(false)
            ?? await ValidateCalendarAsync(actor.Scope, inbox, cancellationToken).ConfigureAwait(false)
            ?? await ClearLeftoverAgentGrantsAsync(actor, inbox.Id, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return refused;
        return Map(await inboxes.CreateAsync(actor.Scope, inbox, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Inbox identifiers are reusable, and agent grants are keyed by the identifier: agent grants a previous inbox with this identifier
    /// left behind (a delete whose revoke sweep could not finish) would silently attach to the new inbox. Revoke them first (as the
    /// actor, authorized and audited) and refuse the create when any remain.
    /// </summary>
    private async Task<TicketFailure?> ClearLeftoverAgentGrantsAsync(PrincipalRef actor, InboxId id, CancellationToken cancellationToken)
    {
        if (await inboxes.GetAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false) is not null)
            return null;
        var leftovers = await AgentGrantsAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false);
        if (leftovers.Count == 0)
            return null;
        if (await CheckCanRevokeAsync(actor, leftovers, cancellationToken).ConfigureAwait(false) is { } forbidden)
            return forbidden;
        return await SweepAgentGrantsAsync(actor, id, leftovers, cancellationToken).ConfigureAwait(false)
            ? null
            : new TicketFailure(TicketFailureKind.Conflict, ["Agent grants of a deleted inbox with this identifier still exist; revoke them before reusing the identifier."]);
    }

    public async Task<TicketResult<StoredInbox>> UpdateAsync(PrincipalRef actor, Inbox inbox, long expectedRevision, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        ArgumentNullException.ThrowIfNull(inbox);
        var refused = await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Inbox(actor.Scope, inbox.Id), cancellationToken).ConfigureAwait(false)
            ?? ValidateRevision(expectedRevision)
            ?? await ValidateCalendarAsync(actor.Scope, inbox, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return refused;
        return Map(await inboxes.UpdateAsync(actor.Scope, inbox, expectedRevision, cancellationToken).ConfigureAwait(false));
    }

    public async Task<TicketResult<StoredInbox>> UpdateAsync(PrincipalRef actor, InboxId id, Func<InboxThreadSettings, Inbox> replacement, long expectedRevision, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        RequireId(id);
        ArgumentNullException.ThrowIfNull(replacement);
        var refused = await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Inbox(actor.Scope, id), cancellationToken).ConfigureAwait(false)
            ?? ValidateRevision(expectedRevision);
        if (refused is not null)
            return refused;
        var current = await inboxes.GetAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false);
        if (Fence(current?.Revision, expectedRevision) is { } fenced)
            return fenced;
        var inbox = replacement(current!.Inbox.Threading);
        if (inbox.Id != id)
            throw new ArgumentException("The replacement must keep the inbox identifier.", nameof(replacement));
        return await UpdateAsync(actor, inbox, expectedRevision, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the inbox and then revokes its inbox agent grants (<see cref="InboxAgentGrants"/>) through
    /// <see cref="IAccessAdministrator"/>. The actor needs the authority to revoke them (checked in bounded batches before anything is
    /// written); other grants that name the inbox are left in place. After the delete the agent grants are re-listed and revoked at
    /// their current revisions until none remain (bounded rounds), so grants added or changed concurrently are not orphaned;
    /// <see cref="AddAgentAsync"/> rolls back a grant whose inbox disappeared, and <see cref="CreateAsync"/> refuses to reuse the
    /// identifier while leftovers remain.
    /// </summary>
    public async Task<TicketResult<StoredInbox>> DeleteAsync(PrincipalRef actor, InboxId id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        RequireId(id);
        var refused = await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Workspace(actor.Scope), cancellationToken).ConfigureAwait(false)
            ?? ValidateRevision(expectedRevision);
        if (refused is not null)
            return refused;
        var current = await inboxes.GetAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false);
        if (Fence(current?.Revision, expectedRevision) is { } fenced)
            return fenced;
        var agentGrants = await AgentGrantsAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false);
        if (await CheckCanRevokeAsync(actor, agentGrants, cancellationToken).ConfigureAwait(false) is { } forbidden)
            return forbidden;
        var result = await inboxes.DeleteAsync(actor.Scope, id, expectedRevision, cancellationToken).ConfigureAwait(false);
        if (result.Value is StoreApplied<StoredInbox>)
            await SweepAgentGrantsAsync(actor, id, agentGrants, cancellationToken).ConfigureAwait(false);
        return Map(result);
    }

    private async Task<TicketFailure?> CheckCanRevokeAsync(PrincipalRef actor, List<StoredAccessGrant> agentGrants, CancellationToken cancellationToken)
    {
        foreach (var batch in agentGrants.Chunk(GrantBatch))
        {
            var grantBatch = new AccessGrant[batch.Length];
            for (var i = 0; i < batch.Length; i++)
                grantBatch[i] = batch[i].Grant;
            if (TeamGrantPolicy.Refuse(await administrator.CheckCanRevokeAsync(actor, grantBatch, cancellationToken).ConfigureAwait(false)) is { } forbidden)
                return forbidden;
        }
        return null;
    }

    /// <summary>
    /// Revokes the inbox's agent grants at their current revisions, re-listing after each round so grants created or changed while
    /// the inbox was being deleted are caught too; true once none remain.
    /// </summary>
    private async Task<bool> SweepAgentGrantsAsync(PrincipalRef actor, InboxId id, List<StoredAccessGrant> known, CancellationToken cancellationToken)
    {
        var current = known;
        for (var round = 0; round < MaximumSweepRounds; round++)
        {
            if (round > 0)
                current = await AgentGrantsAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false);
            if (current.Count == 0)
                return true;
            foreach (var batch in current.Chunk(GrantBatch))
            {
                var targets = new (GrantId Id, long ExpectedRevision)[batch.Length];
                for (var i = 0; i < batch.Length; i++)
                    targets[i] = (batch[i].Grant.Id, batch[i].Revision);
                await administrator.RevokeGrantsAsync(actor, targets, cancellationToken).ConfigureAwait(false);
            }
        }
        return (await AgentGrantsAsync(actor.Scope, id, cancellationToken).ConfigureAwait(false)).Count == 0;
    }

    /// <summary>
    /// Every grant on the inbox whose identifier is the <see cref="InboxAgentGrants.For"/> identifier of its own subject and role: the
    /// grants <see cref="AddAgentAsync"/> created, including ones whose revision or fields were changed since.
    /// </summary>
    private async Task<List<StoredAccessGrant>> AgentGrantsAsync(TicketScope scope, InboxId inbox, CancellationToken cancellationToken)
    {
        var partition = AccessPartition.From(scope);
        var target = new InboxGrantScope(scope.WorkspaceId, inbox);
        var result = new List<StoredAccessGrant>();
        GrantId? after = null;
        while (true)
        {
            var page = await grants.ListForTargetAsync(partition, target, AccessLimits.MaximumTargetPage, after, cancellationToken).ConfigureAwait(false);
            foreach (var entry in page)
                if (entry.Grant.Id.Value.StartsWith(InboxAgentGrants.Prefix, StringComparison.Ordinal) && entry.Grant.Subject.Value is UserId agent
                    && entry.Grant.Scope is InboxGrantScope granted && granted.Workspace == scope.WorkspaceId && granted.Inbox == inbox
                    && entry.Grant.Id == InboxAgentGrants.For(scope.WorkspaceId, inbox, agent, entry.Grant.Role))
                    result.Add(entry);
            if (page.Count < AccessLimits.MaximumTargetPage)
                return result;
            after = page[^1].Grant.Id;
        }
    }

    public async Task<TicketResult<StoredAccessGrant>> AddAgentAsync(PrincipalRef actor, InboxId inbox, UserId agent, RoleId? role = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        RequireId(inbox);
        var (user, granted) = RequireAgent(agent, role);
        if (await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Inbox(actor.Scope, inbox), cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        if (await inboxes.GetAsync(actor.Scope, inbox, cancellationToken).ConfigureAwait(false) is not { } observed)
            return NotFound;
        var grant = InboxAgentGrants.Create(actor.Scope, inbox, user, granted);
        var created = await administrator.CreateGrantAsync(actor, grant, cancellationToken).ConfigureAwait(false);
        if (created.Value is not TicketValue<AccessChangeApplied<StoredAccessGrant>> applied)
            return Map(created);
        // Fence against a concurrent delete: when the inbox vanished (or was recreated) after the check above, the delete's revoke sweep
        // may already have finished, so roll the new grant back instead of leaving it to attach to a recreated inbox with this id. A
        // recreated inbox shows as a lower revision, or the same revision with different content; later updates only raise it.
        if (await inboxes.GetAsync(actor.Scope, inbox, cancellationToken).ConfigureAwait(false) is not { } after
            || after.Revision < observed.Revision
            || (after.Revision == observed.Revision && after.Inbox != observed.Inbox))
        {
            await administrator.RevokeGrantAsync(actor, grant.Id, applied.Value.Value.Revision, cancellationToken).ConfigureAwait(false);
            return NotFound;
        }
        return new TicketValue<StoredAccessGrant>(applied.Value.Value);
    }

    public async Task<TicketResult<StoredAccessGrant>> RemoveAgentAsync(PrincipalRef actor, InboxId inbox, UserId agent, RoleId? role = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        RequireId(inbox);
        var (user, granted) = RequireAgent(agent, role);
        if (await AuthorizeAsync(evaluator, actor, WorkspacePermissions.InboxManage, WorkspaceResources.Inbox(actor.Scope, inbox), cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        var id = InboxAgentGrants.For(actor.Scope.WorkspaceId, inbox, user, granted);
        var existing = await grants.GetAsync(AccessPartition.From(actor.Scope), id, cancellationToken).ConfigureAwait(false);
        // Only grants of the exact shape AddAgentAsync creates are removed through this convenience path.
        if (existing is null || !InboxAgentGrants.Matches(existing.Grant, actor.Scope, inbox, user, granted))
            return NotFound;
        return Map(await administrator.RevokeGrantAsync(actor, id, existing.Revision, cancellationToken).ConfigureAwait(false));
    }

    private async Task<TicketFailure?> ValidateCalendarAsync(TicketScope scope, Inbox inbox, CancellationToken cancellationToken) =>
        inbox.Calendar is { } calendar && await calendars.GetAsync(scope, calendar, cancellationToken).ConfigureAwait(false) is null
            ? Invalid("The referenced business calendar does not exist in this workspace.")
            : null;

    private static (UserId Agent, RoleId Role) RequireAgent(UserId agent, RoleId? role)
    {
        if (agent == default)
            throw new ArgumentException("An agent identifier is required.", nameof(agent));
        if (role is { IsInitialized: false })
            throw new ArgumentException("The role must be initialized when supplied.", nameof(role));
        return (agent, role ?? BuiltInRoles.Agent.Id);
    }

    private static void RequireId(InboxId id)
    {
        if (id == default)
            throw new ArgumentException("An inbox identifier is required.", nameof(id));
    }
}

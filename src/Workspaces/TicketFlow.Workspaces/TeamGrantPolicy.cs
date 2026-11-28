using TicketFlow.Access;
using TicketFlow.Core;

namespace TicketFlow.Workspaces;

/// <summary>
/// Keeps team membership changes within the actor's access-administration authority, using
/// <see cref="IAccessAdministrator.CheckCanConferAsync"/> and <see cref="IAccessAdministrator.CheckCanRevokeAsync"/> (standard grants
/// only, tenant authority for tenant grants, actor grants loaded once, no audit records):
/// <list type="bullet">
/// <item>Adding members confers every allow grant whose subject is the team, makes each added member's live allow grants with positive
/// <see cref="TeamInPrincipalTeamsCondition"/> polarity apply to the team's resources (intersected with the grant's scope), and lifts
/// live member deny grants with negative <see cref="TeamInPrincipalTeamsCondition"/> polarity; the actor must be able to confer or revoke
/// them accordingly.</item>
/// <item>Removing members (or deleting the team) stops live deny grants whose subject is the team from applying to them, lifts removed
/// members' live deny grants with positive <see cref="TeamInPrincipalTeamsCondition"/> polarity, and confers live member allow grants
/// with negative <see cref="TeamInPrincipalTeamsCondition"/> polarity on the team's resources (intersected with the grant's scope); the
/// actor needs the corresponding revoke and conferral authority.</item>
/// </list>
/// </summary>
internal sealed class TeamGrantPolicy(IAccessAdministrator administrator, IAccessGrantStore grants, TimeProvider time)
{
    private const int CheckBatch = 1024;

    public Task<IReadOnlyList<StoredAccessGrant>> TeamGrantsAsync(PrincipalRef actor, TeamId team, CancellationToken cancellationToken) =>
        grants.ListForSubjectsAsync(AccessPartition.From(actor.Scope), actor.Scope.WorkspaceId, [team], cancellationToken);

    public async Task<TicketFailure?> CheckMembershipChangeAsync(PrincipalRef actor, TeamId team, IReadOnlyCollection<UserId> added, IReadOnlyCollection<UserId> removed, CancellationToken cancellationToken)
    {
        if (added.Count == 0 && removed.Count == 0)
            return null;
        var teamGrantsTask = TeamGrantsAsync(actor, team, cancellationToken);
        var addedGrantsTask = added.Count > 0 ? MemberGrantsAsync(actor, added, cancellationToken) : null;
        var removedGrantsTask = removed.Count > 0 ? MemberGrantsAsync(actor, removed, cancellationToken) : null;
        if (addedGrantsTask is not null && removedGrantsTask is not null)
            await Task.WhenAll(teamGrantsTask, addedGrantsTask, removedGrantsTask).ConfigureAwait(false);
        else if (addedGrantsTask is not null)
            await Task.WhenAll(teamGrantsTask, addedGrantsTask).ConfigureAwait(false);
        else if (removedGrantsTask is not null)
            await Task.WhenAll(teamGrantsTask, removedGrantsTask).ConfigureAwait(false);
        else
            await teamGrantsTask.ConfigureAwait(false);
        var teamGrants = await teamGrantsTask.ConfigureAwait(false);
        if (addedGrantsTask is not null && await CheckAdditionsWithGrantsAsync(actor, team, added, teamGrants, await addedGrantsTask.ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is { } escalation)
            return escalation;
        if (removedGrantsTask is not null && await CheckRemovalsWithGrantsAsync(actor, team, teamGrants, await removedGrantsTask.ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is { } lifted)
            return lifted;
        return null;
    }

    public async Task<TicketFailure?> CheckAdditionsAsync(PrincipalRef actor, TeamId team, IReadOnlyCollection<UserId> added, CancellationToken cancellationToken)
    {
        if (added.Count == 0)
            return null;
        var teamGrantsTask = TeamGrantsAsync(actor, team, cancellationToken);
        var addedGrantsTask = MemberGrantsAsync(actor, added, cancellationToken);
        await Task.WhenAll(teamGrantsTask, addedGrantsTask).ConfigureAwait(false);
        return await CheckAdditionsWithGrantsAsync(actor, team, added, await teamGrantsTask.ConfigureAwait(false), await addedGrantsTask.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    private async Task<TicketFailure?> CheckAdditionsWithGrantsAsync(PrincipalRef actor, TeamId team, IReadOnlyCollection<UserId> added, IReadOnlyList<StoredAccessGrant> teamGrants, List<AccessGrant> memberGrants, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var conferrals = new List<GrantConferral>(teamGrants.Count);
        var revoked = new List<AccessGrant>();
        for (var i = 0; i < teamGrants.Count; i++)
            if (teamGrants[i].Grant.Effect == GrantEffect.Allow)
                conferrals.Add(new GrantConferral(teamGrants[i].Grant));
        for (var i = 0; i < memberGrants.Count; i++)
        {
            var grant = memberGrants[i];
            if (!Live(grant, now))
                continue;
            var polarity = PrincipalTeamsPolarity.Collect(grant.Condition);
            if (grant.Effect == GrantEffect.Allow && polarity.HasPositive && ConferralTarget(actor.Scope, team, grant.Scope) is { } target)
                conferrals.Add(new GrantConferral(grant, target));
            else if (grant.Effect == GrantEffect.Deny && polarity.HasNegative)
                revoked.Add(grant);
        }
        if (await CheckConferAsync(actor, conferrals, cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        if (await CheckRevokeAsync(actor, revoked, cancellationToken).ConfigureAwait(false) is { } liftRefused)
            return liftRefused;
        foreach (var member in added)
        {
            if (Refuse(await administrator.CheckCanConferTeamFederatedRolesAsync(actor, member, [team], cancellationToken).ConfigureAwait(false)) is { } federatedRefused)
                return federatedRefused;
            break;
        }
        return null;
    }

    private async Task<TicketFailure?> CheckRemovalsWithGrantsAsync(PrincipalRef actor, TeamId team, IReadOnlyList<StoredAccessGrant> teamGrants, List<AccessGrant> memberGrants, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var revoked = new List<AccessGrant>(teamGrants.Count);
        var conferrals = new List<GrantConferral>();
        for (var i = 0; i < teamGrants.Count; i++)
        {
            var grant = teamGrants[i].Grant;
            if (grant.Effect == GrantEffect.Deny && Live(grant, now))
                revoked.Add(grant);
        }
        for (var i = 0; i < memberGrants.Count; i++)
        {
            var grant = memberGrants[i];
            if (!Live(grant, now))
                continue;
            var polarity = PrincipalTeamsPolarity.Collect(grant.Condition);
            if (grant.Effect == GrantEffect.Deny && polarity.HasPositive)
                revoked.Add(grant);
            else if (grant.Effect == GrantEffect.Allow && polarity.HasNegative && ConferralTarget(actor.Scope, team, grant.Scope) is { } target)
                conferrals.Add(new GrantConferral(grant, target));
        }
        if (await CheckRevokeAsync(actor, revoked, cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        return await CheckConferAsync(actor, conferrals, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TicketFailure?> CheckDeleteAsync(PrincipalRef actor, TeamId team, IReadOnlyCollection<UserId> members, IReadOnlyList<StoredAccessGrant> teamGrants, CancellationToken cancellationToken)
    {
        var revoked = new List<AccessGrant>(teamGrants.Count);
        var conferrals = new List<GrantConferral>();
        for (var i = 0; i < teamGrants.Count; i++)
            revoked.Add(teamGrants[i].Grant);
        if (members.Count > 0)
        {
            var memberGrants = await MemberGrantsAsync(actor, members, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            for (var i = 0; i < memberGrants.Count; i++)
            {
                var grant = memberGrants[i];
                if (!Live(grant, now))
                    continue;
                var polarity = PrincipalTeamsPolarity.Collect(grant.Condition);
                if (grant.Effect == GrantEffect.Deny && polarity.HasPositive)
                    revoked.Add(grant);
                else if (grant.Effect == GrantEffect.Allow && polarity.HasNegative && ConferralTarget(actor.Scope, team, grant.Scope) is { } target)
                    conferrals.Add(new GrantConferral(grant, target));
            }
        }
        if (await CheckRevokeAsync(actor, revoked, cancellationToken).ConfigureAwait(false) is { } refused)
            return refused;
        return await CheckConferAsync(actor, conferrals, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TicketFailure?> CheckConferAsync(PrincipalRef actor, IReadOnlyCollection<GrantConferral> conferrals, CancellationToken cancellationToken)
    {
        foreach (var batch in conferrals.Chunk(CheckBatch))
            if (Refuse(await administrator.CheckCanConferAsync(actor, batch, cancellationToken).ConfigureAwait(false)) is { } refused)
                return refused;
        return null;
    }

    public async Task<TicketFailure?> CheckRevokeAsync(PrincipalRef actor, IReadOnlyCollection<AccessGrant> revoked, CancellationToken cancellationToken)
    {
        foreach (var batch in revoked.Chunk(CheckBatch))
            if (Refuse(await administrator.CheckCanRevokeAsync(actor, batch, cancellationToken).ConfigureAwait(false)) is { } refused)
                return refused;
        return null;
    }

    /// <summary>Revokes grants through the administrator (authorized and audited). Concurrently changed or removed grants are skipped.</summary>
    public Task RevokeAsync(PrincipalRef actor, IReadOnlyList<StoredAccessGrant> stored, CancellationToken cancellationToken)
    {
        if (stored.Count == 0)
            return Task.CompletedTask;
        var targets = new (GrantId Id, long ExpectedRevision)[stored.Count];
        for (var i = 0; i < stored.Count; i++)
            targets[i] = (stored[i].Grant.Id, stored[i].Revision);
        return administrator.RevokeGrantsAsync(actor, targets, cancellationToken);
    }

    public static TicketFailure? Refuse(AccessCheckResult result) => result switch
    {
        AccessCheckPassed => null,
        TicketFailure refused => new TicketFailure(TicketFailureKind.Forbidden, refused.Errors),
    };

    private async Task<List<AccessGrant>> MemberGrantsAsync(PrincipalRef actor, IReadOnlyCollection<UserId> members, CancellationToken cancellationToken)
    {
        var partition = AccessPartition.From(actor.Scope);
        var workspace = actor.Scope.WorkspaceId;
        if (members.Count <= AccessLimits.MaximumSubjectsPerQuery)
        {
            var subjects = new GrantSubject[members.Count];
            var i = 0;
            foreach (var member in members)
                subjects[i++] = member;
            var stored = await grants.ListForSubjectsAsync(partition, workspace, subjects, cancellationToken).ConfigureAwait(false);
            var single = new List<AccessGrant>(stored.Count);
            for (var j = 0; j < stored.Count; j++)
                single.Add(stored[j].Grant);
            return single;
        }
        var tasks = new List<Task<IReadOnlyList<StoredAccessGrant>>>();
        foreach (var batch in members.Chunk(AccessLimits.MaximumSubjectsPerQuery))
        {
            var subjects = new GrantSubject[batch.Length];
            for (var i = 0; i < batch.Length; i++)
                subjects[i] = batch[i];
            tasks.Add(grants.ListForSubjectsAsync(partition, workspace, subjects, cancellationToken));
        }
        var pages = await Task.WhenAll(tasks).ConfigureAwait(false);
        var total = 0;
        for (var i = 0; i < pages.Length; i++)
            total += pages[i].Count;
        var result = new List<AccessGrant>(total);
        for (var i = 0; i < pages.Length; i++)
        {
            var page = pages[i];
            for (var j = 0; j < page.Count; j++)
                result.Add(page[j].Grant);
        }
        return result;
    }

    private static bool Live(AccessGrant grant, DateTimeOffset now) => grant.ValidUntil is not { } until || until > now;

    private static AccessResource? ConferralTarget(TicketScope actorScope, TeamId team, GrantScope grantScope) => grantScope switch
    {
        InboxGrantScope inboxScope => new AccessResource(actorScope, team: team, inbox: inboxScope.Inbox),
        TeamGrantScope teamScope => teamScope.Team == team ? new AccessResource(actorScope, team: team) : null,
        WorkspaceGrantScope or TenantGrantScope => new AccessResource(actorScope, team: team),
    };

    private readonly record struct PrincipalTeamsPolarity(bool HasPositive, bool HasNegative)
    {
        public static PrincipalTeamsPolarity Collect(AccessCondition? condition, bool negated = false) => condition switch
        {
            null => default,
            TeamInPrincipalTeamsCondition => negated ? new(false, true) : new(true, false),
            NotCondition not => Collect(not.Operand, !negated),
            AndCondition and => Combine(and.Operands, negated),
            OrCondition or => Combine(or.Operands, negated),
            AssigneeIsSelfCondition or AttributeEqualsCondition or AttributeInCondition or HasLabelCondition or TimeWindowCondition => default,
        };

        private static PrincipalTeamsPolarity Combine(IReadOnlyList<AccessCondition> operands, bool negated)
        {
            var positive = false;
            var negative = false;
            for (var i = 0; i < operands.Count; i++)
            {
                var child = Collect(operands[i], negated);
                positive |= child.HasPositive;
                negative |= child.HasNegative;
                if (positive && negative)
                    break;
            }
            return new(positive, negative);
        }
    }
}

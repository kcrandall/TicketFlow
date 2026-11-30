using TicketFlow.Core;

namespace TicketFlow.Access;

/// <summary>A valid grant with its resolved role; <see cref="Role"/> is null when the role cannot be resolved.</summary>
internal sealed record ResolvedGrant(
    AccessGrant Grant,
    AccessRole? Role,
    IReadOnlySet<Permission>? EffectivePermissions = null,
    bool IsRoleStripped = false)
{
    public bool Includes(Permission permission) =>
        EffectivePermissions is not null
            ? EffectivePermissions.Contains(permission)
            : Role?.Includes(permission) == true;
}

/// <summary>Grants loaded once for one principal in one workspace scope at one instant.</summary>
internal sealed class AccessContext(PrincipalRef principal, TicketScope scope, DateTimeOffset now, IReadOnlyList<ResolvedGrant> grants)
{
    public PrincipalRef Principal { get; } = principal;
    public UserPrincipal? User { get; } = principal as UserPrincipal;
    public TicketScope Scope { get; } = scope;
    public DateTimeOffset Now { get; } = now;
    public IReadOnlyList<ResolvedGrant> Grants { get; } = grants;
}

/// <summary>Result of the core point evaluation. Standard and break-glass allows are kept apart so callers can tell when break-glass changed an outcome.</summary>
internal readonly struct PointResult(AccessDenialReason? denial, IReadOnlyList<ResolvedGrant> standardAllows, IReadOnlyList<ResolvedGrant> breakGlassAllows)
{
    public AccessDenialReason? Denial { get; } = denial;
    public IReadOnlyList<ResolvedGrant> StandardAllows { get; } = standardAllows;
    public IReadOnlyList<ResolvedGrant> BreakGlassAllows { get; } = breakGlassAllows;

    public bool Allowed => Denial is null;

    /// <summary>Allowed only because of a break-glass grant.</summary>
    public bool UsedBreakGlass => Allowed && StandardAllows.Count == 0;

    public static PointResult Deny(AccessDenialReason reason) => new(reason, [], []);
}

/// <summary>Allocation-free point evaluation result when callers do not need the matched grant lists.</summary>
internal readonly struct SimplePointResult(AccessDenialReason? denial, bool usedBreakGlass)
{
    public AccessDenialReason? Denial { get; } = denial;
    public bool Allowed => Denial is null;
    public bool UsedBreakGlass { get; } = usedBreakGlass;

    public static SimplePointResult Deny(AccessDenialReason reason) => new(reason, false);
}

/// <summary>How grant conditions evaluate resource-instance and schedule predicates.</summary>
internal enum ConditionEvaluationMode
{
    /// <summary>Concrete resource evaluation: all predicates evaluate against the resource and clock.</summary>
    Live = 0,

    /// <summary>
    /// Abstract administrative target (primary authorization gate): resource-instance predicates
    /// (<see cref="AssigneeIsSelfCondition"/> and <see cref="TeamInPrincipalTeamsCondition"/>) evaluate to
    /// <see langword="null"/> so conditional denies fail closed and negated allows cannot match, while
    /// <see cref="TimeWindowCondition"/> evaluates live against the current clock.
    /// </summary>
    ConservativeResources = 1,

    /// <summary>
    /// Anti-escalation, conferral and deny-lifting checks: resource-instance and schedule predicates
    /// (<see cref="AssigneeIsSelfCondition"/>, <see cref="TeamInPrincipalTeamsCondition"/> and <see cref="TimeWindowCondition"/>)
    /// evaluate to <see langword="null"/> so conditional denies fail closed and conditional allows cannot satisfy unconditional checks.
    /// </summary>
    ConservativeAll = 2,
}

/// <summary>
/// The shared decision core. Rules: the principal's scope must equal the resource scope; only valid grants for the principal's
/// subjects that are tenant-wide or name the workspace are considered; any applicable deny whose role includes the permission
/// (or whose role cannot be resolved) and whose condition is not false denies; otherwise an applicable allow whose role includes
/// the permission and whose condition is true allows.
/// </summary>
internal sealed class AccessEngine(
    IPermissionCatalog catalog,
    IAccessGrantStore grants,
    IAccessRoleStore roles,
    TimeProvider time,
    AccessControlOptions? options = null,
    IServiceAccountStore? serviceAccounts = null,
    IRoleFederationMappingStore? roleFederationMappings = null)
{
    private readonly AccessControlOptions options = options ?? new AccessControlOptions();

    public IPermissionCatalog Catalog { get; } = catalog;

    public AccessControlOptions Options => options;

    public DateTimeOffset Now => time.GetUtcNow();

    public async ValueTask<(AccessDenialReason? Denial, StoredServiceAccount? ServiceAccount)> CheckServiceAccountAsync(
        PrincipalRef principal,
        TicketScope scope,
        AccessResource? resource,
        CancellationToken cancellationToken)
    {
        if (principal is not ApiClientPrincipal client || serviceAccounts is null)
            return (null, null);

        var stored = await serviceAccounts.FindAsync(AccessPartition.From(scope), client.ClientId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return (null, null);

        if (!stored.IsEnabled)
            return (AccessDenialReason.ServiceAccountDisabled, stored);

        var withinScope = resource is not null
            ? stored.Account.AppliesTo(resource)
            : stored.Account.AppliesTo(scope);
        return withinScope ? (null, stored) : (AccessDenialReason.ScopeMismatch, stored);
    }

    public async ValueTask<(AccessDenialReason? Denial, StoredServiceAccount? ServiceAccount)> CheckServiceAccountForGrantScopeAsync(
        PrincipalRef principal,
        TicketScope scope,
        GrantScope targetGrantScope,
        CancellationToken cancellationToken)
    {
        if (principal is not ApiClientPrincipal client || serviceAccounts is null)
            return (null, null);

        var partition = AccessPartition.From(scope);
        var stored = await serviceAccounts.FindAsync(partition, client.ClientId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return (null, null);

        if (!stored.IsEnabled)
            return (AccessDenialReason.ServiceAccountDisabled, stored);

        if (stored.Account.Partition != partition || !ScopeContains(stored.Account.Scope, targetGrantScope))
            return (AccessDenialReason.ScopeMismatch, stored);

        return (null, stored);
    }

    /// <summary>
    /// True unless <paramref name="grant"/> names a registered service account (API client subject) whose own resource ceiling does not
    /// contain the grant's scope: a grant can never reach further than the service account it is for.
    /// </summary>
    public async ValueTask<bool> GrantFitsSubjectServiceAccountAsync(AccessGrant grant, CancellationToken cancellationToken)
    {
        if (grant.Subject.Value is not ApiClientId client || serviceAccounts is null)
            return true;
        var stored = await serviceAccounts.FindAsync(grant.Partition, client, cancellationToken).ConfigureAwait(false);
        return stored is null || (stored.Account.Partition == grant.Partition && ScopeContains(stored.Account.Scope, grant.Scope));
    }

    public static bool ScopeContains(GrantScope container, GrantScope candidate) => container switch
    {
        TenantGrantScope => true,
        WorkspaceGrantScope ws => candidate switch
        {
            WorkspaceGrantScope c => c.Workspace == ws.Workspace,
            TeamGrantScope c => c.Workspace == ws.Workspace,
            InboxGrantScope c => c.Workspace == ws.Workspace,
            TenantGrantScope => false,
        },
        TeamGrantScope team => candidate is TeamGrantScope c && c.Workspace == team.Workspace && c.Team == team.Team,
        InboxGrantScope inbox => candidate is InboxGrantScope c && c.Workspace == inbox.Workspace && c.Inbox == inbox.Inbox,
    };

    internal static readonly Permission StaffIdentityManage = new("staff-identity:manage");

    public static bool IsAdministrativePermission(Permission permission) =>
        permission == AccessPermissions.AccessManage
        || permission == AccessPermissions.AccessManageTenant
        || permission == AccessPermissions.AccessBreakGlass
        || permission == StaffIdentityManage;

    public static bool RequiresTenantAllowOnly(Permission permission) =>
        permission == AccessPermissions.AccessManageTenant;

    public AccessDenialReason? Precheck(PrincipalRef principal, Permission permission, TicketScope scope) =>
        Precheck(principal, Catalog.Contains(permission), scope);

    public static AccessDenialReason? Precheck(PrincipalRef principal, bool knownPermission, TicketScope scope)
    {
        if (!knownPermission)
            return AccessDenialReason.UnknownPermission;
        if (principal is not (UserPrincipal or ApiClientPrincipal))
            return AccessDenialReason.UnsupportedPrincipal;
        return principal.Scope == scope ? null : AccessDenialReason.ScopeMismatch;
    }

    public static IReadOnlyList<GrantSubject>? Subjects(PrincipalRef principal) => principal switch
    {
        UserPrincipal user => BuildUserSubjects(user),
        ApiClientPrincipal client => [(GrantSubject)client.ClientId],
        AutomationPrincipal => null,
        SystemPrincipal => null,
    };

    private static GrantSubject[] BuildUserSubjects(UserPrincipal user)
    {
        var result = new GrantSubject[user.Teams.Count + 1];
        result[0] = user.UserId;
        var index = 1;
        foreach (var team in user.Teams)
            result[index++] = team;
        return result;
    }

    private static bool SubjectMatches(PrincipalRef principal, GrantSubject subject) => principal switch
    {
        UserPrincipal user => subject switch
        {
            UserId id => id == user.UserId,
            TeamId team => user.Teams.Contains(team),
            ApiClientId => false,
        },
        ApiClientPrincipal client => subject switch
        {
            ApiClientId id => id == client.ClientId,
            UserId => false,
            TeamId => false,
        },
        AutomationPrincipal => false,
        SystemPrincipal => false,
    };

    public async Task<AccessContext> LoadAsync(PrincipalRef principal, TicketScope scope, CancellationToken cancellationToken, bool forAdministration = false)
    {
        var subjects = Subjects(principal) ?? throw new InvalidOperationException("The principal cannot hold grants.");
        var now = time.GetUtcNow();
        var partition = AccessPartition.From(scope);
        var stored = forAdministration
            ? await grants.ListAllForSubjectsAsync(partition, subjects, cancellationToken).ConfigureAwait(false)
            : await grants.ListForSubjectsAsync(partition, scope.WorkspaceId, subjects, cancellationToken).ConfigureAwait(false);
        var ignoreLocalAllows = options.RoleFederation.Mode == RoleFederationMode.FederatedOnly;
        var preserveLocalAdminOnly = ignoreLocalAllows && !options.RoleFederation.AllowAdministrativeRoles;
        var valid = new List<AccessGrant>(stored.Count);
        RoleId? singleCustomRole = null;
        var multipleCustomRoles = false;
        Dictionary<WorkspaceId, HashSet<RoleId>>? foreignCustomRolesToResolve = null;
        for (var i = 0; i < stored.Count; i++)
        {
            var grant = stored[i].Grant;
            var isForeignWorkspace = grant.Workspace is { } workspace && workspace != scope.WorkspaceId;
            // A store returning grants outside the requested partition, workspace (when workspace-scoped) or subjects violates its contract; fail closed.
            if (grant.Partition != partition || (!forAdministration && isForeignWorkspace) || !SubjectMatches(principal, grant.Subject))
                throw new InvalidOperationException("The grant store returned a grant outside the requested scope or subjects.");
            if (!grant.IsValidAt(now))
                continue;
            if (isForeignWorkspace)
            {
                // Cross-workspace grants are only retained for administrative tenant-scope deny containment; foreign Allows never apply.
                if (grant.Effect != GrantEffect.Deny)
                    continue;
                valid.Add(grant);
                if (!BuiltInRoles.IsBuiltIn(grant.Role))
                {
                    foreignCustomRolesToResolve ??= [];
                    var foreignWorkspace = grant.Workspace!.Value;
                    if (!foreignCustomRolesToResolve.TryGetValue(foreignWorkspace, out var roleIds))
                        foreignCustomRolesToResolve[foreignWorkspace] = roleIds = [];
                    roleIds.Add(grant.Role);
                }
                continue;
            }
            if (ignoreLocalAllows && grant.Effect == GrantEffect.Allow && grant.Kind != GrantKind.BreakGlass && !preserveLocalAdminOnly)
                continue;
            valid.Add(grant);
            if (!multipleCustomRoles && grant.Scope is not TenantGrantScope && !BuiltInRoles.IsBuiltIn(grant.Role))
            {
                if (singleCustomRole is null)
                    singleCustomRole = grant.Role;
                else if (singleCustomRole.Value != grant.Role)
                    multipleCustomRoles = true;
            }
        }

        // Custom roles are resolved with one store round trip per load. Tenant grants never resolve custom roles.
        AccessRole? resolvedSingleCustom = null;
        Dictionary<RoleId, AccessRole>? custom = null;
        if (multipleCustomRoles)
        {
            var list = await roles.ListAsync(scope, cancellationToken).ConfigureAwait(false);
            custom = new Dictionary<RoleId, AccessRole>(list.Count);
            for (var i = 0; i < list.Count; i++)
                custom[list[i].Role.Id] = list[i].Role;
        }
        else if (singleCustomRole is { } roleId)
            resolvedSingleCustom = (await roles.GetAsync(scope, roleId, cancellationToken).ConfigureAwait(false))?.Role;

        // Custom roles referenced by cross-workspace Deny grants are resolved in their own workspace so permissions match accurately;
        // missing custom roles remain null and fail closed during Deny evaluation.
        Dictionary<(WorkspaceId, RoleId), AccessRole>? foreignCustom = null;
        if (foreignCustomRolesToResolve is not null)
        {
            foreignCustom = [];
            foreach (var (foreignWorkspace, roleIds) in foreignCustomRolesToResolve)
            {
                var foreignScope = partition.InWorkspace(foreignWorkspace);
                if (roleIds.Count == 1)
                {
                    foreach (var foreignRoleId in roleIds)
                        if ((await roles.GetAsync(foreignScope, foreignRoleId, cancellationToken).ConfigureAwait(false))?.Role is { } foreignRole)
                            foreignCustom[(foreignWorkspace, foreignRoleId)] = foreignRole;
                }
                else
                {
                    var list = await roles.ListAsync(foreignScope, cancellationToken).ConfigureAwait(false);
                    for (var i = 0; i < list.Count; i++)
                        foreignCustom[(foreignWorkspace, list[i].Role.Id)] = list[i].Role;
                }
            }
        }

        var resolved = new List<ResolvedGrant>(valid.Count);
        for (var i = 0; i < valid.Count; i++)
        {
            var grant = valid[i];
            AccessRole? role;
            if (BuiltInRoles.Find(grant.Role) is { } builtIn)
                role = builtIn;
            else if (grant.Scope is TenantGrantScope)
                role = null;
            else if (grant.Workspace is { } grantWorkspace && grantWorkspace != scope.WorkspaceId)
                role = foreignCustom?.GetValueOrDefault((grantWorkspace, grant.Role));
            else
                role = custom is not null
                    ? custom.GetValueOrDefault(grant.Role)
                    : resolvedSingleCustom is not null && resolvedSingleCustom.Id == grant.Role ? resolvedSingleCustom : null;
            if (preserveLocalAdminOnly && grant.Effect == GrantEffect.Allow && grant.Kind != GrantKind.BreakGlass)
            {
                if (role is null)
                    continue;
                HashSet<Permission>? adminPermissions = null;
                if (role.Includes(AccessPermissions.AccessManage) && Catalog.Contains(AccessPermissions.AccessManage))
                    (adminPermissions ??= []).Add(AccessPermissions.AccessManage);
                if (role.Includes(AccessPermissions.AccessManageTenant) && Catalog.Contains(AccessPermissions.AccessManageTenant))
                    (adminPermissions ??= []).Add(AccessPermissions.AccessManageTenant);
                if (role.Includes(AccessPermissions.AccessBreakGlass) && Catalog.Contains(AccessPermissions.AccessBreakGlass))
                    (adminPermissions ??= []).Add(AccessPermissions.AccessBreakGlass);
                if (role.Includes(StaffIdentityManage) && Catalog.Contains(StaffIdentityManage))
                    (adminPermissions ??= []).Add(StaffIdentityManage);
                if (adminPermissions is null)
                    continue;
                resolved.Add(new(grant, role, adminPermissions, IsRoleStripped: true));
                continue;
            }
            resolved.Add(new(grant, role));
        }

        if (options.RoleFederation.Mode != RoleFederationMode.Disabled)
        {
            var federated = await RoleFederationSupport.ResolveFederatedGrantsAsync(
                principal,
                scope,
                options.RoleFederation,
                roleFederationMappings,
                roles,
                Catalog,
                custom,
                cancellationToken).ConfigureAwait(false);
            if (federated.Count > 0)
                resolved.AddRange(federated);
        }

        return new(principal, scope, now, resolved);
    }

    /// <remarks>With <c>tenantAllowsOnly</c>, only allow grants whose own scope is tenant-wide count (tenant administration authority); denies of every scope still apply.</remarks>
    public static PointResult Evaluate(
        AccessContext context,
        Permission permission,
        AccessResource resource,
        bool includeBreakGlass,
        bool tenantAllowsOnly = false,
        ConditionEvaluationMode conditionMode = ConditionEvaluationMode.Live)
    {
        if (resource.Scope != context.Scope)
            return PointResult.Deny(AccessDenialReason.ScopeMismatch);
        var effectiveTenantOnly = tenantAllowsOnly || RequiresTenantAllowOnly(permission);
        List<ResolvedGrant>? standard = null;
        List<ResolvedGrant>? breakGlass = null;
        var grants = context.Grants;
        for (var i = 0; i < grants.Count; i++)
        {
            var candidate = grants[i];
            var grant = candidate.Grant;
            if (!includeBreakGlass && grant.Kind == GrantKind.BreakGlass)
                continue;
            switch (grant.Effect)
            {
                case GrantEffect.Deny:
                    if (!ScopeMatchesDeny(grant.Scope, resource, effectiveTenantOnly, conditionMode))
                        break;
                    if ((candidate.Role is null || candidate.Includes(permission)) && Evaluate(grant.Condition, context, resource, conditionMode) != false)
                        return PointResult.Deny(AccessDenialReason.ExplicitDeny);
                    break;
                case GrantEffect.Allow:
                    if (effectiveTenantOnly && grant.Scope is not TenantGrantScope)
                        break;
                    if (!ScopeMatches(grant.Scope, resource))
                        break;
                    if (candidate.Includes(permission) && Evaluate(grant.Condition, context, resource, conditionMode) == true)
                    {
                        if (grant.Kind == GrantKind.BreakGlass)
                            (breakGlass ??= []).Add(candidate);
                        else
                            (standard ??= []).Add(candidate);
                    }
                    break;
            }
        }
        if (standard is null && breakGlass is null)
            return PointResult.Deny(AccessDenialReason.NoMatchingGrant);
        return new(null, (IReadOnlyList<ResolvedGrant>?)standard ?? [], (IReadOnlyList<ResolvedGrant>?)breakGlass ?? []);
    }

    /// <summary>Allocation-free variant of point evaluation for callers that only need Allowed/Denial/UsedBreakGlass.</summary>
    public static SimplePointResult EvaluateSimple(
        AccessContext context,
        Permission permission,
        AccessResource resource,
        bool includeBreakGlass,
        bool tenantAllowsOnly = false,
        ConditionEvaluationMode conditionMode = ConditionEvaluationMode.Live)
    {
        if (resource.Scope != context.Scope)
            return SimplePointResult.Deny(AccessDenialReason.ScopeMismatch);
        var effectiveTenantOnly = tenantAllowsOnly || RequiresTenantAllowOnly(permission);
        var hasStandard = false;
        var hasBreakGlass = false;
        var grants = context.Grants;
        for (var i = 0; i < grants.Count; i++)
        {
            var candidate = grants[i];
            var grant = candidate.Grant;
            if (!includeBreakGlass && grant.Kind == GrantKind.BreakGlass)
                continue;
            switch (grant.Effect)
            {
                case GrantEffect.Deny:
                    if (!ScopeMatchesDeny(grant.Scope, resource, effectiveTenantOnly, conditionMode))
                        break;
                    if ((candidate.Role is null || candidate.Includes(permission)) && Evaluate(grant.Condition, context, resource, conditionMode) != false)
                        return SimplePointResult.Deny(AccessDenialReason.ExplicitDeny);
                    break;
                case GrantEffect.Allow:
                    if (effectiveTenantOnly && grant.Scope is not TenantGrantScope)
                        break;
                    if (!ScopeMatches(grant.Scope, resource))
                        break;
                    if (grant.Kind == GrantKind.BreakGlass)
                    {
                        if (!hasBreakGlass && !hasStandard && candidate.Includes(permission) && Evaluate(grant.Condition, context, resource, conditionMode) == true)
                            hasBreakGlass = true;
                    }
                    else if (!hasStandard && candidate.Includes(permission) && Evaluate(grant.Condition, context, resource, conditionMode) == true)
                        hasStandard = true;
                    break;
            }
        }
        if (!hasStandard && !hasBreakGlass)
            return SimplePointResult.Deny(AccessDenialReason.NoMatchingGrant);
        return new(null, !hasStandard);
    }

    public static bool ScopeMatches(GrantScope scope, AccessResource resource) => scope switch
    {
        TenantGrantScope => true,
        WorkspaceGrantScope workspace => workspace.Workspace == resource.Scope.WorkspaceId,
        TeamGrantScope team => team.Workspace == resource.Scope.WorkspaceId && resource.TeamId == team.Team,
        InboxGrantScope inbox => inbox.Workspace == resource.Scope.WorkspaceId && resource.InboxId == inbox.Inbox,
    };

    /// <summary>
    /// Scope matching for <see cref="GrantEffect.Deny"/> grants. Under <see cref="ConditionEvaluationMode.Live"/>, only denies covering
    /// the concrete resource match. On abstract administrative targets (<see cref="ConditionEvaluationMode.ConservativeResources"/> or
    /// <see cref="ConditionEvaluationMode.ConservativeAll"/>), any deny strictly contained by the target scope also matches: any team or
    /// inbox deny in the workspace blocks workspace-level targets, and any workspace, team or inbox deny in the partition blocks
    /// tenant-wide targets.
    /// </summary>
    public static bool ScopeMatchesDeny(GrantScope scope, AccessResource resource, bool tenantAllowsOnly, ConditionEvaluationMode conditionMode)
    {
        if (conditionMode == ConditionEvaluationMode.Live)
            return ScopeMatches(scope, resource);
        if (tenantAllowsOnly)
            return true;
        return scope switch
        {
            TenantGrantScope => true,
            WorkspaceGrantScope workspace => workspace.Workspace == resource.Scope.WorkspaceId,
            TeamGrantScope team => team.Workspace == resource.Scope.WorkspaceId
                && (resource.TeamId is null || resource.TeamId == team.Team),
            InboxGrantScope inbox => inbox.Workspace == resource.Scope.WorkspaceId
                && (resource.InboxId is null || resource.InboxId == inbox.Inbox),
        };
    }

    /// <summary>
    /// Kleene evaluation of a grant condition; <see langword="null"/> means unknown. Under
    /// <see cref="ConditionEvaluationMode.ConservativeResources"/> (abstract administrative targets), resource-instance predicates
    /// (<see cref="AssigneeIsSelfCondition"/> and <see cref="TeamInPrincipalTeamsCondition"/>) evaluate to <see langword="null"/> so
    /// conditional denies fail closed and negated allows cannot match, while <see cref="TimeWindowCondition"/> evaluates live. Under
    /// <see cref="ConditionEvaluationMode.ConservativeAll"/>, <see cref="TimeWindowCondition"/> also evaluates to <see langword="null"/>.
    /// </summary>
    public static bool? Evaluate(AccessCondition? condition, AccessContext context, AccessResource resource, ConditionEvaluationMode conditionMode = ConditionEvaluationMode.Live) => condition switch
    {
        null => true,
        AndCondition and => EvaluateAnd(and.Operands, context, resource, conditionMode),
        OrCondition or => EvaluateOr(or.Operands, context, resource, conditionMode),
        NotCondition not => !Evaluate(not.Operand, context, resource, conditionMode),
        AssigneeIsSelfCondition => conditionMode != ConditionEvaluationMode.Live ? null : context.User is { } user ? resource.AssigneeId == user.UserId : null,
        TeamInPrincipalTeamsCondition => conditionMode != ConditionEvaluationMode.Live ? null : context.User is { } user ? resource.TeamId is { } team && user.Teams.Contains(team) : null,
        AttributeEqualsCondition equals => resource.Attributes.TryGetValue(equals.Key, out var value) ? string.Equals(value, equals.Value, global::System.StringComparison.Ordinal) : null,
        AttributeInCondition @in => resource.Attributes.TryGetValue(@in.Key, out var value) ? @in.ContainsValue(value) : null,
        HasLabelCondition label => resource.Labels?.Contains(label.Label),
        TimeWindowCondition window => conditionMode == ConditionEvaluationMode.ConservativeAll ? null : window.Contains(context.Now),
    };

    private static bool? EvaluateAnd(IReadOnlyList<AccessCondition> operands, AccessContext context, AccessResource resource, ConditionEvaluationMode conditionMode)
    {
        var unknown = false;
        for (var i = 0; i < operands.Count; i++)
        {
            var value = Evaluate(operands[i], context, resource, conditionMode);
            if (value == false)
                return false;
            unknown |= value is null;
        }
        return unknown ? null : true;
    }

    private static bool? EvaluateOr(IReadOnlyList<AccessCondition> operands, AccessContext context, AccessResource resource, ConditionEvaluationMode conditionMode)
    {
        var unknown = false;
        for (var i = 0; i < operands.Count; i++)
        {
            var value = Evaluate(operands[i], context, resource, conditionMode);
            if (value == true)
                return true;
            unknown |= value is null;
        }
        return unknown ? null : false;
    }

    public static WorkspaceId? WorkspaceOf(GrantScope scope) => scope switch
    {
        TenantGrantScope => null,
        WorkspaceGrantScope workspace => workspace.Workspace,
        TeamGrantScope team => team.Workspace,
        InboxGrantScope inbox => inbox.Workspace,
    };

    /// <summary>The resource a grant change targets, used to authorize the actor.</summary>
    public static AccessResource Target(TicketScope actorScope, GrantScope scope) => scope switch
    {
        TenantGrantScope => new(actorScope),
        WorkspaceGrantScope => new(actorScope),
        TeamGrantScope team => new(actorScope, team: team.Team),
        InboxGrantScope inbox => new(actorScope, inbox: inbox.Inbox),
    };

    public static AccessAuditEvent AuditEvent(
        DateTimeOffset now,
        PrincipalRef actor,
        AccessAuditKind kind,
        AccessAuditOutcome outcome,
        Permission? permission = null,
        AccessResource? resource = null,
        GrantId? grant = null,
        RoleId? role = null,
        FieldPath? field = null,
        bool usedBreakGlass = false,
        AccessDenialReason? denialReason = null,
        string? justification = null) =>
        new(Guid.CreateVersion7(now), now, actor.Scope, kind, outcome, AccessActor.From(actor), permission is { IsInitialized: true } ? permission : null,
            resource?.ResourceId, resource?.TeamId, resource?.InboxId, grant, role, field, usedBreakGlass, denialReason, justification);
}

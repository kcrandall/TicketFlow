using Microsoft.Extensions.Options;
using TicketFlow.Core;

namespace TicketFlow.Access;

/// <summary>
/// Default <see cref="IAccessQueryPlanner"/>. The plan is <c>scope ∧ (allow₁ ∨ … ∨ allowₙ) ∧ ¬deny₁ ∧ … ∧ ¬denyₘ</c> where each term is
/// the grant's scope predicate conjoined with its condition. Self and team references are bound to the principal and time windows
/// and validity are evaluated once at plan time, so the filter equals point checks at the planning instant.
/// </summary>
public sealed class AccessQueryPlanner : IAccessQueryPlanner
{
    private readonly AccessEngine engine;
    private readonly IAccessAuditSink audit;

    public AccessQueryPlanner(
        IPermissionCatalog catalog,
        IAccessGrantStore grants,
        IAccessRoleStore roles,
        IAccessAuditSink audit,
        TimeProvider time,
        IOptions<AccessControlOptions>? options = null,
        IServiceAccountStore? serviceAccounts = null,
        IRoleFederationMappingStore? roleFederationMappings = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(time);
        var resolvedOptions = options?.Value;
        resolvedOptions?.Validate();
        engine = new(catalog, grants, roles, time, resolvedOptions, serviceAccounts, roleFederationMappings);
        this.audit = audit ?? throw new ArgumentNullException(nameof(audit));
    }

    public async Task<AccessFilter> PlanAsync(AccessQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var permission = query.Permission;
        var definition = engine.Catalog.Find(permission);
        var sensitive = definition?.IsSensitive == true;
        if (AccessEngine.Precheck(query.Principal, definition is not null, query.Scope) is { } reason)
        {
            if (sensitive)
                await RecordAsync(query, DenyAllFilter.Instance, false, reason, engine.Now, cancellationToken).ConfigureAwait(false);
            return DenyAllFilter.Instance;
        }

        var (serviceAccountDenial, serviceAccount) = await engine.CheckServiceAccountAsync(query.Principal, query.Scope, resource: null, cancellationToken).ConfigureAwait(false);
        if (serviceAccountDenial is { } saReason)
        {
            if (sensitive)
                await RecordAsync(query, DenyAllFilter.Instance, false, saReason, engine.Now, cancellationToken).ConfigureAwait(false);
            return DenyAllFilter.Instance;
        }

        var context = await engine.LoadAsync(query.Principal, query.Scope, cancellationToken, forAdministration: AccessEngine.RequiresTenantAllowOnly(permission)).ConfigureAwait(false);
        return await PlanAsync(query, context, serviceAccount, sensitive, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Plans every permission against one grant snapshot (one store load instead of one per permission).</summary>
    public async Task<IReadOnlySet<Permission>> HeldAnywhereAsync(PrincipalRef principal, TicketScope scope, IEnumerable<Permission> permissions, CancellationToken cancellationToken = default)
    {
        var loaded = AccessDecisionContexts.Validate(principal, scope, permissions);
        var anyTenantAllowsOnly = false;
        foreach (var permission in loaded)
            if (AccessEngine.RequiresTenantAllowOnly(permission))
            {
                anyTenantAllowsOnly = true;
                break;
            }
        var held = new HashSet<Permission>();
        AccessContext? context = null;
        var serviceAccountChecked = false;
        AccessDenialReason? serviceAccountDenial = null;
        StoredServiceAccount? serviceAccount = null;
        foreach (var permission in loaded)
        {
            var query = new AccessQuery(principal, permission, scope);
            var definition = engine.Catalog.Find(permission);
            var sensitive = definition?.IsSensitive == true;
            if (AccessEngine.Precheck(principal, definition is not null, scope) is { } reason)
            {
                if (sensitive)
                    await RecordAsync(query, DenyAllFilter.Instance, false, reason, engine.Now, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (!serviceAccountChecked)
            {
                (serviceAccountDenial, serviceAccount) = await engine.CheckServiceAccountAsync(principal, scope, resource: null, cancellationToken).ConfigureAwait(false);
                serviceAccountChecked = true;
            }
            if (serviceAccountDenial is { } saReason)
            {
                if (sensitive)
                    await RecordAsync(query, DenyAllFilter.Instance, false, saReason, engine.Now, cancellationToken).ConfigureAwait(false);
                continue;
            }
            context ??= await engine.LoadAsync(principal, scope, cancellationToken, forAdministration: anyTenantAllowsOnly).ConfigureAwait(false);
            if (CanMatchAnyResource(await PlanAsync(query, context, serviceAccount, sensitive, cancellationToken).ConfigureAwait(false)))
                held.Add(permission);
        }
        return held;
    }

    private async Task<AccessFilter> PlanAsync(AccessQuery query, AccessContext context, StoredServiceAccount? serviceAccount, bool sensitive, CancellationToken cancellationToken)
    {
        var permission = query.Permission;
        var isAdmin = AccessEngine.IsAdministrativePermission(permission);
        var includeBreakGlass = !isAdmin;
        var tenantAllowsOnly = AccessEngine.RequiresTenantAllowOnly(permission);
        var conditionMode = isAdmin ? ConditionEvaluationMode.ConservativeResources : ConditionEvaluationMode.Live;
        if (tenantAllowsOnly && serviceAccount is not null && !AccessEngine.ScopeContains(serviceAccount.Account.Scope, TenantGrantScope.Instance))
        {
            if (sensitive)
                await RecordAsync(query, DenyAllFilter.Instance, false, AccessDenialReason.ScopeMismatch, context.Now, cancellationToken).ConfigureAwait(false);
            return DenyAllFilter.Instance;
        }
        var allows = new List<AccessFilter>();
        var denies = new List<AccessFilter>();
        var usedBreakGlass = false;
        foreach (var candidate in context.Grants)
        {
            var grant = candidate.Grant;
            if (!includeBreakGlass && grant.Kind == GrantKind.BreakGlass)
                continue;
            // Grant conditions are bounded (≤ 64 nodes), so individual terms cannot exceed the filter limit.
            switch (grant.Effect)
            {
                case GrantEffect.Deny:
                    if (!tenantAllowsOnly && grant.Workspace is { } grantWorkspace && grantWorkspace != query.Scope.WorkspaceId)
                        break;
                    if (candidate.Role is null || candidate.Includes(permission))
                    {
                        var denyScope = tenantAllowsOnly ? AllowAllFilter.Instance : ScopeTerm(grant.Scope);
                        denies.Add(AccessFilters.Not(AccessFilters.And(denyScope, Translate(grant.Condition, context, conditionMode))));
                    }
                    break;
                case GrantEffect.Allow:
                    if (tenantAllowsOnly && grant.Scope is not TenantGrantScope)
                        break;
                    if (!candidate.Includes(permission))
                        break;
                    var term = AccessFilters.And(ScopeTerm(grant.Scope), Translate(grant.Condition, context, conditionMode));
                    // Allow terms sit in a positive position under the root conjunction, so an unknown term can never make a row
                    // true and is dropped like false. Deny terms keep unknown: ¬unknown must stay unknown (fail closed).
                    if (!CanMatchAnyResource(term))
                        break;
                    allows.Add(term);
                    usedBreakGlass |= grant.Kind == GrantKind.BreakGlass;
                    break;
            }
        }

        AccessFilter filter;
        try
        {
            var serviceAccountTerm = serviceAccount is not null ? ScopeTerm(serviceAccount.Account.Scope) : AllowAllFilter.Instance;
            filter = AccessFilters.And([new ScopeFilter(query.Scope), serviceAccountTerm, AccessFilters.Or(allows), .. denies]);
        }
        catch (AccessFilterLimitExceededException)
        {
            // Fail closed: an oversized plan is never truncated or weakened. Always audited.
            await RecordAsync(query, DenyAllFilter.Instance, false, AccessDenialReason.FilterLimitExceeded, context.Now, cancellationToken).ConfigureAwait(false);
            return DenyAllFilter.Instance;
        }
        if (!CanMatchAnyResource(filter))
            filter = DenyAllFilter.Instance;
        if (filter is DenyAllFilter)
            usedBreakGlass = false;
        if (sensitive || usedBreakGlass)
            await RecordAsync(query, filter, usedBreakGlass, filter is DenyAllFilter ? AccessDenialReason.NoMatchingGrant : null, context.Now, cancellationToken).ConfigureAwait(false);
        return filter;
    }

    private static AccessFilter ScopeTerm(GrantScope scope) => scope switch
    {
        TenantGrantScope => AllowAllFilter.Instance,
        WorkspaceGrantScope => AllowAllFilter.Instance,
        TeamGrantScope team => new TeamInFilter([team.Team]),
        InboxGrantScope inbox => new InboxInFilter([inbox.Inbox]),
    };

    private static AccessFilter Translate(AccessCondition? condition, AccessContext context, ConditionEvaluationMode conditionMode) => condition switch
    {
        null => AllowAllFilter.Instance,
        AndCondition and => AccessFilters.And(TranslateAll(and.Operands, context, conditionMode)),
        OrCondition or => AccessFilters.Or(TranslateAll(or.Operands, context, conditionMode)),
        NotCondition not => AccessFilters.Not(Translate(not.Operand, context, conditionMode)),
        AssigneeIsSelfCondition => conditionMode != ConditionEvaluationMode.Live
            ? UnknownFilter.Instance
            : context.User is { } user ? new AssigneeIsFilter(user.UserId) : UnknownFilter.Instance,
        TeamInPrincipalTeamsCondition => conditionMode != ConditionEvaluationMode.Live
            ? UnknownFilter.Instance
            : context.User is { } user
                ? user.Teams.Count == 0 ? DenyAllFilter.Instance : new TeamInFilter(user.Teams)
                : UnknownFilter.Instance,
        AttributeEqualsCondition equals => new AttributeEqualsFilter(equals.Key, equals.Value),
        AttributeInCondition @in => new AttributeInFilter(@in.Key, @in.Values),
        HasLabelCondition label => new HasLabelFilter(label.Label),
        TimeWindowCondition window => conditionMode == ConditionEvaluationMode.ConservativeAll
            ? UnknownFilter.Instance
            : window.Contains(context.Now) ? AllowAllFilter.Instance : DenyAllFilter.Instance,
    };

    private static AccessFilter[] TranslateAll(IReadOnlyList<AccessCondition> operands, AccessContext context, ConditionEvaluationMode conditionMode)
    {
        var result = new AccessFilter[operands.Count];
        for (var i = 0; i < operands.Count; i++)
            result[i] = Translate(operands[i], context, conditionMode);
        return result;
    }

    private static bool CanMatchAnyResource(AccessFilter filter) => KleeneRange(filter).CanBeTrue;

    /// <summary>Conservative static Kleene bounds: whether <paramref name="filter"/> can ever evaluate to true or false.</summary>
    private static (bool CanBeTrue, bool CanBeFalse) KleeneRange(AccessFilter filter) => filter switch
    {
        AllowAllFilter => (true, false),
        DenyAllFilter => (false, true),
        UnknownFilter => (false, false),
        NotFilter not => NegateRange(KleeneRange(not.Operand)),
        AndFilter and => AndRange(and.Operands),
        OrFilter or => OrRange(or.Operands),
        TeamInFilter team => (team.Teams.Count > 0, true),
        InboxInFilter inbox => (inbox.Inboxes.Count > 0, true),
        _ => (true, true),
    };

    private static (bool CanBeTrue, bool CanBeFalse) NegateRange((bool CanBeTrue, bool CanBeFalse) range) =>
        (range.CanBeFalse, range.CanBeTrue);

    private static (bool CanBeTrue, bool CanBeFalse) AndRange(IReadOnlyList<AccessFilter> operands)
    {
        var canBeTrue = true;
        var canBeFalse = false;
        for (var i = 0; i < operands.Count; i++)
        {
            var range = KleeneRange(operands[i]);
            canBeTrue &= range.CanBeTrue;
            canBeFalse |= range.CanBeFalse;
        }
        return (canBeTrue, canBeFalse);
    }

    private static (bool CanBeTrue, bool CanBeFalse) OrRange(IReadOnlyList<AccessFilter> operands)
    {
        var canBeTrue = false;
        var canBeFalse = true;
        for (var i = 0; i < operands.Count; i++)
        {
            var range = KleeneRange(operands[i]);
            canBeTrue |= range.CanBeTrue;
            canBeFalse &= range.CanBeFalse;
        }
        return (canBeTrue, canBeFalse);
    }

    private Task RecordAsync(AccessQuery query, AccessFilter filter, bool usedBreakGlass, AccessDenialReason? reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        audit.RecordAsync(AccessEngine.AuditEvent(now, query.Principal, AccessAuditKind.FilterPlanned,
            filter is DenyAllFilter ? AccessAuditOutcome.Denied : AccessAuditOutcome.Allowed, query.Permission, usedBreakGlass: usedBreakGlass, denialReason: reason), cancellationToken);
}

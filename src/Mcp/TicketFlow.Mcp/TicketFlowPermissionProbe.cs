using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Mcp;

internal readonly record struct TicketFlowPermissionProbeResult(
    IReadOnlyDictionary<string, bool?> Decisions,
    IReadOnlySet<string> ExplicitlyDenied)
{
    public static TicketFlowPermissionProbeResult Empty { get; } = new(
        new Dictionary<string, bool?>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// Permission probes for self-awareness and tool-list marking. <see cref="ProbeAsync"/> reports a permission as held when the caller
/// holds it on <em>some</em> resource of the workspace — under a workspace, team or inbox grant (<see cref="IAccessQueryPlanner.HeldAnywhereAsync"/>),
/// so team- or inbox-scoped agents see the tools they can use somewhere. <see cref="WorkspaceAsync"/> reports workspace-level decisions
/// (the same as <c>GET /me</c>). Sensitive permissions are probed only when asked, because Access audits every sensitive decision or plan.
/// </summary>
internal static class TicketFlowPermissionProbe
{
    private const int Batch = 32;

    /// <summary>
    /// Decisions for <paramref name="permissions"/>: true (permitted), false (denied or not registered) or <see langword="null"/>
    /// (sensitive and not probed, or Access is not registered).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, bool?>> ProbeAsync(IServiceProvider services, PrincipalRef principal, IEnumerable<string> permissions,
        bool includeSensitive, CancellationToken cancellationToken) =>
        (await DecideAsync(services, principal, permissions, fallbackGroups: null, includeSensitive, anyScope: true, cancellationToken).ConfigureAwait(false)).Decisions;

    /// <summary>
    /// Probes permissions for <paramref name="tools"/> and also records workspace-level <see cref="AccessDenialReason.ExplicitDeny"/>
    /// status for primary permissions of tools whose <see cref="TicketFlowToolDescriptor.PrimaryDenyBlocksFallback"/> is true.
    /// </summary>
    public static Task<TicketFlowPermissionProbeResult> ProbeForToolsAsync(
        IServiceProvider services,
        PrincipalRef principal,
        IEnumerable<TicketFlowToolDescriptor> tools,
        bool includeSensitive,
        bool includeOptional,
        CancellationToken cancellationToken)
    {
        var permissions = new List<string>();
        Dictionary<string, HashSet<string>>? fallbackGroups = null;
        foreach (var tool in tools)
        {
            for (var i = 0; i < tool.Permissions.Count; i++)
                permissions.Add(tool.Permissions[i]);
            if (includeOptional)
                for (var i = 0; i < tool.OptionalPermissions.Count; i++)
                    permissions.Add(tool.OptionalPermissions[i]);
            if (tool.AnyOf && tool.PrimaryDenyBlocksFallback && tool.Permissions.Count > 1)
            {
                fallbackGroups ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var primary = tool.Permissions[0];
                if (!fallbackGroups.TryGetValue(primary, out var fallbacks))
                    fallbackGroups[primary] = fallbacks = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 1; i < tool.Permissions.Count; i++)
                    fallbacks.Add(tool.Permissions[i]);
            }
        }
        return permissions.Count == 0
            ? Task.FromResult(TicketFlowPermissionProbeResult.Empty)
            : DecideAsync(services, principal, permissions, fallbackGroups, includeSensitive, anyScope: true, cancellationToken);
    }

    /// <summary>Workspace-level decisions only (narrower team/inbox grants are not reflected).</summary>
    public static async Task<IReadOnlyDictionary<string, bool?>> WorkspaceAsync(IServiceProvider services, PrincipalRef principal, IEnumerable<string> permissions,
        bool includeSensitive, CancellationToken cancellationToken) =>
        (await DecideAsync(services, principal, permissions, fallbackGroups: null, includeSensitive, anyScope: false, cancellationToken).ConfigureAwait(false)).Decisions;

    private static async Task<TicketFlowPermissionProbeResult> DecideAsync(
        IServiceProvider services,
        PrincipalRef principal,
        IEnumerable<string> permissions,
        Dictionary<string, HashSet<string>>? fallbackGroups,
        bool includeSensitive,
        bool anyScope,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var explicitlyDenied = new HashSet<string>(StringComparer.Ordinal);
        var evaluator = services.GetService<IAccessEvaluator>();
        var catalog = services.GetService<IPermissionCatalog>();
        var probe = new List<Permission>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in permissions)
        {
            if (!seen.Add(value))
                continue;
            if (evaluator is null || catalog is null)
            {
                result[value] = null;
                continue;
            }
            var permission = new Permission(value);
            if (catalog.Find(permission) is not { } definition)
                result[value] = false;
            else if (definition.IsSensitive && !includeSensitive)
                result[value] = null;
            else
                probe.Add(permission);
        }
        if (evaluator is null || probe.Count == 0)
            return new(result, explicitlyDenied);
        if (anyScope && services.GetService<IAccessQueryPlanner>() is { } planner)
        {
            if (probe.Count <= Batch)
            {
                var held = await planner.HeldAnywhereAsync(principal, principal.Scope, probe, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < probe.Count; i++)
                    result[probe[i].Value] = held.Contains(probe[i]);
            }
            else
            {
                var chunks = probe.Chunk(Batch).ToArray();
                var tasks = new Task<IReadOnlySet<Permission>>[chunks.Length];
                for (var i = 0; i < chunks.Length; i++)
                    tasks[i] = planner.HeldAnywhereAsync(principal, principal.Scope, chunks[i], cancellationToken);
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                for (var i = 0; i < chunks.Length; i++)
                {
                    var chunk = chunks[i];
                    var held = results[i];
                    for (var j = 0; j < chunk.Length; j++)
                        result[chunk[j].Value] = held.Contains(chunk[j]);
                }
            }
            if (fallbackGroups is not null)
                await CheckPrimaryExplicitDeniesAsync(evaluator, principal, result, fallbackGroups, explicitlyDenied, cancellationToken).ConfigureAwait(false);
            return new(result, explicitlyDenied);
        }
        var resource = WorkspaceResources.Workspace(principal.Scope);
        if (probe.Count <= Batch)
        {
            var context = await evaluator.LoadDecisionContextAsync(principal, principal.Scope, probe, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < probe.Count; i++)
            {
                var decision = await context.DecideAsync(probe[i], resource, cancellationToken).ConfigureAwait(false);
                result[probe[i].Value] = decision.IsPermitted;
                if (decision is AccessDenied { Reason: AccessDenialReason.ExplicitDeny })
                    explicitlyDenied.Add(probe[i].Value);
            }
            return new(result, explicitlyDenied);
        }
        var workspaceChunks = probe.Chunk(Batch).ToArray();
        var contextTasks = new Task<IAccessDecisionContext>[workspaceChunks.Length];
        for (var i = 0; i < workspaceChunks.Length; i++)
            contextTasks[i] = evaluator.LoadDecisionContextAsync(principal, principal.Scope, workspaceChunks[i], cancellationToken);
        var contexts = await Task.WhenAll(contextTasks).ConfigureAwait(false);
        for (var i = 0; i < workspaceChunks.Length; i++)
        {
            var chunk = workspaceChunks[i];
            var context = contexts[i];
            for (var j = 0; j < chunk.Length; j++)
            {
                var decision = await context.DecideAsync(chunk[j], resource, cancellationToken).ConfigureAwait(false);
                result[chunk[j].Value] = decision.IsPermitted;
                if (decision is AccessDenied { Reason: AccessDenialReason.ExplicitDeny })
                    explicitlyDenied.Add(chunk[j].Value);
            }
        }
        return new(result, explicitlyDenied);
    }

    private static async Task CheckPrimaryExplicitDeniesAsync(
        IAccessEvaluator evaluator,
        PrincipalRef principal,
        Dictionary<string, bool?> decisions,
        Dictionary<string, HashSet<string>> fallbackGroups,
        HashSet<string> explicitlyDenied,
        CancellationToken cancellationToken)
    {
        AccessResource? workspaceTarget = null;
        foreach (var (primary, fallbacks) in fallbackGroups)
        {
            var primaryDecision = decisions.GetValueOrDefault(primary);
            if (primaryDecision is null)
                continue;
            var anyFallbackPermitted = false;
            if (primaryDecision != true)
                foreach (var fallback in fallbacks)
                    if (decisions.GetValueOrDefault(fallback) == true)
                    {
                        anyFallbackPermitted = true;
                        break;
                    }
            if (primaryDecision != true && !anyFallbackPermitted)
                continue;
            workspaceTarget ??= WorkspaceResources.Workspace(principal.Scope);
            var decision = await evaluator.AuthorizeAsync(new AccessRequest(principal, new Permission(primary), workspaceTarget), cancellationToken).ConfigureAwait(false);
            if (decision is AccessDenied { Reason: AccessDenialReason.ExplicitDeny })
                explicitlyDenied.Add(primary);
        }
    }

    /// <summary>Whether the probed decisions satisfy a tool: true, false or <see langword="null"/> (undetermined).</summary>
    public static bool? Satisfies(TicketFlowToolDescriptor tool, TicketFlowPermissionProbeResult probe)
    {
        var decisions = probe.Decisions;
        var count = tool.Permissions.Count;
        if (count == 0)
            return true;
        var anyNull = false;
        if (tool.AnyOf)
        {
            if (tool.PrimaryDenyBlocksFallback && probe.ExplicitlyDenied.Contains(tool.Permissions[0]))
                return false;
            for (var i = 0; i < count; i++)
            {
                var value = decisions.GetValueOrDefault(tool.Permissions[i]);
                if (value == true)
                    return true;
                if (value is null)
                    anyNull = true;
            }
            return anyNull ? null : false;
        }
        for (var i = 0; i < count; i++)
        {
            var value = decisions.GetValueOrDefault(tool.Permissions[i]);
            if (value == false)
                return false;
            if (value is null)
                anyNull = true;
        }
        return anyNull ? null : true;
    }
}

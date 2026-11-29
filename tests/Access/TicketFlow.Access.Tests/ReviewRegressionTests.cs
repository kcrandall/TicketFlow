using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Core;
using TicketFlow.Testing;

namespace TicketFlow.Access.Tests;

[TestClass]
public sealed class EngineRegressionTests
{
    [TestMethod]
    public async Task TeamDenyOverridesUserAllowAndApiClientDenyApplies()
    {
        using var fixture = AccessFixture.Create();
        var user = fixture.User("ada", "billing");
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent);
        await fixture.GrantAsync(new TeamId("billing"), BuiltInRoles.Agent, effect: GrantEffect.Deny);
        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(user, AccessPermissions.ConversationReply));
        Assert.AreEqual("allowed", await fixture.DescribeAsync(fixture.User("ada", "sales"), AccessPermissions.ConversationReply));

        var client = fixture.Client();
        await fixture.GrantAsync(client.ClientId, BuiltInRoles.Agent);
        await fixture.GrantAsync(client.ClientId, BuiltInRoles.Viewer, new InboxGrantScope(fixture.Scope.WorkspaceId, new InboxId("vip")), GrantEffect.Deny);
        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(client, AccessPermissions.ConversationRead, fixture.Resource(inbox: "vip")));
        Assert.AreEqual("allowed", await fixture.DescribeAsync(client, AccessPermissions.ConversationReply, fixture.Resource(inbox: "vip")));
        Assert.AreEqual("allowed", await fixture.DescribeAsync(client, AccessPermissions.ConversationRead, fixture.Resource(inbox: "email")));
    }

    [TestMethod]
    public async Task ExpiredDenyReEnablesAllow()
    {
        using var fixture = AccessFixture.Create();
        var user = fixture.User();
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent);
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, effect: GrantEffect.Deny, validUntil: fixture.Clock.GetUtcNow().AddMinutes(10));
        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(user, AccessPermissions.ConversationReply));
        Assert.IsFalse(AccessFilterEvaluator.Matches(await fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationReply, fixture.Scope)), fixture.Resource()));
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual("allowed", await fixture.DescribeAsync(user, AccessPermissions.ConversationReply));
        Assert.AreEqual(new ScopeFilter(fixture.Scope), await fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationReply, fixture.Scope)));
    }

    [TestMethod]
    public async Task TeamAndInboxGrantsInAnotherWorkspaceNeverApply()
    {
        using var fixture = AccessFixture.Create();
        var user = fixture.User();
        var elsewhere = new WorkspaceId("elsewhere");
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, new TeamGrantScope(elsewhere, new TeamId("billing")));
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, new InboxGrantScope(elsewhere, new InboxId("email")));
        Assert.AreEqual("denied:NoMatchingGrant", await fixture.DescribeAsync(user, AccessPermissions.ConversationReply, fixture.Resource(team: "billing", inbox: "email")));
        Assert.AreSame(DenyAllFilter.Instance, await fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationReply, fixture.Scope)));
        var there = TestScopes.Create(workspaceId: "elsewhere");
        Assert.AreEqual("allowed", await fixture.DescribeAsync(TestPrincipals.User(there, "ada"), AccessPermissions.ConversationReply, fixture.Resource(team: "billing", scope: there)));
    }

    public static IEnumerable<object[]> ForeignGrants()
    {
        var scope = TestScopes.Create();
        var partition = AccessPartition.From(scope);
        yield return [new AccessGrant(new GrantId("foreign-partition"), AccessPartition.From(TestScopes.Create(tenantId: "other")), new UserId("ada"), BuiltInRoles.Agent.Id, TenantGrantScope.Instance)];
        yield return [new AccessGrant(new GrantId("foreign-workspace"), partition, new UserId("ada"), BuiltInRoles.Agent.Id, new TeamGrantScope(new WorkspaceId("elsewhere"), new TeamId("t")))];
        yield return [new AccessGrant(new GrantId("foreign-subject"), partition, new UserId("mallory"), BuiltInRoles.Agent.Id, new WorkspaceGrantScope(scope.WorkspaceId))];
    }

    [TestMethod]
    [DynamicData(nameof(ForeignGrants))]
    public async Task StoreContractViolationsFailClosed(AccessGrant foreign)
    {
        using var fixture = AccessFixture.Create(services => services.AddSingleton<IAccessGrantStore>(new FixedGrantStore(foreign)));
        var user = fixture.User();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.AuthorizeAsync(user, AccessPermissions.ConversationRead));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationRead, fixture.Scope)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Evaluator.RevealAsync(
            new RevealRequest(user, fixture.Resource(), AccessPermissions.ContactRead, new FieldPath("contact.email"))));
    }

    [TestMethod]
    public async Task RevealAndSensitivePlansFailClosedWhenAuditFails()
    {
        var sink = new SwitchableAuditSink { Fail = true };
        using var fixture = AccessFixture.Create(services => services.AddSingleton<IAccessAuditSink>(sink));
        var supervisor = fixture.User("supervisor");
        await fixture.GrantAsync(supervisor.UserId, BuiltInRoles.Supervisor);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Evaluator.RevealAsync(
            new RevealRequest(supervisor, fixture.Resource(), AccessPermissions.ContactRead, new FieldPath("contact.email"))));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Planner.PlanAsync(new AccessQuery(supervisor, AccessPermissions.ContactExport, fixture.Scope)));
        // Non-sensitive plans do not audit and still succeed.
        Assert.AreEqual(new ScopeFilter(fixture.Scope), await fixture.Planner.PlanAsync(new AccessQuery(supervisor, AccessPermissions.ConversationRead, fixture.Scope)));
    }

    [TestMethod]
    public async Task PlannerCoalescesMembershipSiblings()
    {
        using var fixture = AccessFixture.Create();
        var user = fixture.User();
        foreach (var team in new[] { "t1", "t2" })
            await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, new TeamGrantScope(fixture.Scope.WorkspaceId, new TeamId(team)));
        await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, new InboxGrantScope(fixture.Scope.WorkspaceId, new InboxId("i1")));
        foreach (var team in new[] { "t3", "t4" })
            await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, new TeamGrantScope(fixture.Scope.WorkspaceId, new TeamId(team)), GrantEffect.Deny);
        var expected = new AndFilter(
            new ScopeFilter(fixture.Scope),
            new OrFilter(new TeamInFilter([new TeamId("t1"), new TeamId("t2")]), new InboxInFilter([new InboxId("i1")])),
            new NotFilter(new TeamInFilter([new TeamId("t3"), new TeamId("t4")])));
        var plan = await fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationReply, fixture.Scope));
        Assert.AreEqual(expected, plan);
        foreach (var resource in new[] { fixture.Resource(team: "t1"), fixture.Resource(team: "t3", inbox: "i1"), fixture.Resource(inbox: "i1"), fixture.Resource(team: "t9") })
            Assert.AreEqual((await fixture.AuthorizeAsync(user, AccessPermissions.ConversationReply, resource)).IsPermitted, AccessFilterEvaluator.Matches(plan, resource));
    }

    [TestMethod]
    public async Task OversizedPlansFailClosedAndAreAudited()
    {
        using var fixture = AccessFixture.Create();
        var user = fixture.User();
        var wide = new OrCondition(Enumerable.Range(0, 60).Select(index => (AccessCondition)new AttributeEqualsCondition("tier", $"v{index}")));
        for (var index = 0; index < 80; index++)
            await fixture.GrantAsync(user.UserId, BuiltInRoles.Agent, condition: new AndCondition(wide, new AttributeEqualsCondition("region", $"r{index}")));
        Assert.AreSame(DenyAllFilter.Instance, await fixture.Planner.PlanAsync(new AccessQuery(user, AccessPermissions.ConversationReply, fixture.Scope)));
        var audit = fixture.Audit.Snapshot().Single();
        Assert.AreEqual((AccessAuditKind.FilterPlanned, AccessAuditOutcome.Denied, AccessDenialReason.FilterLimitExceeded), (audit.Kind, audit.Outcome, audit.DenialReason));
        // Point checks still work for individual resources.
        Assert.AreEqual("allowed", await fixture.DescribeAsync(user, AccessPermissions.ConversationReply, fixture.Resource(attributes: new() { ["tier"] = "v3", ["region"] = "r7" })));
    }

    [TestMethod]
    public async Task CustomRolesResolveWithOneStoreRoundTrip()
    {
        var roles = new CountingRoleStore();
        using var fixture = AccessFixture.Create(services => services.AddSingleton<IAccessRoleStore>(roles));
        var user = fixture.User();
        foreach (var id in new[] { "a", "b", "c" })
        {
            await roles.CreateAsync(fixture.Scope, new AccessRole(new RoleId(id), id, [AccessPermissions.ConversationRead]));
            await fixture.GrantAsync(user.UserId, new AccessRole(new RoleId(id), id, []));
        }
        Assert.AreEqual("allowed", await fixture.DescribeAsync(user, AccessPermissions.ConversationRead));
        Assert.AreEqual((1, 0), (roles.Lists, roles.Gets));
        await fixture.GrantAsync(fixture.User("bob").UserId, BuiltInRoles.Agent);
        Assert.AreEqual("allowed", await fixture.DescribeAsync(fixture.User("bob"), AccessPermissions.ConversationRead));
        Assert.AreEqual((1, 0), (roles.Lists, roles.Gets));
    }

    [TestMethod]
    public async Task PlannerMatchesEvaluatorForTenantAdminDeniesAcrossWorkspacesAndSubScopes()
    {
        using var fixture = AccessFixture.Create();
        var otherWorkspace = new WorkspaceId("ws-other");
        var otherScope = TestScopes.Create(workspaceId: otherWorkspace.Value);

        // 1. Cross-workspace Deny(Owner) blocks AccessManageTenant in PlanAsync and HeldAnywhereAsync,
        //    without blocking non-tenant-only permissions (ConversationRead / AccessManage) in the current workspace.
        var crossWsDenied = fixture.User("cross-ws-denied");
        await fixture.GrantAsync(crossWsDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(crossWsDenied.UserId, BuiltInRoles.Owner, new WorkspaceGrantScope(otherWorkspace), GrantEffect.Deny);

        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(crossWsDenied, AccessPermissions.AccessManageTenant));
        Assert.AreSame(DenyAllFilter.Instance, await fixture.Planner.PlanAsync(new AccessQuery(crossWsDenied, AccessPermissions.AccessManageTenant, fixture.Scope)));
        var heldCrossWs = await fixture.Planner.HeldAnywhereAsync(
            crossWsDenied,
            fixture.Scope,
            [AccessPermissions.AccessManageTenant, AccessPermissions.AccessManage, AccessPermissions.ConversationRead]);
        Assert.IsFalse(heldCrossWs.Contains(AccessPermissions.AccessManageTenant));
        Assert.IsTrue(heldCrossWs.Contains(AccessPermissions.AccessManage));
        Assert.IsTrue(heldCrossWs.Contains(AccessPermissions.ConversationRead));

        // 2. Cross-workspace custom-role Deny(AccessManageTenant) also blocks AccessManageTenant.
        var foreignCustomDenied = fixture.User("foreign-custom-denied");
        await fixture.GrantAsync(foreignCustomDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        var foreignTenantDenyRole = new AccessRole(new RoleId("deny-tenant-only"), "Deny Tenant Only", [AccessPermissions.AccessManageTenant]);
        Assert.IsInstanceOfType<StoreApplied<StoredAccessRole>>((await fixture.Roles.CreateAsync(otherScope, foreignTenantDenyRole)).Value);
        await fixture.GrantAsync(foreignCustomDenied.UserId, foreignTenantDenyRole, new WorkspaceGrantScope(otherWorkspace), GrantEffect.Deny);

        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(foreignCustomDenied, AccessPermissions.AccessManageTenant));
        Assert.AreSame(DenyAllFilter.Instance, await fixture.Planner.PlanAsync(new AccessQuery(foreignCustomDenied, AccessPermissions.AccessManageTenant, fixture.Scope)));
        Assert.IsFalse((await fixture.Planner.HeldAnywhereAsync(foreignCustomDenied, fixture.Scope, [AccessPermissions.AccessManageTenant])).Contains(AccessPermissions.AccessManageTenant));

        // 3. Same-workspace TeamGrantScope and InboxGrantScope Deny(AccessManageTenant) deny tenant-wide (DenyAllFilter), matching ScopeMatchesDeny.
        var teamDenied = fixture.User("team-denied");
        await fixture.GrantAsync(teamDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(teamDenied.UserId, BuiltInRoles.Owner, new TeamGrantScope(fixture.Scope.WorkspaceId, new TeamId("restricted")), GrantEffect.Deny);
        var teamFilter = await fixture.Planner.PlanAsync(new AccessQuery(teamDenied, AccessPermissions.AccessManageTenant, fixture.Scope));
        Assert.AreSame(DenyAllFilter.Instance, teamFilter);
        Assert.IsFalse((await fixture.Planner.HeldAnywhereAsync(teamDenied, fixture.Scope, [AccessPermissions.AccessManageTenant])).Contains(AccessPermissions.AccessManageTenant));
        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(teamDenied, AccessPermissions.AccessManageTenant, fixture.Resource(team: "other")));

        var inboxDenied = fixture.User("inbox-denied");
        await fixture.GrantAsync(inboxDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(inboxDenied.UserId, BuiltInRoles.Owner, new InboxGrantScope(fixture.Scope.WorkspaceId, new InboxId("vip")), GrantEffect.Deny);
        var inboxFilter = await fixture.Planner.PlanAsync(new AccessQuery(inboxDenied, AccessPermissions.AccessManageTenant, fixture.Scope));
        Assert.AreSame(DenyAllFilter.Instance, inboxFilter);
        Assert.IsFalse((await fixture.Planner.HeldAnywhereAsync(inboxDenied, fixture.Scope, [AccessPermissions.AccessManageTenant])).Contains(AccessPermissions.AccessManageTenant));
        Assert.AreEqual("denied:ExplicitDeny", await fixture.DescribeAsync(inboxDenied, AccessPermissions.AccessManageTenant, fixture.Resource(inbox: "other")));

        // 4. Workspace-only Owner Allow cannot satisfy AccessManageTenant.
        var wsOwner = fixture.User("ws-owner");
        await fixture.GrantAsync(wsOwner.UserId, BuiltInRoles.Owner);
        Assert.AreSame(DenyAllFilter.Instance, await fixture.Planner.PlanAsync(new AccessQuery(wsOwner, AccessPermissions.AccessManageTenant, fixture.Scope)));
        Assert.IsFalse((await fixture.Planner.HeldAnywhereAsync(wsOwner, fixture.Scope, [AccessPermissions.AccessManageTenant])).Contains(AccessPermissions.AccessManageTenant));
    }

    [TestMethod]
    public async Task PlannerUsesConservativeResourceConditionsForAdministrativePermissions()
    {
        var staffIdentityManage = new Permission("staff-identity:manage");
        using var fixture = AccessFixture.Create(services => services.AddAccessPermissions(new PermissionDefinition(staffIdentityManage, isSensitive: true, description: "Manage staff identities")));
        var adminPermissions = new[]
        {
            AccessPermissions.AccessManage,
            AccessPermissions.AccessManageTenant,
            AccessPermissions.AccessBreakGlass,
            staffIdentityManage,
        };

        // 1. Deny conditioned on TeamInPrincipalTeamsCondition (with 0 teams) or AssigneeIsSelfCondition or Or(both) fails closed for every admin permission.
        var teamCondDenied = fixture.User("zero-teams-deny");
        await fixture.GrantAsync(teamCondDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(teamCondDenied.UserId, BuiltInRoles.Owner, effect: GrantEffect.Deny, condition: new TeamInPrincipalTeamsCondition());

        var assigneeCondDenied = fixture.User("assignee-deny");
        await fixture.GrantAsync(assigneeCondDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(assigneeCondDenied.UserId, BuiltInRoles.Owner, effect: GrantEffect.Deny, condition: new AssigneeIsSelfCondition());

        var orCondDenied = fixture.User("or-cond-deny");
        await fixture.GrantAsync(orCondDenied.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(orCondDenied.UserId, BuiltInRoles.Owner, effect: GrantEffect.Deny,
            condition: new OrCondition(new AssigneeIsSelfCondition(), new TeamInPrincipalTeamsCondition()));

        var resources = new[]
        {
            fixture.Resource(),
            fixture.Resource(team: "t1"),
            fixture.Resource(assignee: "other"),
        };

        foreach (var principal in new[] { teamCondDenied, assigneeCondDenied, orCondDenied })
        {
            var held = await fixture.Planner.HeldAnywhereAsync(principal, fixture.Scope, adminPermissions.Append(AccessPermissions.ConversationRead));
            foreach (var permission in adminPermissions)
            {
                var filter = await fixture.Planner.PlanAsync(new AccessQuery(principal, permission, fixture.Scope));
                Assert.IsFalse(held.Contains(permission), $"{principal.UserId} should not hold {permission}");
                foreach (var resource in resources)
                {
                    var decision = await fixture.AuthorizeAsync(principal, permission, resource);
                    Assert.IsFalse(decision.IsPermitted, $"{principal.UserId} {permission}");
                    Assert.IsFalse(AccessFilterEvaluator.Matches(filter, resource), $"{principal.UserId} {permission}");
                }
            }
            // Non-admin ConversationRead still evaluates live: zero-teams TeamInPrincipalTeamsCondition deny evaluates to false, so ConversationRead is allowed.
            if (principal == teamCondDenied)
            {
                Assert.IsTrue(held.Contains(AccessPermissions.ConversationRead));
                Assert.IsTrue(AccessFilterEvaluator.Matches(await fixture.Planner.PlanAsync(new AccessQuery(principal, AccessPermissions.ConversationRead, fixture.Scope)), fixture.Resource(team: "t1")));
            }
        }

        // 2. Allow conditioned on Not(TeamInPrincipalTeamsCondition) (with 0 teams) or Not(AssigneeIsSelfCondition) never grants admin permissions.
        var negatedTeamAllow = fixture.User("neg-team-allow");
        await fixture.GrantAsync(negatedTeamAllow.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance, condition: new NotCondition(new TeamInPrincipalTeamsCondition()));

        var negatedAssigneeAllow = fixture.User("neg-assignee-allow");
        await fixture.GrantAsync(negatedAssigneeAllow.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance, condition: new NotCondition(new AssigneeIsSelfCondition()));

        foreach (var principal in new[] { negatedTeamAllow, negatedAssigneeAllow })
        {
            var held = await fixture.Planner.HeldAnywhereAsync(principal, fixture.Scope, adminPermissions.Append(AccessPermissions.ConversationRead));
            foreach (var permission in adminPermissions)
            {
                var filter = await fixture.Planner.PlanAsync(new AccessQuery(principal, permission, fixture.Scope));
                Assert.AreSame(DenyAllFilter.Instance, filter, $"{principal.UserId} {permission}");
                Assert.IsFalse(held.Contains(permission), $"{principal.UserId} {permission}");
                Assert.IsFalse((await fixture.AuthorizeAsync(principal, permission, fixture.Resource())).IsPermitted);
            }
            // Non-admin ConversationRead evaluates live and is allowed when the negated predicate is true.
            Assert.IsTrue(held.Contains(AccessPermissions.ConversationRead));
        }
    }

    [TestMethod]
    public async Task PlannerNormalizesUnsatisfiableUnknownDenyToDenyAllAndAuditsDenied()
    {
        using var fixture = AccessFixture.Create();
        var admin = fixture.User("admin");
        await fixture.GrantAsync(admin.UserId, BuiltInRoles.Owner, TenantGrantScope.Instance);
        await fixture.GrantAsync(admin.UserId, BuiltInRoles.Owner, effect: GrantEffect.Deny, condition: new AssigneeIsSelfCondition());

        // Sensitive administrative permission with a fail-closed conditional deny producing UnknownFilter at root:
        // must normalize to DenyAllFilter and audit Denied (never Allowed).
        var auditBefore = fixture.Audit.Snapshot().Count;
        var adminFilter = await fixture.Planner.PlanAsync(new AccessQuery(admin, AccessPermissions.AccessManage, fixture.Scope));
        Assert.AreSame(DenyAllFilter.Instance, adminFilter);
        var adminAudit = fixture.Audit.Snapshot().Skip(auditBefore).Single();
        Assert.AreEqual((AccessAuditKind.FilterPlanned, AccessAuditOutcome.Denied, false, AccessDenialReason.NoMatchingGrant),
            (adminAudit.Kind, adminAudit.Outcome, adminAudit.UsedBreakGlass, adminAudit.DenialReason));

        // API client with a live break-glass grant plus a conditional deny on AssigneeIsSelfCondition (UnknownFilter for non-user):
        // must normalize to DenyAllFilter, clear usedBreakGlass, and audit Denied for sensitive permission and skip audit for non-sensitive.
        var client = fixture.Client("bot");
        var now = fixture.Clock.GetUtcNow();
        await fixture.SeedAsync(new AccessGrant(new GrantId("bg-client"), fixture.Partition, client.ClientId, BuiltInRoles.Supervisor.Id, fixture.Workspace,
            validFrom: now, validUntil: now.AddHours(1), justification: "Incident 77 read", kind: GrantKind.BreakGlass));
        await fixture.GrantAsync(client.ClientId, BuiltInRoles.Supervisor, effect: GrantEffect.Deny, condition: new AssigneeIsSelfCondition());

        var sensitiveBefore = fixture.Audit.Snapshot().Count;
        var exportFilter = await fixture.Planner.PlanAsync(new AccessQuery(client, AccessPermissions.ContactExport, fixture.Scope));
        Assert.AreSame(DenyAllFilter.Instance, exportFilter);
        var exportAudit = fixture.Audit.Snapshot().Skip(sensitiveBefore).Single();
        Assert.AreEqual((AccessAuditKind.FilterPlanned, AccessAuditOutcome.Denied, false, AccessDenialReason.NoMatchingGrant),
            (exportAudit.Kind, exportAudit.Outcome, exportAudit.UsedBreakGlass, exportAudit.DenialReason));

        var nonSensitiveBefore = fixture.Audit.Snapshot().Count;
        var readFilter = await fixture.Planner.PlanAsync(new AccessQuery(client, AccessPermissions.ConversationRead, fixture.Scope));
        Assert.AreSame(DenyAllFilter.Instance, readFilter);
        Assert.IsEmpty(fixture.Audit.Snapshot().Skip(nonSensitiveBefore).ToList());
    }

    [TestMethod]
    public async Task PlannerMatchesEvaluatorForAdministrativeTeamAndInboxDenies()
    {
        var staffIdentityManage = new Permission("staff-identity:manage");
        using var fixture = AccessFixture.Create(services => services.AddAccessPermissions(new PermissionDefinition(staffIdentityManage, isSensitive: true, description: "Manage staff identities")));
        var permissions = new[]
        {
            AccessPermissions.AccessManage,
            AccessPermissions.AccessBreakGlass,
            staffIdentityManage,
        };
        var ws = fixture.Scope.WorkspaceId;
        var t1 = new TeamId("t1");
        var t2 = new TeamId("t2");
        var t3 = new TeamId("t3");
        var i1 = new InboxId("i1");
        var i2 = new InboxId("i2");
        var targets = new[]
        {
            fixture.Resource(),
            fixture.Resource(team: t1.Value),
            fixture.Resource(team: t2.Value),
            fixture.Resource(team: t3.Value),
            fixture.Resource(inbox: i1.Value),
            fixture.Resource(inbox: i2.Value),
        };

        // 1. Workspace Allow + Team(t1) Deny: Workspace, Team(t1), Inbox(i1), Inbox(i2) denied; Team(t2)/Team(t3) allowed -> HeldAnywhere = true.
        var wsAllowTeamDeny = fixture.User("ws-allow-t1-deny");
        await fixture.GrantAsync(wsAllowTeamDeny.UserId, BuiltInRoles.Owner);
        await fixture.GrantAsync(wsAllowTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny);

        // 2. Workspace Allow + Inbox(i1) Deny: Workspace, Team(t1), Team(t2), Inbox(i1) denied; Inbox(i2) allowed -> HeldAnywhere = true.
        var wsAllowInboxDeny = fixture.User("ws-allow-i1-deny");
        await fixture.GrantAsync(wsAllowInboxDeny.UserId, BuiltInRoles.Owner);
        await fixture.GrantAsync(wsAllowInboxDeny.UserId, BuiltInRoles.Owner, new InboxGrantScope(ws, i1), GrantEffect.Deny);

        // 3. Team(t1) Allow + Inbox(i1) Deny: no administrative target permitted -> DenyAllFilter & HeldAnywhere = false.
        var teamAllowInboxDeny = fixture.User("t1-allow-i1-deny");
        await fixture.GrantAsync(teamAllowInboxDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1));
        await fixture.GrantAsync(teamAllowInboxDeny.UserId, BuiltInRoles.Owner, new InboxGrantScope(ws, i1), GrantEffect.Deny);

        // 4. Team(t1) Allow + Team(t1) Deny: no administrative target permitted -> DenyAllFilter & HeldAnywhere = false.
        var teamAllowSameDeny = fixture.User("t1-allow-t1-deny");
        await fixture.GrantAsync(teamAllowSameDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1));
        await fixture.GrantAsync(teamAllowSameDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny);

        // 5. Workspace Allow + Team(t1) Deny + Inbox(i1) Deny: every Workspace, Team, and Inbox target is blocked -> DenyAllFilter & HeldAnywhere = false.
        var wsAllowBothDeny = fixture.User("ws-allow-t1-i1-deny");
        await fixture.GrantAsync(wsAllowBothDeny.UserId, BuiltInRoles.Owner);
        await fixture.GrantAsync(wsAllowBothDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny);
        await fixture.GrantAsync(wsAllowBothDeny.UserId, BuiltInRoles.Owner, new InboxGrantScope(ws, i1), GrantEffect.Deny);

        // 6. Team(t1) Allow + Team(t2) Deny: Team(t1) allowed; Workspace, Team(t2), Inbox(i1) denied -> HeldAnywhere = true.
        var teamAllowOtherTeamDeny = fixture.User("t1-allow-t2-deny");
        await fixture.GrantAsync(teamAllowOtherTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1));
        await fixture.GrantAsync(teamAllowOtherTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t2), GrantEffect.Deny);

        // 7. Team(t1) Allow + conditional Team(t1) Deny (AssigneeIsSelf -> Unknown under ConservativeResources): DenyAllFilter & HeldAnywhere = false.
        var condSameDeny = fixture.User("t1-allow-cond-t1-deny");
        await fixture.GrantAsync(condSameDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1));
        await fixture.GrantAsync(condSameDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny, condition: new AssigneeIsSelfCondition());

        // 8. Workspace Allow + conditional Team(t1) Deny (AssigneeIsSelf): Workspace/Team(t1)/Inbox denied; Team(t2) allowed -> HeldAnywhere = true.
        var condWsTeamDeny = fixture.User("ws-allow-cond-t1-deny");
        await fixture.GrantAsync(condWsTeamDeny.UserId, BuiltInRoles.Owner);
        await fixture.GrantAsync(condWsTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny, condition: new AssigneeIsSelfCondition());

        // 9. Workspace Allow + Team(t1) Deny + Team(t2) Deny: coalesced Team denies still allow Team(t3) and block Workspace/Team(t1)/Team(t2)/Inbox.
        var multiTeamDeny = fixture.User("ws-allow-t1-t2-deny");
        await fixture.GrantAsync(multiTeamDeny.UserId, BuiltInRoles.Owner);
        await fixture.GrantAsync(multiTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t1), GrantEffect.Deny);
        await fixture.GrantAsync(multiTeamDeny.UserId, BuiltInRoles.Owner, new TeamGrantScope(ws, t2), GrantEffect.Deny);

        var cases = new (UserPrincipal Principal, bool ExpectedHeld, bool ExpectDenyAll)[]
        {
            (wsAllowTeamDeny, true, false),
            (wsAllowInboxDeny, true, false),
            (teamAllowInboxDeny, false, true),
            (teamAllowSameDeny, false, true),
            (wsAllowBothDeny, false, true),
            (teamAllowOtherTeamDeny, true, false),
            (condSameDeny, false, true),
            (condWsTeamDeny, true, false),
            (multiTeamDeny, true, false),
        };

        foreach (var (principal, expectedHeld, expectDenyAll) in cases)
        {
            var held = await fixture.Planner.HeldAnywhereAsync(principal, fixture.Scope, permissions);
            foreach (var permission in permissions)
            {
                Assert.AreEqual(expectedHeld, held.Contains(permission), $"{principal.UserId} HeldAnywhere({permission})");
                var filter = await fixture.Planner.PlanAsync(new AccessQuery(principal, permission, fixture.Scope));
                if (expectDenyAll)
                    Assert.AreSame(DenyAllFilter.Instance, filter, $"{principal.UserId} PlanAsync({permission}) should fold to DenyAllFilter.");
                else
                    Assert.AreNotSame(DenyAllFilter.Instance, filter, $"{principal.UserId} PlanAsync({permission}) should remain satisfiable.");
                foreach (var target in targets)
                {
                    var decision = await fixture.AuthorizeAsync(principal, permission, target);
                    Assert.AreEqual(decision.IsPermitted, AccessFilterEvaluator.Matches(filter, target),
                        $"{principal.UserId} {permission} team={target.TeamId?.Value ?? "null"} inbox={target.InboxId?.Value ?? "null"}");
                }
            }
        }
    }

    private sealed class CountingRoleStore : IAccessRoleStore
    {
        private readonly InMemoryAccessRoleStore inner = new();

        public int Gets { get; private set; }
        public int Lists { get; private set; }

        public Task<StoredAccessRole?> GetAsync(TicketScope scope, RoleId id, CancellationToken cancellationToken = default)
        {
            Gets++;
            return inner.GetAsync(scope, id, cancellationToken);
        }

        public Task<IReadOnlyList<StoredAccessRole>> ListAsync(TicketScope scope, CancellationToken cancellationToken = default)
        {
            Lists++;
            return inner.ListAsync(scope, cancellationToken);
        }

        public Task<StoreWriteResult<StoredAccessRole, AccessWriteRejection>> CreateAsync(TicketScope scope, AccessRole role, CancellationToken cancellationToken = default) => inner.CreateAsync(scope, role, cancellationToken);

        public Task<StoreWriteResult<StoredAccessRole, AccessWriteRejection>> UpdateAsync(TicketScope scope, AccessRole role, long expectedRevision, CancellationToken cancellationToken = default) => inner.UpdateAsync(scope, role, expectedRevision, cancellationToken);

        public Task<StoreWriteResult<StoredAccessRole, AccessWriteRejection>> DeleteAsync(TicketScope scope, RoleId id, long expectedRevision, CancellationToken cancellationToken = default) => inner.DeleteAsync(scope, id, expectedRevision, cancellationToken);
    }
}

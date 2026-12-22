using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Core;

namespace TicketFlow.Mcp.Tests;

[TestClass]
public sealed class SelfToolTests
{
    [TestMethod]
    public async Task WhoAmIDescribesTheCallerWithoutProbingSensitivePermissionsByDefault()
    {
        await using var host = await McpTestHost.CreateAsync();
        var auditBefore = await AuditCountAsync(host);
        var (_, me) = await host.CallAsync("whoami", user: null, apiClient: "assistant");
        Assert.AreEqual("apiClient", me.GetProperty("principal").GetProperty("kind").GetString());
        Assert.AreEqual("assistant", me.GetProperty("principal").GetProperty("id").GetString());
        Assert.AreEqual("workspace", me.GetProperty("scope").GetProperty("workspace").GetString());
        Assert.AreEqual("agent", me.GetProperty("roles")[0].GetString());
        var permissions = Strings(me.GetProperty("workspacePermissions"));
        CollectionAssert.Contains(permissions, "conversation:reply");
        CollectionAssert.DoesNotContain(permissions, "conversation:delete");
        CollectionAssert.Contains(Strings(me.GetProperty("notProbed")), "contact:reveal", "Sensitive permissions are not probed by default.");
        Assert.AreEqual(auditBefore, await AuditCountAsync(host), "whoami records no audit events unless sensitive probing is requested.");

        var (_, sensitive) = await host.CallAsync("whoami", new() { ["includeSensitive"] = true }, user: "owner");
        CollectionAssert.Contains(Strings(sensitive.GetProperty("workspacePermissions")), "conversation:delete");
        Assert.IsGreaterThan(auditBefore, await AuditCountAsync(host), "Sensitive probes are audited by Access.");
    }

    [TestMethod]
    public async Task DescribeToolsListsEveryToolIncludingDisabledOnesWithCallerVerdicts()
    {
        await using var host = await McpTestHost.CreateAsync(options => options.Toolsets = TicketFlowToolsets.Conversations);
        var (_, described) = await host.CallAsync("describe_tools", user: "light");
        var tools = described.GetProperty("tools").EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
        CollectionAssert.AreEquivalent(TicketFlowToolCatalog.Tools.Select(tool => tool.Name).ToList(), tools.Keys.ToList());
        Assert.IsTrue(tools["conversations_add_note"].GetProperty("callerHasPermissions").GetBoolean());
        Assert.IsFalse(tools["conversations_reply"].GetProperty("callerHasPermissions").GetBoolean());
        Assert.IsTrue(tools["conversations_reply"].GetProperty("enabledOnServer").GetBoolean());
        Assert.IsFalse(tools["contacts_search"].GetProperty("enabledOnServer").GetBoolean(), "The contacts toolset is not plugged in on this server.");
        CollectionAssert.Contains(Strings(tools["conversations_reply"].GetProperty("grantedByBuiltInRoles")), "agent");
        Assert.AreEqual("conversations", tools["conversations_reply"].GetProperty("toolset").GetString());

        var (_, toolsets) = await host.CallAsync("list_toolsets");
        var conversations = toolsets.GetProperty("toolsets").EnumerateArray().Single(item => string.Equals(item.GetProperty("name").GetString(), "conversations", StringComparison.Ordinal));
        Assert.IsTrue(conversations.GetProperty("enabled").GetBoolean());
        var assist = toolsets.GetProperty("toolsets").EnumerateArray().Single(item => string.Equals(item.GetProperty("name").GetString(), "assist", StringComparison.Ordinal));
        Assert.IsFalse(assist.GetProperty("registered").GetBoolean());
        Assert.AreEqual("contacts_search", TicketFlowToolCatalog.Find("contacts_search")!.Name);
        Assert.AreEqual("toolset-unavailable", McpTestHost.Code((await host.CallAsync("contacts_search")).Content), "Unregistered toolsets are not callable.");
    }

    [TestMethod]
    public async Task ExplainAccessGivesReasonsAndRolesWithoutLeakingResources()
    {
        await using var host = await McpTestHost.CreateAsync();
        var (_, reply) = await host.CallAsync("explain_access", new() { ["tool"] = "conversations_reply" }, user: "viewer");
        Assert.IsFalse(reply.GetProperty("allowed").GetBoolean());
        var decision = reply.GetProperty("permissions")[0];
        Assert.AreEqual("denied", decision.GetProperty("decision").GetString());
        Assert.AreEqual("noMatchingGrant", decision.GetProperty("reason").GetString());
        CollectionAssert.Contains(Strings(decision.GetProperty("grantedByBuiltInRoles")), "agent");

        var (_, masked) = await host.CallAsync("explain_access", new() { ["permission"] = "contact:read", ["contactId"] = host.Contact.Value }, user: "agent");
        Assert.AreEqual("masked", masked.GetProperty("permissions")[0].GetProperty("decision").GetString());
        Assert.AreEqual("contact.email", masked.GetProperty("permissions")[0].GetProperty("maskedFields")[0].GetProperty("field").GetString());
        Assert.DoesNotContain("grace", masked.GetRawText(), StringComparison.Ordinal);

        var (hidden, notVisible) = await host.CallAsync("explain_access", new() { ["permission"] = "conversation:read", ["conversationId"] = host.Conversation.Value }, user: "nobody");
        Assert.IsTrue(hidden);
        Assert.AreEqual("not-found", McpTestHost.Code(notVisible), "Resources the caller cannot read are reported as not found.");

        var (_, unknown) = await host.CallAsync("explain_access", new() { ["permission"] = "events:read" }, user: "owner");
        Assert.AreEqual("unknownPermission", unknown.GetProperty("permissions")[0].GetProperty("reason").GetString(), "the events feature is not installed here.");
        Assert.AreEqual("invalid", McpTestHost.Code((await host.CallAsync("explain_access", new() { ["permission"] = "a:b", ["tool"] = "whoami" })).Content));
    }

    [TestMethod]
    public async Task ToolListIsMarkedOrFilteredByTheCallersPermissions()
    {
        await using (var showAll = await McpTestHost.CreateAsync())
        {
            showAll.Caller.User = "light";
            var tools = (await showAll.Client.ListToolsAsync()).ToDictionary(tool => tool.Name);
            Assert.IsFalse(tools["conversations_reply"].ProtocolTool.Meta!["ticketflow/permitted"]!.GetValue<bool>());
            Assert.IsTrue(tools["conversations_add_note"].ProtocolTool.Meta!["ticketflow/permitted"]!.GetValue<bool>());
            Assert.IsFalse(tools["conversations_delete"].ProtocolTool.Meta!.ContainsKey("ticketflow/permitted"), "Sensitive permissions are not probed for tools/list by default.");
            Assert.IsTrue(tools.ContainsKey("whoami"));
        }
        await using var hide = await McpTestHost.CreateAsync(options => options.ToolList = TicketFlowToolListMode.HideUnpermitted);
        hide.Caller.User = "light";
        var visible = (await hide.Client.ListToolsAsync()).Select(tool => tool.Name).ToList();
        CollectionAssert.DoesNotContain(visible, "conversations_reply");
        CollectionAssert.Contains(visible, "conversations_add_note");
        CollectionAssert.DoesNotContain(visible, "conversations_delete", "Unprobed sensitive tools fail closed under HideUnpermitted.");
        CollectionAssert.Contains(visible, "describe_tools");

        // Unresolvable caller (decisions is null) fails closed for all permission-gated tools under HideUnpermitted.
        hide.Caller.User = null;
        hide.Caller.ApiClient = null;
        var anonVisible = (await hide.Client.ListToolsAsync()).Select(tool => tool.Name).ToList();
        CollectionAssert.DoesNotContain(anonVisible, "conversations_add_note");
        CollectionAssert.DoesNotContain(anonVisible, "conversations_reply");
        CollectionAssert.DoesNotContain(anonVisible, "conversations_delete");
        CollectionAssert.Contains(anonVisible, "whoami");
        CollectionAssert.Contains(anonVisible, "describe_tools");
    }

    [TestMethod]
    public async Task TeamScopedCallersSeeThePermissionsTheyHoldOnTheirTeam()
    {
        await using (var host = await McpTestHost.CreateAsync(options => options.ToolList = TicketFlowToolListMode.HideUnpermitted))
        {
            var (_, me) = await host.CallAsync("whoami", user: "teamagent");
            CollectionAssert.Contains(Strings(me.GetProperty("heldPermissions")), "conversation:reply", "A team-scoped Agent grant holds conversation:reply on its team.");
            CollectionAssert.DoesNotContain(Strings(me.GetProperty("workspacePermissions")), "conversation:reply", "It does not hold it workspace-wide.");

            var (_, described) = await host.CallAsync("describe_tools", new() { ["tool"] = "conversations_reply" }, user: "teamagent");
            Assert.IsTrue(described.GetProperty("tools")[0].GetProperty("callerHasPermissions").GetBoolean());

            host.Caller.User = "teamagent";
            var visible = (await host.Client.ListToolsAsync()).Select(tool => tool.Name).ToList();
            CollectionAssert.Contains(visible, "conversations_reply", "HideUnpermitted keeps tools usable under team/inbox grants.");
            CollectionAssert.Contains(visible, "conversations_start", "Agents hold conversation:create on their team.");
            CollectionAssert.DoesNotContain(visible, "conversations_delete", "Agents do not hold conversation:delete anywhere.");

            Assert.IsFalse((await host.CallAsync("conversations_reply", new() { ["conversationId"] = host.TeamConversation.Value, ["body"] = "On it" }, user: "teamagent")).IsError);
            Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("conversations_reply", new() { ["conversationId"] = host.Conversation.Value, ["body"] = "x" },
                user: "teamagent")).Content), "Outside the team the service still refuses.");
        }
    }

    [TestMethod]
    public async Task WhoAmIReportsIdentityProviderExternalRolesAndFederatedGrantsAndRespectsFederatedOnly()
    {
        await using (var merged = await McpTestHost.CreateAsync(configureAccess: access =>
        {
            access.RoleFederation.Mode = RoleFederationMode.MergeWithLocalGrants;
            access.RoleFederation.StaticMappings["ext-viewer"] = BuiltInRoles.Viewer.Id;
        }))
        {
            await using (var scope = merged.Services.CreateAsyncScope())
            {
                var mappings = scope.ServiceProvider.GetRequiredService<IRoleFederationMappingStore>();
                await mappings.UpsertAsync(
                    new RoleFederationMappingId("okta-agent"),
                    new RoleFederationMapping("okta", "support-agents", BuiltInRoles.Agent.Id, AccessPartition.From(merged.Scope), new WorkspaceGrantScope(merged.Scope.WorkspaceId)),
                    isEnabled: true,
                    "seed");
            }

            // Matching provider activates dynamic mapping + static mapping
            var (_, me) = await merged.CallAsync("whoami", user: "nobody", externalRoles: ["support-agents", "ext-viewer"], identityProvider: "okta");
            var principal = me.GetProperty("principal");
            Assert.AreEqual("okta", principal.GetProperty("identityProvider").GetString());
            CollectionAssert.AreEquivalent(new[] { "ext-viewer", "support-agents" }, Strings(principal.GetProperty("externalRoles")));
            var roles = Strings(me.GetProperty("roles"));
            CollectionAssert.Contains(roles, "agent");
            CollectionAssert.Contains(roles, "viewer");
            var grants = me.GetProperty("grants").EnumerateArray().ToList();
            Assert.IsTrue(grants.Any(g => string.Equals(g.GetProperty("role").GetString(), "agent", StringComparison.Ordinal)
                && string.Equals(g.GetProperty("kind").GetString(), "federated", StringComparison.Ordinal)));
            CollectionAssert.Contains(Strings(me.GetProperty("workspacePermissions")), "conversation:reply");

            // Wrong provider ignores okta-pinned dynamic mapping, keeps static mapping
            var (_, wrongProvider) = await merged.CallAsync("whoami", user: "nobody", externalRoles: ["support-agents", "ext-viewer"], identityProvider: "azuread");
            var wrongRoles = Strings(wrongProvider.GetProperty("roles"));
            CollectionAssert.DoesNotContain(wrongRoles, "agent", "Okta-pinned mapping must not apply to azuread callers.");
            CollectionAssert.Contains(wrongRoles, "viewer");
            CollectionAssert.DoesNotContain(Strings(wrongProvider.GetProperty("workspacePermissions")), "conversation:reply");
        }

        // FederatedOnly mode must NOT report ignored local non-admin allow grants as active, while still showing federated roles and preserved local admin grants.
        await using (var fedOnly = await McpTestHost.CreateAsync(features: false, configureAccess: access =>
        {
            access.RoleFederation.Mode = RoleFederationMode.FederatedOnly;
            access.RoleFederation.StaticMappings["idp-viewer"] = BuiltInRoles.Viewer.Id;
        }))
        {
            // "agent" has a local Agent allow grant, which FederatedOnly ignores; external role grants Viewer.
            var (_, agentFed) = await fedOnly.CallAsync("whoami", user: "agent", externalRoles: ["idp-viewer"], identityProvider: "okta");
            var agentRoles = Strings(agentFed.GetProperty("roles"));
            CollectionAssert.Contains(agentRoles, "viewer");
            CollectionAssert.DoesNotContain(agentRoles, "agent", "Ignored local non-admin allow grants must not appear as active in FederatedOnly mode.");
            CollectionAssert.DoesNotContain(Strings(agentFed.GetProperty("workspacePermissions")), "conversation:reply");
            CollectionAssert.Contains(Strings(agentFed.GetProperty("workspacePermissions")), "conversation:read");

            // "owner" has a local Owner grant; with AllowAdministrativeRoles = false, local admin grant stays preserved for admin permissions.
            var (_, ownerFed) = await fedOnly.CallAsync("whoami", new() { ["includeSensitive"] = true }, user: "owner", externalRoles: ["idp-viewer"], identityProvider: "okta");
            var ownerRoles = Strings(ownerFed.GetProperty("roles"));
            CollectionAssert.Contains(ownerRoles, "owner");
            CollectionAssert.Contains(ownerRoles, "viewer");
            CollectionAssert.Contains(Strings(ownerFed.GetProperty("workspacePermissions")), "access:manage");
        }
    }

    [TestMethod]
    public async Task ToolListHideUnpermittedRespectsAnyOfForBreakGlassAndTenantAdmin()
    {
        await using var host = await McpTestHost.CreateAsync(options =>
        {
            options.ToolList = TicketFlowToolListMode.HideUnpermitted;
            options.ProbeSensitivePermissions = true;
        });

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<IAccessRoleStore>();
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("oncall"), "On-Call", [AccessPermissions.AccessBreakGlass]));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-oncall"), AccessPartition.From(host.Scope), new TicketFlow.Core.UserId("oncall-user"),
                new RoleId("oncall"), new WorkspaceGrantScope(host.Scope.WorkspaceId)));
            // Tenant-scoped Owner + workspace deny of AccessManage & AccessBreakGlass leaves ONLY AccessManageTenant active.
            await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("deny-ws-admin"), "Deny WS Admin", [AccessPermissions.AccessManage, AccessPermissions.AccessBreakGlass]));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-tenant-only"), AccessPartition.From(host.Scope), new TicketFlow.Core.UserId("tenant-only"),
                BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-tenant-only-deny"), AccessPartition.From(host.Scope), new TicketFlow.Core.UserId("tenant-only"),
                new RoleId("deny-ws-admin"), new WorkspaceGrantScope(host.Scope.WorkspaceId), GrantEffect.Deny));

            // Workspace-scoped role with AccessManageTenant must NOT satisfy tenant-only tools.
            await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("ws-tenant-ops"), "WS Tenant Ops", [AccessPermissions.AccessManageTenant]));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-ws-tenant-ops"), AccessPartition.From(host.Scope), new TicketFlow.Core.UserId("ws-tenant-fake"),
                new RoleId("ws-tenant-ops"), new WorkspaceGrantScope(host.Scope.WorkspaceId)));
        }

        host.Caller.User = "oncall-user";
        var onCallTools = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        CollectionAssert.Contains(onCallTools, "access_activate_break_glass");
        CollectionAssert.Contains(onCallTools, "access_list_break_glass");
        CollectionAssert.DoesNotContain(onCallTools, "access_list_roles");
        CollectionAssert.DoesNotContain(onCallTools, "access_list_service_accounts");

        host.Caller.User = "tenant-only";
        var tenantTools = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        // Grant tools and direct tenant-scope create/upsert tools genuinely allow tenant-scope calls under access:manage-tenant.
        CollectionAssert.Contains(tenantTools, "access_list_grants");
        CollectionAssert.Contains(tenantTools, "access_create_grant");
        CollectionAssert.Contains(tenantTools, "access_revoke_grant");
        CollectionAssert.Contains(tenantTools, "access_create_service_account");
        CollectionAssert.Contains(tenantTools, "access_upsert_federation_mapping");
        // Tools backed by AuthorizeBaseAdminAsync refuse explicit Deny(access:manage) before checking access:manage-tenant.
        string[] blockedByPrimaryDeny =
        [
            "access_list_service_accounts",
            "access_set_service_account_enabled",
            "access_delete_service_account",
            "access_list_api_keys",
            "access_issue_api_key",
            "access_revoke_api_key",
            "access_list_federation_mappings",
            "access_delete_federation_mapping",
        ];
        foreach (var blocked in blockedByPrimaryDeny)
            CollectionAssert.DoesNotContain(tenantTools, blocked, $"{blocked} must be hidden when access:manage is explicitly denied.");
        CollectionAssert.DoesNotContain(tenantTools, "access_list_roles");
        CollectionAssert.DoesNotContain(tenantTools, "access_activate_break_glass");

        // Verify describe_tools, explain_access, and actual tool execution agree for explicit Deny(access:manage) + Allow(access:manage-tenant).
        var (_, describedTenant) = await host.CallAsync("describe_tools", new() { ["toolset"] = "access", ["includeSensitive"] = true }, user: "tenant-only");
        var describedByName = describedTenant.GetProperty("tools").EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.IsTrue(describedByName["access_list_grants"].GetProperty("callerHasPermissions").GetBoolean());
        Assert.IsTrue(describedByName["access_create_service_account"].GetProperty("callerHasPermissions").GetBoolean());
        Assert.IsTrue(describedByName["access_upsert_federation_mapping"].GetProperty("callerHasPermissions").GetBoolean());
        foreach (var blocked in blockedByPrimaryDeny)
            Assert.IsFalse(describedByName[blocked].GetProperty("callerHasPermissions").GetBoolean(), $"describe_tools should report {blocked} as not permitted.");

        var (_, explainedBlockedSa) = await host.CallAsync("explain_access", new() { ["tool"] = "access_list_service_accounts" }, user: "tenant-only");
        Assert.IsFalse(explainedBlockedSa.GetProperty("allowed").GetBoolean());
        var (_, explainedBlockedFed) = await host.CallAsync("explain_access", new() { ["tool"] = "access_list_federation_mappings" }, user: "tenant-only");
        Assert.IsFalse(explainedBlockedFed.GetProperty("allowed").GetBoolean());
        var (_, explainedAllowedGrant) = await host.CallAsync("explain_access", new() { ["tool"] = "access_list_grants" }, user: "tenant-only");
        Assert.IsTrue(explainedAllowedGrant.GetProperty("allowed").GetBoolean());
        var (_, explainedAllowedCreateSa) = await host.CallAsync("explain_access", new() { ["tool"] = "access_create_service_account" }, user: "tenant-only");
        Assert.IsTrue(explainedAllowedCreateSa.GetProperty("allowed").GetBoolean());

        // Real tool execution confirms exact parity with advisory outputs.
        Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("access_list_service_accounts", user: "tenant-only")).Content));
        Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("access_list_federation_mappings", user: "tenant-only")).Content));
        Assert.IsFalse((await host.CallAsync("access_list_grants", new() { ["scope"] = "tenant" }, user: "tenant-only")).IsError);
        Assert.IsFalse((await host.CallAsync("access_create_service_account", new() { ["clientId"] = "sa-tenant-ok", ["displayName"] = "Tenant SA", ["scope"] = "tenant" }, user: "tenant-only")).IsError);

        host.Caller.User = "ws-tenant-fake";
        var fakeTenantTools = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        CollectionAssert.DoesNotContain(fakeTenantTools, "access_list_grants");
        CollectionAssert.DoesNotContain(fakeTenantTools, "access_list_service_accounts");

        // Sub-scope TeamGrantScope Deny(access:manage) also blocks PrimaryDenyBlocksFallback tools via ConservativeResources,
        // both when the caller holds access:manage-tenant and when they only hold workspace-scoped access:manage.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            var partition = AccessPartition.From(host.Scope);
            var teamDenied = new UserId("tenant-team-denied-manage");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-ttd-owner"), partition, teamDenied, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-ttd-deny-team"), partition, teamDenied, new RoleId("deny-ws-admin"),
                new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a")), GrantEffect.Deny));

            var wsAdminTeamDenied = new UserId("ws-admin-team-denied-manage");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-watd-admin"), partition, wsAdminTeamDenied, BuiltInRoles.Admin.Id,
                new WorkspaceGrantScope(host.Scope.WorkspaceId)));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-watd-deny-team"), partition, wsAdminTeamDenied, new RoleId("deny-ws-admin"),
                new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a")), GrantEffect.Deny));
        }
        host.Caller.User = "tenant-team-denied-manage";
        var teamDeniedTools = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        CollectionAssert.Contains(teamDeniedTools, "access_list_grants");
        CollectionAssert.DoesNotContain(teamDeniedTools, "access_list_service_accounts");
        CollectionAssert.DoesNotContain(teamDeniedTools, "access_list_federation_mappings");

        host.Caller.User = "ws-admin-team-denied-manage";
        var wsAdminTeamDeniedTools = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        CollectionAssert.DoesNotContain(wsAdminTeamDeniedTools, "access_list_service_accounts");
        CollectionAssert.DoesNotContain(wsAdminTeamDeniedTools, "access_list_federation_mappings");
    }

    [TestMethod]
    public async Task WhoAmITreatsStaffIdentityManageAsAdministrativeInFederatedOnlyMode()
    {
        var staffIdentityManage = new Permission("staff-identity:manage");
        await using var host = await McpTestHost.CreateAsync(
            features: false,
            configureAccess: access =>
            {
                access.RoleFederation.Mode = RoleFederationMode.FederatedOnly;
                access.RoleFederation.AllowAdministrativeRoles = false;
                access.RoleFederation.StaticMappings["idp-staff-admin"] = new RoleId("staff-admin-only");
                access.RoleFederation.StaticMappings["idp-viewer"] = BuiltInRoles.Viewer.Id;
            },
            configureServices: services => services.AddAccessPermissions(new PermissionDefinition(staffIdentityManage, isSensitive: true, description: "Manage staff identities")));

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<IAccessRoleStore>();
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("staff-admin-only"), "Staff Identity Admin", [staffIdentityManage]));
            await grants.CreateAsync(new AccessGrant(
                new GrantId("g-local-staff-admin"),
                AccessPartition.From(host.Scope),
                new UserId("local-staff-admin"),
                new RoleId("staff-admin-only"),
                new WorkspaceGrantScope(host.Scope.WorkspaceId)));
        }

        // Local grant holding only staff-identity:manage is preserved when AllowAdministrativeRoles = false.
        var (_, localAdmin) = await host.CallAsync("whoami", new() { ["includeSensitive"] = true }, user: "local-staff-admin", externalRoles: ["idp-viewer"], identityProvider: "okta");
        CollectionAssert.Contains(Strings(localAdmin.GetProperty("roles")), "staff-admin-only");
        CollectionAssert.Contains(Strings(localAdmin.GetProperty("workspacePermissions")), staffIdentityManage.Value);

        // Federated role holding only staff-identity:manage is stripped and omitted when AllowAdministrativeRoles = false.
        var (_, fedAdmin) = await host.CallAsync("whoami", new() { ["includeSensitive"] = true }, user: "nobody", externalRoles: ["idp-staff-admin", "idp-viewer"], identityProvider: "okta");
        CollectionAssert.DoesNotContain(Strings(fedAdmin.GetProperty("roles")), "staff-admin-only");
        CollectionAssert.Contains(Strings(fedAdmin.GetProperty("roles")), "viewer");
        CollectionAssert.DoesNotContain(Strings(fedAdmin.GetProperty("workspacePermissions")), staffIdentityManage.Value);
    }

    [TestMethod]
    public async Task WhoAmIFiltersExpiredAndFutureLocalGrantsAndExcludesDenyFromRoles()
    {
        await using var host = await McpTestHost.CreateAsync(features: false);
        var now = DateTimeOffset.UtcNow;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            var partition = AccessPartition.From(host.Scope);
            var ws = new WorkspaceGrantScope(host.Scope.WorkspaceId);
            var subject = new TicketFlow.Core.UserId("windowed");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-expired"), partition, subject, BuiltInRoles.Supervisor.Id, ws, validUntil: now.AddMinutes(-5)));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-future"), partition, subject, BuiltInRoles.Admin.Id, ws, validFrom: now.AddMinutes(30)));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-active"), partition, subject, BuiltInRoles.Viewer.Id, ws, validFrom: now.AddMinutes(-5), validUntil: now.AddHours(1)));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-deny"), partition, subject, BuiltInRoles.Agent.Id, ws, GrantEffect.Deny));
        }

        var (_, me) = await host.CallAsync("whoami", user: "windowed");
        var grantRoles = me.GetProperty("grants").EnumerateArray().Select(g => g.GetProperty("role").GetString()!).ToList();
        CollectionAssert.Contains(grantRoles, "viewer");
        CollectionAssert.DoesNotContain(grantRoles, "supervisor", "Expired local grant must be filtered out.");
        CollectionAssert.DoesNotContain(grantRoles, "admin", "Future local grant must be filtered out.");

        var activeRoles = Strings(me.GetProperty("roles"));
        CollectionAssert.AreEquivalent(new[] { "viewer" }, activeRoles, "Only active allow grants should appear in roles.");
    }

    [TestMethod]
    public async Task CoreMcpEnforcesScopeClaimsAndServiceAccountStatusEvenWithCustomResolver()
    {
        await using var host = await McpTestHost.CreateAsync(options => options.ToolList = TicketFlowToolListMode.HideUnpermitted);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var saStore = scope.ServiceProvider.GetRequiredService<IServiceAccountStore>();
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            var partition = AccessPartition.From(host.Scope);

            var activeId = new ApiClientId("sa-active");
            await saStore.CreateAsync(new ServiceAccount(activeId, partition, new WorkspaceGrantScope(host.Scope.WorkspaceId), "Active SA"), "seed");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-sa-active"), partition, activeId, BuiltInRoles.Agent.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId)));

            var disabledId = new ApiClientId("sa-disabled");
            await saStore.CreateAsync(new ServiceAccount(disabledId, partition, new WorkspaceGrantScope(host.Scope.WorkspaceId), "Disabled SA"), "seed");
            await saStore.SetEnabledAsync(partition, disabledId, isEnabled: false, actorPrincipalId: "seed", expectedVersion: 1);
            await grants.CreateAsync(new AccessGrant(new GrantId("g-sa-disabled"), partition, disabledId, BuiltInRoles.Owner.Id, new WorkspaceGrantScope(host.Scope.WorkspaceId)));

            var otherWsId = new ApiClientId("sa-other-ws");
            await saStore.CreateAsync(new ServiceAccount(otherWsId, partition, new WorkspaceGrantScope(new WorkspaceId("other-ws")), "Other WS SA"), "seed");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-sa-other-ws"), partition, otherWsId, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
        }

        // Active in-scope service account succeeds on whoami, tools, and HideUnpermitted tools/list.
        var (activeErr, activeMe) = await host.CallAsync("whoami", user: null, apiClient: "sa-active");
        Assert.IsFalse(activeErr, activeMe.GetRawText());
        Assert.AreEqual("sa-active", activeMe.GetProperty("principal").GetProperty("id").GetString());
        host.Caller.User = null;
        host.Caller.ApiClient = "sa-active";
        CollectionAssert.Contains((await host.Client.ListToolsAsync()).Select(t => t.Name).ToList(), "conversations_reply");

        // Disabled and out-of-scope service accounts are rejected even with custom ResolvePrincipal (including on whoami and tools/list).
        foreach (var rejectedClient in new[] { "sa-disabled", "sa-other-ws" })
        {
            var (whoErr, whoBody) = await host.CallAsync("whoami", user: null, apiClient: rejectedClient);
            Assert.IsTrue(whoErr);
            Assert.AreEqual("unauthenticated", McpTestHost.Code(whoBody));

            var (listErr, listBody) = await host.CallAsync("conversations_list", user: null, apiClient: rejectedClient);
            Assert.IsTrue(listErr);
            Assert.AreEqual("unauthenticated", McpTestHost.Code(listBody));

            host.Caller.User = null;
            host.Caller.ApiClient = rejectedClient;
            var visible = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            CollectionAssert.DoesNotContain(visible, "conversations_reply");
            CollectionAssert.DoesNotContain(visible, "conversations_list");
        }

        // Scope-claim pinning: a ClaimsPrincipal pinned to another workspace or tenant cannot cross boundaries via TicketFlowToolContext.
        host.Caller.User = "owner";
        host.Caller.ApiClient = null;
        var descriptor = TicketFlowToolCatalog.Find("whoami")!;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var wrongWorkspaceUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim("workspace_id", "other-ws")], "test"));
            var wrongWorkspaceCtx = new TicketFlowToolContext(scope.ServiceProvider, wrongWorkspaceUser, descriptor);
            Assert.IsNull(await wrongWorkspaceCtx.ResolvePrincipalAsync(host.Scope.WorkspaceId, CancellationToken.None));
            var wrongWsResult = await wrongWorkspaceCtx.RunAsync(host.Scope.WorkspaceId.Value, _ => Task.FromResult<object>(new { ok = true }), CancellationToken.None);
            Assert.IsTrue(wrongWsResult.IsError);
            Assert.AreEqual("unauthenticated", McpTestHost.Code(wrongWsResult.StructuredContent!.Value));

            var wrongTenantUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", "other-tenant")], "test"));
            var wrongTenantCtx = new TicketFlowToolContext(scope.ServiceProvider, wrongTenantUser, descriptor);
            Assert.IsNull(await wrongTenantCtx.ResolvePrincipalAsync(host.Scope.WorkspaceId, CancellationToken.None));

            var matchingUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", host.Scope.TenantId), new Claim("workspace_id", host.Scope.WorkspaceId.Value)], "test"));
            var matchingCtx = new TicketFlowToolContext(scope.ServiceProvider, matchingUser, descriptor);
            Assert.IsNotNull(await matchingCtx.ResolvePrincipalAsync(host.Scope.WorkspaceId, CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task WorkspaceOnlyToolsReflectWorkspaceScopeAcrossToolListAndDescribeTools()
    {
        string[] workspaceOnlyAccessTools =
        [
            "access_list_roles",
            "access_list_field_policies",
            "access_create_role",
            "access_update_role",
            "access_delete_role",
            "access_create_field_policy",
            "access_update_field_policy",
            "access_delete_field_policy",
        ];

        // 1. Workspace Admin with sub-scope Team(team-a) Deny(access:manage) and Team-only Admin both fail workspace-level access:manage.
        await using (var hideHost = await McpTestHost.CreateAsync(options =>
        {
            options.ToolList = TicketFlowToolListMode.HideUnpermitted;
            options.ProbeSensitivePermissions = true;
        }))
        {
            await SeedWorkspaceOnlyTestUsersAsync(hideHost);

            // Workspace Admin + Team(team-a) Deny(access:manage): all 8 workspace-only role/field-policy tools hidden;
            // access_list_grants remains visible because Team(other) is still permitted.
            hideHost.Caller.User = "ws-admin-subscope-deny";
            var deniedVisible = (await hideHost.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            foreach (var name in workspaceOnlyAccessTools)
                CollectionAssert.DoesNotContain(deniedVisible, name, $"{name} must be hidden when sub-scope deny blocks workspace access:manage.");
            CollectionAssert.Contains(deniedVisible, "access_list_grants");

            var (_, describedDenied) = await hideHost.CallAsync("describe_tools", new() { ["toolset"] = "access", ["includeSensitive"] = true }, user: "ws-admin-subscope-deny");
            var describedDeniedByName = describedDenied.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            foreach (var name in workspaceOnlyAccessTools)
            {
                Assert.IsFalse(describedDeniedByName[name].GetProperty("callerHasPermissions").GetBoolean(), $"describe_tools should report {name} as not permitted.");
                Assert.IsFalse(describedDeniedByName[name].GetProperty("requiredPermissions")[0].GetProperty("callerHas").GetBoolean(), $"describe_tools should report workspace access:manage as not held on {name}.");
            }
            Assert.IsTrue(describedDeniedByName["access_list_grants"].GetProperty("callerHasPermissions").GetBoolean());
            Assert.AreEqual("forbidden", McpTestHost.Code((await hideHost.CallAsync("access_list_roles", user: "ws-admin-subscope-deny")).Content));

            // Team-only Admin (Team(team-a) Allow(Admin)): all 8 workspace-only tools hidden; access_list_grants remains visible.
            hideHost.Caller.User = "team-only-admin";
            var teamAdminVisible = (await hideHost.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            foreach (var name in workspaceOnlyAccessTools)
                CollectionAssert.DoesNotContain(teamAdminVisible, name, $"{name} must be hidden for team-only access:manage holders.");
            CollectionAssert.Contains(teamAdminVisible, "access_list_grants");

            var (_, describedTeamAdmin) = await hideHost.CallAsync("describe_tools", new() { ["toolset"] = "access", ["includeSensitive"] = true }, user: "team-only-admin");
            var describedTeamAdminByName = describedTeamAdmin.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            foreach (var name in workspaceOnlyAccessTools)
                Assert.IsFalse(describedTeamAdminByName[name].GetProperty("callerHasPermissions").GetBoolean(), $"describe_tools should report {name} as not permitted for team-only admin.");
            Assert.IsTrue(describedTeamAdminByName["access_list_grants"].GetProperty("callerHasPermissions").GetBoolean());
            Assert.AreEqual("forbidden", McpTestHost.Code((await hideHost.CallAsync("access_list_roles", user: "team-only-admin")).Content));

            // Full workspace Owner still sees all 8 workspace-only role/field-policy tools.
            hideHost.Caller.User = "owner";
            var ownerVisible = (await hideHost.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            foreach (var name in workspaceOnlyAccessTools)
                CollectionAssert.Contains(ownerVisible, name);

            // Team-scoped Agent (teamagent) must not see workspace-only non-sensitive tools like admin_get_workspace / sla_list_policies / macros_list.
            hideHost.Caller.User = "teamagent";
            var teamAgentVisible = (await hideHost.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            CollectionAssert.Contains(teamAgentVisible, "conversations_reply");
            foreach (var wsTool in new[] { "admin_get_workspace", "admin_list_calendars", "sla_list_policies", "routing_list_policies", "automation_list_rules", "macros_list" })
                CollectionAssert.DoesNotContain(teamAgentVisible, wsTool, $"{wsTool} is workspace-only and must be hidden for team-only Agent.");
        }

        // 2. ShowAll mode marks _meta["ticketflow/permitted"] = false for workspace-only tools when blocked at workspace scope.
        await using (var showAllHost = await McpTestHost.CreateAsync(options =>
        {
            options.ToolList = TicketFlowToolListMode.ShowAll;
            options.ProbeSensitivePermissions = true;
        }))
        {
            await SeedWorkspaceOnlyTestUsersAsync(showAllHost);
            showAllHost.Caller.User = "ws-admin-subscope-deny";
            var marked = (await showAllHost.Client.ListToolsAsync()).ToDictionary(t => t.Name);
            foreach (var name in workspaceOnlyAccessTools)
                Assert.IsFalse(marked[name].ProtocolTool.Meta!["ticketflow/permitted"]!.GetValue<bool>(), $"{name} meta must mark permitted=false.");
            Assert.IsTrue(marked["access_list_grants"].ProtocolTool.Meta!["ticketflow/permitted"]!.GetValue<bool>());
        }

        // 3. Sensitive permission gating: when ProbeSensitivePermissions / includeSensitive is false, sensitive WorkspaceOnly tools
        //    are neither probed nor audited and report null/absent permitted status.
        await using (var noSensitiveHost = await McpTestHost.CreateAsync(options =>
        {
            options.ToolList = TicketFlowToolListMode.ShowAll;
            options.ProbeSensitivePermissions = false;
        }))
        {
            var auditBefore = await AuditCountAsync(noSensitiveHost);
            noSensitiveHost.Caller.User = "owner";
            var listed = (await noSensitiveHost.Client.ListToolsAsync()).ToDictionary(t => t.Name);
            foreach (var name in workspaceOnlyAccessTools)
                Assert.IsFalse(listed[name].ProtocolTool.Meta!.ContainsKey("ticketflow/permitted"), $"{name} must not be probed when ProbeSensitivePermissions is false.");
            var (_, describedNoSensitive) = await noSensitiveHost.CallAsync("describe_tools", new() { ["toolset"] = "access", ["includeSensitive"] = false }, user: "owner");
            foreach (var tool in describedNoSensitive.GetProperty("tools").EnumerateArray())
                Assert.IsFalse(tool.TryGetProperty("callerHasPermissions", out var hasPerms) && hasPerms.ValueKind != JsonValueKind.Null,
                    $"{tool.GetProperty("name").GetString()} must have null/omitted callerHasPermissions when includeSensitive is false.");
            Assert.AreEqual(auditBefore, await AuditCountAsync(noSensitiveHost), "Sensitive workspace-only permissions must not be probed or audited when includeSensitive is false.");
        }
    }

    [TestMethod]
    public async Task BaseAdminServiceAccountAndFederationToolsEnforceWorkspaceOnlyAcrossListDescribeAndExplain()
    {
        string[] baseAdminTools =
        [
            "access_list_service_accounts",
            "access_set_service_account_enabled",
            "access_delete_service_account",
            "access_list_api_keys",
            "access_issue_api_key",
            "access_revoke_api_key",
            "access_list_federation_mappings",
            "access_delete_federation_mapping",
        ];
        string[] scopedCreateTools =
        [
            "access_create_service_account",
            "access_upsert_federation_mapping",
        ];

        await using var host = await McpTestHost.CreateAsync(options =>
        {
            options.ToolList = TicketFlowToolListMode.HideUnpermitted;
            options.ProbeSensitivePermissions = true;
        });

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<IAccessRoleStore>();
            var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
            var partition = AccessPartition.From(host.Scope);
            await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("deny-manage"), "Deny Manage", [AccessPermissions.AccessManage]));

            // 1. Team-only Allow(access:manage) via Admin on team-a: no workspace access:manage, no access:manage-tenant.
            var teamAdmin = new UserId("team-only-sa-admin");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-tosa-allow"), partition, teamAdmin, BuiltInRoles.Admin.Id,
                new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a"))));

            // 2. Tenant Allow(access:manage-tenant) without any Deny(access:manage).
            var tenantOwner = new UserId("tenant-owner-clean");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-toc-owner"), partition, tenantOwner, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));

            // 3. Tenant Allow(access:manage-tenant) + workspace Deny(access:manage).
            var tenantWsDenied = new UserId("tenant-ws-denied");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-twd-owner"), partition, tenantWsDenied, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-twd-deny"), partition, tenantWsDenied, new RoleId("deny-manage"),
                new WorkspaceGrantScope(host.Scope.WorkspaceId), GrantEffect.Deny));

            // 4. Tenant Allow(access:manage-tenant) + team Deny(access:manage).
            var tenantTeamDenied = new UserId("tenant-team-denied");
            await grants.CreateAsync(new AccessGrant(new GrantId("g-ttd2-owner"), partition, tenantTeamDenied, BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
            await grants.CreateAsync(new AccessGrant(new GrantId("g-ttd2-deny"), partition, tenantTeamDenied, new RoleId("deny-manage"),
                new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a")), GrantEffect.Deny));
        }

        // Case 1: Team-only Allow(access:manage) — all 8 base-admin tools are hidden/denied, while scoped create/upsert remain permitted.
        host.Caller.User = "team-only-sa-admin";
        var teamVisible = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        foreach (var name in baseAdminTools)
            CollectionAssert.DoesNotContain(teamVisible, name, $"{name} must be hidden for team-only access:manage.");
        foreach (var name in scopedCreateTools)
            CollectionAssert.Contains(teamVisible, name, $"{name} accepts team targets and must remain visible for team-only access:manage.");

        var (_, describedTeam) = await host.CallAsync("describe_tools", new() { ["toolset"] = "access", ["includeSensitive"] = true }, user: "team-only-sa-admin");
        var describedTeamByName = describedTeam.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        foreach (var name in baseAdminTools)
            Assert.IsFalse(describedTeamByName[name].GetProperty("callerHasPermissions").GetBoolean(), $"describe_tools must report {name} as not permitted for team-only admin.");
        foreach (var name in scopedCreateTools)
            Assert.IsTrue(describedTeamByName[name].GetProperty("callerHasPermissions").GetBoolean(), $"describe_tools must report {name} as permitted for team-only admin.");

        // explain_access on WorkspaceOnly tools evaluates strictly against workspace even when teamId/inboxId is supplied.
        foreach (var name in baseAdminTools.Concat(["access_list_roles"]))
        {
            var (_, explainedTeam) = await host.CallAsync("explain_access", new() { ["tool"] = name, ["teamId"] = "team-a" }, user: "team-only-sa-admin");
            Assert.AreEqual("workspace", explainedTeam.GetProperty("resource").GetString(), $"explain_access on WorkspaceOnly tool {name} must evaluate workspace.");
            Assert.IsFalse(explainedTeam.GetProperty("allowed").GetBoolean(), $"explain_access on {name} with teamId must deny team-only admin.");
        }
        // Contrast: non-WorkspaceOnly tool still evaluates the supplied teamId resource.
        var (_, explainedCreateOnTeam) = await host.CallAsync("explain_access", new() { ["tool"] = "access_create_service_account", ["teamId"] = "team-a" }, user: "team-only-sa-admin");
        Assert.AreEqual("team:team-a", explainedCreateOnTeam.GetProperty("resource").GetString());
        Assert.IsTrue(explainedCreateOnTeam.GetProperty("allowed").GetBoolean());

        // Runtime execution agrees with tools/list, describe_tools and explain_access.
        Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("access_list_service_accounts", user: "team-only-sa-admin")).Content));
        Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("access_list_federation_mappings", user: "team-only-sa-admin")).Content));
        Assert.IsFalse((await host.CallAsync("access_create_service_account", new() { ["clientId"] = "sa-team-a", ["displayName"] = "Team A SA", ["scope"] = "team", ["targetId"] = "team-a" }, user: "team-only-sa-admin")).IsError);

        // Case 2: Tenant Allow(access:manage-tenant) without Deny(access:manage) — all 8 base-admin tools are allowed.
        host.Caller.User = "tenant-owner-clean";
        var tenantCleanVisible = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        foreach (var name in baseAdminTools)
            CollectionAssert.Contains(tenantCleanVisible, name, $"{name} must be visible for tenant owner without deny.");
        var (_, explainedClean) = await host.CallAsync("explain_access", new() { ["tool"] = "access_list_service_accounts", ["teamId"] = "team-a" }, user: "tenant-owner-clean");
        Assert.AreEqual("workspace", explainedClean.GetProperty("resource").GetString());
        Assert.IsTrue(explainedClean.GetProperty("allowed").GetBoolean());
        Assert.IsFalse((await host.CallAsync("access_list_service_accounts", user: "tenant-owner-clean")).IsError);

        // Cases 3 & 4: Tenant Allow(access:manage-tenant) + workspace or team Deny(access:manage) — all 8 base-admin tools are denied.
        foreach (var deniedUser in new[] { "tenant-ws-denied", "tenant-team-denied" })
        {
            host.Caller.User = deniedUser;
            var visible = (await host.Client.ListToolsAsync()).Select(t => t.Name).ToList();
            foreach (var name in baseAdminTools)
                CollectionAssert.DoesNotContain(visible, name, $"{name} must be hidden for {deniedUser}.");
            foreach (var name in scopedCreateTools)
                CollectionAssert.Contains(visible, name, $"{name} must remain visible for {deniedUser}.");

            var (_, explainedDenied) = await host.CallAsync("explain_access", new() { ["tool"] = "access_list_service_accounts", ["teamId"] = "team-a" }, user: deniedUser);
            Assert.AreEqual("workspace", explainedDenied.GetProperty("resource").GetString());
            Assert.IsFalse(explainedDenied.GetProperty("allowed").GetBoolean());
            Assert.AreEqual("forbidden", McpTestHost.Code((await host.CallAsync("access_list_service_accounts", user: deniedUser)).Content));
        }
    }

    private static async Task SeedWorkspaceOnlyTestUsersAsync(McpTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var roles = scope.ServiceProvider.GetRequiredService<IAccessRoleStore>();
        var grants = scope.ServiceProvider.GetRequiredService<IAccessGrantStore>();
        var partition = AccessPartition.From(host.Scope);
        await roles.CreateAsync(host.Scope, new AccessRole(new RoleId("deny-manage"), "Deny Manage", [AccessPermissions.AccessManage]));
        var wsAdminSubscopeDeny = new UserId("ws-admin-subscope-deny");
        await grants.CreateAsync(new AccessGrant(new GrantId("g-wasd-allow"), partition, wsAdminSubscopeDeny, BuiltInRoles.Admin.Id,
            new WorkspaceGrantScope(host.Scope.WorkspaceId)));
        await grants.CreateAsync(new AccessGrant(new GrantId("g-wasd-deny"), partition, wsAdminSubscopeDeny, new RoleId("deny-manage"),
            new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a")), GrantEffect.Deny));

        var teamOnlyAdmin = new UserId("team-only-admin");
        await grants.CreateAsync(new AccessGrant(new GrantId("g-toa-allow"), partition, teamOnlyAdmin, BuiltInRoles.Admin.Id,
            new TeamGrantScope(host.Scope.WorkspaceId, new TeamId("team-a"))));
    }

    private static List<string> Strings(JsonElement array) => [.. array.EnumerateArray().Select(item => item.GetString()!)];

    private static async Task<int> AuditCountAsync(McpTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IAccessAuditSink>();
        return sink is InMemoryAccessAuditSink memory ? memory.Snapshot().Count : 0;
    }
}

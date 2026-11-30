using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Automation;
using TicketFlow.Contacts;
using TicketFlow.Core;
using TicketFlow.Conversations;
using TicketFlow.Reporting;
using TicketFlow.UI.Blazor.Components;
using TicketFlow.UI.Blazor.Infrastructure;
using TicketFlow.Workspaces;

namespace TicketFlow.UI.Blazor.Tests;

[TestClass]
public sealed class NavigationTests
{
    private static readonly Type[] Features = [typeof(IConversationService), typeof(IContactService), typeof(IInboxService), typeof(ITeamService), typeof(IAccessAdministrator), typeof(IAutomationRuleService)];

    [TestMethod]
    public void AgentSeesPermittedSectionsOnly()
    {
        using var context = UiTestSupport.Context(services => services.AddStubs(Features));
        var session = UiTestSupport.Session(context, [AccessPermissions.ConversationRead, AccessPermissions.ContactRead, AccessPermissions.InboxRead]);

        var shell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(session));

        var links = shell.FindAll("a.tf-nav__link").Select(link => link.TextContent.Trim()).ToList();
        CollectionAssert.IsSubsetOf(new[] { "Dashboard", "Conversations", "Contacts", "Inboxes", "Settings" }, links);
        CollectionAssert.DoesNotContain(links, "Access", "access:manage is required for the Access section.");
        CollectionAssert.DoesNotContain(links, "Teams");
        CollectionAssert.DoesNotContain(links, "Automation");
        Assert.IsEmpty(shell.FindAll(".tf-nav__link.is-disabled"));
    }

    [TestMethod]
    public void UnregisteredFeaturesAreHiddenEvenWithPermission()
    {
        using var context = UiTestSupport.Context(services => services.AddStubs(typeof(IConversationService)));
        var session = UiTestSupport.Session(context, [AccessPermissions.ConversationRead, AccessPermissions.ReportView, AccessPermissions.ContactRead]);

        var shell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(session));

        var links = shell.FindAll("a.tf-nav__link").Select(link => link.TextContent.Trim()).ToList();
        CollectionAssert.Contains(links, "Conversations");
        CollectionAssert.DoesNotContain(links, "Reports", "IReportingService is not registered.");
        CollectionAssert.DoesNotContain(links, "Contacts", "IContactService is not registered.");
    }

    [TestMethod]
    public void DisabledSectionsRenderLockedWhenConfigured()
    {
        using var context = UiTestSupport.Context(services =>
        {
            services.AddStubs(Features);
            services.Configure<TicketFlowBlazorUIOptions>(options => options.ShowDisabledSections = true);
        });
        var session = UiTestSupport.Session(context, [AccessPermissions.ConversationRead]);

        var shell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(session));

        var disabled = shell.FindAll(".tf-nav__link.is-disabled").Select(item => item.TextContent.Trim()).ToList();
        CollectionAssert.Contains(disabled, "Access");
        CollectionAssert.Contains(disabled, "Contacts");
        Assert.IsTrue(shell.FindAll("a.tf-nav__link").All(link => !string.Equals(link.TextContent.Trim(), "Access", StringComparison.Ordinal)), "Disabled sections are not links.");
    }

    [TestMethod]
    public void ForbiddenRouteRendersAccessDeniedState()
    {
        using var context = UiTestSupport.Context(services => services.AddStubs(Features));
        var session = UiTestSupport.Session(context, [AccessPermissions.ConversationRead], path: "access");

        var shell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(session).Add(p => p.Route, UiRoutes.Match("access")).Add(p => p.StatusCode, 403));

        StringAssert.Contains(shell.Find(".tf-state__title").TextContent, "Access denied", StringComparison.Ordinal);
    }

    [TestMethod]
    public void RoutesMatchPagesAndIdentifiers()
    {
        Assert.AreEqual(typeof(TicketFlow.UI.Blazor.Pages.DashboardPage), UiRoutes.Match("")!.Component);
        var detail = UiRoutes.Match("conversations/c-1001")!;
        Assert.AreEqual(typeof(TicketFlow.UI.Blazor.Pages.ConversationDetailPage), detail.Component);
        Assert.AreEqual("c-1001", detail.Parameters["Id"]);
        Assert.AreEqual("automation", UiRoutes.Match("automation/rules/tag-refunds")!.Section);
        Assert.AreEqual(typeof(TicketFlow.UI.Blazor.Pages.ServiceAccountsPage), UiRoutes.Match("access/service-accounts")!.Component);
        Assert.AreEqual("access", UiRoutes.Match("access/service-accounts")!.Section);
        Assert.AreEqual(typeof(TicketFlow.UI.Blazor.Pages.RoleFederationPage), UiRoutes.Match("access/federation")!.Component);
        Assert.AreEqual("access", UiRoutes.Match("access/federation")!.Section);
        Assert.IsNull(UiRoutes.Match("conversations/a/b"));
        Assert.IsNull(UiRoutes.Match("unknown"));
        Assert.IsNull(UiRoutes.Match("inboxes/%20"), "Whitespace-only route parameters must be rejected.");
        Assert.IsNull(UiRoutes.Match("teams/%0A"), "Control-character route parameters must be rejected.");
        Assert.IsNull(UiRoutes.Match("automation/rules/bad%00id"), "NUL control-character route parameters must be rejected.");
        Assert.IsNull(UiRoutes.Match("help-center/articles/bad%7Fid"), "DEL control-character route parameters must be rejected.");
    }

    [TestMethod]
    public void AccessSectionAndTabsRespectManageTenantAndBreakGlassPermissions()
    {
        using var context = UiTestSupport.Context(services =>
        {
            services.AddStubs(Features);
            services.AddStubs(typeof(IServiceAccountService), typeof(IRoleFederationService));
        });

        // Break-glass-only user sees Access nav pointing to access/break-glass and only break-glass route is allowed
        var bgSession = UiTestSupport.Session(context, [AccessPermissions.AccessBreakGlass]);
        var bgShell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(bgSession));
        var accessLink = bgShell.FindAll("a.tf-nav__link").Single(link => string.Equals(link.TextContent.Trim(), "Access", StringComparison.Ordinal));
        Assert.AreEqual("/support/access/break-glass", accessLink.GetAttribute("href"));
        Assert.IsTrue(UiNavigation.Allows(bgSession, UiRoutes.Match("access/break-glass")!));
        Assert.IsFalse(UiNavigation.Allows(bgSession, UiRoutes.Match("access")!));
        Assert.IsFalse(UiNavigation.Allows(bgSession, UiRoutes.Match("access/service-accounts")!));

        var bgTabs = context.Render<TicketFlow.UI.Blazor.Pages.AccessTabs>(p => p.AddCascadingValue(bgSession).Add(t => t.Active, "break-glass"));
        var bgTabLabels = bgTabs.FindAll("a").Select(a => a.TextContent.Trim()).ToList();
        CollectionAssert.AreEqual(new[] { "Break-glass" }, bgTabLabels);

        // Tenant-admin-only user sees Access nav pointing to service-accounts and only SA + Federation routes/tabs are allowed
        var tenantSession = UiTestSupport.Session(context, [AccessPermissions.AccessManageTenant]);
        var tenantShell = context.Render<TicketFlowShell>(parameters => parameters.AddCascadingValue(tenantSession));
        var tenantLink = tenantShell.FindAll("a.tf-nav__link").Single(link => string.Equals(link.TextContent.Trim(), "Access", StringComparison.Ordinal));
        Assert.AreEqual("/support/access/service-accounts", tenantLink.GetAttribute("href"));
        Assert.IsTrue(UiNavigation.Allows(tenantSession, UiRoutes.Match("access/service-accounts")!));
        Assert.IsTrue(UiNavigation.Allows(tenantSession, UiRoutes.Match("access/federation")!));
        Assert.IsFalse(UiNavigation.Allows(tenantSession, UiRoutes.Match("access")!));
        Assert.IsFalse(UiNavigation.Allows(tenantSession, UiRoutes.Match("access/break-glass")!));

        var tenantTabs = context.Render<TicketFlow.UI.Blazor.Pages.AccessTabs>(p => p.AddCascadingValue(tenantSession).Add(t => t.Active, "service-accounts"));
        var tenantTabLabels = tenantTabs.FindAll("a").Select(a => a.TextContent.Trim()).ToList();
        CollectionAssert.AreEqual(new[] { "Service Accounts", "Role Federation" }, tenantTabLabels);
    }

    [TestMethod]
    public async Task BreakGlassAndRolePagesFilterAdminRolesRenderApiClientAndCheckOwnerPermissions()
    {
        var scope = UiTestSupport.Scope;
        var partition = AccessPartition.From(scope);
        using var context = UiTestSupport.Context(services =>
        {
            services.AddTicketFlow().AddAccessControl().AddInMemoryAccessStores();
        });

        var grantStore = context.Services.GetRequiredService<IAccessGrantStore>();
        var roleStore = context.Services.GetRequiredService<IAccessRoleStore>();
        var now = TimeProvider.System.GetUtcNow();

        // Seed owner grant for UiTestSupport's "agent" actor + custom role with AccessManageTenant + active ApiClientId break-glass grant
        await grantStore.CreateAsync(new AccessGrant(new GrantId("g-owner"), partition, new TicketFlow.Core.UserId("agent"), BuiltInRoles.Owner.Id, TenantGrantScope.Instance));
        await roleStore.CreateAsync(scope, new AccessRole(new RoleId("tenant-mgr"), "Tenant Manager", [AccessPermissions.AccessManageTenant]));
        await roleStore.CreateAsync(scope, new AccessRole(new RoleId("safe-helper"), "Safe Helper", [AccessPermissions.ConversationRead]));
        await grantStore.CreateAsync(new AccessGrant(new GrantId("g-bg-sa"), partition, new TicketFlow.Core.ApiClientId("sa-emergency"), BuiltInRoles.Supervisor.Id, new WorkspaceGrantScope(scope.WorkspaceId),
            validFrom: now.AddMinutes(-5), validUntil: now.AddHours(1), justification: "Emergency automation", kind: GrantKind.BreakGlass));

        var session = UiTestSupport.Session(context, [AccessPermissions.AccessManage, AccessPermissions.AccessManageTenant, AccessPermissions.AccessBreakGlass]);

        // BreakGlassPage excludes Owner, Admin, and tenant-mgr; includes safe-helper; renders ApiClientId subject
        var bgPage = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(session));
        var options = bgPage.FindAll("#tf-b-role option").Select(o => o.GetAttribute("value")).ToList();
        CollectionAssert.DoesNotContain(options, BuiltInRoles.Owner.Id.Value, "Owner (IncludesAllPermissions) must be excluded from break-glass.");
        CollectionAssert.DoesNotContain(options, BuiltInRoles.Admin.Id.Value, "Admin must be excluded from break-glass.");
        CollectionAssert.DoesNotContain(options, "tenant-mgr", "Custom role with AccessManageTenant must be excluded from break-glass.");
        CollectionAssert.Contains(options, "safe-helper");
        StringAssert.Contains(bgPage.Markup, "sa-emergency", StringComparison.Ordinal);

        // BreakGlassPage denies users lacking both AccessBreakGlass and AccessManage
        var deniedSession = UiTestSupport.Session(context, [AccessPermissions.AccessManageTenant]);
        var deniedBg = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(deniedSession));
        StringAssert.Contains(deniedBg.Markup, "Access denied", StringComparison.Ordinal);

        // AccessRolePage checks every permission checkbox when viewing built-in Owner
        var rolePage = context.Render<TicketFlow.UI.Blazor.Pages.AccessRolePage>(p => p.AddCascadingValue(session).Add(r => r.Id, BuiltInRoles.Owner.Id.Value));
        var checkboxes = rolePage.FindAll("input[type=checkbox][name=permission]");
        Assert.IsNotEmpty(checkboxes);
        Assert.IsTrue(checkboxes.All(cb => cb.HasAttribute("checked")), "Owner role must show every catalog permission checked.");
    }

    private static async Task<BunitContext> AccessWorkspaceContextAsync()
    {
        var scope = UiTestSupport.Scope;
        var context = UiTestSupport.Context(services => services.AddTicketFlow().AddAccessControl().AddInMemoryAccessStores().AddWorkspaces().AddInMemoryWorkspaceStores());
        var inboxes = context.Services.GetRequiredService<IInboxStore>();
        await inboxes.CreateAsync(scope, new Inbox(new InboxId("billing"), "Billing", new ChannelBinding(new ChannelKind("email"), "cfg-billing")));
        await inboxes.CreateAsync(scope, new Inbox(new InboxId("sales"), "Sales", new ChannelBinding(new ChannelKind("email"), "cfg-sales")));
        await context.Services.GetRequiredService<ITeamStore>().CreateAsync(scope, new Team(new TeamId("tier1"), "Tier 1", "First line", []));
        return context;
    }

    private static AccessGrant BreakGlassGrant(string id, GrantSubject subject, GrantScope target, DateTimeOffset now) =>
        new(new GrantId(id), AccessPartition.From(UiTestSupport.Scope), subject, BuiltInRoles.Supervisor.Id, target,
            validFrom: now.AddMinutes(-5), validUntil: now.AddHours(1), justification: "Incident 77 escalation", kind: GrantKind.BreakGlass);

    [TestMethod]
    public async Task BreakGlassPageListsTeamAndInboxElevationsAndOwnElevationsForResponders()
    {
        var scope = UiTestSupport.Scope;
        var partition = AccessPartition.From(scope);
        var now = TimeProvider.System.GetUtcNow();
        using var context = await AccessWorkspaceContextAsync();
        var grants = context.Services.GetRequiredService<IAccessGrantStore>();
        var team = new TeamGrantScope(scope.WorkspaceId, new TeamId("tier1"));
        var inbox = new InboxGrantScope(scope.WorkspaceId, new InboxId("billing"));
        await grants.CreateAsync(BreakGlassGrant("bg-team", new UserId("responder-a"), team, now));
        await grants.CreateAsync(BreakGlassGrant("bg-inbox", new UserId("responder-b"), inbox, now));
        await grants.CreateAsync(BreakGlassGrant("bg-own", new UserId("agent"), inbox, now));
        await grants.CreateAsync(BreakGlassGrant("bg-workspace", new UserId("responder-c"), new WorkspaceGrantScope(scope.WorkspaceId), now));

        // An administrator sees team and inbox activations, not only workspace ones.
        await grants.CreateAsync(new AccessGrant(new GrantId("g-agent-owner"), partition, new UserId("agent"), BuiltInRoles.Owner.Id, new WorkspaceGrantScope(scope.WorkspaceId)));
        var admin = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(UiTestSupport.Session(context, [AccessPermissions.AccessManage])));
        var listed = admin.FindAll("[data-break-glass-grant]").Select(row => row.GetAttribute("data-break-glass-grant")).ToList();
        CollectionAssert.AreEquivalent(new[] { "bg-team", "bg-inbox", "bg-own", "bg-workspace" }, listed);
        Assert.IsFalse(admin.Markup.Contains("No active break-glass grants", StringComparison.Ordinal));

        // A responder without access:manage sees their own elevations, never others', and never a misleading "none".
        Assert.IsInstanceOfType<StoreApplied<StoredAccessGrant>>((await grants.DeleteAsync(partition, new GrantId("g-agent-owner"), 1)).Value);
        await context.Services.GetRequiredService<IAccessRoleStore>().CreateAsync(scope, new AccessRole(new RoleId("responder"), "Responder",
            [AccessPermissions.AccessBreakGlass, AccessPermissions.InboxRead, AccessPermissions.TeamRead]));
        await grants.CreateAsync(new AccessGrant(new GrantId("g-agent-responder"), partition, new UserId("agent"), new RoleId("responder"), new WorkspaceGrantScope(scope.WorkspaceId)));
        var responder = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(UiTestSupport.Session(context, [AccessPermissions.AccessBreakGlass])));
        CollectionAssert.AreEqual(new[] { "bg-own" }, responder.FindAll("[data-break-glass-grant]").Select(row => row.GetAttribute("data-break-glass-grant")).ToList());
        StringAssert.Contains(responder.Markup, "Your own elevations", StringComparison.Ordinal);

        // A viewer whose cached navigation still says access:manage but who cannot list anything sees an explicit notice.
        Assert.IsInstanceOfType<StoreApplied<StoredAccessGrant>>((await grants.DeleteAsync(partition, new GrantId("g-agent-responder"), 1)).Value);
        var stale = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(UiTestSupport.Session(context, [AccessPermissions.AccessManage])));
        Assert.IsNotNull(stale.Find("[data-break-glass-unavailable]"));
        Assert.IsFalse(stale.Markup.Contains("No active break-glass grants", StringComparison.Ordinal), "a refused listing must not claim there are none");
    }

    [TestMethod]
    public async Task AccessFormsOfferOnlyTargetsWithinTheActorAndTargetAccountAuthority()
    {
        var scope = UiTestSupport.Scope;
        var partition = AccessPartition.From(scope);
        using var context = await AccessWorkspaceContextAsync();
        var grants = context.Services.GetRequiredService<IAccessGrantStore>();

        // Inbox-scoped responder: break-glass activation offers only the inbox it may break glass on, never the whole workspace.
        await context.Services.GetRequiredService<IAccessRoleStore>().CreateAsync(scope, new AccessRole(new RoleId("inbox-responder"), "Inbox Responder",
            [AccessPermissions.AccessBreakGlass]));
        await grants.CreateAsync(new AccessGrant(new GrantId("g-agent-viewer"), partition, new UserId("agent"), BuiltInRoles.Viewer.Id, new WorkspaceGrantScope(scope.WorkspaceId)));
        await grants.CreateAsync(new AccessGrant(new GrantId("g-agent-bg-billing"), partition, new UserId("agent"), new RoleId("inbox-responder"),
            new InboxGrantScope(scope.WorkspaceId, new InboxId("billing"))));
        var breakGlass = context.Render<TicketFlow.UI.Blazor.Pages.BreakGlassPage>(p => p.AddCascadingValue(UiTestSupport.Session(context, [AccessPermissions.AccessBreakGlass])));
        CollectionAssert.AreEqual(new[] { "inbox:billing" }, breakGlass.FindAll("#tf-b-scope option").Select(option => option.GetAttribute("value")).ToList());

        // Workspace administrator granting to a narrower service account: only the account's own inbox is offered.
        await grants.CreateAsync(new AccessGrant(new GrantId("g-agent-admin"), partition, new UserId("agent"), BuiltInRoles.Owner.Id, new WorkspaceGrantScope(scope.WorkspaceId)));
        var accounts = context.Services.GetRequiredService<IServiceAccountStore>();
        await accounts.CreateAsync(new ServiceAccount(new ApiClientId("sa-billing"), partition, new InboxGrantScope(scope.WorkspaceId, new InboxId("billing")), "Billing Bot"), "system:test");
        await accounts.CreateAsync(new ServiceAccount(new ApiClientId("sa-workspace"), partition, new WorkspaceGrantScope(scope.WorkspaceId), "Workspace Bot"), "system:test");
        var serviceAccounts = context.Render<TicketFlow.UI.Blazor.Pages.ServiceAccountsPage>(p => p.AddCascadingValue(
            UiTestSupport.Session(context, [AccessPermissions.AccessManage, AccessPermissions.AccessManageTenant])));
        List<string?> GrantScopes(string clientId) => [.. serviceAccounts.Find($"[data-service-account=\"{clientId}\"]")
            .QuerySelectorAll("form select[name=scope] option").Select(option => option.GetAttribute("value"))];
        CollectionAssert.AreEqual(new[] { "inbox:billing" }, GrantScopes("sa-billing"), "a narrower service account is never offered the workspace or sibling targets");
        CollectionAssert.AreEqual(new[] { "workspace", "team:tier1", "inbox:billing", "inbox:sales" }, GrantScopes("sa-workspace"));
    }

    [TestMethod]
    public void MalformedRouteIdsDoNotThrowAndEmbeddedTicketFlowUiSetsNoStore()
    {
        using var context = UiTestSupport.Context(services =>
        {
            services.AddLogging();
            services.AddAntiforgery();
            services.AddStubs(typeof(IInboxService), typeof(ITeamService), typeof(IAutomationRuleService), typeof(TicketFlow.HelpCenter.IHelpCenterService));
        });
        var session = UiTestSupport.Session(context, [AccessPermissions.InboxRead, AccessPermissions.TeamRead, AutomationPermissions.Read, TicketFlow.HelpCenter.HelpCenterPermissions.Read]);

        // Whitespace / control-char IDs fail gracefully with StatePanel instead of throwing ArgumentException (500)
        var inbox = context.Render<TicketFlow.UI.Blazor.Pages.InboxDetailPage>(p => p.AddCascadingValue(session).Add(c => c.Id, "   "));
        StringAssert.Contains(inbox.Markup, "Inbox not available", StringComparison.Ordinal);

        var team = context.Render<TicketFlow.UI.Blazor.Pages.TeamDetailPage>(p => p.AddCascadingValue(session).Add(c => c.Id, "bad\nid"));
        StringAssert.Contains(team.Markup, "Team not available", StringComparison.Ordinal);

        var rule = context.Render<TicketFlow.UI.Blazor.Pages.AutomationRulePage>(p => p.AddCascadingValue(session).Add(c => c.Id, "bad\0rule"));
        StringAssert.Contains(rule.Markup, "Rule not available", StringComparison.Ordinal);

        var article = context.Render<TicketFlow.UI.Blazor.Pages.ArticleEditorPage>(p => p.AddCascadingValue(session).Add(c => c.Id, "   "));
        StringAssert.Contains(article.Markup, "Article not available", StringComparison.Ordinal);

        // Embedded <TicketFlowUI /> sets Cache-Control: no-store
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = context.Services };
        context.Render<TicketFlowUI>(p => p.AddCascadingValue(http).Add(c => c.Path, ""));
        StringAssert.Contains(http.Response.Headers.CacheControl.ToString(), "no-store", StringComparison.Ordinal);
    }
}

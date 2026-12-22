using Microsoft.AspNetCore.Components;
using TicketFlow.Access;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.UI.Blazor.Infrastructure;
using TicketFlow.Workspaces;

namespace TicketFlow.UI.Blazor.Pages;

/// <summary>Base class of UI pages: the cascaded session plus helpers for optional services and display lookups.</summary>
public abstract class UiPageBase : ComponentBase
{
    private readonly Dictionary<ContactId, string> contactNames = [];
    private Dictionary<InboxId, StoredInbox>? inboxById;
    private Dictionary<TeamId, TeamSummary>? teamById;

    [CascadingParameter] public TicketFlowUISession Session { get; set; } = default!;

    protected DateTimeOffset Now { get; } = TimeProvider.System.GetUtcNow();

    protected PrincipalRef Actor => Session.Principal;

    protected CancellationToken Aborted => Session.Aborted;

    protected T? Service<T>() where T : class => Session.Service<T>();

    protected string Url(string path, params (string Key, string? Value)[] query) => Session.Url(path, query);

    protected string? Query(string key) => Session.Query(key);

    /// <summary>Inboxes the viewer can read (first 100), loaded by <see cref="LoadWorkspaceAsync"/>.</summary>
    protected IReadOnlyList<StoredInbox> Inboxes { get; private set; } = [];

    /// <summary>Teams the viewer can read (first 100), loaded by <see cref="LoadWorkspaceAsync"/>.</summary>
    protected IReadOnlyList<TeamSummary> Teams { get; private set; } = [];

    protected async Task LoadWorkspaceAsync()
    {
        var inboxService = Service<IInboxService>();
        var teamService = Service<ITeamService>();
        var inboxTask = inboxService?.ListAsync(Actor, new WorkspacePageRequest(100), Aborted);
        var teamTask = teamService?.ListAsync(Actor, new WorkspacePageRequest(100), Aborted);
        if (inboxTask is not null && teamTask is not null)
            await Task.WhenAll(inboxTask, teamTask);
        if (inboxTask is not null && await inboxTask is TicketValue<WorkspacePage<StoredInbox>> inboxPage)
            SetInboxes(inboxPage.Value.Items);
        if (teamTask is not null && await teamTask is TicketValue<WorkspacePage<TeamSummary>> teamPage)
            SetTeams(teamPage.Value.Items);
    }

    protected async Task LoadInboxesAsync()
    {
        if (Service<IInboxService>() is { } inboxes && await inboxes.ListAsync(Actor, new WorkspacePageRequest(100), Aborted) is TicketValue<WorkspacePage<StoredInbox>> inboxPage)
            SetInboxes(inboxPage.Value.Items);
    }

    protected async Task LoadTeamsAsync()
    {
        if (Service<ITeamService>() is { } teams && await teams.ListAsync(Actor, new WorkspacePageRequest(100), Aborted) is TicketValue<WorkspacePage<TeamSummary>> teamPage)
            SetTeams(teamPage.Value.Items);
    }

    private void SetInboxes(IReadOnlyList<StoredInbox> items)
    {
        Inboxes = items;
        var map = new Dictionary<InboxId, StoredInbox>(items.Count);
        for (var i = 0; i < items.Count; i++)
            map[items[i].Inbox.Id] = items[i];
        inboxById = map;
    }

    private void SetTeams(IReadOnlyList<TeamSummary> items)
    {
        Teams = items;
        var map = new Dictionary<TeamId, TeamSummary>(items.Count);
        for (var i = 0; i < items.Count; i++)
            map[items[i].Id] = items[i];
        teamById = map;
    }

    protected string InboxName(InboxId inbox) => inboxById is not null && inboxById.TryGetValue(inbox, out var found) ? found.Inbox.Name : inbox.Value;

    protected string InboxChannel(InboxId inbox) => inboxById is not null && inboxById.TryGetValue(inbox, out var found) ? found.Inbox.Channel.Kind.Value : "api";

    protected string TeamName(TeamId? team) => team is not { } id ? "No team" : teamById is not null && teamById.TryGetValue(id, out var found) ? found.Name : id.Value;

    protected void SeedContact(ContactView view) => contactNames[view.Id] = UiText.ContactName(view);

    /// <summary>
    /// The open backlog from reporting (current open conversations matching <paramref name="filter"/>), or <see langword="null"/> when
    /// reporting is not registered or the viewer has no report access. Counts come from the store, never from loading pages of rows.
    /// </summary>
    protected async Task<long?> OpenBacklogAsync(TicketFlow.Reporting.ReportFilter? filter = null)
    {
        if (Service<TicketFlow.Reporting.IReportingService>() is not { } reporting || !Session.CanAny(AccessPermissions.ReportView, TicketFlow.Reporting.ReportPermissions.ViewOwn))
            return null;
        var (_, to) = UiFormat.Range(null, null, Now);
        return await reporting.GetOverviewAsync(Actor, new TicketFlow.Reporting.ReportQuery(to.AddDays(-1), to, filter), Aborted)
            is TicketValue<TicketFlow.Reporting.ReportOverview> overview ? overview.Value.OpenBacklog : null;
    }

    protected string ContactName(ContactId contact) => contactNames.TryGetValue(contact, out var name) ? name : "Contact " + Short(contact.Value);

    /// <summary>
    /// Loads contact display names through the authorized contact service (masked or forbidden contacts keep a placeholder). Returns the
    /// contacts it found.
    /// </summary>
    protected async Task<IReadOnlySet<ContactId>> LoadContactsAsync(IEnumerable<ContactId> contacts)
    {
        var found = new HashSet<ContactId>();
        if (Service<IContactService>() is not { } service)
            return found;
        // One batched, authorized read for every contact on the page (IContactService.GetManyAsync).
        foreach (var chunk in contacts.Distinct().Where(contact => !contactNames.ContainsKey(contact)).Chunk(IContactService.MaximumBatch))
            foreach (var view in await service.GetManyAsync(Actor, chunk, Aborted))
            {
                contactNames[view.Id] = UiText.ContactName(view);
                found.Add(view.Id);
            }
        return found;
    }

    /// <summary>Set when a page's fresh, per-request authorization (for example an Access listing) refused the viewer.</summary>
    protected bool Denied { get; set; }

    /// <summary>
    /// Runs an authorized Access listing through <see cref="IAccessAdministrator"/> (a fresh <c>access:manage</c> decision per request, never
    /// the cached navigation snapshot). A refusal sets <see cref="Denied"/> and returns <see langword="null"/>.
    /// </summary>
    protected async Task<T?> AccessListAsync<T>(Func<IAccessAdministrator, Task<TicketResult<T>>> list) where T : class
    {
        if (Service<IAccessAdministrator>() is not { } administrator)
        {
            Denied = true;
            return null;
        }
        switch (await list(administrator))
        {
            case TicketValue<T> listed:
                return listed.Value;
            case TicketFailure:
                Denied = true;
                return null;
        }
        return null;
    }

    /// <summary>
    /// The workspace, team and inbox targets (of the loaded <see cref="Teams"/> and <see cref="Inboxes"/>) on which the viewer holds
    /// <paramref name="permission"/>, decided once per request through <see cref="IAccessEvaluator"/>, and narrowed to the targets
    /// <paramref name="ceiling"/> contains (for example a service account's own scope). Workspace first, then teams, then inboxes;
    /// forms render only these choices and default to the first. Tenant choices are added by pages that check tenant authority.
    /// </summary>
    protected async Task<IReadOnlyList<UiScopeOption>> ScopeOptionsAsync(Permission permission, GrantScope? ceiling = null)
    {
        var scope = Session.Scope;
        var candidates = new List<UiScopeOption>(1 + Teams.Count + Inboxes.Count)
        {
            new("workspace", "Whole workspace", new WorkspaceGrantScope(scope.WorkspaceId), new AccessResource(scope)),
        };
        foreach (var team in Teams)
            candidates.Add(new("team:" + team.Id.Value, "Team · " + team.Name, new TeamGrantScope(scope.WorkspaceId, team.Id), new AccessResource(scope, team: team.Id)));
        foreach (var inbox in Inboxes)
            candidates.Add(new("inbox:" + inbox.Inbox.Id.Value, "Inbox · " + inbox.Inbox.Name, new InboxGrantScope(scope.WorkspaceId, inbox.Inbox.Id),
                new AccessResource(scope, inbox: inbox.Inbox.Id)));
        if (ceiling is not null)
            candidates.RemoveAll(option => !UiScopeOption.Contains(ceiling, option.Scope));
        if (candidates.Count == 0 || Service<IAccessEvaluator>() is not { } evaluator)
            return [];
        var decisions = await evaluator.LoadDecisionContextAsync(Actor, scope, [permission], Aborted);
        var allowed = new List<UiScopeOption>(candidates.Count);
        foreach (var option in candidates)
            if ((await decisions.DecideAsync(permission, option.Resource, Aborted)).IsPermitted)
                allowed.Add(option);
        return allowed;
    }

    protected static string Short(string id) => id.Length > 8 ? id[..8] : id;

    protected static string StatusToken(ConversationStatus status) => UiFormat.Status(status.Kind);
}

/// <summary>A grant-target choice of a UI form: its posted <see cref="Value"/>, label, grant scope and Access resource.</summary>
public sealed record UiScopeOption(string Value, string Label, GrantScope Scope, AccessResource Resource)
{
    /// <summary>Whether <paramref name="container"/> covers <paramref name="candidate"/> (tenant ⊇ workspace ⊇ its teams and inboxes).</summary>
    public static bool Contains(GrantScope container, GrantScope candidate) => container switch
    {
        TenantGrantScope => true,
        WorkspaceGrantScope workspace => candidate switch
        {
            WorkspaceGrantScope other => other.Workspace == workspace.Workspace,
            TeamGrantScope team => team.Workspace == workspace.Workspace,
            InboxGrantScope inbox => inbox.Workspace == workspace.Workspace,
            TenantGrantScope => false,
        },
        TeamGrantScope team => candidate is TeamGrantScope other && other.Workspace == team.Workspace && other.Team == team.Team,
        InboxGrantScope inbox => candidate is InboxGrantScope other && other.Workspace == inbox.Workspace && other.Inbox == inbox.Inbox,
    };

    /// <summary>The posted value of <paramref name="scope"/> (<c>tenant</c>, <c>workspace</c>, <c>team:id</c> or <c>inbox:id</c>).</summary>
    public static string ValueOf(GrantScope scope) => scope switch
    {
        TenantGrantScope => "tenant",
        WorkspaceGrantScope => "workspace",
        TeamGrantScope team => "team:" + team.Team.Value,
        InboxGrantScope inbox => "inbox:" + inbox.Inbox.Value,
    };
}

using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Conversations;
using TicketFlow.Core;

namespace TicketFlow.Automation.Tests;

/// <summary>Interrupted executions whose occurrence is never redelivered, rules sharing a scheduled slot, and pre-plan records.</summary>
[TestClass]
public sealed class AutomationRecoveryTests
{
    private static readonly ConversationId C1 = new("c1");
    private static readonly DateTimeOffset Start = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Slot = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task SchedulerResumesAnInterruptedRunOfARuleDisabledSince()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var rule = Daily("daily", new AddLabelsAction(new LabelId("checked")), new AddNoteAction(new AutomationTemplate("daily check")));
        var created = await fixture.CreateRuleAsync(rule);
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        var crashed = await CrashedAsync(fixture, created.Rule, AutomationTriggerKeys.Scheduled(Slot), AutomationEventKind.Scheduled, leaseUntil: fixture.Clock.GetUtcNow());
        Assert.IsInstanceOfType<TicketValue<StoredAutomationRule>>((await fixture.RulesAsync(service => service.UpdateAsync(fixture.Owner,
            Daily("daily", enabled: false, actions: [.. rule.Actions]), created.Revision))).Value);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));

        var run = await fixture.InScopeAsync(services => services.GetRequiredService<AutomationScheduler>().RunOnceAsync());

        Assert.AreEqual(1, run.Recovered, "The disabled rule's interrupted run is resumed from its persisted plan.");
        var resumed = (await fixture.Get<IAutomationExecutionStore>().GetAsync(fixture.Scope, crashed))!.Execution;
        Assert.AreEqual(AutomationExecutionStatus.Completed, resumed.Status);
        Assert.IsTrue(resumed.Outcomes.All(outcome => outcome.Value is AutomationActionApplied));
        Assert.IsTrue((await fixture.ConversationAsync("c1")).Labels.Contains(new LabelId("checked")));
        Assert.AreEqual(0, (await fixture.InScopeAsync(services => services.GetRequiredService<AutomationScheduler>().RunOnceAsync())).Recovered, "Finished records are never re-run.");
    }

    [TestMethod]
    public async Task ContactFollowerResumesInterruptedRunsWhenNoContactRuleIsEnabledAnyMore()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var rule = Contact("contact", enabled: true);
        var created = await fixture.CreateRuleAsync(rule);
        var crashed = await CrashedAsync(fixture, created.Rule, AutomationTriggerKeys.ContactChange(7), AutomationEventKind.ContactUpdated, leaseUntil: fixture.Clock.GetUtcNow());
        Assert.IsInstanceOfType<TicketValue<StoredAutomationRule>>((await fixture.RulesAsync(service => service.UpdateAsync(fixture.Owner, Contact("contact", enabled: false),
            created.Revision))).Value);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));

        await fixture.InScopeAsync(services => services.GetRequiredService<AutomationContactFollower>().CatchUpAsync(fixture.Scope));

        var resumed = (await fixture.Get<IAutomationExecutionStore>().GetAsync(fixture.Scope, crashed))!.Execution;
        Assert.AreEqual(AutomationExecutionStatus.Completed, resumed.Status, "Advancing the checkpoint must not strand the interrupted run.");
        Assert.AreEqual(ConversationPriority.High, (await fixture.ConversationAsync("c1")).Priority);
    }

    [TestMethod]
    public async Task ContactFollowerResumesInterruptedRunsOnConversationsClosedSince()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var created = await fixture.CreateRuleAsync(Contact("contact", enabled: true));
        var crashed = await CrashedAsync(fixture, created.Rule, AutomationTriggerKeys.ContactChange(7), AutomationEventKind.ContactUpdated, leaseUntil: fixture.Clock.GetUtcNow());
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.ChangeStatusAsync(fixture.Owner, C1, ConversationStatus.Closed))).Value);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));

        await fixture.InScopeAsync(services => services.GetRequiredService<AutomationContactFollower>().CatchUpAsync(fixture.Scope));

        var resumed = (await fixture.Get<IAutomationExecutionStore>().GetAsync(fixture.Scope, crashed))!.Execution;
        Assert.AreNotEqual(AutomationExecutionStatus.Running, resumed.Status, "The interrupted run on a closed conversation is finished, not left half-applied.");
        Assert.HasCount(created.Rule.Actions.Count, resumed.Outcomes);
    }

    [TestMethod]
    public async Task ScheduledRulesSharingASlotNeverStallOnEachOthersLiveLease()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var first = await fixture.CreateRuleAsync(Daily("a-rule", new AddLabelsAction(new LabelId("from-a"))));
        var second = await fixture.CreateRuleAsync(Daily("b-rule", priority: 1, new AddLabelsAction(new LabelId("from-b"))));
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        // Another scheduler is still running rule b-rule's slot on c1 (live lease).
        var foreign = await CrashedAsync(fixture, second.Rule, AutomationTriggerKeys.Scheduled(Slot), AutomationEventKind.Scheduled,
            leaseUntil: fixture.Clock.GetUtcNow().AddMinutes(2));

        var run = await fixture.InScopeAsync(services => services.GetRequiredService<AutomationScheduler>().RunOnceAsync());

        Assert.AreEqual(1, run.Fired, "a-rule fires; only b-rule's own slot waits on b-rule's live lease.");
        Assert.AreEqual(1, run.Retried);
        var labels = (await fixture.ConversationAsync("c1")).Labels;
        Assert.IsTrue(labels.Contains(new LabelId("from-a")));
        Assert.IsFalse(labels.Contains(new LabelId("from-b")));
        var executions = fixture.Get<IAutomationExecutionStore>();
        Assert.AreEqual(AutomationExecutionStatus.Completed, (await executions.FindAsync(fixture.Scope, first.Rule.Id, C1, AutomationTriggerKeys.Scheduled(Slot)))!.Execution.Status);
        Assert.AreEqual(AutomationExecutionStatus.Running, (await executions.GetAsync(fixture.Scope, foreign))!.Execution.Status, "b-rule's record is left to its owner.");
    }

    [TestMethod]
    public async Task AStopProcessingRuleSharingASlotNeverSkipsAnotherScheduledRule()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var first = await fixture.CreateRuleAsync(Daily("a-rule", new AddLabelsAction(new LabelId("from-a"))));
        var stopping = new AutomationRule(new AutomationRuleId("b-rule"), "b-rule", DailyTrigger(), null, [new AddLabelsAction(new LabelId("from-b"))], priority: 1, stopProcessing: true);
        var second = await fixture.CreateRuleAsync(stopping);
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        // b-rule's slot run was interrupted (expired lease); its rule stops processing.
        await CrashedAsync(fixture, second.Rule, AutomationTriggerKeys.Scheduled(Slot), AutomationEventKind.Scheduled, leaseUntil: fixture.Clock.GetUtcNow());

        var run = await fixture.InScopeAsync(services => services.GetRequiredService<AutomationScheduler>().RunOnceAsync());

        Assert.AreEqual(2, run.Fired);
        var labels = (await fixture.ConversationAsync("c1")).Labels;
        Assert.IsTrue(labels.Contains(new LabelId("from-a")), "b-rule's StopProcessing never applies to a-rule's own scheduled run.");
        Assert.IsTrue(labels.Contains(new LabelId("from-b")));
        var executions = fixture.Get<IAutomationExecutionStore>();
        foreach (var rule in new[] { first.Rule.Id, second.Rule.Id })
            Assert.AreEqual(AutomationExecutionStatus.Completed, (await executions.FindAsync(fixture.Scope, rule, C1, AutomationTriggerKeys.Scheduled(Slot)))!.Execution.Status);
    }

    [TestMethod]
    public async Task APrePlanRunningRecordIsFailedOnceItsLeaseHasPassedAndLowerPriorityRulesRun()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var legacy = new AutomationRule(new AutomationRuleId("legacy"), "Legacy", MessageReceivedTrigger.Instance, null,
            [new AddLabelsAction(new LabelId("legacy-1")), new AddLabelsAction(new LabelId("legacy-2"))], priority: 1, stopProcessing: true);
        var lower = new AutomationRule(new AutomationRuleId("lower"), "Lower", MessageReceivedTrigger.Instance, null, [new AddLabelsAction(new LabelId("lower"))], priority: 2);
        var store = fixture.Get<IAutomationExecutionStore>();
        // A record written before action plans and leases were persisted: no plan, no owner, no lease; one action had finished.
        var preUpgrade = new AutomationExecution(Guid.NewGuid(), legacy.Id, C1, "evt:99", AutomationEventKind.MessageReceived, 1, AutomationExecutionStatus.Running, null,
            fixture.Clock.GetUtcNow(), null, legacy.Actions.Count, [new AutomationActionOutcome(new AutomationActionApplied([]))]);
        await store.BeginAsync(fixture.Scope, preUpgrade);
        var occurrence = new AutomationOccurrence(fixture.Scope, C1, AutomationEvent.MessageReceived(99), "evt:99", false, null, null);
        Task<AutomationRunResult> RunAsync() => fixture.InScopeAsync(services => services.GetRequiredService<AutomationRunner>().RunAsync(occurrence, [legacy, lower]));

        Assert.IsTrue((await RunAsync()).Pending, "A pre-plan record started within a lease length may still be owned by a pre-upgrade runner.");
        Assert.AreEqual(AutomationExecutionStatus.Running, (await store.GetAsync(fixture.Scope, preUpgrade.Id))!.Execution.Status);

        fixture.Clock.Advance(TimeSpan.FromMinutes(3));
        var result = await RunAsync();

        Assert.IsFalse(result.Pending, "The occurrence is no longer retried forever.");
        Assert.AreEqual(1, result.Executed);
        var failed = (await store.GetAsync(fixture.Scope, preUpgrade.Id))!.Execution;
        Assert.AreEqual(AutomationExecutionStatus.Failed, failed.Status);
        Assert.IsNotNull(failed.CompletedAt);
        Assert.IsInstanceOfType<AutomationActionApplied>(failed.Outcomes[0].Value, "Finished outcomes are kept.");
        Assert.AreEqual(AutomationRunner.PlanMissingFailure, Assert.IsInstanceOfType<AutomationActionFailed>(failed.Outcomes[1].Value).Code);
        var labels = (await fixture.ConversationAsync("c1")).Labels;
        Assert.IsFalse(labels.Contains(new LabelId("legacy-2")), "Unfinished actions of a record without a plan are never guessed from the current rule.");
        Assert.IsTrue(labels.Contains(new LabelId("lower")), "Lower-priority rules run.");

        var again = await RunAsync();
        Assert.AreEqual(0, again.Executed, "A failed record is never re-run.");
        Assert.IsFalse(again.Pending);
    }

    [TestMethod]
    public async Task RecoveryFailsAPrePlanScheduledRecordInsteadOfRetryingItForever()
    {
        using var fixture = await AutomationFixture.CreateAsync(start: Start);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var store = fixture.Get<IAutomationExecutionStore>();
        var preUpgrade = new AutomationExecution(Guid.NewGuid(), new AutomationRuleId("removed"), C1, AutomationTriggerKeys.Scheduled(Slot), AutomationEventKind.Scheduled, 1,
            AutomationExecutionStatus.Running, null, fixture.Clock.GetUtcNow(), null, 1, []);
        await store.BeginAsync(fixture.Scope, preUpgrade);
        fixture.Clock.Advance(TimeSpan.FromMinutes(3));

        var run = await fixture.InScopeAsync(services => services.GetRequiredService<AutomationScheduler>().RunOnceAsync());

        Assert.AreEqual(1, run.Recovered);
        var failed = (await store.GetAsync(fixture.Scope, preUpgrade.Id))!.Execution;
        Assert.AreEqual(AutomationExecutionStatus.Failed, failed.Status);
        Assert.AreEqual(AutomationRunner.PlanMissingFailure, Assert.IsInstanceOfType<AutomationActionFailed>(failed.Outcomes.Single().Value).Code);
    }

    private static ScheduledTrigger DailyTrigger() => new(new AutomationSchedule("0 9 * * *", "UTC"), [ConversationStatusKind.Open]);

    private static AutomationRule Daily(string id, params AutomationAction[] actions) => Daily(id, enabled: true, actions: actions);

    private static AutomationRule Daily(string id, int priority, params AutomationAction[] actions) =>
        new(new AutomationRuleId(id), id, DailyTrigger(), null, actions, priority: priority);

    private static AutomationRule Daily(string id, bool enabled, AutomationAction[] actions) =>
        new(new AutomationRuleId(id), id, DailyTrigger(), null, actions, enabled: enabled);

    private static AutomationRule Contact(string id, bool enabled) =>
        new(new AutomationRuleId(id), id, ContactUpdatedTrigger.Instance, null,
            [new SetPriorityAction(ConversationPriority.High), new AddNoteAction(new AutomationTemplate("contact changed"))], enabled: enabled);

    /// <summary>A running record left by a crashed runner after it began (no action finished), owned until <paramref name="leaseUntil"/>.</summary>
    private static async Task<Guid> CrashedAsync(AutomationFixture fixture, AutomationRule rule, string triggerKey, AutomationEventKind kind, DateTimeOffset leaseUntil)
    {
        var execution = new AutomationExecution(Guid.NewGuid(), rule.Id, C1, triggerKey, kind, 1, AutomationExecutionStatus.Running, null, fixture.Clock.GetUtcNow(), null,
            rule.Actions.Count, []) { Plan = rule, RuleRevision = rule.StoredRevision, Owner = Guid.NewGuid(), LeaseUntil = leaseUntil };
        Assert.IsInstanceOfType<AutomationExecutionStarted>((await fixture.Get<IAutomationExecutionStore>().BeginAsync(fixture.Scope, execution)).Value);
        return execution.Id;
    }
}

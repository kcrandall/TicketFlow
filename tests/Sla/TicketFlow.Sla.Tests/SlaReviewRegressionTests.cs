using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;
using static TicketFlow.Sla.Tests.SlaScenarios;

namespace TicketFlow.Sla.Tests;

[TestClass]
public sealed class SlaReviewRegressionTests
{
    private static Task<StoredSlaTracker?> TrackerAsync(SlaFixture fixture, string id) => fixture.Get<ISlaTrackerStore>().GetAsync(fixture.Scope, new ConversationId(id));

    [TestMethod]
    public async Task ConcurrentSchedulersSyncsAndDispatcherEmitExactlyOnce()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await VerifyExactlyOnceUnderConcurrencyAsync(fixture);
    }

    [TestMethod]
    public async Task OutboxWritesDoNotReleaseAnotherWorkersLease()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        AdvanceTo(fixture, Monday(14, 30));
        var store = fixture.Get<ISlaTrackerStore>();
        var claim = (await store.ClaimDueAsync(10, TimeSpan.FromMinutes(5))).Single();
        // An outbox-path sync fires the warning while the timer is leased elsewhere; the lease must survive.
        await fixture.InScopeAsync(async services =>
        {
            await services.GetRequiredService<SlaConversationTracker>().SyncAsync(fixture.Scope, new ConversationId("c1"));
            return 0;
        });
        Assert.AreEqual(SlaEventCodec.WarningKind, (await fixture.SlaEventsAsync("c1"))[^1].Kind);
        AdvanceTo(fixture, Monday(14, 33));
        Assert.IsTrue(await store.ReleaseAsync(claim, fixture.Clock.GetUtcNow()), "the lease owner still holds its lease and fence");
    }

    [TestMethod]
    public async Task ForgedSlaEventsDoNotSuppressRealEmissionsAndFailedFlushesBackOff()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday, grantWorker: false);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        var tracker = (await TrackerAsync(fixture, "c1"))!.Tracker;
        Assert.AreEqual("sla-1", tracker.Pending.Single().Key);
        Assert.AreEqual(Friday.AddMinutes(1), tracker.FlushRetryAt, "a refused append defers flushing by TimerRetryDelay");
        Assert.AreEqual(Friday.AddMinutes(1), tracker.Schedule.NextCheckAt);

        // No spin: the timer is not due again until the retry instant.
        AdvanceTo(fixture, Friday.AddSeconds(30));
        Assert.AreEqual(new SlaTimerRunResult(0, 0, 0), await fixture.RunTimersAsync());
        AdvanceTo(fixture, Friday.AddSeconds(90));
        Assert.AreEqual(new SlaTimerRunResult(0, 1, 0), await fixture.RunTimersAsync(), "refused again: deferred, not lost");
        Assert.AreEqual(Friday.AddSeconds(150), (await TrackerAsync(fixture, "c1"))!.Tracker.Schedule.NextCheckAt);
        Assert.AreEqual(new SlaTimerRunResult(0, 0, 0), await fixture.RunTimersAsync());

        // Another conversation:manage holder forges the pending emission's key; it must not count as the SLA worker's.
        var forged = SlaEventCodec.Encode(new SlaAppliedEvent("sla-1", new SlaPolicyId("standard"), 1, 0, "default", SlaClockBasis.BusinessHours, null,
            new SlaTargets(TimeSpan.FromHours(4)), Friday));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.AppendExtensionAsync(fixture.Owner, new ConversationId("c1"), forged))).Value);
        await fixture.GrantWorkerAsync();
        AdvanceTo(fixture, Friday.AddMinutes(3));
        Assert.AreEqual(1, (await fixture.RunTimersAsync()).Evaluated);

        var events = await fixture.SlaEventsWithActorsAsync("c1");
        Assert.AreEqual(2, events.Count(item => string.Equals(item.Event.Kind, SlaEventCodec.AppliedKind, StringComparison.Ordinal)), "the forged and the real event");
        Assert.AreEqual(1, events.Count(item => item.Actor == SlaFixture.Worker));
        tracker = (await TrackerAsync(fixture, "c1"))!.Tracker;
        Assert.AreEqual(0, tracker.Pending.Count);
        Assert.IsNull(tracker.FlushRetryAt);
        Assert.AreEqual(Monday(14), tracker.Schedule.NextCheckAt);
    }

    [TestMethod]
    public async Task UndecidableDuplicateScanKeepsEmissionsPending()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday, grantWorker: false);
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        // More than MaximumDuplicateScanEvents (1000) events after the pending emission's recorded head.
        await fixture.InScopeAsync(async services =>
        {
            var service = services.GetRequiredService<IConversationService>();
            for (var index = 0; index < 1005; index++)
                Assert.IsInstanceOfType<ConversationApplied>((await service.AppendExtensionAsync(fixture.Owner, new ConversationId("c1"),
                    new ExtensionEvent("test.noise", 1, "{}"))).Value);
            return 0;
        });
        await fixture.GrantWorkerAsync();
        AdvanceTo(fixture, Friday.AddMinutes(5));
        Assert.AreEqual(new SlaTimerRunResult(0, 1, 0), await fixture.RunTimersAsync(), "deferred, never appended blindly");
        Assert.AreEqual(0, (await fixture.SlaEventsWithActorsAsync("c1")).Count);
        var tracker = (await TrackerAsync(fixture, "c1"))!.Tracker;
        Assert.AreEqual(1, tracker.Pending.Count);
        Assert.AreEqual(Friday.AddMinutes(6), tracker.FlushRetryAt);
    }

    [TestMethod]
    public async Task ResumedTrackersReplayLabelsInsteadOfUsingTheSnapshot()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await fixture.InScopeAsync(async services =>
        {
            var policies = services.GetRequiredService<ISlaPolicyService>();
            Assert.IsInstanceOfType<TicketValue<StoredSlaPolicy>>((await policies.UpdateAsync(fixture.Owner, new SlaPolicy(new SlaPolicyId("standard"), "VIP only",
                [new SlaRule("vip", new SlaCondition(labels: [new LabelId("vip")]), new SlaTargets(TimeSpan.FromHours(1)), SlaClockBasis.CalendarTime)]), 1)).Value);
            return 0;
        });
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        Assert.IsNull((await TrackerAsync(fixture, "c1"))!.Tracker.Applied);

        // A priority change at +10 min and the vip label at +20 min, synchronized together: the rule applies at +20 min, not +10.
        AdvanceTo(fixture, Friday.AddMinutes(10));
        await fixture.CommandAsync(service => service.SetPriorityAsync(fixture.Owner, new ConversationId("c1"), ConversationPriority.High));
        AdvanceTo(fixture, Friday.AddMinutes(20));
        await fixture.CommandAsync(service => service.UpdateLabelsAsync(fixture.Owner, new ConversationId("c1"), [new LabelId("vip")], []));
        await fixture.InScopeAsync(async services =>
        {
            await services.GetRequiredService<SlaConversationTracker>().SyncAsync(fixture.Scope, new ConversationId("c1"));
            return 0;
        });
        var applied = (SlaAppliedEvent)(await fixture.SlaEventsAsync("c1")).Single().Value!;
        Assert.AreEqual(Friday.AddMinutes(20), applied.At);
        await fixture.DispatchAsync();
        Assert.AreEqual(1, (await fixture.SlaEventsAsync("c1")).Count);
    }

    private static Task UseTieredPolicyAsync(SlaFixture fixture) => fixture.InScopeAsync(async services =>
    {
        var policies = services.GetRequiredService<ISlaPolicyService>();
        Assert.IsInstanceOfType<TicketValue<StoredSlaPolicy>>((await policies.UpdateAsync(fixture.Owner, new SlaPolicy(new SlaPolicyId("standard"), "Tiered",
        [
            new SlaRule("urgent", new SlaCondition([ConversationPriority.Urgent]), new SlaTargets(TimeSpan.FromHours(1)), SlaClockBasis.CalendarTime),
            new SlaRule("vip", new SlaCondition(labels: [new LabelId("vip")]), new SlaTargets(TimeSpan.FromHours(1)), SlaClockBasis.CalendarTime),
            new SlaRule("default", SlaCondition.Always, new SlaTargets(TimeSpan.FromHours(8)), SlaClockBasis.CalendarTime),
        ]), 1)).Value);
        return 0;
    });

    private static async Task AssertNoRetroactiveUrgentBreachAsync(SlaFixture fixture, string id, string urgentRule, DateTimeOffset escalatedAt)
    {
        var events = await fixture.SlaEventsAsync(id);
        var applied = events.Select(item => item.Value).OfType<SlaAppliedEvent>().ToList();
        CollectionAssert.AreEqual(new[] { ("default", Friday), (urgentRule, escalatedAt) }, applied.Select(item => (item.RuleName, item.At)).ToArray(),
            "the first sync applies the creation-time rule first and the escalation only when it happened");
        var breach = events.Select(item => item.Value).OfType<SlaBreachedEvent>().Single();
        Assert.AreEqual(escalatedAt, breach.At, "the urgent target counts only from the escalation (elapsed time carries over), never backdated to creation");
    }

    [TestMethod]
    public async Task DelayedFirstSyncUsesTheCreationTimePriorityInsteadOfTheEscalatedOne()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await UseTieredPolicyAsync(fixture);
        await fixture.StartAsync("c1");
        AdvanceTo(fixture, Friday.AddHours(1));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.SetPriorityAsync(fixture.Owner, new ConversationId("c1"), ConversationPriority.High))).Value);
        AdvanceTo(fixture, Friday.AddHours(3));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.SetPriorityAsync(fixture.Owner, new ConversationId("c1"), ConversationPriority.Urgent))).Value);
        AdvanceTo(fixture, Friday.AddHours(3).AddMinutes(5));
        await fixture.DispatchAsync();
        await AssertNoRetroactiveUrgentBreachAsync(fixture, "c1", "urgent", Friday.AddHours(3));
    }

    [TestMethod]
    public async Task DelayedFirstSyncReconstructsTheCreationTimeLabels()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await UseTieredPolicyAsync(fixture);
        // Labels supplied by the start request have no timeline event and stay; later changes are undone newest first.
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.StartAsync(fixture.Channel, new StartConversationRequest(new InboxId("email"),
            new ContactId("ada"), Labels: [new LabelId("keep"), new LabelId("temp")], InitialMessage: new IncomingMessageDraft("Help please"), Id: new ConversationId("c1"))))).Value);
        AdvanceTo(fixture, Friday.AddHours(1));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.UpdateLabelsAsync(fixture.Owner, new ConversationId("c1"), [new LabelId("other")], [new LabelId("temp")]))).Value);
        AdvanceTo(fixture, Friday.AddHours(2));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.UpdateLabelsAsync(fixture.Owner, new ConversationId("c1"), [new LabelId("temp")], [new LabelId("other")]))).Value);
        AdvanceTo(fixture, Friday.AddHours(3));
        Assert.IsInstanceOfType<ConversationApplied>((await fixture.CommandAsync(service => service.UpdateLabelsAsync(fixture.Owner, new ConversationId("c1"), [new LabelId("vip")], [new LabelId("keep")]))).Value);
        AdvanceTo(fixture, Friday.AddHours(3).AddMinutes(5));
        await fixture.DispatchAsync();
        await AssertNoRetroactiveUrgentBreachAsync(fixture, "c1", "vip", Friday.AddHours(3));
        var stored = (await TrackerAsync(fixture, "c1"))!.Tracker;
        CollectionAssert.AreEqual(new[] { "temp", "vip" }, stored.Access.Labels.Select(label => label.Value).ToArray());
    }

    [TestMethod]
    public async Task EditingTheCalendarNeverChangesBusinessTimeAlreadyEarned()
    {
        // Monday 2026-03-09 09:00 EDT (13:00Z); 16 business hours of first response under Mon-Fri 09:00-17:00 New York.
        var monday = Monday(13);
        using var fixture = await SlaFixture.CreateAsync(monday);
        await fixture.InScopeAsync(async services =>
        {
            Assert.IsInstanceOfType<TicketValue<StoredSlaPolicy>>((await services.GetRequiredService<ISlaPolicyService>().UpdateAsync(fixture.Owner,
                new SlaPolicy(new SlaPolicyId("standard"), "Two days", [new SlaRule("default", SlaCondition.Always, new SlaTargets(TimeSpan.FromHours(16)), SlaClockBasis.BusinessHours)]), 1)).Value);
            return 0;
        });
        await fixture.StartAsync("c1");
        await fixture.DispatchAsync();
        async Task<SlaClockView> FirstResponseAsync() =>
            ((TicketValue<SlaStatusView>)(await fixture.InScopeAsync(services => services.GetRequiredService<ISlaService>().GetStatusAsync(fixture.Supervisor, new ConversationId("c1")))).Value!)
            .Value.Clocks.Single(clock => clock.Metric == SlaMetric.FirstResponse);
        Task SyncAsync() => fixture.InScopeAsync(async services =>
        {
            await services.GetRequiredService<SlaConversationTracker>().SyncAsync(fixture.Scope, new ConversationId("c1"));
            return 0;
        });
        var calendars = fixture.Get<IBusinessCalendarStore>();

        // Tuesday 12:00 EDT: 8 h on Monday + 3 h on Tuesday were earned. Today Monday is marked a holiday.
        AdvanceTo(fixture, monday.AddDays(1).AddHours(3));
        Assert.AreEqual(TimeSpan.FromHours(11), (await FirstResponseAsync()).Elapsed);
        var holiday = SlaFixture.NewYork(CalendarDateOverride.Holiday(new DateOnly(2026, 3, 9), "Retroactive"));
        Assert.IsInstanceOfType<StoreApplied<StoredBusinessCalendar>>((await calendars.UpdateAsync(fixture.Scope, holiday, 1)).Value);
        Assert.AreEqual(TimeSpan.FromHours(11), (await FirstResponseAsync()).Elapsed, "the edit does not erase Monday's earned time (status view)");
        await SyncAsync();
        var synced = (await TrackerAsync(fixture, "c1"))!.Tracker;
        Assert.AreEqual(2L, synced.CalendarRevision, "the tracker settled earlier time and now measures the edited revision");
        Assert.AreEqual(TimeSpan.FromHours(11), synced.Clock(SlaMetric.FirstResponse)!.Elapsed);
        Assert.AreEqual(monday.AddDays(1).AddHours(8), synced.Schedule.DueAt, "5 h remain: due Tuesday 17:00 EDT");
        Assert.IsTrue(SlaTrackerCodec.Deserialize(SlaTrackerCodec.Serialize(synced)) is { CalendarRevision: 2 }, "the revision round-trips");

        // Tuesday 13:00 EDT: Tuesday's hours are cut to 09:00-12:00. The 12:00-13:00 hour already earned stays; only later time changes.
        AdvanceTo(fixture, monday.AddDays(1).AddHours(4));
        var shortened = SlaFixture.NewYork(CalendarDateOverride.Holiday(new DateOnly(2026, 3, 9), "Retroactive"),
            new CalendarDateOverride(new DateOnly(2026, 3, 10), [BusinessHours.From(9, 0, 12, 0)]));
        Assert.IsInstanceOfType<StoreApplied<StoredBusinessCalendar>>((await calendars.UpdateAsync(fixture.Scope, shortened, 2)).Value);
        var view = await FirstResponseAsync();
        Assert.AreEqual(TimeSpan.FromHours(12), view.Elapsed);
        Assert.AreEqual(monday.AddDays(2).AddHours(4), view.DueAt, "4 h remain from Wednesday 09:00 EDT: due 13:00 EDT");

        // The timer (scheduled before the edit) finds the breach at the edited due instant, never earlier.
        AdvanceTo(fixture, monday.AddDays(2).AddHours(5));
        await fixture.RunTimersAsync();
        var breach = (await fixture.SlaEventsAsync("c1")).Select(item => item.Value).OfType<SlaBreachedEvent>().Single();
        Assert.AreEqual(monday.AddDays(2).AddHours(4), breach.At);
        Assert.AreEqual(3L, (await TrackerAsync(fixture, "c1"))!.Tracker.CalendarRevision);
    }

    [TestMethod]
    public void VersionedClockTimeMeasuresEachSpanUnderTheRevisionInForce()
    {
        var before = SlaClockTime.Business(new BusinessCalendarCalculator(SlaFixture.NewYork()), 1);
        var after = SlaClockTime.Business(new BusinessCalendarCalculator(SlaFixture.NewYork(CalendarDateOverride.Holiday(new DateOnly(2026, 3, 9)))), 2);
        var editedAt = Monday(20); // Monday 16:00 EDT
        var time = SlaClockTime.Versioned([(before, editedAt)], after);
        Assert.IsTrue(time.IsVersioned);
        Assert.AreEqual(2L, time.Revision);
        Assert.AreSame(after, SlaClockTime.Versioned([], after));
        Assert.AreEqual(TimeSpan.FromHours(7), time.Between(Monday(13), editedAt), "Monday 09:00-16:00 under the old schedule");
        Assert.AreEqual(TimeSpan.FromHours(7 + 8), time.Between(Monday(13), Monday(13).AddDays(1).AddHours(8)), "then Tuesday under the new one");
        Assert.AreEqual(TimeSpan.Zero, time.Between(editedAt, Monday(21)), "Monday after the edit is a holiday");
        Assert.AreEqual(Monday(19), time.Add(Monday(13), TimeSpan.FromHours(6)));
        Assert.AreEqual(Monday(13).AddDays(1).AddHours(1), time.Add(Monday(13), TimeSpan.FromHours(8)), "the 8th hour falls on Tuesday 10:00 EDT");
        Assert.ThrowsExactly<ArgumentException>(() => SlaClockTime.Versioned([(before, editedAt), (before, editedAt.AddHours(-1))], after));
        Assert.ThrowsExactly<ArgumentException>(() => SlaClockTime.Versioned([(SlaClockTime.Calendar, editedAt)], after));
    }

    [TestMethod]
    public async Task UnknownCalendarTimeZoneFallsBackToCalendarTimeWithoutThrowing()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        var badCalendar = new BusinessCalendar(new BusinessCalendarId("bad-tz"), "Unknown TZ", "Invalid/Zone_Does_Not_Exist",
            [new WeeklyBusinessHours(DayOfWeek.Monday, BusinessHours.From(9, 0, 17, 0))]);
        Assert.IsInstanceOfType<StoreApplied<StoredBusinessCalendar>>((await fixture.Get<IBusinessCalendarStore>().CreateAsync(fixture.Scope, badCalendar)).Value);
        Assert.IsInstanceOfType<StoreApplied<StoredInbox>>((await fixture.Get<IInboxStore>().CreateAsync(fixture.Scope,
            new Inbox(new InboxId("bad-tz-inbox"), "Bad TZ", new ChannelBinding(new ChannelKind("email"), "cfg-bad-tz"),
                new BusinessCalendarId("bad-tz"), new SlaPolicyId("standard")))).Value);

        await fixture.StartAsync("c-bad-tz", inbox: "bad-tz-inbox");
        var dispatch = await fixture.DispatchAsync();
        Assert.AreEqual(0, dispatch.Retried);
        Assert.AreEqual(0, dispatch.DeadLettered);

        var status = await fixture.InScopeAsync(services => services.GetRequiredService<ISlaService>().GetStatusAsync(fixture.Supervisor, new ConversationId("c-bad-tz")));
        var view = ((TicketValue<SlaStatusView>)status.Value!).Value;
        Assert.AreEqual(new SlaPolicyId("standard"), view.Policy);
        Assert.AreEqual(Friday.AddHours(4), view.Clocks.Single(clock => clock.Metric == SlaMetric.FirstResponse).DueAt, "Falls back cleanly to calendar time.");

        AdvanceTo(fixture, Friday.AddHours(3.5));
        var listed = await fixture.InScopeAsync(services => services.GetRequiredService<ISlaService>().ListAsync(fixture.Supervisor, new SlaRiskQuery()));
        var page = ((TicketValue<SlaRiskPage>)listed.Value!).Value;
        Assert.IsTrue(page.Items.Any(item => item.Conversation == new ConversationId("c-bad-tz")));
    }

    [TestMethod]
    public async Task BreachedBusinessClockRunningPastTheCalendarHorizonStillReadsCleanly()
    {
        using var fixture = await SlaFixture.CreateAsync(Friday);
        await fixture.StartAsync("c-ancient");
        await fixture.DispatchAsync();
        AdvanceTo(fixture, Monday(14, 30));
        await fixture.RunTimersAsync();

        // Twelve years later the breached first-response clock is still running: more than the 3,660-day BusinessTimeBetween horizon.
        AdvanceTo(fixture, Friday.AddYears(12));
        var status = await fixture.InScopeAsync(services => services.GetRequiredService<ISlaService>().GetStatusAsync(fixture.Supervisor, new ConversationId("c-ancient")));
        var view = ((TicketValue<SlaStatusView>)status.Value!).Value;
        var firstResponse = view.Clocks.Single(clock => clock.Metric == SlaMetric.FirstResponse);
        Assert.AreEqual(SlaClockState.Running, firstResponse.State);
        Assert.IsTrue(firstResponse.Breached);
        Assert.IsTrue(view.Breached);
        // 12 years of Monday-Friday 09:00-17:00 is roughly 12 * 261 * 8 hours of business time; measured across horizon chunks.
        Assert.IsGreaterThan(TimeSpan.FromHours(12 * 255 * 8), firstResponse.Elapsed);
        Assert.IsLessThan(TimeSpan.FromHours(12 * 262 * 8), firstResponse.Elapsed);

        var listed = await fixture.InScopeAsync(services => services.GetRequiredService<ISlaService>().ListAsync(fixture.Supervisor, new SlaRiskQuery(SlaRiskFilter.Breached)));
        var page = ((TicketValue<SlaRiskPage>)listed.Value!).Value;
        Assert.IsTrue(page.Items.Any(item => item.Conversation == new ConversationId("c-ancient")), "the risk page lists the ancient breached clock");
        await fixture.RunTimersAsync();

        // Absurd spans saturate instead of scanning unboundedly.
        var calculator = new BusinessCalendarCalculator(SlaFixture.NewYork());
        var time = SlaClockTime.Business(calculator);
        var century = time.Between(Friday, Friday.AddYears(300));
        Assert.IsLessThanOrEqualTo(TimeSpan.FromDays(3660 * SlaClockTime.MaximumBusinessChunks), century);
        Assert.IsGreaterThan(TimeSpan.Zero, century);
    }
}

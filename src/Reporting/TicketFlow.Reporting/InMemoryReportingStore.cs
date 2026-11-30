using TicketFlow.Access;
using TicketFlow.Conversations;
using TicketFlow.Core;

namespace TicketFlow.Reporting;

/// <summary>
/// Development-only <see cref="IReportingStore"/>: process-local, bounded (<see cref="MaximumFacts"/>), not durable. Every operation runs
/// under one lock, so projections are atomic and facts are counted exactly once. Aggregates scan the scope's cells.
/// </summary>
public sealed class InMemoryReportingStore : IReportingStore
{
    public const int DefaultMaximumFacts = 1_000_000;

    private readonly Lock gate = new();
    private readonly Dictionary<(TicketScope Scope, ConversationId Conversation), StoredReportConversation> states = [];
    private readonly Dictionary<(TicketScope Scope, Guid Source, ReportMetric Metric), ReportFact> facts = [];
    private readonly Dictionary<CellKey, CellValue> cells = [];
    private readonly Dictionary<(TicketScope Scope, Guid Source, ReportMetric Metric), DateTimeOffset> projectedAt = [];
    private readonly TimeProvider time;
    private DateTimeOffset lastProjectedAt = DateTimeOffset.MinValue;
    private DateTimeOffset? factHorizon;

    public InMemoryReportingStore(int maximumFacts = DefaultMaximumFacts, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumFacts, 1);
        MaximumFacts = maximumFacts;
        this.time = time ?? TimeProvider.System;
    }

    public int MaximumFacts { get; }

    public Task<StoredReportConversation?> GetConversationAsync(TicketScope scope, ConversationId conversation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Require(conversation);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(states.GetValueOrDefault(scope, conversation));
    }

    public Task<ReportWriteResult> ApplyAsync(TicketScope scope, ReportProjection projection, long? expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(projection);
        if (expectedRevision is < 1)
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var key = (scope, projection.State.Conversation);
            var current = states.GetValueOrDefault(key);
            if (current?.Revision != expectedRevision)
                return Task.FromResult<ReportWriteResult>(new ReportWriteConflict(current?.Revision));
            var inserted = new List<ReportFact>();
            var seen = new HashSet<(Guid, ReportMetric)>();
            foreach (var fact in projection.Facts)
                if (seen.Add((fact.SourceId, fact.Metric)) && !facts.ContainsKey(scope, fact.SourceId, fact.Metric))
                    inserted.Add(fact);
            if (facts.Count + inserted.Count > MaximumFacts)
                return Task.FromResult<ReportWriteResult>(new ReportWriteRejected(ReportWriteRejection.CapacityExceeded));
            // Every projection is atomic and immediately visible under the lock, so a strictly increasing projection instant per write
            // keeps the projection feed gap-free without a settle delay.
            var stamp = inserted.Count == 0 ? lastProjectedAt : NextProjectionInstant();
            foreach (var fact in inserted)
            {
                facts[scope, fact.SourceId, fact.Metric] = fact;
                projectedAt[(scope, fact.SourceId, fact.Metric)] = stamp;
                AddCells(scope, fact);
            }
            var stored = new StoredReportConversation(scope, projection.State, (current?.Revision ?? 0) + 1);
            states[key] = stored;
            return Task.FromResult<ReportWriteResult>(new ReportWriteApplied(stored, inserted.Count));
        }
    }

    public Task<ReportWriteResult> DeleteConversationAsync(TicketScope scope, ConversationId conversation, long expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Require(conversation);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedRevision, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var current = states.GetValueOrDefault(scope, conversation);
            if (current?.Revision != expectedRevision)
                return Task.FromResult<ReportWriteResult>(new ReportWriteConflict(current?.Revision));
            states.Remove(scope, conversation);
            return Task.FromResult<ReportWriteResult>(new ReportWriteApplied(current, 0));
        }
    }

    public Task<ReportAggregateResult> AggregateAsync(TicketScope scope, ReportAggregateQuery query, AccessFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        uint metricMask = 0;
        for (var i = 0; i < query.Metrics.Count; i++)
            metricMask |= 1u << (int)query.Metrics[i];
        var labelRows = query.UsesLabelRows;
        var restriction = query.Filter;
        var decisions = new Dictionary<(InboxId, TeamId?, UserId?), bool>();
        var groups = new Dictionary<(int Bucket, string? Group, ReportMetric Metric, int Bin), CellValue>();

        bool Admit(InboxId inbox, TeamId? team, UserId? agent, string? channel, ConversationPriority priority)
        {
            if ((restriction.Inbox is { } i && inbox != i) || (restriction.Team is { } t && team != t) || (restriction.Agent is { } a && agent != a)
                || (restriction.Channel is { } c && !string.Equals(channel, c, StringComparison.Ordinal)) || (restriction.Priority is { } p && priority != p))
                return false;
            var resource = (inbox, team, agent);
            if (!decisions.TryGetValue(resource, out var allowed))
                decisions[resource] = allowed = AccessFilterEvaluator.Matches(filter, ReportResources.Rollup(scope, inbox, team, agent));
            return allowed;
        }

        CellValue GetGroup(DateTimeOffset cell, string? group, ReportMetric metric, int cellBin)
        {
            var bin = query.Histograms && metric.IsDuration ? cellBin : 0;
            var bucket = query.Boundaries.Count == 2 ? 0 : ReportBuckets.IndexOf(query.Boundaries, cell);
            var groupKey = (bucket, group, metric, bin);
            if (!groups.TryGetValue(groupKey, out var total))
                groups[groupKey] = total = new CellValue();
            return total;
        }

        lock (gate)
        {
            if (labelRows)
            {
                // Labels are not rolled up: label groupings and filters are answered from the facts, once per carried label, over the
                // same rollup Access resource (labels unknown).
                foreach (var ((factScope, _, _), fact) in facts)
                {
                    if ((metricMask & (1u << (int)fact.Metric)) == 0 || factScope != scope)
                        continue;
                    var cell = fact.CellStart;
                    if (cell < query.From || cell >= query.To)
                        continue;
                    var d = fact.Dimensions;
                    if (!Admit(d.Inbox, d.Team, d.Agent, d.Channel, d.Priority))
                        continue;
                    var factLabels = d.Labels;
                    for (var i = 0; i < factLabels.Count; i++)
                    {
                        var label = factLabels[i];
                        if (restriction.Label is not { } only || label == only)
                            GetGroup(cell, ReportGroups.Key(query.GroupBy, d.Inbox, d.Team, d.Agent, d.Channel, d.Priority, label), fact.Metric, fact.Bin)
                                .Add(fact.Value);
                    }
                }
            }
            else
                foreach (var (key, value) in cells)
                {
                    if ((metricMask & (1u << (int)key.Metric)) == 0 || key.Scope != scope || key.Start < query.From || key.Start >= query.To
                        || !Admit(key.Inbox, key.Team, key.Agent, key.Channel, key.Priority))
                        continue;
                    GetGroup(key.Start, ReportGroups.Key(query.GroupBy, key.Inbox, key.Team, key.Agent, key.Channel, key.Priority, null), key.Metric, key.Bin)
                        .Add(value);
                }
        }
        var rows = groups
            .OrderBy(pair => pair.Key.Bucket).ThenBy(pair => pair.Key.Group is not null).ThenBy(pair => pair.Key.Group, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Metric).ThenBy(pair => pair.Key.Bin)
            .Take(ReportAggregateQuery.MaximumRows + 1)
            .Select(pair => new ReportAggregateRow(pair.Key.Bucket, pair.Key.Group, pair.Key.Metric, pair.Key.Bin, pair.Value.Count, pair.Value.Sum, pair.Value.Minimum, pair.Value.Maximum))
            .ToList();
        var truncated = rows.Count > ReportAggregateQuery.MaximumRows;
        if (truncated)
            rows.RemoveAt(rows.Count - 1);
        return Task.FromResult(new ReportAggregateResult(rows, truncated));
    }

    public Task<long> CountBacklogAsync(TicketScope scope, ReportFilter query, AccessFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        long count = 0;
        lock (gate)
            foreach (var stored in states.Values)
                if (stored.Scope == scope && stored.State.IsOpen && query.Matches(stored.State.Dimensions())
                    && AccessFilterEvaluator.Matches(filter, ReportResources.Conversation(scope, stored.State)))
                    count++;
        return Task.FromResult(count);
    }

    public Task<ReportFactPage> ListFactsAsync(TicketScope scope, ReportFactQuery query, AccessFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        List<ReportFact> page;
        lock (gate)
        {
            var matches = new List<ReportFact>();
            var after = query.After;
            foreach (var (key, fact) in facts)
            {
                if (key.Scope != scope || fact.OccurredAt < query.From || fact.OccurredAt >= query.To || !query.Filter.Matches(fact.Dimensions))
                    continue;
                if (after is not null && ReportFactQuery.Compare(fact.OccurredAt, fact.SourceId, fact.Metric, after.OccurredAt, after.SourceId, after.Metric) <= 0)
                    continue;
                if (AccessFilterEvaluator.Matches(filter, ReportResources.Fact(scope, fact)))
                    matches.Add(fact);
            }
            matches.Sort(ReportFactQuery.Compare);
            var take = Math.Min(matches.Count, query.Limit + 1);
            page = matches.GetRange(0, take);
        }
        var more = page.Count > query.Limit;
        if (more)
            page.RemoveAt(page.Count - 1);
        return Task.FromResult(new ReportFactPage(page, more ? new ReportFactCursor(page[^1].OccurredAt, page[^1].SourceId, page[^1].Metric) : null));
    }

    public Task<ReportFactFeedPage> ListProjectedFactsAsync(TicketScope scope, ReportFactFeedQuery query, AccessFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        List<ProjectedReportFact> page;
        lock (gate)
        {
            var matches = new List<ProjectedReportFact>();
            var after = query.After;
            foreach (var (key, fact) in facts)
            {
                if (key.Scope != scope)
                    continue;
                var at = projectedAt[(key.Scope, key.Source, key.Metric)];
                if (at < query.ProjectedFrom)
                    continue;
                if (after is not null && ReportFactQuery.Compare(at, fact.SourceId, fact.Metric, after.OccurredAt, after.SourceId, after.Metric) <= 0)
                    continue;
                if (AccessFilterEvaluator.Matches(filter, ReportResources.Fact(scope, fact)))
                    matches.Add(new ProjectedReportFact(fact, at));
            }
            matches.Sort(static (left, right) => ReportFactQuery.Compare(left.ProjectedAt, left.Fact.SourceId, left.Fact.Metric, right.ProjectedAt, right.Fact.SourceId, right.Fact.Metric));
            page = matches.GetRange(0, Math.Min(matches.Count, query.Limit + 1));
        }
        var more = page.Count > query.Limit;
        if (more)
            page.RemoveAt(page.Count - 1);
        return Task.FromResult(new ReportFactFeedPage(page, more ? new ReportFactCursor(page[^1].ProjectedAt, page[^1].Fact.SourceId, page[^1].Fact.Metric) : null));
    }

    public Task<int> PruneFactsAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        RequireLimit(limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (factHorizon is null || olderThan > factHorizon)
                factHorizon = ReportText.Instant(olderThan);
            var doomed = facts.Where(pair => pair.Value.OccurredAt < olderThan).OrderBy(pair => pair.Value.OccurredAt).Take(limit).Select(pair => pair.Key).ToList();
            foreach (var key in doomed)
            {
                facts.Remove(key);
                projectedAt.Remove(key);
            }
            return Task.FromResult(doomed.Count);
        }
    }

    public Task<int> PruneRollupsAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        RequireLimit(limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var doomed = cells.Keys.Where(key => key.Start < olderThan).OrderBy(key => key.Start).Take(limit).ToList();
            foreach (var key in doomed)
                cells.Remove(key);
            return Task.FromResult(doomed.Count);
        }
    }

    public Task<ReportRebuildResult> RebuildRollupsAsync(TicketScope scope, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ReportStoreLimits.RequireRebuildRange(from, to);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (factHorizon is { } horizon && from < horizon)
                return Task.FromResult<ReportRebuildResult>(new ReportRebuildRefused(horizon));
            foreach (var key in cells.Keys.Where(key => key.Scope == scope && key.Start >= from && key.Start < to).ToList())
                cells.Remove(key);
            long counted = 0;
            foreach (var (key, fact) in facts)
                if (key.Scope == scope && fact.CellStart >= from && fact.CellStart < to)
                {
                    AddCells(scope, fact);
                    counted++;
                }
            return Task.FromResult<ReportRebuildResult>(new ReportRebuilt(counted));
        }
    }

    public Task<DateTimeOffset?> GetFactHorizonAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(factHorizon);
    }

    private void AddCells(TicketScope scope, ReportFact fact)
    {
        var dimensions = fact.Dimensions;
        var key = new CellKey(scope, fact.Metric, fact.CellStart, dimensions.Inbox, dimensions.Team, dimensions.Agent, dimensions.Channel, dimensions.Priority, fact.Bin);
        if (!cells.TryGetValue(key, out var value))
            cells[key] = value = new CellValue();
        value.Add(fact.Value);
    }

    private DateTimeOffset NextProjectionInstant()
    {
        var now = ReportText.Instant(time.GetUtcNow());
        lastProjectedAt = now > lastProjectedAt ? now : lastProjectedAt.AddTicks(10);
        return lastProjectedAt;
    }

    private static void Require(ConversationId conversation)
    {
        if (conversation == default)
            throw new ArgumentException("A conversation identifier is required.", nameof(conversation));
    }

    private static void RequireLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ReportStoreLimits.MaximumPrune);
    }

    private readonly record struct CellKey(TicketScope Scope, ReportMetric Metric, DateTimeOffset Start, InboxId Inbox, TeamId? Team, UserId? Agent, string? Channel,
        ConversationPriority Priority, int Bin);

    private sealed class CellValue
    {
        public long Count { get; private set; }
        public long Sum { get; private set; }
        public long Minimum { get; private set; } = long.MaxValue;
        public long Maximum { get; private set; } = long.MinValue;

        public void Add(long value)
        {
            Count++;
            Sum += value;
            Minimum = Math.Min(Minimum, value);
            Maximum = Math.Max(Maximum, value);
        }

        public void Add(CellValue other)
        {
            Count += other.Count;
            Sum += other.Sum;
            Minimum = Math.Min(Minimum, other.Minimum);
            Maximum = Math.Max(Maximum, other.Maximum);
        }
    }
}

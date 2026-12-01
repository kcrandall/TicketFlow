using TicketFlow.Workspaces;

namespace TicketFlow.Sla;

/// <summary>
/// The time basis SLA clocks are measured in: elapsed wall-clock time (<see cref="Calendar"/>) or the open time of a business
/// calendar through <see cref="BusinessCalendarCalculator"/> (<see cref="Business"/>). A business calendar that was edited while a clock
/// ran is measured piecewise (<see cref="Versioned"/>): each span under the revision in force then, so an edit only affects time after
/// it took effect. All SLA business-time math goes through it.
/// </summary>
public sealed class SlaClockTime
{
    private readonly BusinessCalendarCalculator? calculator;
    private readonly SlaClockTime[]? earlier;
    private readonly DateTimeOffset[]? until;

    private SlaClockTime(BusinessCalendarCalculator? calculator, long? revision)
    {
        this.calculator = calculator;
        Revision = revision;
    }

    private SlaClockTime(SlaClockTime current, SlaClockTime[] earlier, DateTimeOffset[] until)
    {
        calculator = current.calculator;
        Revision = current.Revision;
        this.earlier = earlier;
        this.until = until;
    }

    /// <summary>Elapsed wall-clock time.</summary>
    public static SlaClockTime Calendar { get; } = new(null, null);

    /// <param name="calculator">The calendar's calculator.</param>
    /// <param name="revision">The calendar revision the calculator was built from, when known.</param>
    public static SlaClockTime Business(BusinessCalendarCalculator calculator, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(calculator);
        if (revision is < 1)
            throw new ArgumentOutOfRangeException(nameof(revision));
        return new(calculator, revision);
    }

    /// <summary>
    /// A business calendar measured under earlier revisions before their successors took effect: <paramref name="earlier"/> lists, in
    /// order, each earlier revision's time and the instant the next revision took effect (non-decreasing); <paramref name="current"/>
    /// measures from the last of those instants on. Returns <paramref name="current"/> when there is no earlier revision.
    /// </summary>
    public static SlaClockTime Versioned(IReadOnlyList<(SlaClockTime Time, DateTimeOffset Until)> earlier, SlaClockTime current)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        ArgumentNullException.ThrowIfNull(current);
        if (current.calculator is null || current.earlier is not null)
            throw new ArgumentException("The current time must be a single business calendar.", nameof(current));
        if (earlier.Count == 0)
            return current;
        var times = new SlaClockTime[earlier.Count];
        var ends = new DateTimeOffset[earlier.Count];
        for (var i = 0; i < earlier.Count; i++)
        {
            var (time, end) = earlier[i];
            ArgumentNullException.ThrowIfNull(time, nameof(earlier));
            if (time.calculator is null || time.earlier is not null || (i > 0 && end < ends[i - 1]))
                throw new ArgumentException("Earlier revisions are single business calendars in effect order.", nameof(earlier));
            times[i] = time;
            ends[i] = end;
        }
        return new(current, times, ends);
    }

    /// <summary>The calculator (of the current revision), or <see langword="null"/> for calendar time.</summary>
    public BusinessCalendarCalculator? Calculator => calculator;

    /// <summary>The calendar revision measured from now on, or <see langword="null"/> for calendar time or an unknown revision.</summary>
    public long? Revision { get; }

    /// <summary>True when spans before an edit are measured under earlier revisions.</summary>
    public bool IsVersioned => earlier is not null;

    /// <summary>
    /// Most <see cref="BusinessCalendarCalculator.MaximumHorizon"/>-sized chunks one business-time measurement scans (about a century of
    /// wall-clock time); longer spans saturate at the time measured over those chunks.
    /// </summary>
    public const int MaximumBusinessChunks = 10;

    /// <summary>
    /// Measured time in [<paramref name="from"/>, <paramref name="to"/>); zero when <paramref name="to"/> precedes <paramref name="from"/>.
    /// Business-time spans beyond the calculator horizon (a clock left running for more than ten years, typically long breached) are
    /// measured in horizon-sized chunks, at most <see cref="MaximumBusinessChunks"/>; past that the result saturates at the time
    /// measured so far, which is far beyond any SLA target, so reads never fail and stay bounded.
    /// </summary>
    public TimeSpan Between(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
            return TimeSpan.Zero;
        if (earlier is null)
            return Single(from, to);
        var total = TimeSpan.Zero;
        var cursor = from;
        for (var i = 0; i < earlier.Length && cursor < to; i++)
        {
            if (until![i] <= cursor)
                continue;
            var end = until[i] < to ? until[i] : to;
            total += earlier[i].Single(cursor, end);
            cursor = end;
        }
        return cursor < to ? total + Single(cursor, to) : total;
    }

    /// <summary>The earliest instant at which <paramref name="duration"/> of measured time has accumulated since <paramref name="from"/>, or <see langword="null"/> beyond the calculator horizon.</summary>
    public DateTimeOffset? Add(DateTimeOffset from, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return from;
        if (earlier is null)
            return calculator is null ? from + duration : calculator.AddBusinessTime(from, duration);
        var cursor = from;
        var remaining = duration;
        for (var i = 0; i < earlier.Length; i++)
        {
            if (until![i] <= cursor)
                continue;
            var available = earlier[i].Single(cursor, until[i]);
            if (available >= remaining)
                return earlier[i].calculator!.AddBusinessTime(cursor, remaining);
            remaining -= available;
            cursor = until[i];
        }
        return calculator!.AddBusinessTime(cursor, remaining);
    }

    private TimeSpan Single(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
            return TimeSpan.Zero;
        if (calculator is null)
            return to - from;
        var horizon = BusinessCalendarCalculator.MaximumHorizon;
        if (to - from <= horizon)
            return calculator.BusinessTimeBetween(from, to);
        var total = TimeSpan.Zero;
        var cursor = from;
        for (var chunk = 0; chunk < MaximumBusinessChunks && cursor < to; chunk++)
        {
            var end = to - cursor > horizon ? cursor + horizon : to;
            total += calculator.BusinessTimeBetween(cursor, end);
            cursor = end;
        }
        return total;
    }
}

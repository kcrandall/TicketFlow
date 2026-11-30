using TicketFlow.Workspaces;

namespace TicketFlow.Sla;

/// <summary>
/// The time basis SLA clocks are measured in: elapsed wall-clock time (<see cref="Calendar"/>) or the open time of a business
/// calendar through <see cref="BusinessCalendarCalculator"/> (<see cref="Business"/>). All SLA business-time math goes through it.
/// </summary>
public sealed class SlaClockTime
{
    private readonly BusinessCalendarCalculator? calculator;

    private SlaClockTime(BusinessCalendarCalculator? calculator) => this.calculator = calculator;

    /// <summary>Elapsed wall-clock time.</summary>
    public static SlaClockTime Calendar { get; } = new(null);

    public static SlaClockTime Business(BusinessCalendarCalculator calculator) => new(calculator ?? throw new ArgumentNullException(nameof(calculator)));

    /// <summary>The calculator, or <see langword="null"/> for calendar time.</summary>
    public BusinessCalendarCalculator? Calculator => calculator;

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

    /// <summary>The earliest instant at which <paramref name="duration"/> of measured time has accumulated since <paramref name="from"/>, or <see langword="null"/> beyond the calculator horizon.</summary>
    public DateTimeOffset? Add(DateTimeOffset from, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return from;
        return calculator is null ? from + duration : calculator.AddBusinessTime(from, duration);
    }
}

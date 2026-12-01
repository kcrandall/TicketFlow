using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Sla;

/// <summary>Builds the <see cref="SlaClockTime"/> a tracker measures with, honoring calendar edits made since it last measured.</summary>
internal static class SlaCalendarTimes
{
    /// <summary>The business time of one calendar revision, or <see langword="null"/> when its time zone does not resolve.</summary>
    public static SlaClockTime? From(BusinessCalendar calendar, long revision) =>
        WorkspaceTimeZones.TryResolve(calendar.TimeZoneId, out var zone) ? SlaClockTime.Business(new BusinessCalendarCalculator(calendar, zone), revision) : null;

    /// <summary>
    /// The time for a tracker whose running clocks were last measured against revision <paramref name="settled"/> of calendar
    /// <paramref name="id"/> while <paramref name="current"/> is now in force: each retained revision from <paramref name="settled"/> on
    /// measures until its successor took effect, the current one afterwards (see <see cref="SlaClockTime.Versioned"/>). Returns
    /// <paramref name="current"/> when nothing changed, the revision is unknown, or the store keeps no history. When the settled revision
    /// was pruned, the oldest retained revision stands in for the time before it.
    /// </summary>
    public static async Task<SlaClockTime?> ForTrackerAsync(IBusinessCalendarStore store, TicketScope scope, BusinessCalendarId id, long? settled, SlaClockTime? current,
        CancellationToken cancellationToken)
    {
        if (current?.Revision is not { } now || settled is not { } from || from >= now)
            return current;
        var revisions = await store.ListRevisionsAsync(scope, id, from, cancellationToken).ConfigureAwait(false);
        var earlier = new List<(SlaClockTime Time, DateTimeOffset Until)>(revisions.Count);
        var floor = DateTimeOffset.MinValue;
        for (var i = 0; i + 1 < revisions.Count && revisions[i].Revision < now; i++)
        {
            var until = revisions[i + 1].EffectiveAt;
            if (until < floor)
                until = floor;
            floor = until;
            // An unresolvable earlier time zone cannot be measured; the next revision stands in for its span.
            if (From(revisions[i].Calendar, revisions[i].Revision) is { } time)
                earlier.Add((time, until));
        }
        return SlaClockTime.Versioned(earlier, current);
    }
}

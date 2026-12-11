using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;

namespace TicketFlow.Realtime.SignalR;

/// <summary>
/// Server-side typing throttle per connection and conversation: at most one typing event per
/// <see cref="TicketFlowSignalROptions.TypingThrottleInterval"/>, except that a stop after a start is always forwarded once. Throttled
/// calls succeed without publishing.
/// </summary>
public sealed class RealtimeTypingThrottle
{
    private readonly ConcurrentDictionary<string, Dictionary<string, (bool Typing, long AtTimestamp)>> connections = new(StringComparer.Ordinal);
    private readonly TimeSpan interval;
    private readonly TimeProvider time;
    private readonly bool useSystemClock;
    private readonly long exactIntervalTimestampDelta;

    public RealtimeTypingThrottle(IOptions<TicketFlowSignalROptions> options, TimeProvider time)
    {
        interval = (options ?? throw new ArgumentNullException(nameof(options))).Value.TypingThrottleInterval;
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        useSystemClock = ReferenceEquals(this.time, TimeProvider.System);
        var frequency = useSystemClock ? Stopwatch.Frequency : this.time.TimestampFrequency;
        exactIntervalTimestampDelta = interval > TimeSpan.Zero && interval <= TimeSpan.FromMinutes(1)
            ? ComputeExactTimestampDelta(frequency, interval)
            : 0;
    }

    private TimeSpan Interval => interval >= TimeSpan.Zero && interval <= TimeSpan.FromMinutes(1)
        ? interval
        : throw new InvalidOperationException("TicketFlowSignalROptions.TypingThrottleInterval must be 0 to 1 minute.");

    /// <summary>True when the typing change should be published (and records it).</summary>
    public bool Allow(string connectionId, string conversation, bool typing)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        ArgumentNullException.ThrowIfNull(conversation);
        var perConnection = connections.GetOrAdd(connectionId, static _ => new Dictionary<string, (bool, long)>(StringComparer.Ordinal));
        var now = GetTimestamp();
        var minInterval = Interval;
        lock (perConnection)
        {
            if (perConnection.Count >= 256 && !perConnection.ContainsKey(conversation))
                return false;
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(perConnection, conversation, out var exists);
            if (exists && IsWithinThrottleWindow(entry.AtTimestamp, now, minInterval) && !(entry.Typing && !typing))
                return false;
            entry = (typing, now);
            return true;
        }
    }

    public void Forget(string connectionId)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        connections.TryRemove(connectionId, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetTimestamp() =>
        useSystemClock ? Stopwatch.GetTimestamp() : time.GetTimestamp();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsWithinThrottleWindow(long recordedAtTimestamp, long nowTimestamp, TimeSpan minInterval)
    {
        if (minInterval <= TimeSpan.Zero)
            return false;

        if (exactIntervalTimestampDelta > 0)
            return unchecked(nowTimestamp - recordedAtTimestamp) < exactIntervalTimestampDelta;

        return (useSystemClock
            ? Stopwatch.GetElapsedTime(recordedAtTimestamp, nowTimestamp)
            : time.GetElapsedTime(recordedAtTimestamp, nowTimestamp)) < minInterval;
    }

    private static long ComputeExactTimestampDelta(long timestampFrequency, TimeSpan window)
    {
        if (timestampFrequency <= 0 || window.Ticks <= 0)
            return 0;

        if (timestampFrequency == TimeSpan.TicksPerSecond)
            return window.Ticks;

        if (timestampFrequency % TimeSpan.TicksPerSecond == 0)
        {
            var scale = timestampFrequency / TimeSpan.TicksPerSecond;
            if (window.Ticks <= long.MaxValue / scale)
                return window.Ticks * scale;
        }
        else if (TimeSpan.TicksPerSecond % timestampFrequency == 0)
        {
            var divisor = TimeSpan.TicksPerSecond / timestampFrequency;
            if (window.Ticks % divisor == 0)
                return window.Ticks / divisor;
        }

        return 0;
    }
}

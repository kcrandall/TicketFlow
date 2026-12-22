namespace TicketFlow.Workspaces;

/// <summary>What a new conversation takes from the previous conversation on the same channel thread.</summary>
[Flags]
public enum InboxCarryOver
{
    None = 0,
    Assignee = 1,
    Team = 2,
    Labels = 4,
    Priority = 8,
}

/// <summary>
/// How an inbox splits an endless channel thread into conversations. Applies only to channels that keep one thread per customer
/// (WhatsApp, Telegram, Apple Messages for Business, SMS); email and other threaded channels ignore it.
/// </summary>
public sealed record InboxThreadSettings
{
    public static readonly TimeSpan MaximumResolvedGracePeriod = TimeSpan.FromDays(30);

    /// <summary>One conversation per thread, no grace period, nothing carried over.</summary>
    public static InboxThreadSettings Default { get; } = new();

    /// <param name="lockToSingleConversation">Reopen the resolved conversation when the customer writes again, instead of starting a new one.</param>
    /// <param name="resolvedGracePeriod">When unlocked: how long after resolution (or the last agent reply, if later) a message still reopens. Whole seconds, 0 to 30 days.</param>
    /// <param name="carryOver">What a new conversation takes from the previous one on the thread.</param>
    public InboxThreadSettings(bool lockToSingleConversation = true, TimeSpan resolvedGracePeriod = default, InboxCarryOver carryOver = InboxCarryOver.None)
    {
        if (resolvedGracePeriod < TimeSpan.Zero || resolvedGracePeriod > MaximumResolvedGracePeriod || resolvedGracePeriod.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentOutOfRangeException(nameof(resolvedGracePeriod), "Grace periods are whole seconds from 0 to 30 days.");
        if ((carryOver & ~(InboxCarryOver.Assignee | InboxCarryOver.Team | InboxCarryOver.Labels | InboxCarryOver.Priority)) != InboxCarryOver.None)
            throw new ArgumentOutOfRangeException(nameof(carryOver));
        LockToSingleConversation = lockToSingleConversation;
        ResolvedGracePeriod = resolvedGracePeriod;
        CarryOver = carryOver;
    }

    /// <summary>True: one conversation holds the whole thread. False: a message after resolution starts a new conversation.</summary>
    public bool LockToSingleConversation { get; }

    public TimeSpan ResolvedGracePeriod { get; }
    public InboxCarryOver CarryOver { get; }
}

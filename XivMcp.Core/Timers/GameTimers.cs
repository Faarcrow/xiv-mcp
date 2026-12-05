using System;

namespace XivMcp.Timers;

/// <summary>One timer: what it is, its state in words, the moment it names (a reset, or when something is ready), and the tool with the details.</summary>
public sealed record TimerRow(string Name, string Status, DateTime? At = null, string? Details = null);

/// <summary>Game timers from the values the game keeps (timestamps, counts), as get_timers shows them.</summary>
public static class GameTimers
{
    /// <summary>The next weekly reset: Tuesday 08:00 UTC (custom deliveries and the Fashion Report in the Timers window, 2026-12-05).</summary>
    public static DateTime NextWeeklyReset(DateTime utcNow)
    {
        var at = utcNow.Date.AddHours(8);
        while (at.DayOfWeek != DayOfWeek.Tuesday || at <= utcNow) at = at.AddDays(1);
        return at;
    }

    /// <summary>A unix timestamp in seconds as UTC, or null when the game holds none (0).</summary>
    public static DateTime? FromUnix(long seconds) => seconds > 0 ? DateTime.UnixEpoch.AddSeconds(seconds) : null;

    /// <summary>
    /// A timer the game keeps as the moment something is ready: <paramref name="ready"/> once it has passed, <paramref name="waiting"/>
    /// before, <paramref name="none"/> without a moment.
    /// </summary>
    public static TimerRow Moment(string name, long unixSeconds, DateTime utcNow, string ready, string waiting, string none, string? details = null) =>
        FromUnix(unixSeconds) is not { } at ? new TimerRow(name, none, null, details)
        : at <= utcNow ? new TimerRow(name, ready, at, details)
        : new TimerRow(name, waiting, at, details);

    /// <summary>Ventures as the Timers window counts them: of the retainers on a venture, how many are back; the next return.</summary>
    public static (int Back, int Out, DateTime? NextReturn) Ventures(ReadOnlySpan<(ushort VentureId, uint Complete)> retainers, DateTime utcNow)
    {
        int back = 0, out_ = 0;
        DateTime? next = null;
        foreach (var (venture, complete) in retainers)
        {
            if (venture == 0 || FromUnix(complete) is not { } at) continue;
            out_++;
            if (at <= utcNow) back++;
            else if (next is null || at < next) next = at;
        }
        return (back, out_, next);
    }
}

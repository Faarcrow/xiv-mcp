using System;

namespace XivMcp.Timers;

/// <summary>
/// The game's resets: daily at 15:00 UTC (allied society allowances, the day's daily quests), weekly on Tuesday at 08:00 UTC (custom
/// deliveries and the Fashion Report's themes, as the Timers window showed them 2026-12-05).
/// </summary>
public static class GameResets
{
    public static readonly TimeSpan DailyAt = TimeSpan.FromHours(15);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>The first daily reset after <paramref name="utc"/>.</summary>
    public static DateTime NextDaily(DateTime utc)
    {
        var today = utc.Date + DailyAt;
        return utc < today ? today : today.AddDays(1);
    }

    /// <summary>The weekly reset at or before <paramref name="utc"/>.</summary>
    public static DateTime LastWeekly(DateTime utc)
    {
        var tuesday = utc.Date.AddDays(-(((int)utc.DayOfWeek - (int)DayOfWeek.Tuesday + 7) % 7)).AddHours(8);
        return tuesday > utc ? tuesday - Week : tuesday;
    }

    /// <summary>The first weekly reset after <paramref name="utc"/>.</summary>
    public static DateTime NextWeekly(DateTime utc) => LastWeekly(utc) + Week;
}

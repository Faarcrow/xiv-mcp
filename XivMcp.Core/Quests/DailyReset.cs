using System;

namespace XivMcp.Quests;

/// <summary>The game's daily reset at 15:00 UTC: the allied society allowances and the day's daily quests start over.</summary>
public static class DailyReset
{
    public static readonly TimeSpan TimeOfDay = TimeSpan.FromHours(15);

    /// <summary>The first reset after <paramref name="utc"/>.</summary>
    public static DateTime After(DateTime utc)
    {
        var today = utc.Date + TimeOfDay;
        return utc < today ? today : today.AddDays(1);
    }
}

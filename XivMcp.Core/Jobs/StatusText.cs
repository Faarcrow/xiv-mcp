using System;

namespace XivMcp.Jobs;

/// <summary>A status as the player reads it ("Crafting Cordial (HQ) · 412 of 999"), numbers in the given culture (the game's).</summary>
public static class StatusText
{
    public static string Line(StatusLine line, IFormatProvider? culture = null) =>
        line.Done is { } done ? $"{line.Text} · {Count(done, line.Total, line.Unit, culture)}" : line.Text;

    /// <summary>"412 of 999", "4 of 9 quests", "12 kills".</summary>
    public static string Count(int done, int? total, string? unit, IFormatProvider? culture = null)
    {
        var n = done.ToString("N0", culture);
        var u = string.IsNullOrEmpty(unit) ? "" : " " + unit;
        return total is { } t ? $"{n} of {t.ToString("N0", culture)}{u}" : n + u;
    }

    /// <summary>"Questionable hasn't moved on Clammed Up · 25 min": a warning with how long it has lasted.</summary>
    public static string Warning(StatusWarning warning, DateTime now) =>
        $"{warning.Text.TrimEnd('.', ' ')} · {Lasted(now - warning.Since > TimeSpan.Zero ? now - warning.Since : TimeSpan.Zero)}";

    /// <summary>How long something has lasted, to the minute once it is over one: "40 s", "25 min", "2 h 05 min".</summary>
    public static string Lasted(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds} s" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes:00} min";
}

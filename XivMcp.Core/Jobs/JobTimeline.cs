using System;
using System.Collections.Generic;

namespace XivMcp.Jobs;

/// <summary>
/// When a step ran: <see cref="Started"/> (its latest run) is null for a step that hasn't run, <see cref="Finished"/> null while it
/// runs. <see cref="Worked"/>: all its runs that ended, added up (null for a step saved before it was kept: then its latest run).
/// </summary>
public readonly record struct StepTiming(DateTime? Started, DateTime? Finished, TimeSpan? Worked = null);

/// <summary>Times, durations and log lines of a background job, as the Jobs tab shows them.</summary>
public static class JobTimeline
{
    /// <summary>Steps kept visible before the current one; earlier ones fold into "N earlier steps".</summary>
    public const int KeepBefore = 2;

    /// <summary>
    /// Time spent running steps: every run of every step (a step paused and resumed, or retried, ran more than once), the running one
    /// up to <paramref name="now"/>. Pauses and waiting for a turn don't count.
    /// </summary>
    public static TimeSpan Working(IEnumerable<StepTiming> steps, DateTime now)
    {
        var total = TimeSpan.Zero;
        foreach (var s in steps)
        {
            if (s.Worked is { } worked)
            {
                total += worked;
                if (s.Started is { } running && s.Finished is null && now > running) total += now - running;
            }
            else if (s.Started is { } start)
            {
                var span = (s.Finished ?? now) - start;
                if (span > TimeSpan.Zero) total += span;
            }
        }
        return total;
    }

    /// <summary>Time since the job was created, until <paramref name="ended"/> once it is over.</summary>
    public static TimeSpan Elapsed(DateTime created, DateTime? ended, DateTime now)
    {
        var span = (ended ?? now) - created;
        return span > TimeSpan.Zero ? span : TimeSpan.Zero;
    }

    /// <summary>A stopwatch: "0:42", "12:05", "1:02:05" (hours keep counting past a day).</summary>
    public static string Clock(TimeSpan t) => t.TotalHours >= 1
        ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
        : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>The two largest units: "42s", "3m 12s", "2h 05m", "1d 3h".</summary>
    public static string Compact(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds}s"
        : t.TotalHours < 1 ? $"{t.Minutes}m {t.Seconds:00}s"
        : t.TotalDays < 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m"
        : $"{(int)t.TotalDays}d {t.Hours}h";

    /// <summary>
    /// When a waiting call or step ends: the wait tool's "seconds" after it started, or its "until" time; a gather_until session
    /// its "session_minutes" after it started (it can end earlier, when the targets are reached). Null for other tools, or arguments
    /// that don't say.
    /// </summary>
    public static DateTime? WaitEnds(string tool, System.Text.Json.Nodes.JsonObject? args, DateTime started)
    {
        if (args is null) return null;
        if (tool == "gather_until")
            return args["session_minutes"] is { } m && double.TryParse(m.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
                ? started.AddMinutes(minutes) : null;
        if (tool != "wait") return null;
        if (args["until"]?.ToString() is { } until)
            return DateTime.TryParse(until, System.Globalization.CultureInfo.InvariantCulture,
                       System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
                ? when : null;
        return args["seconds"] is { } s && double.TryParse(s.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? started.AddSeconds(seconds) : null;
    }

    /// <summary>"3m 12s left" until <paramref name="ends"/>, "done" after it.</summary>
    public static string Left(DateTime ends, DateTime now) => ends > now ? $"{Compact(ends - now)} left" : "done";

    /// <summary>
    /// When a log line was written, from its time of day (UTC, "HH:mm:ss"): today's, or yesterday's when that would be later than
    /// <paramref name="utcNow"/>. Null for a line without one.
    /// </summary>
    public static DateTime? LogMoment(string time, DateTime utcNow)
    {
        if (!TimeSpan.TryParseExact(time, @"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture, out var of)) return null;
        var moment = DateTime.SpecifyKind(utcNow.Date + of, DateTimeKind.Utc);
        return moment > utcNow.AddMinutes(1) ? moment.AddDays(-1) : moment;
    }

    /// <summary>A log line "HH:mm:ss text" as its time and its text (time empty when the line has none).</summary>
    public static (string Time, string Text) SplitLog(string line) =>
        line.Length > 9 && line[2] == ':' && line[5] == ':' && line[8] == ' ' ? (line[..8], line[9..]) : ("", line);

    /// <summary>
    /// How many steps at the start fold away: all but <see cref="KeepBefore"/> before the current step (index
    /// <paramref name="current"/>), or all but the last two when there is none (-1, the job is over).
    /// </summary>
    public static int HiddenBefore(int count, int current) =>
        Math.Max(0, (current < 0 ? count : current) - KeepBefore);

    /// <summary>
    /// Which steps to show when there is room for <paramref name="size"/>: [start, end), with the current step in view (a third of
    /// the room before it, the rest ahead) and the room filled at either end. A finished job (-1) shows its last steps.
    /// </summary>
    public static (int Start, int End) StepWindow(int count, int current, int size)
    {
        if (count <= size) return (0, count);
        var at = current < 0 ? count - 1 : current;
        var start = Math.Max(0, at - size / 3);
        var end = Math.Min(count, start + size);
        return (Math.Max(0, end - size), end);
    }
}

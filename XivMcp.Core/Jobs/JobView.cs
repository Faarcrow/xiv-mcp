using System;

namespace XivMcp.Jobs;

/// <summary>
/// What the overlay and the Jobs tab show of a job, worked out the same way for both: a step's time, how full its bar segment is,
/// how long is left. One time per row, belonging to that row: a stopwatch while it runs, its length once it ended, what is left of
/// a wait.
/// </summary>
public static class JobView
{
    /// <summary>An estimate needs the count to have moved for this long, and by two at least.</summary>
    public static readonly TimeSpan EstimateAfter = TimeSpan.FromSeconds(45);

    /// <summary>
    /// A step's time: while it runs, what is left of a wait (<paramref name="ends"/>) or a stopwatch ("1:23"); once its run ended, how
    /// long it took ("3m 12s", "&lt;1s"); null for a step that hasn't run or whose run has no end.
    /// </summary>
    public static string? StepTime(bool running, bool ended, DateTime? started, DateTime? finished, DateTime? ends, DateTime now)
    {
        if (started is not { } start) return null;
        if (running) return ends is { } e ? JobTimeline.Left(e, now) : JobTimeline.Clock(now - start > TimeSpan.Zero ? now - start : TimeSpan.Zero);
        if (!ended || finished is not { } end || end < start) return null;
        return end - start < TimeSpan.FromSeconds(1) ? "<1s" : JobTimeline.Compact(end - start);
    }

    /// <summary>
    /// How long is left of what a status counts or waits for: exact when it says when it ends ("3m 12s left"); an estimate once its
    /// count has moved steadily ("~14 min left"); null when it can't know.
    /// </summary>
    public static string? TimeLeft(StatusSnapshot? status, DateTime now)
    {
        if (status?.Line is not { } line) return null;
        if (line.Ends is { } ends) return ends > now ? JobTimeline.Left(ends, now) : null;
        if (line is not { Done: { } done, Total: { } total } || status.CountFrom is not { } from || done >= total) return null;
        var elapsed = now - from.At;
        var moved = done - from.Done;
        if (elapsed < EstimateAfter || moved < 2) return null;
        return $"~{Rough(TimeSpan.FromTicks(elapsed.Ticks / moved * (total - done)))} left";
    }

    /// <summary>"1 min", "14 min", "2 h 05 min": an estimate's precision.</summary>
    public static string Rough(TimeSpan t) =>
        t.TotalMinutes < 1.5 ? "1 min" : t.TotalHours < 1 ? $"{Math.Round(t.TotalMinutes):0} min" : $"{(int)t.TotalHours} h {t.Minutes:00} min";

    /// <summary>How full a step's bar segment is: a finished one full, a counting one as far as its count, others empty.</summary>
    public static float Fill(bool finished, StatusLine? line) =>
        finished ? 1f : line is { Done: { } done, Total: { } total } && total > 0 ? Math.Clamp(done / (float)total, 0f, 1f) : 0f;
}

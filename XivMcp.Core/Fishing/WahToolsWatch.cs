using System;

namespace XivMcp.Fishing;

public enum WatchEnd { Wait, Done, Failed }

/// <summary>
/// A WahTools status line, by its first word: Feesh's catch ("Idle", "fishing …", "finishing …", then "done|partial|failed|stopped …[:
/// why]", or "Stopped · why"), or Hunter's ("Idle", or the monster and what it does).
/// </summary>
public sealed record WahToolsLine(string Word, string Text)
{
    public static WahToolsLine Parse(string? line)
    {
        var text = (line ?? "").Trim();
        var end = text.IndexOfAny([' ', ':', '·']);
        return new((end < 0 ? text : text[..end]).ToLowerInvariant(), text);
    }

    public bool Idle => Word is "idle" or "";

    /// <summary>A catch's last line: how it ended.</summary>
    public bool Ended => Word is "done" or "partial" or "failed" or "stopped";
}

/// <summary>
/// The wait for a job XIV MCP gave WahTools (a catch, a hunt): over when WahTools says it ended (its done event, or its status line
/// once it was seen working), failed when it went idle without saying so, or at the timeout. Before WahTools has started, its line
/// can still show how its previous job ended, which says nothing about this one.
/// </summary>
public sealed class WahToolsWatch(DateTime started, TimeSpan timeout, string what)
{
    private bool seenWorking;

    /// <param name="line">WahTools' status line now.</param>
    /// <param name="doneEvent">Its done event, when it came: true when the job was done in full.</param>
    /// <param name="isCatch">Feesh's catch line, which names how the catch ended; Hunter's line goes back to "Idle".</param>
    public (WatchEnd End, string? Why) Next(string? line, bool? doneEvent, DateTime now, bool isCatch = true)
    {
        var l = WahToolsLine.Parse(line);
        if (doneEvent is { } done) return done ? (WatchEnd.Done, null) : (WatchEnd.Failed, Why(l));
        if (!l.Idle && !(isCatch && l.Ended)) seenWorking = true;
        if (seenWorking && isCatch && l.Ended) return l.Word == "done" ? (WatchEnd.Done, null) : (WatchEnd.Failed, Why(l));
        if (seenWorking && l.Idle) return (WatchEnd.Failed, $"WahTools stopped {what} without saying why");
        if (now - started > timeout) return (WatchEnd.Failed, $"{what} was not done after {timeout.TotalMinutes:0} minutes");
        return (WatchEnd.Wait, null);
    }

    private string Why(WahToolsLine l) => l.Idle || !l.Ended ? $"WahTools ended {what} before it was done" : $"WahTools: {l.Text}";
}

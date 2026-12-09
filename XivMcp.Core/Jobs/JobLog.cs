using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Jobs;

/// <summary>
/// A stretch of a job's log: one line, or a run of lines that repeated (<see cref="Times"/> &gt; 1), such as a stall noted every two
/// minutes or a step failing, retried and failing again. <see cref="First"/> and <see cref="Last"/> are the log's own times
/// ("HH:mm:ss" UTC) of its first line and of the last repeat's last line.
/// </summary>
public sealed record LogEntry(string First, string Last, IReadOnlyList<string> Lines, int Times)
{
    public bool Repeated => Times > 1;
}

/// <summary>A job's log with its repeats folded, for the Jobs tab and for the assistant (shorter, and the pattern shows).</summary>
public static class JobLog
{
    /// <summary>Repeats of up to this many lines in a row are folded.</summary>
    public const int MaxBlock = 4;

    /// <summary>
    /// Folds lines (or runs of up to <see cref="MaxBlock"/> lines) that repeat back to back, comparing their text without the time.
    /// Where several sizes repeat, the one covering most lines wins, the shorter one on a tie.
    /// </summary>
    public static List<LogEntry> Collapse(IReadOnlyList<string> log)
    {
        var split = log.Select(JobTimeline.SplitLog).ToList();
        var entries = new List<LogEntry>();
        var i = 0;
        while (i < split.Count)
        {
            var (size, times) = (1, 1);
            for (var b = 1; b <= MaxBlock && i + 2 * b <= split.Count; b++)
            {
                var n = 1;
                while (i + (n + 1) * b <= split.Count && Same(split, i, i + n * b, b)) n++;
                if (n > 1 && n * b > size * times) (size, times) = (b, n);
            }
            var lines = split.Skip(i).Take(size).Select(l => l.Text).ToList();
            entries.Add(new LogEntry(split[i].Time, split[i + size * times - 1].Time, lines, times));
            i += size * times;
        }
        return entries;
    }

    /// <summary>The last <paramref name="count"/> entries as plain lines for the assistant: "15:37:44 to 16:02:22, 13 times: …".</summary>
    public static List<string> Text(IReadOnlyList<string> log, int count) =>
        Collapse(log).TakeLast(Math.Max(0, count)).Select(Text).ToList();

    public static string Text(LogEntry e)
    {
        var text = string.Join(" / ", e.Lines);
        if (!e.Repeated) return e.First.Length > 0 ? $"{e.First} {text}" : text;
        var span = e.First == e.Last || e.First.Length == 0 ? e.First : $"{e.First} to {e.Last}";
        return $"{span}, {e.Times} times: {text}".TrimStart(',', ' ');
    }

    private static bool Same(List<(string Time, string Text)> lines, int a, int b, int size)
    {
        for (var k = 0; k < size; k++)
            if (lines[a + k].Text != lines[b + k].Text) return false;
        return true;
    }
}

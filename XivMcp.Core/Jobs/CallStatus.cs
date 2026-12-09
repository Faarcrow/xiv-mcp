using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace XivMcp.Jobs;

/// <summary>
/// What a tool call is doing right now, as the player reads it on the overlay: one line ("Crafting Cordial (HQ)"), an optional count
/// (412 of 999), the activity the mascot acts out (<see cref="Activities"/>), and when a wait ends. <see cref="From"/>: the third-party
/// plugin that wrote it, so the assistant reads it as that plugin's words.
/// </summary>
public sealed record StatusLine(string Text, int? Done = null, int? Total = null, string? Unit = null, string? Activity = null,
                                DateTime? Ends = null, string? From = null);

/// <summary>A problem the call lives with ("Questionable hasn't moved on Clammed Up"), since it began; <see cref="From"/> as for a line.</summary>
public sealed record StatusWarning(string Text, DateTime Since, string? From = null);

/// <summary>Where a line's count stood when it began to be counted, for an estimate of the time left.</summary>
public sealed record StatusCount(DateTime At, int Done);

/// <summary>
/// A call's status at one moment: the innermost line (a helper's "Flying to …" over the tool's own line), the warning, when that
/// line began, and where its count began. Immutable: windows read it every frame, the job keeps the last one of a step's run.
/// </summary>
public sealed record StatusSnapshot(StatusLine? Line, StatusWarning? Warning, DateTime? LineSince, StatusCount? CountFrom = null)
{
    public static readonly StatusSnapshot Empty = new(null, null, null);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Line is null && Warning is null;
}

/// <summary>
/// The status of one tool call (a direct call, or one run of a job step), written by the tool and the helpers it uses, read by the
/// overlay, the Jobs tab and the job tools. Updates only swap an immutable snapshot: no file is written and nobody is notified, so a
/// tool may update it as often as it likes. Milestones and warnings also go to <see cref="Log"/> (the job's log), once each.
/// </summary>
public sealed class StatusSink(Func<DateTime>? clock = null)
{
    private readonly object sync = new();
    private readonly List<Frame> frames = [new Frame(true)];
    private readonly Func<DateTime> now = clock ?? (() => DateTime.UtcNow);
    private StatusWarning? warning;
    private volatile StatusSnapshot snapshot = StatusSnapshot.Empty;

    /// <summary>Where milestones and warnings are written: the job's log for a job step; null for a direct call (the result says it).</summary>
    public Action<string>? Log { get; set; }

    public StatusSnapshot Snapshot => snapshot;

    private sealed class Frame(bool scope)
    {
        public bool Scope { get; } = scope;
        public StatusLine? Line { get; set; }
        public DateTime? Since { get; set; }
        public StatusCount? CountFrom { get; set; }
    }

    /// <summary>Sets the line of the innermost tool call (a nested call has its own); helpers' pushed lines stay on top of it.</summary>
    public void Set(StatusLine? line)
    {
        lock (sync)
        {
            var frame = frames.Last(f => f.Scope);
            Assign(frame, line);
            Publish();
        }
    }

    /// <summary>Changes the count of the innermost tool call's line, keeping its text.</summary>
    public void Count(int done, int? total)
    {
        lock (sync)
        {
            var frame = frames.Last(f => f.Scope);
            if (frame.Line is null) return;
            Assign(frame, frame.Line with { Done = done, Total = total ?? frame.Line.Total });
            Publish();
        }
    }

    /// <summary>A line on top of the current one while the handle lives (a helper: "Flying to …"); disposing it shows the one below again.</summary>
    public StatusHandle Push(StatusLine line)
    {
        lock (sync)
        {
            var frame = new Frame(false);
            Assign(frame, line);
            frames.Add(frame);
            Publish();
            return new StatusHandle(this, frame);
        }
    }

    /// <summary>A nested tool call's own level: its <see cref="Set"/> doesn't overwrite the calling tool's line.</summary>
    public IDisposable Nest()
    {
        lock (sync)
        {
            var frame = new Frame(true);
            frames.Add(frame);
            return new StatusHandle(this, frame);
        }
    }

    /// <summary>
    /// Shows a warning (one at a time); the same text again keeps when it began. Logged when it begins. <paramref name="since"/>: when
    /// the trouble began, if before now (a stall noticed after two minutes began two minutes ago).
    /// </summary>
    public void Warn(string text, DateTime? since = null, string? from = null)
    {
        text = CallStatus.Clean(text);
        if (text.Length == 0) return;
        lock (sync)
        {
            if (warning?.Text == text) return;
            var at = now();
            warning = new StatusWarning(text, since is { } s && s < at ? s : at, from);
            Publish();
        }
        Log?.Invoke($"Warning: {text}");
    }

    /// <summary>Removes the warning, logging that it is over.</summary>
    public void ClearWarning()
    {
        string? over;
        lock (sync)
        {
            over = warning?.Text;
            if (over is null) return;
            warning = null;
            Publish();
        }
        Log?.Invoke($"Warning over: {over}");
    }

    /// <summary>Something worth keeping in the job's log ("Crafted 999 Cordials"); not shown as the live line.</summary>
    public void Milestone(string text)
    {
        text = CallStatus.Clean(text);
        if (text.Length > 0) Log?.Invoke(text);
    }

    internal void Update(object frame, StatusLine line)
    {
        lock (sync)
        {
            if (frame is not Frame f || !frames.Contains(f)) return;
            Assign(f, line);
            Publish();
        }
    }

    internal void Remove(object frame)
    {
        lock (sync)
        {
            if (frame is not Frame f || f == frames[0] || !frames.Remove(f)) return;
            Publish();
        }
    }

    private void Assign(Frame frame, StatusLine? line)
    {
        line = line is null ? null : CallStatus.Clean(line);
        if (line is not null && line.Text.Length == 0) line = null;
        // A new text starts a new line; a count or an end changing on the same text doesn't.
        var newText = line?.Text != frame.Line?.Text;
        if (newText) frame.Since = line is null ? null : now();
        // The count's start: kept while the same line counts on toward the same total; a new text, a new total, or a count that went
        // back starts it over.
        if (line?.Done is not { } done) frame.CountFrom = null;
        else if (newText || frame.CountFrom is null || line.Total != frame.Line?.Total || done < frame.CountFrom.Done)
            frame.CountFrom = new StatusCount(now(), done);
        frame.Line = line;
    }

    private void Publish()
    {
        var top = frames.LastOrDefault(f => f.Line is not null);
        snapshot = new StatusSnapshot(top?.Line, warning, top?.Since, top?.CountFrom);
    }
}

/// <summary>A pushed line (or a nested call's level): <see cref="Set"/> changes it, disposing removes it.</summary>
public sealed class StatusHandle : IDisposable
{
    private readonly StatusSink? sink;
    private readonly object? frame;
    private int disposed;

    internal StatusHandle(StatusSink? sink, object? frame)
    {
        this.sink = sink;
        this.frame = frame;
    }

    /// <summary>A handle that does nothing: what a push returns outside a tool call.</summary>
    public static readonly StatusHandle None = new(null, null);

    public void Set(string text, int? done = null, int? total = null, string? unit = null, string? activity = null, DateTime? ends = null)
    {
        if (sink is not null && frame is not null) sink.Update(frame, new StatusLine(text, done, total, unit, activity, ends));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        if (sink is not null && frame is not null) sink.Remove(frame);
    }
}

/// <summary>
/// The status of the tool call running here: what tools and helpers call. The permission gate opens it for each call (a job step's run
/// gets the runner's); it flows into everything the call awaits, the framework thread included (Dalamud's RunOnFrameworkThread keeps the
/// caller's ExecutionContext). Event handlers that run outside the call (Framework.Update, IPC events) capture <see cref="Current"/>.
/// Outside a call every method does nothing.
/// </summary>
public static class CallStatus
{
    public const int MaxText = 300;

    private static readonly AsyncLocal<StatusSink?> current = new();

    public static StatusSink? Current
    {
        get => current.Value;
        set => current.Value = value;
    }

    /// <summary>Sets this call's line: what it is doing ("Crafting Cordial (HQ)"), with a count when it has one.</summary>
    public static void Set(string text, int? done = null, int? total = null, string? unit = null, string? activity = null, DateTime? ends = null) =>
        Current?.Set(new StatusLine(text, done, total, unit, activity, ends));

    /// <summary>Changes the count of this call's line.</summary>
    public static void Count(int done, int? total = null) => Current?.Count(done, total);

    /// <summary>A line on top while the handle lives, for a phase inside the call ("Flying to Mowen's Merchant").</summary>
    public static StatusHandle Push(string text, string? activity = null, int? done = null, int? total = null, string? unit = null, DateTime? ends = null) =>
        Current?.Push(new StatusLine(text, done, total, unit, activity, ends)) ?? StatusHandle.None;

    public static void Warn(string text, DateTime? since = null) => Current?.Warn(text, since);

    public static void ClearWarning() => Current?.ClearWarning();

    public static void Milestone(string text) => Current?.Milestone(text);

    /// <summary>One line of plain text: control characters and line breaks become spaces, at most <see cref="MaxText"/> characters.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var chars = text.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var clean = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= MaxText ? clean : clean[..(MaxText - 1)].TrimEnd() + "…";
    }

    internal static StatusLine Clean(StatusLine line) => line with
    {
        Text = Clean(line.Text),
        Unit = string.IsNullOrWhiteSpace(line.Unit) ? null : Clean(line.Unit),
        Done = line.Done is { } d ? Math.Max(0, d) : null,
        Total = line.Total is > 0 ? line.Total : null,
        Activity = Activities.Known(line.Activity) ? line.Activity : null,
    };
}

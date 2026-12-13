using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using XivMcp.Jobs;
using XivMcp.Mascot;
using XivMcp.Mcp;
using XivMcp.Ui;
using XivMcp.Util;
using static XivMcp.Windows.ConfigWindow;
using JobState = XivMcp.Util.JobManager.JobState;
using StepState = XivMcp.Util.JobManager.StepState;

namespace XivMcp.Windows;

/// <summary>
/// The activity overlay: a small window that shows the tool calls and background jobs running right now, and only while something
/// runs. Layout, size, opacity, locking, click-through and its buttons are set in /xivmcp → Overlay (<see cref="OverlaySettings"/>).
/// Lumi, the mascot, acts out what runs: beside the list in Full; in Minimal she is the overlay, with a bar under her feet, a count, and
/// the list on hover. A click on her switches between the two, a drag moves the overlay.
/// </summary>
internal sealed class OverlayWindow : Window
{
    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                                               ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav |
                                               ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoCollapse;

    private readonly Plugin plugin;
    private readonly ConfigWindow settingsWindow;
    private readonly Dictionary<string, DateTime> cancelArmed = [];
    private readonly HashSet<string> expanded = [];

    /// <summary>Steps shown when a job is clicked open: up to this many around the current one.</summary>
    private const int ExpandedSteps = 12;

    /// <summary>A status line said "Waiting for your approval" this frame, so the line at the bottom isn't needed.</summary>
    private bool approvalShown;

    private static readonly Vector4 Bright = new(0.93f, 0.94f, 0.96f, 1);
    private List<JobManager.Job> jobs = [];
    private IReadOnlyList<CallActivity> calls = [];
    private bool resetPosition;
    private int pushedStyles;

    private readonly LumiView lumi = new();

    /// <summary>
    /// Where Lumi was on screen when a click on her switched layouts. The next frame lays the new layout out unseen (where she lands in it,
    /// how big the window gets: neither is known before) with her drawn on this spot; the frame after, the window has moved so the new
    /// layout puts her here. So she never leaves it; the card comes or goes a frame late.
    /// </summary>
    private Vector2? keepLumiAt;

    /// <summary>This frame lays out a new layout unseen (see <see cref="keepLumiAt"/>).</summary>
    private bool unseen;

    /// <summary>Where the overlay goes on the next frame (after a layout switch).</summary>
    private Vector2? moveTo;

    private bool lumiDragged;

    /// <summary>Shows the overlay with sample content, to place it and try settings (from the Overlay tab).</summary>
    public bool Preview { get; set; }

    /// <summary>What the preview shows: the worst case, or the common ones (one job, one call).</summary>
    public enum PreviewSample { Many, OneJob, OneCall }

    public PreviewSample Sample { get; set; }

    /// <summary>Whether the overlay is on screen this frame (the window stays open; <see cref="DrawConditions"/> hides it).</summary>
    public bool Shown { get; private set; }

    /// <summary>Where the overlay was drawn last, in game client pixels (for take_screenshot); null until it was shown.</summary>
    public (Vector2 Position, Vector2 Size)? Bounds { get; private set; }

    public OverlayWindow(Plugin plugin, ConfigWindow settingsWindow) : base("XIV MCP activity###XivMcpOverlay", BaseFlags)
    {
        this.plugin = plugin;
        this.settingsWindow = settingsWindow;
        // Always open: Dalamud only runs Update for open windows, and the overlay decides each frame whether to draw.
        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        ShowCloseButton = false;
        AllowPinning = false;
        AllowClickthrough = false;
        // First use: on the left, below where other plugins put their bars. Afterwards ImGui remembers where the player put it.
        Position = DefaultPosition;
        PositionCondition = ImGuiCond.FirstUseEver;
    }

    private static Vector2 DefaultPosition => new Vector2(40, 260) * Ui.Scale;

    private OverlaySettings Settings => plugin.Config.Overlay;

    private bool LumiOn => Settings.ShowLumi && LumiArt.Available;

    /// <summary>Minimal with Lumi: she is the overlay, without its panel.</summary>
    private bool Alone => Settings.Layout == OverlayLayout.Minimal && LumiOn;

    /// <summary>Puts the overlay back near the top left on the next frame.</summary>
    public void ResetPosition() => resetPosition = true;

    // Runs every frame (the overlay is always open): start the control queue's frame, and decide whether there is anything to show.
    public override void Update()
    {
        settingsWindow.Controls.BeginFrame();
        IsOpen = true;
        var s = Settings;
        if (LumiOn) LumiArt.Texture(LumiArt.Scale(s.LumiSize)); // made ahead, so she is there when the overlay first shows
        var now = DateTime.UtcNow;
        calls = s.ShowToolCalls ? plugin.Server.Activity.Visible(now, s.ShowAfter, s.Linger) : [];
        jobs = s.ShowJobs && plugin.Jobs is { } manager
            ? manager.AllForUi()
                     .Where(j => j.State is JobState.Running or JobState.Queued || s.KeepStoppedJobs && j.State is JobState.Paused or JobState.Pending ||
                                 now - j.UpdatedUtc <= Lingers(j, s))
                     .OrderBy(Rank).ToList()
            : [];
        Shown = s.ShouldShow(Preview, calls.Count, jobs.Count);
    }

    public override bool DrawConditions() => Shown;

    /// <summary>
    /// How long a job that stopped running stays: finished ones for the player's setting; paused and pending ones at least 10 seconds,
    /// so they can be resumed or retried here right after pausing.
    /// </summary>
    private static TimeSpan Lingers(JobManager.Job job, OverlaySettings s) =>
        job.Finished ? s.Linger : TimeSpan.FromSeconds(Math.Max(10, s.LingerSeconds));

    /// <summary>What comes first when not everything fits: what runs, what waits its turn, what waits for the assistant, paused, ended.</summary>
    private static int Rank(JobManager.Job job) => job.State switch
    {
        JobState.Running => 0,
        JobState.Queued => 1,
        JobState.Pending => 2,
        JobState.Paused => 3,
        _ => 4,
    };

    public override void PreDraw()
    {
        var s = Settings;
        var alone = Alone;
        Flags = BaseFlags | (s.CanMove ? 0 : ImGuiWindowFlags.NoMove) | (s.ClickThrough ? ImGuiWindowFlags.NoInputs : 0) |
                (alone ? ImGuiWindowFlags.NoBackground : 0);
        BgAlpha = alone ? 0 : s.Opacity;
        if (resetPosition)
        {
            Position = DefaultPosition;
            PositionCondition = ImGuiCond.Always;
            resetPosition = false;
        }
        else if (moveTo is { } to)
        {
            Position = to;
            PositionCondition = ImGuiCond.Always;
            moveTo = null;
        }
        else if (PositionCondition == ImGuiCond.Always)
        {
            // Applied once; from now on the player places it.
            Position = null;
            PositionCondition = ImGuiCond.FirstUseEver;
        }
        var k = s.Scale * Ui.Scale;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, alone ? new Vector2(2, 2) * Ui.Scale : new Vector2(10, 8) * k);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8 * k);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, alone ? 0 : 1);
        ImGui.PushStyleColor(ImGuiCol.Border, Accent with { W = 0.35f });
        pushedStyles = 3;
        // Everything drawn with the style's colours is invisible; Lumi's images aren't (LumiView draws them opaque). Not 0: ImGui skips a
        // window whose style alpha is 0 at Begin altogether, layout included; this rounds every colour to transparent and still lays out.
        unseen = keepLumiAt is not null;
        if (unseen)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.0001f);
            pushedStyles++;
        }
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(pushedStyles);
        ImGui.PopStyleColor();
        pushedStyles = 0;
        // At most one unseen frame, even if she wasn't drawn in it (turned off meanwhile).
        if (unseen) keepLumiAt = null;
        unseen = false;
    }

    public override void Draw()
    {
        var s = Settings;
        var k = s.Scale * Ui.Scale;
        Bounds = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
        ImGui.SetWindowFontScale(s.Scale);
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(6, 4) * k)
                                  .Push(ImGuiStyleVar.FramePadding, new Vector2(4, 2) * k);

        var nothing = jobs.Count == 0 && calls.Count == 0;
        var shownJobs = Preview && nothing ? Sample switch
        {
            PreviewSample.OneJob => SampleJobs().Take(1).ToList(),
            PreviewSample.OneCall => [],
            _ => SampleJobs(),
        } : jobs;
        var shownCalls = Preview && nothing ? Sample switch
        {
            PreviewSample.OneJob => [],
            PreviewSample.OneCall => [SampleTransfer()],
            _ => SampleCalls(),
        } : calls;
        var sample = !ReferenceEquals(shownJobs, jobs);
        var full = s.Layout == OverlayLayout.Full;
        var width = 300 * k;
        approvalShown = false;
        var withLumi = LumiOn;
        var px = LumiArt.Scale(s.LumiSize);
        var pose = withLumi ? Pose(shownJobs, shownCalls) : null;

        if (!full && withLumi)
        {
            DrawAlone(shownJobs, shownCalls, pose!, px);
            ImGui.SetWindowFontScale(1f);
            return;
        }

        // Full with Lumi: her column on the left of everything, the header included; the card is as tall as its text, and she stands on
        // its floor (drawn at the end, once the floor is known).
        var origin = ImGui.GetCursorScreenPos();
        var column = full && withLumi ? LumiView.StageSize(px).X + 10 * k : 0;
        if (column > 0) ImGui.Indent(column);
        if (full)
        {
            ImGui.Dummy(new Vector2(width, 0)); // the full layout has a fixed width; auto-resize fits the height
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y);
            IconText(FontAwesomeIcon.SatelliteDish, Accent);
            ImGui.SameLine();
            ImGui.TextColored(Accent, "XIV MCP");
            ImGui.SameLine();
            ImGui.TextColored(Muted, Summary(shownJobs.Count, shownCalls.Count));
        }

        var max = s.MaxItems;
        var drawn = 0;
        foreach (var job in shownJobs)
        {
            if (drawn++ >= max) break;
            using var id = ImRaii.PushId(job.Id);
            if (full) { Separator(width); DrawJobFull(job, width, sample); }
            else DrawJobMinimal(job, sample);
        }
        foreach (var call in shownCalls)
        {
            if (drawn++ >= max) break;
            if (full) { Separator(width); DrawCallFull(call, width); }
            else DrawCallMinimal(call);
        }
        var hidden = shownJobs.Count + shownCalls.Count - max;
        if (hidden > 0) ImGui.TextColored(Muted, $"+{hidden} more");

        // A question no row says it asks (a plugin's, say).
        if (Consent.Open.Count > 0 && !approvalShown)
        {
            IconText(FontAwesomeIcon.HandPaper, Amber);
            ImGui.SameLine();
            ImGui.TextColored(Amber, Consent.WaitingText);
        }
        if (Preview)
        {
            if (full) Separator(width);
            ImGui.TextColored(Muted, PreviewNote);
        }
        if (column > 0)
        {
            ImGui.Unindent(column);
            StandOnCard(origin, px, pose!);
        }
        ImGui.SetWindowFontScale(1f);
    }

    /// <summary>
    /// The card is at least this share of Lumi's height: with less text, at most the rest of her rises above its top edge.
    /// </summary>
    private const float LeastCardShare = 0.55f;

    /// <summary>
    /// Lumi in her column at <paramref name="origin"/>, her feet on the card's floor (the bottom of its text). A card shorter than her grows
    /// to <see cref="LeastCardShare"/> of her height; the rest of her rises above its top edge, drawn outside the window so that part takes
    /// no clicks.
    /// </summary>
    private void StandOnCard(Vector2 origin, int px, MascotPose pose)
    {
        var stage = LumiView.StageSize(px);
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var floor = ImGui.GetCursorScreenPos().Y - spacing;
        var least = MathF.Ceiling(stage.Y * LeastCardShare);
        if (floor - origin.Y < least)
        {
            ImGui.Dummy(new Vector2(0, MathF.Max(0, origin.Y + least - floor - spacing)));
            floor = origin.Y + least;
        }
        var cell = LumiView.CellOnFloor(origin.X, floor, px);
        var top = MathF.Max(origin.Y, floor - stage.Y);
        DrawLumi(cell, new Vector2(origin.X, top), new Vector2(stage.X, floor - top), px, pose,
                 () => Tooltip(Settings.ClickThrough ? "Lumi" : "Click to show only Lumi"));
    }

    private string PreviewNote => Settings.CanMove ? "Preview: drag to move" : Settings.ClickThrough ? "Preview: click-through is on" : "Preview: locked";

    private static string Summary(int jobs, int calls)
    {
        var parts = new List<string>();
        if (jobs > 0) parts.Add(jobs == 1 ? "1 job" : $"{jobs} jobs");
        if (calls > 0) parts.Add(calls == 1 ? "1 tool call" : $"{calls} tool calls");
        return string.Join(" · ", parts);
    }

    private static void Separator(float width)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(pos, pos + new Vector2(width, 0), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.10f)), 1);
        ImGui.Dummy(new Vector2(0, 2));
    }

    // ---------------------------------------------------------------- jobs

    /// <summary>
    /// A job's card: its name with the buttons, a bar of its steps, then where it is: the current step (with "n/N" when there are
    /// several) and its time, what it says it is doing, and why it stopped when it did. Clicked open, every step instead.
    /// </summary>
    private void DrawJobFull(JobManager.Job job, float width, bool sample)
    {
        var now = DateTime.UtcNow;
        var color = JobColor(job.State);
        var start = ImGui.GetCursorPosX();
        var several = job.Steps.Count > 1;
        var open = several && expanded.Contains(job.Id);
        var status = StatusOf(job);

        string shown;
        using (ImRaii.Group())
        {
            IconText(JobIcon(job.State), job.State == JobState.Running ? color with { W = 0.55f + 0.45f * Pulse() } : color);
            ImGui.SameLine();
            // The name gets what the chevron and the buttons leave; the full name is on hover.
            var gap = ImGui.GetStyle().ItemSpacing.X;
            var chevron = several && Settings.CanClick ? gap + Ui.IconWidth(FontAwesomeIcon.ChevronDown) : 0;
            var buttons = Settings.CanClick ? JobButtons(job).Count * (ImGui.GetFrameHeight() + gap) : 0;
            shown = Ui.Shorten(job.Name, start + width - ImGui.GetCursorPosX() - chevron - buttons);
            ImGui.TextUnformatted(shown);
            if (chevron > 0)
            {
                ImGui.SameLine();
                IconText(open ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown, Muted);
            }
        }
        ToggleOnClick(job, open, several, shown != job.Name ? job.Name : null);
        DrawJobButtons(job, start + width, sample);

        DrawStepBar(job, width, status);

        if (job.Finished)
        {
            var took = JobTimeline.Clock(JobTimeline.Elapsed(job.CreatedUtc, job.UpdatedUtc, now));
            ImGui.TextColored(color, job.State == JobState.Completed ? $"Done after {took}" : $"Cancelled after {took}");
            if (open) DrawStepRows(job, start, width, status);
            return;
        }
        if (open) DrawStepRows(job, start, width, status);
        else if (job.Current is { } current)
        {
            var time = StepTimeOf(current, status, now);
            var running = current.State == StepState.Running;
            if (several || status?.Line is null)
            {
                var index = job.Steps.IndexOf(current) + 1;
                Row(several ? $"{index}/{job.Steps.Count}  {current.Shown}" : current.Shown, time, start, width, running ? Bright : Bright with { W = 0.75f });
                if (ImGui.IsItemHovered()) Tooltip(current.Tool);
                if (current.State != StepState.Failed && status is { IsEmpty: false }) StatusLines(status, running, start, width, null);
            }
            // One step that says what it does: that line is the row.
            else if (current.State != StepState.Failed && status is not null) StatusLines(status, running, start, width, time);
        }
        DrawWhyStopped(job, start, width);
    }

    /// <summary>
    /// A status's lines: what it is doing (with the time left when <see cref="OverlaySettings.ShowTimeLeft"/> and it can know), and
    /// its warning. <paramref name="time"/>: the row's own time on the first line's right, when the status is the row.
    /// </summary>
    private void StatusLines(XivMcp.Jobs.StatusSnapshot status, bool live, float start, float width, string? time)
    {
        if (status.Line is { } line)
        {
            var text = XivMcp.Jobs.StatusText.Line(line, Locale.GameLocale.Current.Culture);
            // A wait's end is the row's time already; an estimate is added here.
            if (live && Settings.ShowTimeLeft && line.Ends is null && XivMcp.Jobs.JobView.TimeLeft(status, DateTime.UtcNow) is { } left) text += $" · {left}";
            if (text == Consent.WaitingText) approvalShown = true;
            Wrapped(text, time, start, width, live ? Accent : Muted);
        }
        if (status.Warning is { } warning)
        {
            IconText(FontAwesomeIcon.ExclamationTriangle, Amber);
            ImGui.SameLine(0, 5 * Ui.Scale);
            ImGui.PushTextWrapPos(start + width);
            ImGui.TextColored(Amber, live ? XivMcp.Jobs.StatusText.Warning(warning, DateTime.UtcNow) : warning.Text);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>Why a job doesn't run: waiting for its turn, paused, cancelling, or waiting for its assistant (with the error, and whether the assistant was told).</summary>
    private static void DrawWhyStopped(JobManager.Job job, float start, float width)
    {
        ImGui.PushTextWrapPos(start + width);
        if (job.Cancelling) ImGui.TextColored(Muted, "Cancelling: its finally steps run first");
        else if (job.State == JobState.Queued) ImGui.TextColored(Cyan, XivMcp.Jobs.JobWords.Queued);
        else if (job.State == JobState.Paused) ImGui.TextColored(Amber, XivMcp.Jobs.JobWords.Paused(job.Reason));
        else if (job.State == JobState.Pending)
        {
            ImGui.TextColored(Amber, XivMcp.Jobs.JobWords.Pending);
            if (job.Current is { State: StepState.Failed, Error: { } error } failedStep) ImGui.TextColored(failedStep.Short ? Amber : Red, error);
            ImGui.TextColored(Muted, job.AssistantTold ? XivMcp.Jobs.JobWords.Told : XivMcp.Jobs.JobWords.NotTold);
        }
        ImGui.PopTextWrapPos();
    }

    /// <summary>One line: the text shortened to leave room for the time on the right.</summary>
    private static void Row(string text, string? time, float start, float width, Vector4 color)
    {
        time ??= "";
        var room = start + width - ImGui.GetCursorPosX() - (time.Length > 0 ? ImGui.CalcTextSize(time).X + 12 * Ui.Scale : 0);
        ImGui.TextColored(color, Ui.Shorten(text, room));
        if (time.Length > 0) RightAligned(time, start + width, Muted);
    }

    /// <summary>Text that wraps, with an optional time on the right of its first line.</summary>
    private static void Wrapped(string text, string? time, float start, float width, Vector4 color)
    {
        var timeWidth = string.IsNullOrEmpty(time) ? 0 : ImGui.CalcTextSize(time).X + 12 * Ui.Scale;
        if (timeWidth > 0)
        {
            var at = ImGui.GetCursorPos();
            ImGui.SetCursorPos(new Vector2(start + width - ImGui.CalcTextSize(time).X, at.Y));
            ImGui.TextColored(Muted, time);
            ImGui.SetCursorPos(at);
        }
        ImGui.PushTextWrapPos(start + width - timeWidth);
        ImGui.TextColored(color, text);
        ImGui.PopTextWrapPos();
    }

    /// <summary>The current step's status: live while it runs, else where its last run got to (the preview's samples too).</summary>
    private XivMcp.Jobs.StatusSnapshot? StatusOf(JobManager.Job job) => plugin.Jobs?.StatusOf(job) ?? job.Current?.LastStatus;

    /// <summary>A step's time: what is left of a wait, a stopwatch while it runs, its length once ended.</summary>
    private static string? StepTimeOf(JobManager.Step step, XivMcp.Jobs.StatusSnapshot? status, DateTime now)
    {
        var running = step.State == StepState.Running;
        var ends = running && step.StartedUtc is { } began ? status?.Line?.Ends ?? JobTimeline.WaitEnds(step.Tool, step.Args, began) : null;
        return XivMcp.Jobs.JobView.StepTime(running, step.State is StepState.Done or StepState.Failed or StepState.Interrupted or StepState.Skipped,
                                            step.StartedUtc, step.FinishedUtc, ends, now);
    }

    /// <summary>
    /// Clicking a job's header shows or hides all its steps (when the overlay takes clicks and the job has several). Hovering it shows
    /// <paramref name="fullName"/>, the job's name when the header had to shorten it.
    /// </summary>
    private void ToggleOnClick(JobManager.Job job, bool open, bool several, string? fullName = null)
    {
        var pressed = settingsWindow.Controls.Consume($"overlay:job:{job.Id}:expand");
        if (several && Settings.CanClick && ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            Tooltip((fullName is null ? "" : fullName + "\n") + (open ? "Hide the steps" : "Show all steps"));
            pressed |= ImGui.IsItemClicked();
        }
        else if (fullName is not null) Tooltip(fullName);
        if (!pressed || !several) return;
        if (open) expanded.Remove(job.Id);
        else expanded.Add(job.Id);
    }

    /// <summary>
    /// A job's steps around the current one: an icon for its state, its title, and its time; the current step's status (or error)
    /// under it.
    /// </summary>
    private void DrawStepRows(JobManager.Job job, float start, float width, XivMcp.Jobs.StatusSnapshot? status)
    {
        var current = job.Current is { } c ? job.Steps.IndexOf(c) : -1;
        var (from, to) = JobTimeline.StepWindow(job.Steps.Count, current, ExpandedSteps);
        var now = DateTime.UtcNow;
        if (from > 0) ImGui.TextColored(Muted, $"   … {from} earlier step{(from == 1 ? "" : "s")}");
        for (var i = from; i < to; i++)
        {
            var step = job.Steps[i];
            var isCurrent = i == current;
            var color = StepColor(step);
            IconText(StepIcon(step), step.State == StepState.Running ? color with { W = 0.55f + 0.45f * Pulse() } : color);
            ImGui.SameLine();
            Row(step.Shown, StepTimeOf(step, isCurrent ? status : null, now), ImGui.GetCursorPosX(), start + width - ImGui.GetCursorPosX(),
                isCurrent ? Bright : step.State is StepState.Done or StepState.Skipped ? Muted : Bright with { W = 0.75f });
            if (ImGui.IsItemHovered()) Tooltip(step.Tool);
            if (!isCurrent || job.Finished) continue;
            ImGui.Indent(18 * Ui.Scale);
            if (step.State == StepState.Failed && step.Error is { } error)
            {
                ImGui.PushTextWrapPos(start + width);
                ImGui.TextColored(step.Short ? Amber : Red, error);
                ImGui.PopTextWrapPos();
            }
            else if (status is { IsEmpty: false }) StatusLines(status, step.State == StepState.Running, ImGui.GetCursorPosX(), start + width - ImGui.GetCursorPosX(), null);
            ImGui.Unindent(18 * Ui.Scale);
        }
        var more = job.Steps.Count - to;
        if (more > 0) ImGui.TextColored(Muted, $"   … {more} more step{(more == 1 ? "" : "s")}");
    }

    private void DrawJobMinimal(JobManager.Job job, bool sample)
    {
        var color = JobColor(job.State);
        Dot(job.State == JobState.Running ? color with { W = 0.5f + 0.5f * Pulse() } : color);
        ImGui.SameLine();
        ImGui.TextUnformatted(job.Name);
        ImGui.SameLine();
        var status = StatusOf(job);
        if (job.Finished) ImGui.TextColored(color, job.State == JobState.Completed ? "done" : "cancelled");
        else
        {
            var done = job.Steps.Count(st => st.State is StepState.Done or StepState.Skipped);
            ImGui.TextColored(Muted, status?.Line is { Done: { } n } line
                ? XivMcp.Jobs.StatusText.Count(n, line.Total, null, Locale.GameLocale.Current.Culture)
                : $"{done}/{job.Steps.Count}");
            if (status?.Warning is { } warning)
            {
                ImGui.SameLine();
                IconText(FontAwesomeIcon.ExclamationTriangle, Amber);
                Tooltip(warning.Text);
            }
            ImGui.SameLine();
            ImGui.TextColored(job.State switch { JobState.Paused or JobState.Pending => Amber, JobState.Queued => Cyan, _ => Muted },
                job.State switch
                {
                    JobState.Paused => "paused",
                    JobState.Pending => "waiting for your assistant",
                    JobState.Queued => "waiting for its turn",
                    _ => job.Current is { } cur ? StepTimeOf(cur, status, DateTime.UtcNow) ?? "" : "",
                });
            ImGui.SameLine();
            DrawJobButtons(job, null, sample);
        }
    }

    private enum Button { Open, Pause, Resume, Cancel }

    /// <summary>
    /// The overlay's buttons for a job: open it in /xivmcp, pause or resume, cancel. A job waiting for its assistant has no resume
    /// here: retrying or skipping its step is the assistant's call (or the player's, in /xivmcp → Jobs).
    /// </summary>
    private static List<Button> JobButtons(JobManager.Job job)
    {
        if (job.Finished) return [];
        var buttons = new List<Button> { Button.Open };
        if (job.State is JobState.Running or JobState.Queued) buttons.Add(Button.Pause);
        else if (job.State == JobState.Paused) buttons.Add(Button.Resume);
        buttons.Add(Button.Cancel);
        return buttons;
    }

    /// <summary>The job's buttons (cancel asks for a second click within 4 seconds). Right-aligned at <paramref name="right"/> if given.</summary>
    private void DrawJobButtons(JobManager.Job job, float? right, bool sample)
    {
        if (!Settings.CanClick) return;
        var buttons = JobButtons(job);
        if (buttons.Count == 0) return;
        var manager = plugin.Jobs;
        var armed = cancelArmed.TryGetValue(job.Id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(4);
        var size = ImGui.GetFrameHeight();
        var gap = ImGui.GetStyle().ItemSpacing.X;
        if (right is { } r)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(r - buttons.Count * size - (buttons.Count - 1) * gap);
        }
        using var id = ImRaii.PushId($"ov-{job.Id}");
        var first = true;
        foreach (var button in buttons)
        {
            if (!first) ImGui.SameLine();
            first = false;
            switch (button)
            {
                case Button.Open:
                    if (ImGuiComponents.IconButton("##open", FontAwesomeIcon.ListUl) | settingsWindow.Controls.Consume($"overlay:job:{job.Id}:open"))
                        if (!sample) settingsWindow.Show("Jobs", job.Id);
                    Tooltip(job.State == JobState.Pending
                        ? "Open this job in /xivmcp → Jobs: its steps, the error and the log, and Retry or Skip if you want to decide yourself"
                        : "Open this job in /xivmcp → Jobs: every step, its results and the log");
                    break;
                case Button.Pause or Button.Resume:
                    var pause = button == Button.Pause;
                    bool clicked;
                    using (ImRaii.PushColor(ImGuiCol.Button, (pause ? Amber : Green) with { W = 0.18f }))
                        clicked = ImGuiComponents.IconButton("##primary", pause ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play)
                                  | settingsWindow.Controls.Consume($"overlay:job:{job.Id}:{(pause ? "pause" : "resume")}");
                    Tooltip(pause ? "Pause this job" : "Resume this job");
                    if (!clicked || sample || manager is null) break;
                    try
                    {
                        if (pause) manager.Pause(job.Id, "Paused from the overlay.");
                        else manager.Resume(job.Id);
                    }
                    catch (ToolException ex) { Svc.Log.Warning($"[MCP] {ex.Message}"); }
                    break;
                case Button.Cancel:
                    bool cancel;
                    using (ImRaii.PushColor(ImGuiCol.Button, Red with { W = armed ? 0.7f : 0.22f }).Push(ImGuiCol.Text, armed ? new Vector4(1, 1, 1, 1) : Red))
                        cancel = ImGuiComponents.IconButton("##cancel", FontAwesomeIcon.Times) | settingsWindow.Controls.Consume($"overlay:job:{job.Id}:cancel");
                    Tooltip(armed ? "Click again to cancel the job"
                            : job.Cancelling ? "Stop this job now, without the rest of its finally steps (asks once more)"
                            : job.Steps.Any(s => s.Finally && s.State is not (StepState.Done or StepState.Skipped))
                                ? "Cancel this job (asks once more); its finally steps still run"
                                : "Cancel this job (asks once more)");
                    if (!cancel || sample || manager is null) break;
                    if (!armed) cancelArmed[job.Id] = DateTime.UtcNow;
                    else
                    {
                        cancelArmed.Remove(job.Id);
                        try { manager.Cancel(job.Id); }
                        catch (ToolException ex) { Svc.Log.Warning($"[MCP] {ex.Message}"); }
                    }
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- tool calls

    private void DrawCallFull(CallActivity call, float width)
    {
        var start = ImGui.GetCursorPosX();
        var color = call.Running ? Accent : call.Failed ? Red : Green;
        IconText(call.Running ? FontAwesomeIcon.CircleNotch : call.Failed ? FontAwesomeIcon.TimesCircle : FontAwesomeIcon.CheckCircle,
                 call.Running ? color with { W = 0.5f + 0.5f * Pulse(3.2f) } : color);
        ImGui.SameLine();
        Row(call.Shown, CallTime(call), ImGui.GetCursorPosX(), start + width - ImGui.GetCursorPosX(), Bright);
        if (ImGui.IsItemHovered()) Tooltip(call.Tool);
        // What it says it is doing; until it says something, what the tool is for.
        if (call is { Running: true, Status.Snapshot: { IsEmpty: false } status })
        {
            StatusLines(status, true, start, width, null);
            return;
        }
        ImGui.PushTextWrapPos(start + width);
        var about = ToolSummaries.For(call.Tool) ?? "A tool from another plugin.";
        ImGui.TextColored(Muted, call.Client is { Length: > 0 } client ? $"{about} · {client}" : about);
        ImGui.PopTextWrapPos();
    }

    private static void DrawCallMinimal(CallActivity call)
    {
        Dot(call.Running ? Accent with { W = 0.5f + 0.5f * Pulse(3.2f) } : call.Failed ? Red : Green);
        ImGui.SameLine();
        ImGui.TextUnformatted(call.Shown);
        if (ImGui.IsItemHovered()) Tooltip(call.Status?.Snapshot.Line?.Text ?? call.Tool);
        ImGui.SameLine();
        ImGui.TextColored(Muted, CallTime(call));
    }

    /// <summary>How long a call has run; for a waiting call, how long it still waits.</summary>
    private static string CallTime(CallActivity call) =>
        call is { Running: true } && (call.Status?.Snapshot.Line?.Ends ?? call.Ends) is { } ends && ends > DateTime.UtcNow
            ? JobTimeline.Left(ends, DateTime.UtcNow)
            : JobTimeline.Clock((call.Finished ?? DateTime.UtcNow) - call.Started);

    // ---------------------------------------------------------------- Lumi

    /// <summary>One pose for what is shown: the first running job's step or running call, else a stopped job's, else how the last one ended.</summary>
    private MascotPose Pose(List<JobManager.Job> shownJobs, IReadOnlyList<CallActivity> shownCalls) =>
        MascotPose.Choose(shownJobs.Select(j => LumiItems.Of(j, StatusOf(j), plugin.Server.ToolActivity))
                                   .Concat(shownCalls.Select(c => LumiItems.Of(c, plugin.Server.ToolActivity))),
                          Consent.Open.Count > 0);

    /// <summary>
    /// Lumi with her cell's top-left at <paramref name="cell"/>. The part of her inside the window (<paramref name="hitAt"/>,
    /// <paramref name="hitSize"/>) answers the mouse: a click switches between Full and Minimal (keeping her where she is on screen), a drag
    /// moves the overlay, hovering shows <paramref name="tooltip"/>. With click-through on she only shows. She may draw outside the window
    /// (her head above a short card, her bubble).
    /// </summary>
    private void DrawLumi(Vector2 cell, Vector2 hitAt, Vector2 hitSize, int px, MascotPose pose, Action tooltip)
    {
        ImGui.SetCursorScreenPos(hitAt);
        ImGui.InvisibleButton("##lumi", Vector2.Max(hitSize, Vector2.One));
        var hovered = ImGui.IsItemHovered();
        if (keepLumiAt is { } keep)
        {
            // The new layout's unseen frame: the window moves next frame so she lands where she was; this frame she is drawn there.
            moveTo = ImGui.GetWindowPos() + keep - cell;
            keepLumiAt = null;
            cell = keep;
        }
        lumi.DrawCell(ImGui.GetWindowDrawList(), cell, px, pose, Settings.LumiStill, free: true);
        var pressed = settingsWindow.Controls.Consume("overlay:lumi");
        if (!Settings.ClickThrough)
        {
            if (ImGui.IsItemActive() && Settings.CanMove && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4 * Ui.Scale))
            {
                // The whole way since the press, so she stays under the mouse from the first frame of the drag.
                lumiDragged = true;
                ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetMouseDragDelta(ImGuiMouseButton.Left));
                ImGui.ResetMouseDragDelta(ImGuiMouseButton.Left);
            }
            if (ImGui.IsItemDeactivated())
            {
                pressed |= hovered && !lumiDragged;
                lumiDragged = false;
            }
            if (hovered && !lumiDragged)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                tooltip();
            }
        }
        if (!pressed) return;
        Settings.Layout = Settings.Layout == OverlayLayout.Full ? OverlayLayout.Minimal : OverlayLayout.Full;
        plugin.Config.Save();
        keepLumiAt = cell;
    }

    /// <summary>
    /// Minimal with Lumi: only her (the window is her stage; her bubble floats above it), a bar under her feet for the first item's progress,
    /// a badge counting what is active when there is more than one, and every item on hover.
    /// </summary>
    private void DrawAlone(List<JobManager.Job> shownJobs, IReadOnlyList<CallActivity> shownCalls, MascotPose pose, int px)
    {
        var at = ImGui.GetCursorScreenPos();
        var cell = LumiView.CellForStage(at, px);
        DrawLumi(cell, at, LumiView.StageSize(px), px, pose, () => AloneTooltip(shownJobs, shownCalls));
        var dl = ImGui.GetWindowDrawList();

        // The bar: 48 of her pixels wide, centred under her feet (32, 71).
        ImGui.Dummy(new Vector2(0, 4 * px));
        var (fraction, color) = Lead(shownJobs, shownCalls);
        var bar0 = new Vector2(cell.X + 8 * px, cell.Y + 74 * px);
        var bar1 = bar0 + new Vector2(48 * px, 2 * px);
        dl.AddRectFilled(bar0, bar1, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.14f)), px);
        if (fraction > 0) dl.AddRectFilled(bar0, new Vector2(bar0.X + (bar1.X - bar0.X) * fraction, bar1.Y), ImGui.GetColorU32(color), px);

        var active = shownJobs.Count(j => !j.Finished) + shownCalls.Count(c => c.Running);
        if (active > 1)
        {
            var center = cell + new Vector2(62, 63) * px;
            var radius = MathF.Max(5 * px, ImGui.GetTextLineHeight() * 0.62f);
            dl.AddCircleFilled(center, radius, ImGui.GetColorU32(new Vector4(0.07f, 0.08f, 0.10f, 0.92f)));
            dl.AddCircle(center, radius, ImGui.GetColorU32(Accent), 0, 1.5f * Ui.Scale);
            var text = active.ToString(Locale.GameLocale.Current.Culture);
            dl.AddText(center - ImGui.CalcTextSize(text) / 2, ImGui.GetColorU32(Bright), text);
        }
        if (Preview) ImGui.TextColored(Muted, PreviewNote);
    }

    /// <summary>How far the first item is (a running job, else a running call, else the first shown), and its colour.</summary>
    private (float Fraction, Vector4 Color) Lead(List<JobManager.Job> shownJobs, IReadOnlyList<CallActivity> shownCalls)
    {
        var call = shownCalls.FirstOrDefault(c => c.Running) ?? shownCalls.FirstOrDefault();
        if (shownJobs.FirstOrDefault() is { } job && (job.State == JobState.Running || call is not { Running: true }))
        {
            if (job.Finished) return (1, JobColor(job.State));
            var line = StatusOf(job)?.Line;
            var done = job.Steps.Count(st => st.State is StepState.Done or StepState.Skipped);
            var fraction = job.Steps.Count == 1 ? XivMcp.Jobs.JobView.Fill(false, line)
                           : (done + XivMcp.Jobs.JobView.Fill(false, line)) / Math.Max(1, job.Steps.Count);
            return (fraction, JobColor(job.State));
        }
        if (call is null) return (0, Muted);
        if (!call.Running) return (1, call.Failed ? Red : Green);
        // A call without a count fills the bar and pulses.
        return call.Status?.Snapshot.Line is { Done: not null } counted
            ? (XivMcp.Jobs.JobView.Fill(false, counted), Accent)
            : (1, Accent with { W = 0.35f + 0.45f * Pulse(3.2f) });
    }

    /// <summary>Every item shown, two lines each: its name, then what it is doing or where it stopped.</summary>
    private void AloneTooltip(List<JobManager.Job> shownJobs, IReadOnlyList<CallActivity> shownCalls)
    {
        using var tooltip = ImRaii.Tooltip();
        var culture = Locale.GameLocale.Current.Culture;
        var shown = 0;
        foreach (var job in shownJobs)
        {
            if (shown++ >= Settings.MaxItems) break;
            ImGui.TextUnformatted(job.Name);
            var status = StatusOf(job);
            var (text, color) = job.State switch
            {
                JobState.Running when status?.Line is { } line => (XivMcp.Jobs.StatusText.Line(line, culture) +
                    (Settings.ShowTimeLeft && line.Ends is null && XivMcp.Jobs.JobView.TimeLeft(status, DateTime.UtcNow) is { } left ? $" · {left}" : ""), Accent),
                JobState.Running => (job.Current?.Shown ?? "", Accent),
                JobState.Queued => (XivMcp.Jobs.JobWords.Queued, Cyan),
                JobState.Pending => (XivMcp.Jobs.JobWords.Pending, Amber),
                JobState.Paused => (XivMcp.Jobs.JobWords.Paused(job.Reason), Amber),
                JobState.Completed => ("Done", Green),
                _ => ("Cancelled", Muted),
            };
            if (text.Length > 0) ImGui.TextColored(color, text);
            if (job.State == JobState.Running && status?.Warning is { } warning) ImGui.TextColored(Amber, XivMcp.Jobs.StatusText.Warning(warning, DateTime.UtcNow));
        }
        foreach (var call in shownCalls)
        {
            if (shown++ >= Settings.MaxItems) break;
            ImGui.TextUnformatted(call.Shown);
            if (!call.Running) ImGui.TextColored(call.Failed ? Red : Green, call.Failed ? "Failed" : "Done");
            else if (call.Status?.Snapshot.Line is { } line) ImGui.TextColored(Accent, XivMcp.Jobs.StatusText.Line(line, culture));
            else ImGui.TextColored(Muted, ToolSummaries.For(call.Tool) ?? "A tool from another plugin.");
        }
        var hidden = shownJobs.Count + shownCalls.Count - Settings.MaxItems;
        if (hidden > 0) ImGui.TextColored(Muted, $"+{hidden} more");
        if (Consent.Open.Count > 0) ImGui.TextColored(Amber, Consent.WaitingText);
        ImGui.Separator();
        ImGui.TextColored(Muted, "Click for details");
    }

    // ---------------------------------------------------------------- helpers

    private static void Dot(Vector4 color)
    {
        var h = ImGui.GetTextLineHeight();
        var pos = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddCircleFilled(pos + new Vector2(h * 0.35f, h / 2), h * 0.22f, ImGui.GetColorU32(color));
        ImGui.Dummy(new Vector2(h * 0.7f, h));
    }

    private static void RightAligned(string text, float right, Vector4 color)
    {
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right - ImGui.CalcTextSize(text).X));
        ImGui.TextColored(color, text);
    }

    // ---------------------------------------------------------------- preview

    /// <summary>
    /// What the preview shows when nothing runs: the worst case, so the layout can be judged on it. A long job of 45 steps counting
    /// its crafts, a one-step quest job that is stuck, a job waiting for its assistant, one waiting its turn, a paused one; a wait and
    /// a call waiting for approval.
    /// </summary>
    private static List<JobManager.Job> SampleJobs()
    {
        var now = DateTime.UtcNow;
        JobManager.Step Step(string id, string title, StepState state, double fromMin, double? toMin) => new()
        {
            Id = id, Tool = "craft_item", Title = title, State = state, StartedUtc = fromMin < 0 ? null : now.AddMinutes(-fromMin),
            FinishedUtc = toMin is { } t ? now.AddMinutes(-t) : null,
        };
        XivMcp.Jobs.StatusSnapshot Status(string text, int? done, int? total, string? unit, double sinceMin, XivMcp.Jobs.StatusWarning? warning = null,
                                          XivMcp.Jobs.StatusCount? from = null) =>
            new(new XivMcp.Jobs.StatusLine(text, done, total, unit), warning, now.AddMinutes(-sinceMin), from);

        var craftSteps = new List<JobManager.Step>();
        for (var i = 0; i < 45; i++)
            craftSteps.Add(i < 12 ? Step($"s{i}", $"Craft {i + 2} Grade {i % 4 + 5} Tinctures", StepState.Done, 60 - i * 4, 57 - i * 4)
                           : i == 12 ? Step("s12", "Craft 999 Cordial (HQ)", StepState.Running, 22.8, null)
                           : Step($"s{i}", i % 3 == 0 ? "Sell 6 items on the market board" : "Craft 40 Grade 8 Dark Matter", StepState.Queued, -1, null));
        craftSteps[12].LastStatus = Status("Crafting Cordial (HQ)", 412, 999, null, 22.8, from: new(now.AddMinutes(-9.5), 230));

        var quest = Step("quests", "Do 9 quests", StepState.Running, 46.8, null);
        quest.LastStatus = Status("Clammed Up", 4, 9, "quests", 30, new XivMcp.Jobs.StatusWarning("Questionable hasn't moved on Clammed Up.", now.AddMinutes(-25)));

        var gather = Step("gather", "Gather 20 Cobalt Ore", StepState.Failed, 12, 3);
        gather.Error = "Gather & Chill stopped: it found no way to the node.";
        gather.LastStatus = Status("Cobalt Ore 12/20", 12, 20, null, 10);

        var fish = Step("fish", "Catch 20 Thavnairian Leek", StepState.Queued, -1, null);
        var paused = Step("ventures", "Wait until 23:10", StepState.Interrupted, 50, 40);
        paused.LastStatus = Status("Waiting until 23:10", null, null, null, 50);

        return
        [
            new() { Id = "preview-1", Name = "Cordials: fill the HQ stack to 999, then sell the extra on the market board (preview)", State = JobState.Running,
                    CreatedUtc = now.AddMinutes(-61), UpdatedUtc = now, Steps = craftSteps },
            new() { Id = "preview-2", Name = "Dailies: Qitari 2, Ananta 1, Kojin 3, Dwarves 3 (preview)", State = JobState.Running, CreatedUtc = now.AddMinutes(-47),
                    UpdatedUtc = now, Steps = [quest] },
            new() { Id = "preview-3", Name = "Cobalt Ore for the FC (preview)", State = JobState.Pending, CreatedUtc = now.AddMinutes(-12), UpdatedUtc = now.AddMinutes(-3),
                    PendingSince = now.AddMinutes(-3), Steps = [gather] },
            new() { Id = "preview-4", Name = "Leeks (preview)", State = JobState.Queued, CreatedUtc = now.AddMinutes(-2), UpdatedUtc = now, Steps = [fish] },
            new() { Id = "preview-5", Name = "Ventures (preview)", State = JobState.Paused, CreatedUtc = now.AddMinutes(-50), UpdatedUtc = now.AddMinutes(-40), Steps = [paused] },
        ];
    }

    /// <summary>One call moving items from a retainer, partway through: the preview's "One call".</summary>
    private static CallActivity SampleTransfer()
    {
        var moving = new XivMcp.Jobs.StatusSink();
        moving.Set(new XivMcp.Jobs.StatusLine("Moving Butterworm to your bags", 9, 23, "items", XivMcp.Jobs.Activities.Work));
        return new(2, "transfer_retainer_items", "your assistant", DateTime.UtcNow.AddSeconds(-12), null, false, Status: moving, Title: "Move 23 items");
    }

    private static List<CallActivity> SampleCalls()
    {
        var waiting = new XivMcp.Jobs.StatusSink();
        waiting.Set(new XivMcp.Jobs.StatusLine("Waiting until 22:05", Activity: XivMcp.Jobs.Activities.Wait, Ends: DateTime.UtcNow.AddMinutes(3.2)));
        var asking = new XivMcp.Jobs.StatusSink();
        asking.Set(new XivMcp.Jobs.StatusLine(Consent.WaitingText, Activity: XivMcp.Jobs.Activities.Wait));
        return
        [
            new(0, "desynthesize_items", "your assistant", DateTime.UtcNow.AddSeconds(-40), null, false, Status: asking, Title: "Desynthesize 40 items"),
            new(1, "wait", "your assistant", DateTime.UtcNow.AddSeconds(-12), null, false, Status: waiting, Title: "Wait until 22:05"),
        ];
    }
}

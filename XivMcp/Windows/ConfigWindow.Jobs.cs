using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using XivMcp.Jobs;
using XivMcp.Mascot;
using XivMcp.Mcp;
using XivMcp.Util;
using JobState = XivMcp.Util.JobManager.JobState;
using StepState = XivMcp.Util.JobManager.StepState;

namespace XivMcp.Windows;

/// <summary>
/// The Jobs tab: a card per job with its state, a progress bar of its steps, elapsed and working time, a timeline that shows where
/// the job is, the controls (pause, resume, cancel; retry or skip a failed step) and its log.
/// </summary>
internal sealed partial class ConfigWindow
{
    /// <summary>Jobs the player folded (active jobs start open) or opened (finished jobs start folded).</summary>
    private readonly HashSet<string> toggledJobs = [];

    /// <summary>Jobs whose earlier steps the player unfolded.</summary>
    private readonly HashSet<string> jobHistoryShown = [];

    /// <summary>Cancel asks for a second click within a few seconds: when the first one was.</summary>
    private readonly Dictionary<string, DateTime> cancelArmed = [];

    private static readonly TimeSpan CancelConfirmWindow = TimeSpan.FromSeconds(4);

    /// <summary>Lumi beside the running job (or the first waiting one), and napping when there is none (with Lumi on in the Overlay tab).</summary>
    private readonly LumiView jobLumi = new(), idleLumi = new();

    private bool LumiInJobs => plugin.Config.Overlay.ShowLumi && LumiArt.Available;

    internal static Vector4 JobColor(JobState s) => s switch
    {
        JobState.Running => Accent,
        JobState.Queued => Cyan with { W = 0.85f },
        JobState.Paused or JobState.Pending => Amber,
        JobState.Completed => Green,
        _ => Muted,
    };

    internal static FontAwesomeIcon JobIcon(JobState s) => s switch
    {
        JobState.Running => FontAwesomeIcon.Play,
        JobState.Queued => FontAwesomeIcon.HourglassHalf,
        JobState.Paused => FontAwesomeIcon.Pause,
        JobState.Pending => FontAwesomeIcon.ExclamationTriangle,
        JobState.Completed => FontAwesomeIcon.CheckCircle,
        _ => FontAwesomeIcon.Ban,
    };

    /// <summary>The state's badge, in the player's words (<see cref="XivMcp.Jobs.JobWords"/>).</summary>
    private static string JobStateText(JobState s) => s switch
    {
        JobState.Queued => "WAITING FOR ITS TURN",
        JobState.Pending => "WAITING FOR YOUR ASSISTANT",
        JobState.Completed => "DONE",
        _ => s.ToString().ToUpperInvariant(),
    };

    private static string JobStateTip(JobState s) => s switch
    {
        JobState.Running => "A step is running in the game right now.",
        JobState.Queued => "Waiting for its turn: one job runs a step at a time.",
        JobState.Paused => "Paused. Resume to continue with the current step; it runs again from its start, keeping what it had done.",
        JobState.Pending => "A step failed, and the job waits for your assistant to decide: retry or skip the step, change the steps, or cancel. " +
                            "You can decide yourself with the buttons on the right.",
        JobState.Completed => "Every step is done.",
        _ => "Cancelled. Its remaining steps were not run.",
    };

    /// <summary>A step's color: amber for one that fell short (did part of its work), like a paused one.</summary>
    internal static Vector4 StepColor(JobManager.Step step) => step is { State: StepState.Failed, Short: true } ? Amber : StepColor(step.State);

    /// <summary>A step's icon: a warning for one that fell short.</summary>
    internal static FontAwesomeIcon StepIcon(JobManager.Step step) =>
        step is { State: StepState.Failed, Short: true } ? FontAwesomeIcon.ExclamationTriangle : StepIcon(step.State);

    private static string StepStateText(JobManager.Step step) => step is { State: StepState.Failed, Short: true } ? "fell short" : StepStateText(step.State);

    internal static Vector4 StepColor(StepState s) => s switch
    {
        StepState.Done => Green,
        StepState.Running => Accent,
        StepState.Failed => Red,
        StepState.Interrupted => Amber,
        StepState.Skipped => Muted,
        _ => new Vector4(1, 1, 1, 0.35f),
    };

    /// <summary>A step's state as an icon, the same in the overlay and the Jobs tab.</summary>
    internal static FontAwesomeIcon StepIcon(StepState s) => s switch
    {
        StepState.Done => FontAwesomeIcon.Check,
        StepState.Running => FontAwesomeIcon.Play,
        StepState.Failed => FontAwesomeIcon.Times,
        StepState.Interrupted => FontAwesomeIcon.Pause,
        StepState.Skipped => FontAwesomeIcon.Forward,
        _ => FontAwesomeIcon.Circle,
    };

    private static string StepStateText(StepState s) => s switch
    {
        StepState.Done => "done",
        StepState.Running => "running",
        StepState.Failed => "failed",
        StepState.Interrupted => "paused",
        StepState.Skipped => "skipped",
        _ => "up next",
    };

    /// <summary>
    /// A step's status under it: its line ("Crafting Cordial (HQ) · 412 of 999", bright while it runs, muted for what its last run said)
    /// and its warning in amber with how long it has lasted. Wraps at <paramref name="wrapAt"/>.
    /// </summary>
    internal static void DrawStatus(XivMcp.Jobs.StatusSnapshot status, bool live, float wrapAt)
    {
        ImGui.PushTextWrapPos(wrapAt);
        if (status.Line is { } line)
        {
            var text = XivMcp.Jobs.StatusText.Line(line, Locale.GameLocale.Current.Culture);
            // A wait's end is the step's time already; an estimate is added here.
            if (live && line.Ends is null && XivMcp.Jobs.JobView.TimeLeft(status, DateTime.UtcNow) is { } left) text += $" · {left}";
            ImGui.TextColored(live ? Accent : Muted, text);
        }
        if (status.Warning is { } warning)
        {
            IconText(FontAwesomeIcon.ExclamationTriangle, Amber);
            ImGui.SameLine(0, 5 * Ui.Scale);
            ImGui.TextColored(Amber, live ? XivMcp.Jobs.StatusText.Warning(warning, DateTime.UtcNow) : warning.Text);
        }
        ImGui.PopTextWrapPos();
    }

    /// <summary>A pulse between 0 and 1, for whatever is running right now.</summary>
    internal static float Pulse(float speed = 2.4f) => 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * speed);

    // ---------------------------------------------------------------- the tab

    private void DrawJobs()
    {
        var manager = plugin.Jobs;
        if (manager is null) return;
        var all = manager.AllForUi();
        var active = all.Where(j => !j.Finished).ToList();
        var finished = all.Where(j => j.Finished).ToList();

        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, "Background jobs started by your assistant or a plugin: queues of tool calls that run here in the game, one after another, " +
                                 "for as long as they take. Closing your AI app does not stop them.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        DrawJobCounts(active, finished.Count);
        ImGui.Spacing();

        if (active.Count == 0) DrawNoActiveJobs();
        // Beside the running job; with none running, beside the first job waiting (napping by a paused one, puzzled by a pending one).
        var lumiJob = LumiInJobs ? active.FirstOrDefault(j => j.State == JobState.Running) ?? active.FirstOrDefault() : null;
        foreach (var job in active) DrawJobCard(manager, job, job == lumiJob);

        DrawStandingApprovals();
        DrawSavedDecisions();

        if (finished.Count > 0)
        {
            ImGui.Spacing();
            Section(FontAwesomeIcon.History, $"Finished ({finished.Count})");
            DrawClearFinished(manager);
            ImGui.Spacing();
            // One line each, by the day they ended; a click opens the job's card (its steps, results and log).
            string? day = null;
            foreach (var job in finished.OrderByDescending(j => j.UpdatedUtc))
            {
                var ended = DayOf(job.UpdatedUtc);
                if (ended != day)
                {
                    day = ended;
                    ImGui.TextColored(Muted, day);
                }
                if (focusJob == job.Id) toggledJobs.Add(job.Id);
                if (toggledJobs.Contains(job.Id)) DrawJobCard(manager, job);
                else DrawFinishedRow(job);
            }
        }
    }

    /// <summary>"Today", "Yesterday", or the day as the game writes it ("8/12").</summary>
    private static string DayOf(DateTime utc)
    {
        var day = utc.ToLocalTime().Date;
        var today = DateTime.Now.Date;
        return day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : Locale.GameLocale.Current.DayMonth(day);
    }

    /// <summary>A finished job on one line: its state, its name, its steps, how long it took and when it ended. A click opens its card.</summary>
    private void DrawFinishedRow(JobManager.Job job)
    {
        using var id = ImRaii.PushId(job.Id);
        var scale = Ui.Scale;
        var width = ImGui.GetContentRegionAvail().X - 2 * scale;
        var height = ImGui.GetTextLineHeight() + 6 * scale;
        var start = ImGui.GetCursorScreenPos();
        var pressed = ImGui.InvisibleButton("##row", new Vector2(width, height)) | Controls.Consume($"job:{job.Id}:fold");
        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.GetWindowDrawList().AddRectFilled(start, start + new Vector2(width, height), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.05f)), 4 * scale);
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        var color = JobColor(job.State);
        var y = start.Y + 3 * scale;
        ImGui.SetCursorScreenPos(new Vector2(start.X + 6 * scale, y));
        IconText(JobIcon(job.State), color with { W = 0.85f });
        ImGui.SameLine(0, 8 * scale);
        var done = job.Steps.Count(s => s.State is StepState.Done or StepState.Skipped);
        var took = JobTimeline.Clock(JobTimeline.Elapsed(job.CreatedUtc, job.UpdatedUtc, job.UpdatedUtc));
        var facts = $"{done}/{job.Steps.Count} steps · {took} · {Locale.GameLocale.Current.Time(job.UpdatedUtc.ToLocalTime())}";
        var factsWidth = ImGui.CalcTextSize(facts).X;
        var name = Ui.Shorten(job.Name, start.X + width - 10 * scale - factsWidth - 16 * scale - ImGui.GetCursorScreenPos().X);
        ImGui.TextColored(hovered ? new Vector4(1, 1, 1, 1) : new Vector4(0.85f, 0.86f, 0.89f, 1), name);
        ImGui.SetCursorScreenPos(new Vector2(start.X + width - 10 * scale - factsWidth, y));
        ImGui.TextColored(Muted, facts);
        ImGui.SetCursorScreenPos(new Vector2(start.X, start.Y + height + 2 * scale));
        ImGui.Dummy(Vector2.Zero);
        if (hovered)
            ImGui.SetTooltip((name != job.Name ? job.Name + "\n" : "") +
                             (job.State == JobState.Completed ? "Done" : job.Reason is { } why && why != "Cancelled." ? why : "Cancelled") +
                             ". Click for its steps, results and log.");
        if (pressed) toggledJobs.Add(job.Id);
    }

    /// <summary>"Clear finished": deletes the finished jobs, after a second click.</summary>
    private void DrawClearFinished(JobManager manager)
    {
        const string key = "*finished";
        var armed = cancelArmed.TryGetValue(key, out var at) && DateTime.UtcNow - at < CancelConfirmWindow;
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - ButtonWidth(FontAwesomeIcon.Trash, armed ? "Really clear?" : "Clear finished")));
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.Button, Red with { W = armed ? 0.55f : 0.12f }).Push(ImGuiCol.ButtonHovered, Red with { W = 0.4f }))
            clicked = ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Trash, armed ? "Really clear?" : "Clear finished") | Controls.Consume("jobs:clear-finished");
        Tooltip(armed ? "Click again to delete the finished jobs."
                      : "Deletes the finished jobs, here and for your assistant (list_jobs, get_job). Running, paused and waiting jobs stay. " +
                        "Finished jobs go by themselves after 7 days. Asks once more.");
        if (!clicked) return;
        if (!armed) { cancelArmed[key] = DateTime.UtcNow; return; }
        cancelArmed.Remove(key);
        manager.ClearFinished();
    }

    /// <summary>"1 running · 2 waiting · 5 finished", each in its state's colour.</summary>
    private static void DrawJobCounts(List<JobManager.Job> active, int finished)
    {
        var parts = new List<(string Text, Vector4 Color)>();
        void Add(int n, string text, Vector4 color) { if (n > 0) parts.Add(($"{n} {text}", color)); }
        Add(active.Count(j => j.State == JobState.Running), "running", Accent);
        Add(active.Count(j => j.State == JobState.Queued), "waiting for their turn", Cyan);
        Add(active.Count(j => j.State == JobState.Paused), "paused", Amber);
        Add(active.Count(j => j.State == JobState.Pending), "waiting for your assistant", Amber);
        Add(finished, "finished", Muted);
        if (parts.Count == 0) return;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(Muted, "·");
                ImGui.SameLine();
            }
            ImGui.TextColored(parts[i].Color, parts[i].Text);
        }
    }

    private void DrawNoActiveJobs()
    {
        var scale = Ui.Scale;
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X - 2 * scale;
        var pad = 14 * scale;
        ImGui.Dummy(new Vector2(0, pad - ImGui.GetStyle().ItemSpacing.Y));
        ImGui.Indent(pad);
        var px = LumiArt.Scale(1);
        var at = ImGui.GetCursorScreenPos();
        var lumiBottom = 0f;
        if (LumiInJobs && idleLumi.Draw(ImGui.GetWindowDrawList(), at, px, new MascotPose(Poses.Nap, Poses.BubbleNap), plugin.Config.Overlay.LumiStill))
        {
            ImGui.Dummy(LumiView.Size(px));
            lumiBottom = at.Y + LumiView.Size(px).Y;
            ImGui.SameLine(0, 12 * scale);
            // The text level with her head.
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, at.Y + (LumiView.Headroom + 14) * px));
        }
        else
        {
            using (Ui.IconFont())
            {
                ImGui.SetWindowFontScale(1.6f);
                ImGui.TextColored(Muted with { W = 0.6f }, FontAwesomeIcon.Tasks.ToIconString());
                ImGui.SetWindowFontScale(1f);
            }
            ImGui.SameLine(0, 12 * scale);
        }
        using (ImRaii.Group())
        {
            ImGui.TextUnformatted("No jobs running");
            ImGui.PushTextWrapPos(start.X - ImGui.GetWindowPos().X + width - pad);
            ImGui.TextColored(Muted, "Ask your assistant for something that takes a while, such as \"craft my list, then sell the results\", and it can run it here as a job.");
            ImGui.PopTextWrapPos();
        }
        ImGui.Unindent(pad);
        var end = new Vector2(start.X + width, MathF.Max(ImGui.GetItemRectMax().Y, lumiBottom) + pad);
        var dl = ImGui.GetWindowDrawList();
        dl.AddRect(start, end, ImGui.GetColorU32(Muted with { W = 0.3f }), 6 * scale, ImDrawFlags.None, 1.5f * scale);
        ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y + 10 * scale));
        ImGui.Dummy(Vector2.Zero);
    }

    private void DrawStandingApprovals()
    {
        var approvals = Approvals.All().Where(a => a.Active).ToList();
        if (approvals.Count == 0) return;
        ImGui.Spacing();
        Section(FontAwesomeIcon.CheckCircle, "Standing spending approvals");
        Tooltip("Approvals you gave a job that buys repeatedly. Each purchase is taken from the amount until it runs out or expires.");
        ImGui.Spacing();
        foreach (var a in approvals)
        {
            using var aid = ImRaii.PushId(a.Id);
            var fraction = a.MaxAmount > 0 ? (float)a.Remaining / a.MaxAmount : 0;
            using (ImRaii.PushColor(ImGuiCol.PlotHistogram, Accent with { W = 0.75f }))
                ImGui.ProgressBar(fraction, new Vector2(160 * Ui.Scale, ImGui.GetTextLineHeight()), $"{a.Remaining:N0} / {a.MaxAmount:N0}");
            ImGui.SameLine();
            ImGui.TextUnformatted(Items.Name(a.CurrencyId));
            ImGui.SameLine();
            ImGui.TextColored(Muted, $"{a.Purpose} · until {Locale.GameLocale.Current.When(a.ExpiresUtc)}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Revoke")) Approvals.Revoke(a.Id);
        }
        ImGui.Spacing();
    }

    private void DrawSavedDecisions()
    {
        var saved = Decisions.All();
        if (saved.Count == 0) return;
        ImGui.Spacing();
        Section(FontAwesomeIcon.Bookmark, "Saved decisions");
        Tooltip("Answers you chose to keep in an approval window (\"every time\"). Forget one and you are asked again next time.");
        ImGui.Spacing();
        foreach (var d in saved)
        {
            using var did = ImRaii.PushId(d.Key);
            ImGui.TextUnformatted(d.Shown);
            ImGui.SameLine();
            ImGui.TextColored(Muted, $"since {Locale.GameLocale.Current.When(d.SavedUtc)}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Forget")) Decisions.Forget(d.Key);
        }
        ImGui.Spacing();
    }

    // ---------------------------------------------------------------- one job

    /// <summary>A job's card; <paramref name="withLumi"/>: Lumi acts out its step on the card's left.</summary>
    private void DrawJobCard(JobManager manager, JobManager.Job job, bool withLumi = false)
    {
        using var id = ImRaii.PushId(job.Id);
        var scale = Ui.Scale;
        var now = DateTime.UtcNow;
        var color = JobColor(job.State);
        if (focusJob == job.Id)
        {
            // show_xivmcp_window asked for this job: open its card and scroll it into view.
            if (job.Finished) toggledJobs.Add(job.Id); else toggledJobs.Remove(job.Id);
            ImGui.SetScrollHereY(0);
            focusJob = null;
        }
        var open = toggledJobs.Contains(job.Id) == job.Finished; // active jobs start open, finished ones folded

        var pad = 10 * scale;
        var bar = 4 * scale;
        var width = ImGui.GetContentRegionAvail().X - 2 * scale;
        var inner = width - 2 * pad - bar;
        var start = ImGui.GetCursorScreenPos();

        // Content on the top channel, the card's frame and the timeline's lines beneath it.
        var dl = ImGui.GetWindowDrawList();
        dl.ChannelsSplit(3);
        dl.ChannelsSetCurrent(2);

        ImGui.Indent(pad + bar);
        ImGui.Dummy(new Vector2(0, pad - ImGui.GetStyle().ItemSpacing.Y));
        float lumiColumn = 0, lumiBottom = 0;
        if (withLumi)
        {
            var px = LumiArt.Scale(1);
            var at = ImGui.GetCursorScreenPos();
            var pose = MascotPose.Choose([LumiItems.Of(job, plugin.Jobs?.StatusOf(job), plugin.Server.ToolActivity)], Consent.Open.Count > 0);
            if (jobLumi.Draw(dl, at, px, pose, plugin.Config.Overlay.LumiStill))
            {
                lumiColumn = LumiView.Size(px).X + 12 * scale;
                lumiBottom = at.Y + LumiView.Size(px).Y;
                inner -= lumiColumn;
                ImGui.Indent(lumiColumn);
            }
        }
        var left = ImGui.GetCursorPosX();
        var headerY = ImGui.GetCursorPosY();
        var controlsWidth = job.Finished ? 0 : JobControlsWidth(job);

        // Header: the whole row except the buttons folds and unfolds the card.
        ImGui.SetCursorPos(new Vector2(left, headerY));
        var headerHeight = ImGui.GetTextLineHeightWithSpacing() * 2;
        // Pressed by a click, or by press_xivmcp_control ("|" so both run every frame).
        if (ImGui.InvisibleButton("##fold", new Vector2(Math.Max(1, inner - controlsWidth - 8 * scale), headerHeight)) | Controls.Consume($"job:{job.Id}:fold"))
            if (!toggledJobs.Remove(job.Id)) toggledJobs.Add(job.Id);
        var headerHovered = ImGui.IsItemHovered();
        ImGui.SetCursorPos(new Vector2(left, headerY));

        using (Ui.IconFont())
        {
            ImGui.SetWindowFontScale(1.45f);
            var iconColor = job.State == JobState.Running ? color with { W = 0.55f + 0.45f * Pulse() } : color;
            ImGui.TextColored(iconColor, JobIcon(job.State).ToIconString());
            ImGui.SetWindowFontScale(1f);
        }
        ImGui.SameLine(0, 10 * scale);
        using (ImRaii.Group())
        {
            var cancelling = job.Cancelling && !job.Finished;
            var badge = cancelling ? "CANCELLING" : JobStateText(job.State);
            var right = job.Finished ? Ui.IconWidth(FontAwesomeIcon.ChevronDown) : controlsWidth;
            var name = Ui.Shorten(job.Name, left + inner - right - 8 * scale - ImGui.GetCursorPosX() - BadgeWidth(badge) - ImGui.GetStyle().ItemSpacing.X);
            ImGui.TextColored(headerHovered ? new Vector4(1, 1, 1, 1) : new Vector4(0.92f, 0.93f, 0.95f, 1), name);
            if (headerHovered && name != job.Name) ImGui.SetTooltip(job.Name);
            ImGui.SameLine();
            StateBadge(badge, color);
            Tooltip(cancelling ? $"Cancelled: its finally steps run, then it ends. {JobStateTip(job.State)}" : JobStateTip(job.State));
            var by = string.IsNullOrWhiteSpace(job.Client) ? "" : $"by {job.Client} · ";
            ImGui.TextColored(Muted, $"{by}started {Locale.GameLocale.Current.When(job.CreatedUtc)}");
        }

        if (!job.Finished)
        {
            ImGui.SetCursorPos(new Vector2(left + inner - controlsWidth, headerY));
            DrawJobControls(manager, job);
        }
        else
        {
            using (Ui.IconFont())
            {
                var chevron = (open ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown).ToIconString();
                ImGui.SetCursorPos(new Vector2(left + inner - ImGui.CalcTextSize(chevron).X, headerY + 4 * scale));
                ImGui.TextColored(Muted, chevron);
            }
        }
        ImGui.SetCursorPos(new Vector2(left, headerY + headerHeight));

        // Progress bar and figures.
        var doneSteps = job.Steps.Count(s => s.State is StepState.Done or StepState.Skipped);
        DrawStepBar(job, inner, plugin.Jobs?.StatusOf(job));
        DrawJobFigures(job, doneSteps, now);

        // Why it doesn't run, in the player's words (the job's reason is written for the assistant).
        ImGui.PushTextWrapPos(left + inner);
        if (job.Cancelling && !job.Finished)
            ImGui.TextColored(Muted, "Cancelling: its finally steps run first, then it ends. Cancel again to stop at once.");
        else if (job.State == JobState.Pending)
        {
            ImGui.TextColored(Amber, $"{XivMcp.Jobs.JobWords.Pending}: it decides whether to retry or skip the step, or to change the steps. " +
                                     "You can decide yourself with the buttons on the right.");
            ImGui.TextColored(Muted, job.AssistantTold ? XivMcp.Jobs.JobWords.Told : XivMcp.Jobs.JobWords.NotTold);
        }
        else if (job.State == JobState.Paused) ImGui.TextColored(Amber, XivMcp.Jobs.JobWords.Paused(job.Reason));
        else if (job.State == JobState.Cancelled && job.Reason is { } reason && reason != "Cancelled.") ImGui.TextColored(Muted, reason);
        ImGui.PopTextWrapPos();

        if (open)
        {
            PermissionsPanel.Divider(inner, new Vector4(1, 1, 1, 0.10f));
            DrawTimeline(job, left, inner, now, dl);
            DrawJobLog(job, left, inner);
        }

        var contentBottom = MathF.Max(ImGui.GetItemRectMax().Y, lumiBottom);
        if (lumiColumn > 0) ImGui.Unindent(lumiColumn);
        ImGui.Unindent(pad + bar);

        var end = new Vector2(start.X + width, contentBottom + pad);
        var rounding = 6 * scale;
        dl.ChannelsSetCurrent(0);
        var tint = job.Finished ? new Vector4(1, 1, 1, 0.025f) : color with { W = 0.06f };
        dl.AddRectFilled(start, end, ImGui.GetColorU32(tint), rounding);
        dl.AddRect(start, end, ImGui.GetColorU32(color with { W = job.Finished ? 0.25f : 0.45f }), rounding);
        dl.AddRectFilled(start, new Vector2(start.X + bar, end.Y), ImGui.GetColorU32(job.Finished ? color with { W = 0.55f } : color), rounding, ImDrawFlags.RoundCornersLeft);
        dl.ChannelsMerge();

        ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y + 8 * scale));
        ImGui.Dummy(Vector2.Zero);
    }

    private static float BadgeWidth(string text)
    {
        ImGui.SetWindowFontScale(0.8f);
        var width = ImGui.CalcTextSize(text).X;
        ImGui.SetWindowFontScale(1f);
        return width + 12 * Ui.Scale;
    }

    /// <summary>A small filled label: "RUNNING".</summary>
    private static void StateBadge(string text, Vector4 color)
    {
        var scale = Ui.Scale;
        ImGui.SetWindowFontScale(0.8f);
        var size = ImGui.CalcTextSize(text);
        var pos = ImGui.GetCursorScreenPos() + new Vector2(0, (ImGui.GetTextLineHeight() / 0.8f - size.Y) / 2);
        var padding = new Vector2(6 * scale, 1.5f * scale);
        ImGui.GetWindowDrawList().AddRectFilled(pos - new Vector2(0, padding.Y), pos + size + new Vector2(2 * padding.X, padding.Y),
                                                ImGui.GetColorU32(color with { W = 0.22f }), 3 * scale);
        ImGui.SetCursorScreenPos(pos + new Vector2(padding.X, 0));
        ImGui.TextColored(color, text);
        ImGui.SetWindowFontScale(1f);
    }

    /// <summary>
    /// One segment per step in its state's colour (a plain bar for very long jobs); the running step's segment fills as far as its count
    /// (<paramref name="status"/>), and pulses while it has none.
    /// </summary>
    internal static void DrawStepBar(JobManager.Job job, float width, XivMcp.Jobs.StatusSnapshot? status = null)
    {
        var scale = Ui.Scale;
        var height = 6 * scale;
        var pos = ImGui.GetCursorScreenPos() + new Vector2(0, 2 * scale);
        var dl = ImGui.GetWindowDrawList();
        var count = job.Steps.Count;
        var empty = ImGui.GetColorU32(new Vector4(1, 1, 1, 0.08f));
        var current = job.Current;
        var fill = current is { State: StepState.Running } ? XivMcp.Jobs.JobView.Fill(false, status?.Line) : 0f;
        if (count == 0)
        {
            dl.AddRectFilled(pos, pos + new Vector2(width, height), empty, height / 2);
        }
        else if (count <= 40)
        {
            var gap = 3 * scale;
            var segment = (width - gap * (count - 1)) / count;
            for (var i = 0; i < count; i++)
            {
                var s = job.Steps[i];
                var a = pos + new Vector2(i * (segment + gap), 0);
                if (s.State == StepState.Running)
                {
                    // Counting: as far as the count, the rest faint; not counting: the whole segment pulses.
                    dl.AddRectFilled(a, a + new Vector2(segment, height), fill > 0 ? ImGui.GetColorU32(Accent with { W = 0.18f }) : ImGui.GetColorU32(Accent with { W = 0.45f + 0.55f * Pulse(3.2f) }), 2 * scale);
                    if (fill > 0) dl.AddRectFilled(a, a + new Vector2(segment * fill, height), ImGui.GetColorU32(Accent with { W = 0.9f }), 2 * scale);
                    continue;
                }
                var c = s.State switch
                {
                    StepState.Queued => new Vector4(1, 1, 1, 0.08f),
                    StepState.Skipped => Muted with { W = 0.45f },
                    _ => StepColor(s) with { W = 0.85f },
                };
                dl.AddRectFilled(a, a + new Vector2(segment, height), ImGui.GetColorU32(c), 2 * scale);
            }
        }
        else
        {
            var done = job.Steps.Count(s => s.State is StepState.Done or StepState.Skipped) + fill;
            dl.AddRectFilled(pos, pos + new Vector2(width, height), empty, height / 2);
            dl.AddRectFilled(pos, pos + new Vector2(width * done / count, height), ImGui.GetColorU32(JobColor(job.State) with { W = 0.85f }), height / 2);
        }
        ImGui.Dummy(new Vector2(width, height + 6 * scale));
    }

    /// <summary>"3 / 7 steps", "Elapsed 12:34", "Working 10:02", "Now: navigate_to".</summary>
    private static void DrawJobFigures(JobManager.Job job, int doneSteps, DateTime now)
    {
        var scale = Ui.Scale;
        var elapsed = JobTimeline.Elapsed(job.CreatedUtc, job.Finished ? job.UpdatedUtc : null, now);
        var working = JobTimeline.Working(job.Steps.Select(Timing), now);

        Figure(FontAwesomeIcon.ListOl, $"{doneSteps} / {job.Steps.Count} steps", "Steps done (or skipped) of all steps.");
        ImGui.SameLine(0, 16 * scale);
        Figure(FontAwesomeIcon.Stopwatch, JobTimeline.Clock(elapsed), job.Finished ? "How long the job took, from start to end, pauses included." : "Time since the job started, pauses included.");
        ImGui.SameLine(0, 16 * scale);
        Figure(FontAwesomeIcon.Cog, JobTimeline.Clock(working), "Time spent running steps, without pauses and waiting.");
        if (!job.Finished && job.Current is { } cur)
        {
            ImGui.SameLine(0, 16 * scale);
            var index = job.Steps.IndexOf(cur) + 1;
            Figure(cur.State == StepState.Running ? FontAwesomeIcon.Play : FontAwesomeIcon.MapMarkerAlt, $"Step {index}:", "Where the job is now.");
            ImGui.SameLine(0, 4 * scale);
            ImGui.TextColored(StepColor(cur), cur.Shown);
            if (cur is { State: StepState.Running, StartedUtc: { } began } && JobTimeline.WaitEnds(cur.Tool, cur.Args, began) is { } ends)
            {
                ImGui.SameLine(0, 6 * scale);
                ImGui.TextColored(Accent, JobTimeline.Left(ends, DateTime.UtcNow));
            }
        }

        static void Figure(FontAwesomeIcon icon, string text, string tip)
        {
            using (ImRaii.Group())
            {
                IconText(icon, Muted);
                ImGui.SameLine(0, 5 * Ui.Scale);
                ImGui.TextUnformatted(text);
            }
            Tooltip(tip);
        }
    }

    internal static StepTiming Timing(JobManager.Step s) =>
        new(s.StartedUtc, s.State == StepState.Running ? null : s.FinishedUtc, s.Worked);

    // ---------------------------------------------------------------- controls

    private float JobControlsWidth(JobManager.Job job)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        return JobButtons(job).Sum(b => ButtonWidth(b.Icon, b.Label) + spacing) - spacing;
    }

    private static float ButtonWidth(FontAwesomeIcon icon, string label)
    {
        float iconWidth;
        using (Ui.IconFont()) iconWidth = ImGui.CalcTextSize(icon.ToIconString()).X;
        return iconWidth + ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemInnerSpacing.X;
    }

    private enum JobAction { Pause, Resume, Retry, Skip, Accept, Cancel }

    private const string ReallyCancel = "Really cancel?";

    private IEnumerable<(JobAction Action, FontAwesomeIcon Icon, string Label, Vector4 Color, string Tip)> JobButtons(JobManager.Job job)
    {
        var failed = job.Current?.State == StepState.Failed;
        if (job.State is JobState.Running or JobState.Queued)
            yield return (JobAction.Pause, FontAwesomeIcon.Pause, "Pause", Amber, "Pauses the job. A running step is stopped safely and runs again from its start when you resume.");
        else if (failed && job.Current is { Short: true })
        {
            yield return (JobAction.Accept, FontAwesomeIcon.Check, "Accept", Green, "Keeps what the step did, short as it fell, and continues with the next one.");
            yield return (JobAction.Retry, FontAwesomeIcon.Redo, "Retry", Green, "Runs the step again for what is left and continues the job.");
            yield return (JobAction.Skip, FontAwesomeIcon.Forward, "Skip", Muted, "Skips the step and continues with the next one.");
        }
        else if (failed)
        {
            yield return (JobAction.Retry, FontAwesomeIcon.Redo, "Retry", Green, "Runs the failed step again and continues the job.");
            yield return (JobAction.Skip, FontAwesomeIcon.Forward, "Skip", Muted, "Skips the failed step and continues with the next one.");
        }
        else
            yield return (JobAction.Resume, FontAwesomeIcon.Play, "Resume", Green, "Continues the job with its current step.");

        var armed = cancelArmed.TryGetValue(job.Id, out var at) && DateTime.UtcNow - at < CancelConfirmWindow;
        var cleansUp = !job.Cancelling && job.Steps.Any(s => s.Finally && s.State is not (StepState.Done or StepState.Skipped));
        var what = job.Cancelling ? "Stops the job now, without the rest of its finally steps."
            : cleansUp ? "Its remaining steps will not run, but its finally steps still do: they put back what the job changed."
            : "Its remaining steps will not run.";
        yield return (JobAction.Cancel, FontAwesomeIcon.Stop, armed ? ReallyCancel : job.Cancelling ? "Stop now" : "Cancel", Red,
                      armed ? $"Click again to cancel the job. {what}" : $"Cancels the job. {what} Asks once more.");
    }

    private void DrawJobControls(JobManager manager, JobManager.Job job)
    {
        var first = true;
        foreach (var (action, icon, label, color, tip) in JobButtons(job).ToList())
        {
            if (!first) ImGui.SameLine();
            first = false;
            bool clicked;
            using (ImRaii.PushColor(ImGuiCol.Button, color with { W = action == JobAction.Cancel && label == ReallyCancel ? 0.55f : 0.16f })
                         .Push(ImGuiCol.ButtonHovered, color with { W = 0.4f })
                         .Push(ImGuiCol.ButtonActive, color with { W = 0.6f })
                         .Push(ImGuiCol.Text, action == JobAction.Skip ? new Vector4(0.9f, 0.9f, 0.92f, 1) : color with { W = 1 }))
                clicked = ImGuiComponents.IconButtonWithText(icon, label) | Controls.Consume($"job:{job.Id}:{action.ToString().ToLowerInvariant()}");
            Tooltip(tip);
            if (!clicked) continue;
            try
            {
                switch (action)
                {
                    case JobAction.Pause: manager.Pause(job.Id, "Paused in game."); break;
                    case JobAction.Resume: manager.Resume(job.Id); break;
                    case JobAction.Retry: manager.Update(job.Id, "retry", null, resume: true); break;
                    case JobAction.Skip: manager.Update(job.Id, "skip", null, resume: true); break;
                    case JobAction.Accept: manager.Update(job.Id, "accept", null, resume: true); break;
                    case JobAction.Cancel:
                        if (label != ReallyCancel) cancelArmed[job.Id] = DateTime.UtcNow;
                        else
                        {
                            cancelArmed.Remove(job.Id);
                            manager.Cancel(job.Id);
                        }
                        break;
                }
            }
            catch (ToolException ex) { Svc.Log.Warning($"[MCP] {ex.Message}"); }
        }
    }

    // ---------------------------------------------------------------- timeline

    /// <summary>
    /// The steps as a vertical timeline: a node per step (check, pulsing dot, cross, …) joined by a line that is solid up to where the
    /// job is. Each row shows the tool, what it does, its state and how long it took; hover for its arguments and result.
    /// </summary>
    private void DrawTimeline(JobManager.Job job, float left, float inner, DateTime now, ImDrawListPtr dl)
    {
        var scale = Ui.Scale;
        var current = job.Current is { } c ? job.Steps.IndexOf(c) : -1;
        var hidden = jobHistoryShown.Contains(job.Id) ? 0 : JobTimeline.HiddenBefore(job.Steps.Count, current);
        var gutter = 22 * scale;
        var radius = 5.5f * scale;
        var nodes = new List<(Vector2 Center, bool Reached)>();

        if (hidden > 0)
        {
            var rowTop = ImGui.GetCursorScreenPos();
            ImGui.SetCursorPosX(left + gutter);
            ImGui.TextColored(Muted, $"{hidden} earlier step{(hidden == 1 ? "" : "s")}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Show") | Controls.Consume($"job:{job.Id}:show-earlier")) jobHistoryShown.Add(job.Id);
            nodes.Add((new Vector2(rowTop.X + gutter / 2 - 2 * scale, rowTop.Y + ImGui.GetTextLineHeight() / 2 + 2 * scale), true));
            dl.ChannelsSetCurrent(2);
            for (var k = -1; k <= 1; k++)
                dl.AddCircleFilled(nodes[^1].Center + new Vector2(0, k * 4 * scale), 1.5f * scale, ImGui.GetColorU32(Muted));
            ImGui.Dummy(new Vector2(0, 2 * scale));
        }
        else if (jobHistoryShown.Contains(job.Id) && JobTimeline.HiddenBefore(job.Steps.Count, current) > 0)
        {
            ImGui.SetCursorPosX(left + gutter);
            if (ImGui.SmallButton("Hide earlier steps") | Controls.Consume($"job:{job.Id}:hide-earlier")) jobHistoryShown.Remove(job.Id);
        }

        for (var i = hidden; i < job.Steps.Count; i++)
        {
            var step = job.Steps[i];
            using var sid = ImRaii.PushId(i);
            var rowTop = ImGui.GetCursorScreenPos();
            var center = new Vector2(rowTop.X + gutter / 2 - 2 * scale, rowTop.Y + ImGui.GetTextLineHeight() / 2 + 1 * scale);
            nodes.Add((center, step.State is not StepState.Queued));
            DrawNode(dl, center, radius, step);

            ImGui.SetCursorPosX(left + gutter);
            using (ImRaii.Group())
            {
                // Line 1: number, title, state, and the duration on the right.
                var isCurrent = i == current && !job.Finished;
                ImGui.TextColored(Muted, $"{i + 1}.");
                ImGui.SameLine();
                ImGui.TextColored(step.State == StepState.Queued ? new Vector4(0.8f, 0.81f, 0.85f, 1) : isCurrent ? StepColor(step) : new Vector4(0.92f, 0.93f, 0.95f, 1), step.Shown);
                ImGui.SameLine();
                ImGui.TextColored(StepColor(step) with { W = step.State == StepState.Queued ? 0.7f : 1 }, StepStateText(step));
                if (step.Finally)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Muted, "· finally");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Runs last, also when the job is cancelled.");
                }
                if (step.Attempts > 1)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Muted, $"· attempt {step.Attempts}");
                }
                var duration = StepDuration(step, now);
                if (duration is not null)
                {
                    var w = ImGui.CalcTextSize(duration).X;
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + inner - w));
                    ImGui.TextColored(step.State == StepState.Running ? Accent : Muted, duration);
                }

                // Line 2: what the step is for.
                ImGui.PushTextWrapPos(left + inner);
                // What the tool does, when the step has neither a note nor a title to say it.
                var about = step.Note is null && step.Title is null ? ToolSummaries.For(step.Tool) : null;
                if (about is not null) ImGui.TextColored(Muted, about);
                ImGui.PopTextWrapPos();
                // The current step's: live while it runs, else where its last run got to (a paused or failed step).
                var status = i == current && !job.Finished ? plugin.Jobs?.StatusOf(job) : null;
                if (status is { IsEmpty: false }) DrawStatus(status, step.State == StepState.Running, left + inner);
                ImGui.PushTextWrapPos(left + inner);
                if (step.Error is { } error && step.State is StepState.Failed or StepState.Interrupted)
                    ImGui.TextColored(step is { State: StepState.Failed, Short: false } ? Red : Amber, error);
                ImGui.PopTextWrapPos();
            }
            StepTooltip(step);
            ImGui.Dummy(new Vector2(0, 3 * scale));
        }

        // The line between the nodes: solid where the job has been, faint ahead.
        dl.ChannelsSetCurrent(1);
        for (var k = 1; k < nodes.Count; k++)
        {
            var (a, _) = nodes[k - 1];
            var (b, reached) = nodes[k];
            var col = reached ? new Vector4(1, 1, 1, 0.28f) : new Vector4(1, 1, 1, 0.09f);
            dl.AddLine(a + new Vector2(0, radius + 2 * scale), b - new Vector2(0, radius + 2 * scale), ImGui.GetColorU32(col), 2 * scale);
        }
        dl.ChannelsSetCurrent(2);
    }

    private static void DrawNode(ImDrawListPtr dl, Vector2 center, float radius, JobManager.Step step)
    {
        var scale = Ui.Scale;
        var state = step.State;
        var color = StepColor(step);
        switch (state)
        {
            case StepState.Queued:
                dl.AddCircle(center, radius, ImGui.GetColorU32(color), 20, 1.5f * scale);
                break;
            case StepState.Running:
                // A ring that grows and fades around a solid dot.
                var t = (float)(ImGui.GetTime() % 1.4) / 1.4f;
                dl.AddCircle(center, radius + t * 6 * scale, ImGui.GetColorU32(color with { W = 0.7f * (1 - t) }), 24, 2 * scale);
                dl.AddCircleFilled(center, radius, ImGui.GetColorU32(color));
                break;
            default:
                dl.AddCircleFilled(center, radius, ImGui.GetColorU32(color with { W = state == StepState.Skipped ? 0.5f : 0.95f }));
                var icon = StepIcon(step);
                using (Ui.IconFont())
                {
                    ImGui.SetWindowFontScale(0.55f);
                    var glyph = icon.ToIconString();
                    var size = ImGui.CalcTextSize(glyph);
                    dl.AddText(center - size / 2, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.1f, 1)), glyph);
                    ImGui.SetWindowFontScale(1f);
                }
                break;
        }
    }

    /// <summary>
    /// How long a step took ("3m 12s"), how long it has been running ("1:23"), or for a running wait how long it still waits; null
    /// for a step that hasn't run or whose run has no end. The overlay and the Jobs tab both show this.
    /// </summary>
    internal static string? StepDuration(JobManager.Step step, DateTime now) => step switch
    {
        { State: StepState.Running, StartedUtc: { } s } when JobTimeline.WaitEnds(step.Tool, step.Args, s) is { } ends => JobTimeline.Left(ends, now),
        { State: StepState.Running, StartedUtc: { } s } => JobTimeline.Clock(now - s),
        { State: StepState.Done or StepState.Failed or StepState.Interrupted, StartedUtc: { } s, FinishedUtc: { } f } when f >= s => f - s < TimeSpan.FromSeconds(1) ? "<1s" : JobTimeline.Compact(f - s),
        _ => null,
    };

    /// <summary>The step's arguments and result, for the curious.</summary>
    private static void StepTooltip(JobManager.Step step)
    {
        if (!ImGui.IsItemHovered()) return;
        using var tt = ImRaii.Tooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 34);
        ImGui.TextColored(Muted, $"Step id: {step.Id} · tool: {step.Tool}");
        ImGui.TextColored(Muted, "Arguments");
        using (Ui.MonoFont()) ImGui.TextUnformatted(ToolText.Truncate(step.Args.Count == 0 ? "none" : step.Args.ToJsonString(), 400));
        if (step.Result is { } result)
        {
            ImGui.TextColored(Muted, "Result");
            using (Ui.MonoFont()) ImGui.TextUnformatted(ToolText.Truncate(result.ToJsonString(), 600));
        }
        if (step.StartedUtc is { } started) ImGui.TextColored(Muted, $"Started {Locale.GameLocale.Current.When(started, seconds: true)}" + (step.FinishedUtc is { } f && step.State != StepState.Running ? $", ended {Locale.GameLocale.Current.When(f, seconds: true)}" : ""));
        ImGui.PopTextWrapPos();
    }

    // ---------------------------------------------------------------- log

    /// <summary>The job's log, newest last, with repeats folded ("×13 · 15:37 to 16:02"): times as the game writes them, in your time.</summary>
    private void DrawJobLog(JobManager.Job job, float left, float inner)
    {
        if (job.Log.Count == 0) return;
        var entries = XivMcp.Jobs.JobLog.Collapse(job.Log);
        ImGui.Dummy(new Vector2(0, 2 * Ui.Scale));
        using var node = ImRaii.TreeNode($"Log ({entries.Count})##log");
        if (!node) return;
        var shown = entries.TakeLast(40).ToList();
        var rows = shown.Sum(e => e.Lines.Count + (e.Repeated ? 1 : 0));
        var height = Math.Min(rows, 10) * ImGui.GetTextLineHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2;
        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0.18f));
        using var child = ImRaii.Child("##logscroll", new Vector2(left + inner - ImGui.GetCursorPosX(), height), false);
        if (!child) return;
        ImGui.PushTextWrapPos();
        foreach (var entry in shown)
        {
            using (Ui.MonoFont()) ImGui.TextColored(Muted with { W = 0.7f }, LogTime(entry.First));
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                foreach (var line in entry.Lines) ImGui.TextUnformatted(line);
                if (entry.Repeated)
                    ImGui.TextColored(Muted, $"×{entry.Times} · {LogTime(entry.First)} to {LogTime(entry.Last)}");
            }
        }
        ImGui.PopTextWrapPos();
        if (ImGui.IsWindowAppearing() || ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 1) ImGui.SetScrollHereY(1);
    }

    /// <summary>A log time (UTC, as the log keeps it for the assistant) in the player's time, as the game writes it.</summary>
    private static string LogTime(string time) =>
        JobTimeline.LogMoment(time, DateTime.UtcNow) is { } at ? Locale.GameLocale.Current.Time(at.ToLocalTime(), seconds: true) : time;
}

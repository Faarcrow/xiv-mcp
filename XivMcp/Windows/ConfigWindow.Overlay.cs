using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using XivMcp.Ui;

namespace XivMcp.Windows;

/// <summary>The Overlay tab: settings of the activity overlay (<see cref="OverlayWindow"/>).</summary>
internal sealed partial class ConfigWindow
{
    // The preview only makes sense while the settings are in view.
    public override void OnClose()
    {
        if (plugin.Overlay is { } overlay) overlay.Preview = false;
    }

    private void DrawOverlaySettings()
    {
        var s = plugin.Config.Overlay;
        var overlay = plugin.Overlay;
        var changed = false;
        var scale = Ui.Scale;
        // XIV MCP's accent rather than Dalamud's violet, like the tabs.
        using var accent = ImRaii.PushColor(ImGuiCol.CheckMark, Accent)
                                 .Push(ImGuiCol.SliderGrab, Accent with { W = 0.8f })
                                 .Push(ImGuiCol.SliderGrabActive, Accent);

        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, "A small window on your screen that shows the tool calls and background jobs running right now. " +
                                 "It only appears while something runs, and closes a few seconds after.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        var enabled = s.Enabled;
        if (ImGuiComponents.ToggleButton("##overlay-on", ref enabled)) { s.Enabled = enabled; changed = true; }
        ImGui.SameLine();
        ImGui.TextUnformatted(enabled ? "Show the overlay while something runs" : "The overlay is off");

        // Placing it: it is invisible while idle, so the preview shows it with sample content.
        ImGui.Spacing();
        var preview = overlay.Preview;
        using (ImRaii.PushColor(ImGuiCol.Button, Accent with { W = preview ? 0.55f : 0.18f }))
            if (ImGuiComponents.IconButtonWithText(preview ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, preview ? "Hide preview" : "Show preview")
                | Controls.Consume("overlay:preview"))
                overlay.Preview = !preview;
        Tooltip("Shows the overlay with sample content, so you can place it and try these settings. Hidden again when this window closes.");
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Undo, "Reset position") | Controls.Consume("overlay:reset-position")) overlay.ResetPosition();
        Tooltip("Moves the overlay back to where it starts, on the left of the screen.");
        if (overlay.Preview)
        {
            // The preview's content: the worst case, or the common ones.
            ImGui.TextColored(Muted, "Sample:");
            foreach (var (sample, label, id) in new[] { (OverlayWindow.PreviewSample.Many, "Many items", "many"), (OverlayWindow.PreviewSample.OneJob, "One job", "job"),
                                                       (OverlayWindow.PreviewSample.OneCall, "One tool call", "call") })
            {
                ImGui.SameLine();
                var active = overlay.Sample == sample;
                using var colors = ImRaii.PushColor(ImGuiCol.Button, active ? Accent with { W = 0.6f } : new Vector4(1, 1, 1, 0.06f))
                                         .Push(ImGuiCol.Text, active ? new Vector4(1, 1, 1, 1) : Muted);
                if (ImGui.SmallButton(label) | Controls.Consume($"overlay:sample:{id}")) overlay.Sample = sample;
            }
            Tooltip("What the preview shows. Many items: five jobs and two calls, the worst case. One job and One tool call: what you see most of the time.");
        }

        // Layout and size.
        ImGui.Spacing();
        Section(FontAwesomeIcon.Columns, "Layout");
        changed |= LayoutButtons(s);
        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, s.Layout == OverlayLayout.Full
            ? "Full: a card per job with its progress bar, current step and progress, and each tool call with what it does."
            : s.ShowLumi
                ? "Minimal: only Lumi, acting out what runs, with its progress under her feet. Hover over her for the list, click her for Full."
                : "Minimal: one line per job or tool call, with its progress and time.");
        ImGui.PopTextWrapPos();

        var percent = (int)MathF.Round(s.Scale * 100);
        ImGui.SetNextItemWidth(260 * scale);
        if (ImGui.SliderInt("Size##overlay-scale", ref percent, (int)(OverlaySettings.MinScale * 100), (int)(OverlaySettings.MaxScale * 100), "%d%%"))
        { s.Scale = percent / 100f; changed = true; }
        Tooltip("Size of the text, icons and spacing.");
        var opacity = (int)MathF.Round(s.Opacity * 100);
        ImGui.SetNextItemWidth(260 * scale);
        if (ImGui.SliderInt("Background##overlay-opacity", ref opacity, (int)(OverlaySettings.MinOpacity * 100), 100, "%d%%"))
        { s.Opacity = opacity / 100f; changed = true; }
        Tooltip("How opaque the overlay's background is. The text stays fully visible.");

        // Lumi.
        ImGui.Spacing();
        Section(FontAwesomeIcon.Star, "Lumi");
        changed |= Check("Show Lumi", s.ShowLumi, v => s.ShowLumi = v,
            "XIV MCP's mascot acts out what is running: crafting, travelling, fishing, napping beside a paused job. Beside the list in Full, " +
            "on her own in Minimal, and in the Jobs tab. A click on her switches between Full and Minimal.");
        using (ImRaii.Disabled(!s.ShowLumi))
        {
            var size = s.LumiSize;
            ImGui.SetNextItemWidth(260 * scale);
            if (ImGui.SliderInt("Lumi's size##overlay-lumi-size", ref size, 1, OverlaySettings.MaxLumiSize, "%d×")) { s.LumiSize = size; changed = true; }
            Tooltip("Each of her pixels drawn this many times bigger, so she stays sharp.");
            changed |= Check("Still image", s.LumiStill, v => s.LumiStill = v, "Lumi holds each pose instead of moving.");
        }

        // Behaviour.
        ImGui.Spacing();
        Section(FontAwesomeIcon.HandPointer, "Interaction");
        changed |= Check("Lock position", s.Locked, v => s.Locked = v, "The overlay can't be dragged. Its buttons still work.");
        changed |= Check("Click-through", s.ClickThrough, v => s.ClickThrough = v,
            "Clicks go through the overlay to the game, as if it weren't there. It can't be moved, and its buttons don't work.");
        using (ImRaii.Disabled(s.ClickThrough))
            changed |= Check("Pause and cancel buttons", s.Interactive, v => s.Interactive = v,
                "Shows buttons to pause, resume or cancel a job on the overlay. Cancel asks for a second click. Off: the overlay only shows.");

        // What it shows.
        ImGui.Spacing();
        Section(FontAwesomeIcon.ListUl, "Content");
        changed |= Check("Tool calls", s.ShowToolCalls, v => s.ShowToolCalls = v, "Tool calls your assistant is making right now.");
        changed |= Check("Background jobs", s.ShowJobs, v => s.ShowJobs = v, "Jobs that are running, or waiting for their turn.");
        using (ImRaii.Disabled(!s.ShowJobs))
            changed |= Check("Keep paused and waiting jobs", s.KeepStoppedJobs, v => s.KeepStoppedJobs = v,
                "A paused job, or one waiting for your assistant after a step failed, stays on the overlay until it goes on or is cancelled. Off: it leaves after a few seconds like a finished one.");
        changed |= Check("Show time left", s.ShowTimeLeft, v => s.ShowTimeLeft = v,
            "How long is left, where a step can know: the end of a wait, or an estimate once its count has moved steadily (\"~14 min left\").");
        var after = s.ShowAfterMs;
        ImGui.SetNextItemWidth(260 * scale);
        if (ImGui.SliderInt("Show calls after##overlay-after", ref after, 0, 3000, "%d ms")) { s.ShowAfterMs = after; changed = true; }
        Tooltip("A tool call appears once it has run this long. Most calls only read and take a moment; this keeps the overlay from flickering.");
        var linger = s.LingerSeconds;
        ImGui.SetNextItemWidth(260 * scale);
        if (ImGui.SliderInt("Keep finished items##overlay-linger", ref linger, 0, 30, "%d s")) { s.LingerSeconds = linger; changed = true; }
        Tooltip("How long a finished call or job stays on the overlay, so you can see how it ended.");
        var max = s.MaxItems;
        ImGui.SetNextItemWidth(260 * scale);
        if (ImGui.SliderInt("At most##overlay-max", ref max, 1, 10, "%d items")) { s.MaxItems = max; changed = true; }
        Tooltip("More calls and jobs than this are counted as \"+N more\".");

        if (changed)
        {
            s.Normalize();
            plugin.Config.Save();
        }
    }

    /// <summary>Minimal | Full as two buttons, the active one filled.</summary>
    private bool LayoutButtons(OverlaySettings s)
    {
        var changed = false;
        var width = 130 * Ui.Scale;
        foreach (var (layout, label) in new[] { (OverlayLayout.Minimal, "Minimal"), (OverlayLayout.Full, "Full") })
        {
            if (layout != OverlayLayout.Minimal) ImGui.SameLine(0, 2 * Ui.Scale);
            var active = s.Layout == layout;
            using var colors = ImRaii.PushColor(ImGuiCol.Button, active ? Accent with { W = 0.6f } : new Vector4(1, 1, 1, 0.06f))
                                     .Push(ImGuiCol.ButtonHovered, Accent with { W = active ? 0.6f : 0.3f })
                                     .Push(ImGuiCol.Text, active ? new Vector4(1, 1, 1, 1) : Muted);
            if ((ImGui.Button(label, new Vector2(width, 0)) | Controls.Consume($"overlay:layout:{label.ToLowerInvariant()}")) && !active)
            {
                s.Layout = layout;
                changed = true;
            }
        }
        return changed;
    }

    private static bool Check(string label, bool value, Action<bool> set, string tip)
    {
        var v = value;
        var changed = ImGui.Checkbox(label, ref v);
        Tooltip(tip);
        ImGui.SameLine();
        ImGui.TextColored(Muted, "(?)");
        Tooltip(tip);
        if (changed) set(v);
        return changed;
    }
}

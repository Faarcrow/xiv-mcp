using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using XivMcp.Api;
using XivMcp.Integrations;
using XivMcp.Util;

namespace XivMcp.Windows;

/// <summary>
/// The Plugins tab: every plugin XIV MCP drives, grouped by the job it does (<see cref="PluginGuide"/>), with where each stands, what XIV
/// MCP uses it for, what it needs in turn, and the buttons that get what is missing.
/// </summary>
internal sealed partial class ConfigWindow
{
    private (DateTime At, IReadOnlyList<PluginGuideEntry> Entries)? pluginGuide;
    private (DateTime At, IReadOnlyList<(string Url, bool Enabled)>? Repos) pluginRepos;

    private IReadOnlyList<(string Url, bool Enabled)>? PluginRepos()
    {
        if (DateTime.UtcNow - pluginRepos.At > TimeSpan.FromSeconds(5)) pluginRepos = (DateTime.UtcNow, DalamudInternals.CustomRepositories());
        return pluginRepos.Repos;
    }

    private IReadOnlyList<PluginGuideEntry> GuideEntries()
    {
        if (pluginGuide is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(2)) return cached.Entries;
        var installed = Svc.PluginInterface.InstalledPlugins
                           .GroupBy(p => p.InternalName, StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.IsLoaded).First(), StringComparer.OrdinalIgnoreCase);
        var entries = PluginGuide.Entries(id => installed.TryGetValue(id, out var p) ? new PluginPresence(p.InternalName, p.Name, p.Version, p.IsLoaded) : null);
        pluginGuide = (DateTime.UtcNow, entries);
        return entries;
    }

    private void DrawPlugins()
    {
        var entries = GuideEntries();
        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, "The plugins XIV MCP drives, one for each job. Install the ones for the parts you use: without a plugin, its " +
                                 "tools are not offered, or XIV MCP asks you to do that part yourself. What each plugin does on its own is set in " +
                                 "its own settings.");
        ImGui.PopTextWrapPos();
        var ready = entries.Count(e => e.Shape == PluginShape.Ready);
        var covered = entries.Count(e => e.CoveredBy is not null);
        ImGui.TextColored(Muted, $"{ready} of {entries.Count} ready" + (covered > 0 ? $", {covered} not needed (another plugin does its part)." : "."));
        ImGui.Spacing();

        var inner = ImGui.GetContentRegionAvail().X;
        var left = ImGui.GetCursorPosX();
        foreach (var group in entries.GroupBy(e => e.Group))
        {
            ImGui.Spacing();
            ImGui.TextColored(Accent, group.Key);
            ImGui.Separator();
            foreach (var entry in group) DrawGuideEntry(entry, left, inner);
        }
    }

    private void DrawGuideEntry(PluginGuideEntry e, float left, float inner)
    {
        using var id = ImRaii.PushId($"guide-{e.Plugin.InternalName}");
        ImGui.Dummy(new System.Numerics.Vector2(0, 2 * Ui.Scale));
        var (icon, color) = e.Shape switch
        {
            PluginShape.Ready => e.AllReady ? (FontAwesomeIcon.CheckCircle, Green) : (FontAwesomeIcon.ExclamationCircle, Amber),
            _ when e.CoveredBy is not null => (FontAwesomeIcon.Circle, Muted),
            PluginShape.NotInstalled => (FontAwesomeIcon.Circle, Muted),
            _ => (FontAwesomeIcon.TimesCircle, Red),
        };
        IconText(icon, color);
        ImGui.SameLine();
        ImGui.TextUnformatted(e.Plugin.Name);
        ImGui.SameLine();
        ImGui.TextColored((e.Shape is PluginShape.Off or PluginShape.TooOld) && e.CoveredBy is null ? Red : Muted, e.Shape switch
        {
            PluginShape.Ready => e.Version ?? "",
            PluginShape.NotInstalled => "not installed",
            PluginShape.Off => "installed, turned off",
            _ => $"{e.Version}: XIV MCP needs {e.MinVersion} or newer",
        });

        var indent = ImGui.GetFrameHeight();
        using var _ = ImRaii.PushIndent(indent, false);
        ImGui.PushTextWrapPos(left + inner);
        foreach (var use in e.UsedFor) ImGui.TextColored(Muted, use);
        if (e.CoveredBy is { } by) ImGui.TextColored(Muted, $"Not needed: {string.Join(" and ", by)} {(by.Count == 1 ? "does" : "do")} this.");
        if (e.Needs.Count > 0)
        {
            ImGui.TextColored(Muted, "Needs:");
            foreach (var (need, shape) in e.Needs)
            {
                ImGui.SameLine();
                var names = string.Join(" or ", need.Any.Select(PluginGuide.Name)) + (need.For is { } f ? $" (for {f})" : "");
                ImGui.TextColored(shape == PluginShape.Ready ? Green : Red, names);
            }
        }
        ImGui.PopTextWrapPos();

        if (e.CoveredBy is not null) return;
        if (e.Shape != PluginShape.Ready)
            PluginInstall.Draw(Install(e.Plugin.InternalName, e.Shape, e.MinVersion), left + indent, inner - indent, PluginRepos, showReason: false);
        // Only a plugin that is ready shows what it still needs: until then its own buttons come first.
        else
            foreach (var (need, shape) in e.Needs.Where(n => n.Shape != PluginShape.Ready))
                PluginInstall.Draw(Install(need.PluginId, shape, PluginGuide.MinVersions.GetValueOrDefault(need.PluginId)), left + indent, inner - indent,
                                   PluginRepos, showReason: false);
    }

    private static PluginToInstall Install(string pluginId, PluginShape shape, Version? min)
    {
        var known = PluginCatalog.Find(pluginId);
        return new PluginToInstall(pluginId, known?.Name ?? pluginId, known?.Repo ?? PluginCatalog.Official, min, "", false,
                                   Installed: shape is PluginShape.Off or PluginShape.TooOld, Outdated: shape == PluginShape.TooOld);
    }
}

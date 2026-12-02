using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Api;

namespace XivMcp.Integrations;

public enum PluginShape { Ready, NotInstalled, Off, TooOld }

/// <summary>A plugin another one needs to work at all, or for part of what it does (<paramref name="For"/>; null for all of it).</summary>
/// <param name="Or">Plugins that do the job as well: any one of them is enough.</param>
public sealed record PluginNeed(string PluginId, string? For = null, IReadOnlyList<string>? Or = null)
{
    public IReadOnlyList<string> Any => [PluginId, .. Or ?? []];
}

/// <summary>One plugin in the plugins window: what XIV MCP uses it for, where it stands, and the plugins it needs in turn.</summary>
public sealed record PluginGuideEntry(KnownPlugin Plugin, string Group, PluginShape Shape, string? Version, Version? MinVersion,
                                      IReadOnlyList<string> UsedFor, IReadOnlyList<(PluginNeed Need, PluginShape Shape)> Needs)
{
    /// <summary>Ready, and every plugin it needs is ready too.</summary>
    public bool AllReady => Shape == PluginShape.Ready && Needs.All(n => n.Shape == PluginShape.Ready);
}

/// <summary>
/// The plugins XIV MCP drives, for the plugins window: grouped by the job each does, what XIV MCP uses each for (from the tools'
/// requirements), the oldest version XIV MCP works with, and what each needs in turn (from the plugins' own manifests and setup
/// checks). One plugin per job: the window shows the player what to install for which part of XIV MCP.
/// </summary>
public static class PluginGuide
{
    /// <summary>The job each plugin does, in the order the window shows them.</summary>
    public static IReadOnlyList<(string Group, string[] Plugins)> Groups { get; } =
    [
        ("Travel", ["MappingTheRealm", "vnavmesh", "Lifestream"]),
        ("Quests", ["Questionable", "TextAdvance"]),
        ("Gathering", ["GatherChill"]),
        ("Fishing and hunting", ["WahTools", "BossMod", "WrathCombo"]),
        ("Crafting", ["Artisan"]),
        ("Custom deliveries", ["vsatisfy"]),
        ("Duties", ["AutoDuty"]),
        ("Gold Saucer", ["Saucy", "TriadBuddy"]),
        ("Market and items", ["ItemVendorLocation", "PennyPincher", "FCCH", "AutoRetainer"]),
        ("Waymarks", ["WaymarkPresetPlugin"]),
    ];

    /// <summary>
    /// What each plugin needs in turn. Questionable 16: its manifest's required plugins. MappingTheRealm walks on vnavmesh. Gather
    /// &amp; Chill and WahTools move with vnavmesh and Lifestream; WahTools' Hunter fights with Boss Mod or Wrath Combo (its own setting).
    /// </summary>
    public static IReadOnlyDictionary<string, PluginNeed[]> Needs { get; } = new Dictionary<string, PluginNeed[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["MappingTheRealm"] = [new("vnavmesh")],
        ["Questionable"] = [new("vnavmesh"), new("MappingTheRealm"), new("TextAdvance")],
        ["GatherChill"] = [new("vnavmesh"), new("Lifestream")],
        ["WahTools"] = [new("vnavmesh"), new("Lifestream"), new("BossMod", "hunting", ["WrathCombo"])],
        ["vsatisfy"] = [new("vnavmesh"), new("Artisan", "crafting requests"), new("GatherChill", "gathering requests"), new("WahTools", "fishing requests")],
    };

    /// <summary>The oldest version XIV MCP drives: the one whose IPC it calls.</summary>
    public static IReadOnlyDictionary<string, Version> MinVersions { get; } = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase)
    {
        // The settings profiles, accept-only and Do dailies IPC came in 16.0.0.5.
        ["Questionable"] = new(16, 0, 0, 5),
        // API 6: every route call ends with movement options.
        ["MappingTheRealm"] = new(1, 0, 0, 13),
        // vsatisfy.Start / IsBusy / Stop.
        ["vsatisfy"] = new(0, 0, 0, 51),
    };

    /// <summary>What XIV MCP uses a plugin for: the purposes its tools give, each once, plus what other plugins need it for.</summary>
    public static IReadOnlyList<string> UsedFor(string pluginId)
    {
        var purposes = new List<string>();
        foreach (var tool in ToolRequirements.Tools.Distinct())
            foreach (var r in ToolRequirements.For(tool))
                if (r.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase) || r.Alternatives.Contains(pluginId, StringComparer.OrdinalIgnoreCase))
                {
                    var purpose = r.Purpose.StartsWith("Does the work: ", StringComparison.Ordinal) ? r.Purpose["Does the work: ".Length..] : r.Purpose;
                    if (!purposes.Contains(purpose)) purposes.Add(purpose);
                }
        foreach (var (plugin, needs) in Needs)
            foreach (var need in needs.Where(n => n.Any.Contains(pluginId, StringComparer.OrdinalIgnoreCase)))
            {
                var by = $"{Name(plugin)} needs it{(need.For is { } f ? $" for {f}" : "")}.";
                if (!purposes.Contains(by)) purposes.Add(by);
            }
        return purposes;
    }

    /// <summary>Where an installed plugin stands against what XIV MCP needs.</summary>
    public static PluginShape Shape(PluginPresence? installed, Version? min) =>
        installed is null ? PluginShape.NotInstalled
        : !installed.Loaded ? PluginShape.Off
        : min is not null && installed.Version is { } v && Full(v) < Full(min) ? PluginShape.TooOld
        : PluginShape.Ready;

    /// <summary>Every plugin of <see cref="Groups"/>, with its state and the state of what it needs.</summary>
    public static IReadOnlyList<PluginGuideEntry> Entries(Func<string, PluginPresence?> installed)
    {
        PluginShape ShapeOf(string id) => Shape(installed(id), MinVersions.GetValueOrDefault(id));
        var entries = new List<PluginGuideEntry>();
        foreach (var (group, plugins) in Groups)
            foreach (var id in plugins)
            {
                var known = PluginCatalog.Find(id) ?? new KnownPlugin(id, id, PluginCatalog.Official);
                var needs = Needs.GetValueOrDefault(id, []).Select(n =>
                    (n, n.Any.Select(ShapeOf).OrderBy(s => s == PluginShape.Ready ? 0 : 1).First())).ToList();
                entries.Add(new PluginGuideEntry(known, group, ShapeOf(id), installed(id)?.Version?.ToString(), MinVersions.GetValueOrDefault(id),
                                                 UsedFor(id), needs));
            }
        return entries;
    }

    public static string Name(string pluginId) => PluginCatalog.Find(pluginId)?.Name ?? pluginId;

    private static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}

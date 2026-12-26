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
/// <param name="CoveredBy">
/// For a plugin that is not ready: the ready plugins that do every part it is listed for (Boss Mod for Wrath Combo), so it is not
/// needed. Null when it is ready, or some part has no other plugin.
/// </param>
public sealed record PluginGuideEntry(KnownPlugin Plugin, string Group, PluginShape Shape, string? Version, Version? MinVersion,
                                      IReadOnlyList<string> UsedFor, IReadOnlyList<(PluginNeed Need, PluginShape Shape)> Needs,
                                      IReadOnlyList<string>? CoveredBy = null)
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
        ("Travel", ["MappingTheRealm", "Lifestream", "vnavmesh"]),
        ("Quests", ["Questionable", "TextAdvance"]),
        ("Gathering", ["GatherChill"]),
        ("Fishing and hunting", ["WahTools", "BossMod", "WrathCombo"]),
        ("Crafting", ["Artisan"]),
        ("Custom deliveries", ["vsatisfy"]),
        ("Duties", ["AutoDuty"]),
        ("Gold Saucer", ["Saucy", "TriadBuddy"]),
        ("Market and items", ["PennyPincher", "FCCH", "AutoRetainer"]),
        ("Waymarks", ["WaymarkPresetPlugin"]),
    ];

    /// <summary>
    /// What each plugin needs in turn. Questionable: its manifest's required plugins. Gather &amp; Chill moves with MappingTheRealm or
    /// vnavmesh, WahTools with MappingTheRealm (it pauses vnavmesh while it works); both go to the place they rest at with Lifestream.
    /// WahTools' Hunter fights with Boss Mod or Wrath Combo (its own setting). AutoDuty and Satisfier walk with vnavmesh; AutoDuty also wants Boss Mod.
    /// </summary>
    public static IReadOnlyDictionary<string, PluginNeed[]> Needs { get; } = new Dictionary<string, PluginNeed[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Questionable"] = [new("MappingTheRealm"), new("TextAdvance")],
        ["GatherChill"] = [new("MappingTheRealm", Or: ["vnavmesh"]), new("Lifestream", "return points")],
        ["WahTools"] = [new("MappingTheRealm"), new("Lifestream", "resting places"), new("BossMod", "hunting", ["WrathCombo"])],
        ["AutoDuty"] = [new("vnavmesh"), new("BossMod")],
        ["vsatisfy"] = [new("vnavmesh"), new("Artisan", "crafting requests"), new("GatherChill", "gathering requests")],
    };

    /// <summary>The oldest version XIV MCP drives: the one whose IPC it calls.</summary>
    public static IReadOnlyDictionary<string, Version> MinVersions { get; } = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase)
    {
        ["Questionable"] = Quests.QuestionableVersion.Required,
        // The first of its version 2, on its own navigation mesh.
        ["MappingTheRealm"] = new(2, 0, 0, 0),
        // The first that moves with MappingTheRealm.
        ["WahTools"] = new(20, 0, 0, 123),
        // vsatisfy.Start / IsBusy / Stop.
        ["vsatisfy"] = new(0, 0, 0, 51),
    };

    /// <summary>
    /// What XIV MCP uses a plugin for: the purposes its tools give, each once (the work of its own tools first), plus what other plugins
    /// need it for.
    /// </summary>
    public static IReadOnlyList<string> UsedFor(string pluginId)
    {
        const string ownWork = "Does the work: ";
        var purposes = ToolRequirements.Tools.Distinct()
            .SelectMany(ToolRequirements.For)
            .Where(r => r.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase) || r.Alternatives.Contains(pluginId, StringComparer.OrdinalIgnoreCase))
            .OrderBy(r => r.Purpose.StartsWith(ownWork, StringComparison.Ordinal) ? 0 : 1)
            .Select(r => r.Purpose.StartsWith(ownWork, StringComparison.Ordinal) ? r.Purpose[ownWork.Length..] : r.Purpose)
            .Distinct()
            .ToList();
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

    /// <summary>Whether a loaded plugin's version ("2.0.0.2") is one XIV MCP drives; null (not loaded) is not.</summary>
    public static bool Drives(string pluginId, string? version) =>
        Version.TryParse(version, out var v) && (MinVersions.GetValueOrDefault(pluginId) is not { } min || Full(v) >= Full(min));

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
                var shape = ShapeOf(id);
                entries.Add(new PluginGuideEntry(known, group, shape, installed(id)?.Version?.ToString(), MinVersions.GetValueOrDefault(id),
                                                 UsedFor(id), needs, shape == PluginShape.Ready ? null : CoveredBy(id, ShapeOf)));
            }
        return entries;
    }

    /// <summary>The ready plugins that do every part this one is listed for, or null when some part has no other.</summary>
    private static IReadOnlyList<string>? CoveredBy(string pluginId, Func<string, PluginShape> shapeOf)
    {
        var parts = Parts(pluginId).ToList();
        if (parts.Count == 0) return null;
        var by = new List<string>();
        foreach (var part in parts)
        {
            var others = part.Where(p => !p.Equals(pluginId, StringComparison.OrdinalIgnoreCase) && shapeOf(p) == PluginShape.Ready).ToList();
            if (others.Count == 0) return null;
            by.AddRange(others);
        }
        return [.. by.Distinct(StringComparer.OrdinalIgnoreCase).Select(Name)];
    }

    /// <summary>Each part a plugin is listed for, as the plugins any one of which does it (the plugin among them).</summary>
    private static IEnumerable<IReadOnlyList<string>> Parts(string pluginId)
    {
        var listed = ToolRequirements.Tools.Distinct().SelectMany(ToolRequirements.For).Select(r => (IReadOnlyList<string>)[r.PluginId, .. r.Alternatives])
            .Concat(Needs.Values.SelectMany(n => n).Select(n => n.Any));
        return listed.Where(any => any.Contains(pluginId, StringComparer.OrdinalIgnoreCase));
    }

    public static string Name(string pluginId) => PluginCatalog.Find(pluginId)?.Name ?? pluginId;

    private static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}

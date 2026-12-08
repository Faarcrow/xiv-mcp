using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Integrations;

/// <summary>Whether a plugin is loaded, installed but turned off, or not installed.</summary>
public enum PluginInstall { Loaded, Off, Missing }

/// <summary>
/// Turning on the plugins a tool needs when they are installed but off (the player allows it in the Plugin management settings):
/// the plugins <see cref="ToolRequirements"/> lists for the tool, its own plugin and the ones that do a part of its work, so the task
/// runs by itself. Of plugins that stand in for each other, one is enough.
/// </summary>
public static class OnDemandPlugins
{
    /// <summary>
    /// Core tools that only start another plugin's automation, which <see cref="ToolRequirements.Core"/> doesn't list, as its core
    /// tools work without any plugin.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> CoreNeeds { get; } = new Dictionary<string, string[]>
    {
        ["run_autoretainer"] = ["AutoRetainer"],
    };

    /// <summary>The plugins to turn on before the tool runs, in the order it lists them.</summary>
    public static IReadOnlyList<string> ToTurnOn(string tool, Func<string, PluginInstall> state)
    {
        var groups = ToolRequirements.For(tool).Select(r => (IReadOnlyList<string>)[r.PluginId, .. r.Alternatives])
            .Concat(CoreNeeds.TryGetValue(tool, out var needs) ? needs.Select(n => (IReadOnlyList<string>)[n]) : []);
        var result = new List<string>();
        foreach (var group in groups)
        {
            if (group.Any(p => state(p) == PluginInstall.Loaded || result.Contains(p, StringComparer.OrdinalIgnoreCase))) continue;
            if (group.FirstOrDefault(p => state(p) == PluginInstall.Off) is { } off) result.Add(off);
        }
        return result;
    }
}

/// <summary>
/// The plugins XIV MCP turned on for a task, and when they go off again: once no tool call has run and no job has been queued or running for
/// <see cref="IdleBefore"/>. A task can be a job that runs for hours, and the next call often follows a moment after the last one.
/// Plugins the player had on are never listed, so they stay on.
/// </summary>
public sealed class PluginLeases
{
    public static readonly TimeSpan IdleBefore = TimeSpan.FromSeconds(60);

    private readonly List<string> turnedOn = [];
    private readonly object sync = new();
    private DateTime lastBusy = DateTime.MinValue;

    public IReadOnlyList<string> TurnedOn { get { lock (sync) return turnedOn.ToList(); } }

    public void Add(string plugin, DateTime now)
    {
        lock (sync)
        {
            if (!turnedOn.Contains(plugin, StringComparer.OrdinalIgnoreCase)) turnedOn.Add(plugin);
            lastBusy = now;
        }
    }

    /// <summary>The plugins to turn off now (they are forgotten then), given whether a call or a job is running.</summary>
    public IReadOnlyList<string> Due(bool busy, DateTime now)
    {
        lock (sync)
        {
            if (busy) lastBusy = now;
            if (busy || turnedOn.Count == 0 || now - lastBusy < IdleBefore) return [];
            var due = turnedOn.ToList();
            turnedOn.Clear();
            return due;
        }
    }
}

/// <summary>
/// A Dalamud plugin collection: its name, whether it is on, whether it is the default collection (always on) and the plugins it
/// turns on.
/// </summary>
public sealed record PluginCollection(string Name, bool Enabled, bool IsDefault, IReadOnlyList<string> Plugins)
{
    public static PluginCollection Find(IReadOnlyList<PluginCollection> all, string name) =>
        all.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"There is no plugin collection named '{name}'. Collections: {string.Join(", ", all.Select(c => c.Name))}.");

    /// <summary>
    /// Why the collection can't be turned on or off, or null: the default collection is always on, and a change that unloads
    /// <paramref name="self"/> (see <see cref="CollectionChange"/>) would unload XIV MCP in the middle of the request.
    /// </summary>
    public static string? Refusal(PluginCollection target, bool enable, CollectionChange change, string self)
    {
        if (target.IsDefault) return "The default collection is always on; it can't be turned on or off.";
        return change.Unloads.Any(p => p.InternalName.Equals(self, StringComparison.OrdinalIgnoreCase))
            ? $"Turning {(enable ? "on" : "off")} '{target.Name}' would unload XIV MCP itself, which no other enabled collection keeps on."
            : null;
    }
}

/// <summary>A collection as Dalamud weighs it: on or off, and whether it applies to the character logged in (it can be limited to some).</summary>
public sealed record CollectionState(string Name, bool Enabled, bool ForThisCharacter);

/// <summary>
/// An installed plugin as collections see it. <paramref name="Key"/> tells installs apart (a dev build can sit next to the released
/// one under one internal name); <paramref name="Loadable"/> is false when Dalamud won't load it by itself (outdated, banned, failed
/// before); <paramref name="WantedBy"/> names the collections that turn it on.
/// </summary>
public sealed record CollectionPlugin(string Key, string Name, string InternalName, bool Loaded, bool Loadable, IReadOnlyList<string> WantedBy);

/// <summary>
/// What turning a collection on or off changes, worked out the way Dalamud applies collections: a plugin is wanted when a collection
/// that is on, and applies to this character, wants it; wanted plugins that aren't loaded load (<see cref="WontLoad"/> those Dalamud
/// won't load by itself), loaded plugins nothing wants unload; each list by name. Turning one off, <see cref="Kept"/> of its loaded plugins stay
/// loaded because <see cref="KeptBy"/> want them too. A collection limited to other characters changes nothing.
/// </summary>
public sealed record CollectionChange(IReadOnlyList<CollectionPlugin> Loads, IReadOnlyList<CollectionPlugin> Unloads, IReadOnlyList<CollectionPlugin> WontLoad,
                                      int Kept, IReadOnlyList<string> KeptBy, bool ForThisCharacter)
{
    public static CollectionChange Of(IReadOnlyList<CollectionState> collections, IReadOnlyList<CollectionPlugin> plugins, string target, bool enable)
    {
        var active = collections.Where(c => (c.Name == target ? enable : c.Enabled) && c.ForThisCharacter).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        bool Wanted(CollectionPlugin p) => p.WantedBy.Any(active.Contains);
        // By name, as the plugin installer lists them.
        plugins = plugins.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var kept = enable ? new List<CollectionPlugin>() : plugins.Where(p => p.Loaded && p.WantedBy.Contains(target) && Wanted(p)).ToList();
        return new CollectionChange(
            plugins.Where(p => !p.Loaded && p.Loadable && Wanted(p)).ToList(),
            plugins.Where(p => p.Loaded && !Wanted(p)).ToList(),
            plugins.Where(p => !p.Loaded && !p.Loadable && Wanted(p) && p.WantedBy.Contains(target)).ToList(),
            kept.Count,
            kept.SelectMany(p => p.WantedBy).Where(c => c != target && active.Contains(c)).Distinct().ToList(),
            collections.FirstOrDefault(c => c.Name == target)?.ForThisCharacter ?? true);
    }

    public bool Nothing => Loads.Count == 0 && Unloads.Count == 0;
}

/// <summary>A plugin's state from all its installs with one internal name (a dev build can sit next to the released one).</summary>
public static class PluginInstallState
{
    /// <param name="loaded">Whether each install with that internal name is loaded.</param>
    public static PluginInstall Of(IEnumerable<bool> loaded)
    {
        var any = false;
        foreach (var l in loaded)
        {
            if (l) return PluginInstall.Loaded;
            any = true;
        }
        return any ? PluginInstall.Off : PluginInstall.Missing;
    }
}

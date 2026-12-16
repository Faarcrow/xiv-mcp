using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Integrations;

/// <summary>
/// How much a tool depends on a plugin: <see cref="Needed"/> means the tool does not work without it (only integration tools),
/// <see cref="Improves"/> that the tool works without it, with the player doing that part (see <see cref="ToolRequirement.Without"/>).
/// </summary>
public enum Need { Needed, Improves }

/// <summary>
/// A plugin one of XIV MCP's tools uses: what it does for the tool, and (for core tools) what happens without it. One sentence each,
/// for the player and the plugin developer. <paramref name="Or"/> lists plugins that do the job as well: any one of them is enough.
/// </summary>
public sealed record ToolRequirement(string PluginId, Need Need, string Purpose, string? Without = null, IReadOnlyList<string>? Or = null)
{
    /// <summary>Plugins that can stand in for <see cref="PluginId"/> (e.g. TriadBuddy for Saucy's Triple Triad reading).</summary>
    public IReadOnlyList<string> Alternatives => Or ?? [];

    /// <summary>The plugin and its alternatives, as the player reads them: "Saucy or TriadBuddy".</summary>
    public string Names(System.Func<string, string> name) => string.Join(" or ", new[] { PluginId }.Concat(Alternatives).Select(name));
}

/// <summary>
/// Which of XIV MCP's tools use other plugins. Integration tools (<see cref="IntegrationCatalog"/>) need their plugin. Core tools work
/// without any plugin: <see cref="Core"/> lists the plugins that do a part for them (travel, finding vendors), and what
/// XIV MCP does instead when one is missing, usually asking the player and waiting. Generated into the docs, so keep the format.
/// </summary>
public static class ToolRequirements
{
    private const Need I = Need.Improves;

    /// <summary>Every trip XIV MCP makes, for the tools that take the player somewhere (MappingTheRealm walks on vnavmesh).</summary>
    public static ToolRequirement Route { get; } = new("MappingTheRealm", I,
        "Takes you there: plans the whole way across and inside zones (aetherytes, the aethernet, zone doors) and travels it.",
        "XIV MCP puts a flag on your map and waits while you go there.");

    /// <summary>Travel to another world of the region (visit_world): World Visit, MappingTheRealm's since its IPC API 10.</summary>
    public static ToolRequirement WorldVisit { get; } = new("MappingTheRealm", I, "Travels to any world of your region by World Visit.",
        "XIV MCP asks you to use World Visit, and waits until you arrive.");

    /// <summary>Travel to another region's data center (visit_world): Data Center Travel, which logs out and in again.</summary>
    public static ToolRequirement DataCenterTravel { get; } = new("Lifestream", I, "Travels to another region's data center by Data Center Travel.",
        "XIV MCP asks you to use Data Center Travel, and waits until you arrive.");

    /// <summary>The market board tools' visits to other worlds of the region.</summary>
    public static ToolRequirement MarketWorldTravel { get; } = new("MappingTheRealm", I, "Travels to the other worlds of your region by World Visit, and back.",
        "XIV MCP asks you to travel to each world by World Visit, and waits until you arrive.");

    private const string Undercut = "Undercuts with its settings (amount, rounding, minimum).";
    private const string UndercutWithout = "XIV MCP undercuts by 1 gil.";

    public static IReadOnlyDictionary<string, ToolRequirement[]> Core { get; } = new Dictionary<string, ToolRequirement[]>
    {
        ["navigate_to"] =
        [
            Route,
            new("Lifestream", I, "Takes you into your house, apartment, inn room or workshop.",
                "XIV MCP asks you to go in, and waits until you are there."),
        ],
        ["buy_item"] = [Route],
        ["turn_in_collectables"] = [Route],
        ["visit_world"] = [WorldVisit, DataCenterTravel],
        ["refresh_market_prices"] = [Route, MarketWorldTravel],
        ["buy_from_market_board"] = [Route, MarketWorldTravel],
        ["place_waymark_preset"] = [new("WaymarkPresetPlugin", I, "Also places presets from its library.", "Only the game's own preset slots.")],
        ["list_waymark_presets"] = [new("WaymarkPresetPlugin", I, "Also lists the presets in its library.", "Only the game's own preset slots.")],
        ["get_waymark_preset"] = [new("WaymarkPresetPlugin", I, "Can also read presets from its library.", "Only the game's own preset slots and the waymarks placed now.")],
        ["sell_item"] = [new("PennyPincher", I, Undercut, UndercutWithout)],
        ["reprice_listings"] = [new("PennyPincher", I, Undercut, UndercutWithout)],
    };

    /// <summary>The plugins a tool of XIV MCP uses (empty for tools that need none, and for tools XIV MCP doesn't know).</summary>
    public static IReadOnlyList<ToolRequirement> For(string tool)
    {
        if (IntegrationCatalog.For(tool) is { } own && own.Standalone.Contains(tool))
            return
            [.. own.Helpers.TryGetValue(tool, out var standaloneHelpers) ? standaloneHelpers : []];
        if (IntegrationCatalog.For(tool) is { } integration)
            return
            [
                new ToolRequirement(integration.PluginId, Need.Needed, $"Does the work: {integration.Summary}",
                    Or: integration.AlsoWith.TryGetValue(tool, out var others) ? others : null),
                .. integration.Helpers.TryGetValue(tool, out var helpers) ? helpers : [],
            ];
        return Core.TryGetValue(tool, out var needs) ? needs : [];
    }

    /// <summary>Every tool of XIV MCP that uses another plugin: the core ones listed here and all integration tools.</summary>
    public static IEnumerable<string> Tools => Core.Keys.Concat(IntegrationCatalog.All.SelectMany(i => i.Tools.Keys));
}

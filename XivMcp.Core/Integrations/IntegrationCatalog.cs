using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Mcp;
using static XivMcp.Permissions.Capabilities;

namespace XivMcp.Integrations;

/// <summary>
/// The integrations XIV MCP maintains: tools whose whole purpose is driving one other plugin. They register through the same
/// provider + capability contract as third-party plugins, under a <see cref="ProviderTrust.Maintained"/> provider named after the
/// plugin they drive, and are only offered while that plugin is loaded. Core tools that merely use a plugin as an optional backend
/// (navigate_to with MappingTheRealm, visit_world with Lifestream, buy_item with Item Vendor Location, …) stay core: they also work without.
/// </summary>
public static class IntegrationCatalog
{
    /// <summary>One integration: the plugin's internal name, and per tool the capabilities it uses besides reading.</summary>
    public sealed record Integration(string PluginId, string DisplayName, string Summary, IReadOnlyDictionary<string, string[]> Tools)
    {
        public ToolProvider Provider { get; } = new(PluginId, DisplayName, ProviderTrust.Maintained);

        /// <summary>Tools that other plugins make available as well: offered while any one of them is loaded (e.g. TriadBuddy for reading cards).</summary>
        public IReadOnlyDictionary<string, string[]> AlsoWith { get; init; } = new Dictionary<string, string[]>();

        /// <summary>Tools of the integration that need no plugin at all (the Fashion Report in the Gold Saucer module): always offered.</summary>
        public IReadOnlySet<string> Standalone { get; init; } = new HashSet<string>();

        /// <summary>Plugins that do a part of a tool's work, which the tool also does without (walking, teleporting), like core tools' helpers.</summary>
        public IReadOnlyDictionary<string, ToolRequirement[]> Helpers { get; init; } = new Dictionary<string, ToolRequirement[]>();

        /// <summary>
        /// What the integration does where its plugin falls short (<see cref="Workaround"/>): declared so they are visible in the docs
        /// and in the results of the jobs that use them, and can go once the plugin fixes the gap.
        /// </summary>
        public IReadOnlyList<Workaround> Workarounds { get; init; } = [];
    }

    private static ToolRequirement[] DeliveryHelpers =>
    [
        new("Artisan", Need.Improves, "Crafts the crafting requests.", "Crafting requests can't be delivered; gathering and fishing ones can."),
        new("GatherChill", Need.Improves, "Gathers the gathering requests for Satisfier.", "Gathering requests can't be delivered; crafting and fishing ones can."),
        new("WahTools", Need.Improves, "Catches the fish for the fishing requests.", "Fishing requests can't be delivered; crafting and gathering ones can."),
        new("vnavmesh", Need.Improves, "Walks Satisfier to vendors, clients and gathering spots.", "Satisfier can't move you, and stops."),
    ];

    private static ToolRequirement[] Travel => [ToolRequirements.Route];

    public static IReadOnlyList<Integration> All { get; } =
    [
        new("AutoDuty", "AutoDuty", "Runs and loops dungeons until a loop count, item or currency target is reached.", new Dictionary<string, string[]>
        {
            ["list_duties"] = [],
            ["get_duty_status"] = [],
            ["stop_duty"] = [Combat],
            ["run_duty"] = [Combat, MoveCharacter, GameUi],
            ["farm_duty_item"] = [Combat, MoveCharacter, GameUi, Network],
        }),
        new("Artisan", "Artisan", "Crafts and crafting lists, and Raphael solutions prepared ahead of time.", new Dictionary<string, string[]>
        {
            ["get_crafting_lists"] = [],
            ["set_crafting_list"] = [EditSettings],
            ["delete_crafting_list"] = [EditSettings],
            ["craft_item"] = [GameUi],
            ["crafting_control"] = [GameUi],
            ["run_crafting_list"] = [GameUi],
            ["prepare_craft_plan"] = [EditSettings],
        }),
        new("GatherbuddyReborn", "GatherBuddy Reborn", "Auto-gathering and its gather lists.", new Dictionary<string, string[]>
        {
            ["get_gather_lists"] = [],
            ["set_gather_list"] = [EditSettings],
            ["delete_gather_list"] = [EditSettings],
            ["set_auto_gather"] = [MoveCharacter, GameUi],
            ["gather_until"] = [MoveCharacter, GameUi, EditSettings],
        }),
        new("ItemVendorLocation", "Item Vendor Location", "Which NPCs sell an item and where they stand.", new Dictionary<string, string[]>
        {
            ["find_vendors"] = [],
        }),
        new("FCCH", "FCCH", "Free company chest deposits and withdrawals.", new Dictionary<string, string[]>
        {
            ["fc_chest_transfer"] = [MoveItems, GameUi],
        }),
        new("Saucy", "Gold Saucer", "Triple Triad and the Cactpot lotteries with Saucy; your cards, opponents and decks also with TriadBuddy.", new Dictionary<string, string[]>
        {
            ["list_triad_npcs"] = [],
            ["list_triad_cards"] = [],
            ["get_triad_decks"] = [],
            ["set_triad_deck"] = [EditSettings],
            ["get_saucy_stats"] = [],
            ["build_triad_deck"] = [EditSettings, GameUi],
            ["play_triple_triad"] = [MoveCharacter, GameUi, SpendCurrency],
            ["farm_triad_cards"] = [MoveCharacter, GameUi, SpendCurrency],
            ["play_mini_cactpot"] = [MoveCharacter, GameUi, SpendCurrency, EditSettings],
            ["play_jumbo_cactpot"] = [MoveCharacter, GameUi, SpendCurrency, EditSettings],
            ["stop_saucy"] = [GameUi],
            ["present_fashion_report"] = [MoveCharacter, MoveItems, GameUi, DiscardItems],
            ["complete_fashion_report"] = [MoveCharacter, MoveItems, GameUi, SpendGil, Network, DiscardItems],
        })
        {
            // The Fashion Report needs no plugin: it belongs here because it happens at the Gold Saucer.
            Standalone = new HashSet<string> { "present_fashion_report", "complete_fashion_report" },
            // Reading cards, opponents and decks needs no automation: TriadBuddy players get it too.
            AlsoWith = new Dictionary<string, string[]>
            {
                ["list_triad_npcs"] = ["TriadBuddy"],
                ["list_triad_cards"] = ["TriadBuddy"],
                ["get_triad_decks"] = ["TriadBuddy"],
                ["set_triad_deck"] = ["TriadBuddy"],
            },
            Helpers = new Dictionary<string, ToolRequirement[]>
            {
                ["play_triple_triad"] = Travel,
                ["farm_triad_cards"] = Travel,
                ["play_mini_cactpot"] = Travel,
                ["play_jumbo_cactpot"] = Travel,
                ["present_fashion_report"] = Travel,
                ["complete_fashion_report"] = Travel,
            },
        },
        new("vsatisfy", "Custom Deliveries", "Custom deliveries with Satisfier: this week's requests, and delivering them by crafting, gathering or fishing.", new Dictionary<string, string[]>
        {
            ["get_custom_deliveries"] = [],
            ["deliver_custom_delivery"] = [MoveCharacter, GameUi, SpendGil],
            ["do_custom_deliveries"] = [MoveCharacter, GameUi, SpendGil],
            ["stop_custom_delivery"] = [GameUi],
        })
        {
            Helpers = new Dictionary<string, ToolRequirement[]>
            {
                ["deliver_custom_delivery"] = DeliveryHelpers,
                ["do_custom_deliveries"] = DeliveryHelpers,
            },
            Workarounds = SatisfierWorkarounds.All,
        },
        new("WahTools", "Fishing and hunting", "Fishing, ocean fishing voyages and hunting with WahTools: catching the fish you are after, voyages until a target, and monsters until they drop what you need.", new Dictionary<string, string[]>
        {
            ["fish_until"] = [MoveCharacter, GameUi, SpendGil],
            ["catch_fish"] = [MoveCharacter, GameUi, SpendGil],
            ["stop_fishing"] = [GameUi],
            ["get_ocean_fishing_schedule"] = [],
            ["get_ocean_fishing_status"] = [],
            ["board_ocean_fishing"] = [MoveCharacter, GameUi],
            ["go_ocean_fishing"] = [MoveCharacter, GameUi, SpendGil],
            ["fish_ocean_voyages"] = [MoveCharacter, GameUi, SpendGil],
            ["farm_monster_drops"] = [Combat, MoveCharacter, GameUi, Network],
        })
        {
            // The schedule, a voyage's state and boarding need no plugin: they belong here because they are ocean fishing.
            Standalone = new HashSet<string> { "get_ocean_fishing_schedule", "get_ocean_fishing_status", "board_ocean_fishing" },
            Helpers = new Dictionary<string, ToolRequirement[]> { ["board_ocean_fishing"] = Travel },
        },
        new("Questionable", "Questionable", "Quests with Questionable: a quest with the quests it needs first, the day's allied society quests, and the main scenario.", new Dictionary<string, string[]>
        {
            ["get_questing_status"] = [],
            ["find_quests"] = [],
            ["complete_quest"] = [Combat, MoveCharacter, GameUi, EditSettings],
            ["do_tribe_dailies"] = [Combat, MoveCharacter, GameUi, EditSettings],
            ["do_quests"] = [Combat, MoveCharacter, GameUi, EditSettings],
            ["start_main_scenario"] = [Combat, MoveCharacter, GameUi],
            ["stop_questing"] = [GameUi],
        })
        {
            Helpers = new Dictionary<string, ToolRequirement[]>
            {
                ["complete_quest"] = QuestTravel,
                ["do_tribe_dailies"] = QuestTravel,
                ["do_quests"] = QuestTravel,
                ["start_main_scenario"] = QuestTravel,
            },
            Workarounds = QuestionableWorkarounds.All,
        },
    ];

    private static ToolRequirement[] QuestTravel =>
    [
        new("vnavmesh", Need.Improves, "MappingTheRealm walks on its navigation mesh.", "Questionable can't move you, and stops."),
        new("MappingTheRealm", Need.Improves, "Questionable moves to quest objectives in any zone with it.", "Questionable can't move you, and stops."),
    ];

    /// <summary>Whether a tool of an integration is offered: its plugin, or one of the plugins that also make it available, is loaded.</summary>
    public static bool IsAvailable(string toolName, Func<string, bool> isLoaded) =>
        For(toolName) is not { } i
        || i.Standalone.Contains(toolName) || isLoaded(i.PluginId) || i.AlsoWith.TryGetValue(toolName, out var others) && others.Any(isLoaded);

    /// <summary>The integration a tool belongs to, if any.</summary>
    public static Integration? For(string toolName) => All.FirstOrDefault(i => i.Tools.ContainsKey(toolName));

    /// <summary>Moves the tools that belong to an integration to its provider; <paramref name="isLoaded"/> tells whether a plugin is loaded.</summary>
    public static IEnumerable<McpTool> Apply(IEnumerable<McpTool> tools, Func<string, bool> isLoaded)
    {
        foreach (var tool in tools)
        {
            if (For(tool.Name) is not { } integration)
            {
                yield return tool;
                continue;
            }
            var name = tool.Name;
            yield return tool.WithProvider(integration.Provider, [ReadGame, .. integration.Tools[name]], () => IsAvailable(name, isLoaded));
        }
    }
}

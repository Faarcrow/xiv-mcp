using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Ui;

/// <summary>
/// What state each of XIV MCP's tools that act in the game needs the character in (<see cref="CharacterNeed"/>), in one place: the job
/// runner gets the character there before a step runs. Every such tool is listed (ToolNeedsTests checks it from the source), so a new
/// one gets a decision instead of a default. Reading tools, and other plugins' tools, need nothing.
/// </summary>
public static class ToolNeeds
{
    /// <summary>Tools that need the character free: they go somewhere, talk to someone, change gear or start another plugin's work.</summary>
    private static readonly string[] Free =
    [
        "turn_in_collectables", "deliver_custom_delivery", "do_custom_deliveries", "desynthesize_items", "discard_items", "farm_duty_item",
        "run_duty", "dye_item", "restore_outfit", "edit_glamour_plate", "equip_items", "store_in_armoire", "retrieve_glamour_item",
        "present_fashion_report", "complete_fashion_report", "fish_until", "catch_fish", "switch_gearset", "equip_recommended_gear",
        "update_gearset", "deliver_to_grand_company", "farm_monster_drops", "use_item", "sort_inventory", "gather_until",
        "start_route", "refresh_market_prices", "buy_from_market_board", "meld_materia", "navigate_to",
        "board_ocean_fishing", "go_ocean_fishing", "fish_ocean_voyages", "complete_quest", "do_tribe_dailies", "do_quests",
        "start_main_scenario", "play_triple_triad", "farm_triad_cards", "play_mini_cactpot", "play_jumbo_cactpot", "trade_with_player",
        "visit_world", "switch_character", "buy_item", "abandon_quest",
    ];

    /// <summary>Tools that work at a summoning bell: the retainer list, or a bell within reach.</summary>
    private static readonly string[] AtBell =
    [
        "open_retainer", "transfer_retainer_items", "refresh_retainer_inventories", "get_sale_history", "sell_item", "reprice_listings",
        "retrieve_listing", "assign_venture", "recall_venture", "collect_venture",
    ];

    /// <summary>
    /// Tools that take the character as it is: they work on a window already open (a menu, the company chest, the voyage control panel,
    /// a shop the player opened, the Gil Transfer window), stop or set up another plugin, wait, or change no game state.
    /// </summary>
    private static readonly string[] Any =
    [
        "set_macro", "clear_macro", "crafting_control", "set_crafting_list", "delete_crafting_list", "prepare_craft_plan",
        "stop_custom_delivery", "leave_duty", "stop_duty", "fc_chest_transfer", "stop_fishing", "move_gil", "open_window", "close_window",
        "recover_game_state", "interact_with_object", "run_autoretainer", "select_menu_option", "load_game_data", "move_items", "start_job",
        "update_job", "wait", "refresh_character_list", "set_map_flag", "clear_map_flag", "stop_navigation", "set_plugin_enabled",
        "reload_plugin", "update_plugins", "set_plugin_collection_enabled", "set_plugin_config", "stop_questing", "set_triad_deck",
        "build_triad_deck", "stop_saucy", "rehearse_buy_item", "request_spending_approval", "revoke_approval", "recall_submersible",
        "repair_submersible", "collect_submersible", "deploy_submersible", "cancel_trade", "sell_to_vendor", "set_waymark_preset",
        "place_waymark_preset", "show_xivmcp_window", "press_xivmcp_control", "close_retainer", "obtain_items",
    ];

    /// <summary>Tools that need the character free and off the mount: crafting (the game refuses it mounted, seen in game).</summary>
    private static readonly string[] OnFoot = ["run_crafting_list", "craft_item", "reduce_items"];

    /// <summary>Tools that work at the title screen.</summary>
    private static readonly string[] NotInGame = ["log_back_in"];

    private static readonly Dictionary<string, CharacterNeed> Table =
        OnFoot.Select(n => (n, CharacterNeed.OnFoot))
            .Concat(Free.Select(n => (n, CharacterNeed.Free)))
            .Concat(AtBell.Select(n => (n, CharacterNeed.AtBell)))
            .Concat(Any.Select(n => (n, CharacterNeed.Any)))
            .Concat(NotInGame.Select(n => (n, CharacterNeed.NotInGame)))
            .ToDictionary(x => x.n, x => x.Item2);

    /// <summary>Every tool the table decides for.</summary>
    public static IReadOnlyCollection<string> Listed => Table.Keys;

    /// <summary>The tool's need; a tool not listed (reading, another plugin's) needs nothing.</summary>
    public static CharacterNeed Of(string tool) => Table.TryGetValue(tool, out var need) ? need : CharacterNeed.Any;
}

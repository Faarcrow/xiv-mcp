using System.Collections.Generic;

namespace XivMcp.Jobs;

/// <summary>
/// What a tool call looks like it is doing when its status doesn't say: the mascot plays this. A status line's own activity wins,
/// then the tool's (a third-party tool's registration), then this table, then <see cref="Activities.Work"/>.
/// </summary>
public static class ToolActivities
{
    private static readonly Dictionary<string, string> Defaults = new()
    {
        ["navigate_to"] = Activities.Walk, ["wait_until_arrived"] = Activities.Walk, ["start_route"] = Activities.Walk,
        ["visit_world"] = Activities.Teleport, ["switch_character"] = Activities.Teleport, ["log_back_in"] = Activities.Teleport,
        ["buy_item"] = Activities.Shop, ["rehearse_buy_item"] = Activities.Shop, ["buy_from_market_board"] = Activities.Shop,
        ["refresh_market_prices"] = Activities.Shop, ["sell_item"] = Activities.Shop, ["sell_to_vendor"] = Activities.Shop,
        ["reprice_listings"] = Activities.Shop, ["retrieve_listing"] = Activities.Shop,
        ["craft_item"] = Activities.Craft, ["run_crafting_list"] = Activities.Craft, ["meld_materia"] = Activities.Craft,
        ["desynthesize_items"] = Activities.Craft, ["dye_item"] = Activities.Craft,
        ["prepare_craft_plan"] = Activities.Think, ["complete_fashion_report"] = Activities.Think,
        ["gather_until"] = Activities.Gather,
        ["fish_until"] = Activities.Fish, ["catch_fish"] = Activities.Fish, ["fish_ocean_voyages"] = Activities.Fish,
        ["go_ocean_fishing"] = Activities.Fish, ["board_ocean_fishing"] = Activities.Walk,
        ["farm_monster_drops"] = Activities.Fight, ["run_duty"] = Activities.Fight, ["farm_duty_item"] = Activities.Fight,
        ["do_quests"] = Activities.Talk, ["complete_quest"] = Activities.Talk, ["do_tribe_dailies"] = Activities.Talk,
        ["deliver_to_grand_company"] = Activities.Deliver, ["deliver_custom_delivery"] = Activities.Deliver,
        ["do_custom_deliveries"] = Activities.Deliver, ["turn_in_collectables"] = Activities.Deliver, ["trade_with_player"] = Activities.Deliver,
        ["play_triple_triad"] = Activities.Think, ["farm_triad_cards"] = Activities.Think, ["build_triad_deck"] = Activities.Think,
        ["play_mini_cactpot"] = Activities.Think, ["play_jumbo_cactpot"] = Activities.Think,
        ["open_retainer"] = Activities.Talk, ["close_retainer"] = Activities.Talk, ["assign_venture"] = Activities.Talk,
        ["recall_venture"] = Activities.Talk, ["transfer_retainer_items"] = Activities.Work, ["run_autoretainer"] = Activities.Talk,
        ["present_fashion_report"] = Activities.Talk,
        ["wait"] = Activities.Wait, ["wait_for_job"] = Activities.Wait, ["wait_for_cache_refresh"] = Activities.Wait,
    };

    /// <summary>What the call looks like it is doing: <paramref name="own"/> (the tool's registration) or the table's, else work.</summary>
    public static string For(string tool, string? own = null) =>
        Activities.Known(own) ? own! : Defaults.GetValueOrDefault(tool, Activities.Work);

    /// <summary>What the call is doing now: its status line's activity when the line names one, else <see cref="For"/>.</summary>
    public static string Now(string tool, string? own, StatusLine? line) =>
        Activities.Known(line?.Activity) ? line!.Activity! : For(tool, own);

    /// <summary>The tools the table names.</summary>
    public static IEnumerable<string> Tools => Defaults.Keys;

    /// <summary>
    /// A quest step as an activity: moving (riding when mounted) while the character goes somewhere, fighting in combat, else what
    /// Questionable's step is (its interaction type: Interact, Combat, Craft, Gather…).
    /// </summary>
    public static string ForQuestStep(string? interaction, bool moving, bool mounted, bool inCombat)
    {
        if (inCombat) return Activities.Fight;
        if (moving) return mounted ? Activities.Ride : Activities.Walk;
        return interaction switch
        {
            "Combat" or "Duty" or "SinglePlayerDuty" or "Snipe" or "FateAction" => Activities.Fight,
            "WalkTo" or "Jump" or "Dive" or "WaitForObjectAtPosition" => Activities.Walk,
            "AttuneAetheryte" or "AttuneAethernetShard" or "AttuneAetherCurrent" or "RegisterFreeOrFavoredAetheryte" => Activities.Teleport,
            "Craft" => Activities.Craft,
            "Gather" => Activities.Gather,
            "Fish" => Activities.Fish,
            "PurchaseItem" => Activities.Shop,
            "WaitForManualProgress" or "Instruction" => Activities.Wait,
            "UseItem" or "EquipItem" or "EquipRecommended" or "Action" or "StatusOff" => Activities.Work,
            _ => Activities.Talk, // Interact, AcceptQuest, CompleteQuest, Say, Emote, leves
        };
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Locale;

namespace XivMcp.Jobs;

/// <summary>
/// A tool call in a few words for the player ("Buy 5 Grade 6 Dark Matter", "Do 9 quests", "Wait until 18:00"), built from its arguments:
/// what the overlay and the Jobs tab show for a step or a call instead of the tool's id. A step's own note wins over it; a tool without
/// a title here shows its name made readable ("Craft item"). <c>name</c> turns an item id the arguments give into its name.
/// </summary>
public static class StepTitles
{
    private delegate string? Titler(JsonObject a, Func<string, string> name);

    private static readonly Dictionary<string, Titler> Titles = new()
    {
        ["navigate_to"] = (a, _) => Text(a, "destination") switch
        {
            "summoning_bell" => "Go to a summoning bell",
            "company_chest" => "Go to the company chest",
            "workshop" => "Go to the workshop",
            "inn" => "Go to an inn room",
            "home" => "Go home",
            "fc_house" => "Go to the free company house",
            "apartment" => "Go to the apartment",
            "object" or "npc" => Text(a, "name") is { } who ? $"Go to {who}" : null,
            "place" => Text(a, "name") is { } spot ? $"Go to {spot}" : Text(a, "zone") is { } zone ? $"Go to {zone}" : "Go to a place on the map",
            "flag" => "Go to the map flag",
            "zone" => Text(a, "zone") is { } z ? $"Go to {z}" : null,
            "plot" => Int(a, "plot") is { } plot && Int(a, "ward") is { } ward ? $"Go to plot {plot}, ward {ward}" : "Go to a housing plot",
            _ => null,
        },
        ["wait"] = (a, _) => Text(a, "until") is { } until && DateTime.TryParse(until, CultureInfo.InvariantCulture,
                                 DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when)
            ? $"Wait until {GameLocale.Current.When(when)}"
            : Int(a, "seconds") is { } s ? $"Wait {JobTimeline.Compact(TimeSpan.FromSeconds(s))}" : null,
        ["buy_item"] = (a, n) => Shopping(a, n, "Buy", ""),
        ["rehearse_buy_item"] = (a, n) => Shopping(a, n, "Rehearse buying", ""),
        ["buy_from_market_board"] = (a, n) => Shopping(a, n, "Buy", " on the market board"),
        ["do_quests"] = Quests,
        ["complete_quest"] = Quests,
        ["do_tribe_dailies"] = Quests,
        ["use_item"] = (a, n) => Text(a, "item") is { } i ? $"Use {Amount(Int(a, "quantity"), n(i))}" : null,
        ["switch_gearset"] = (a, _) => Text(a, "gearset") is { } g ? $"Switch to gear set {g}" : null,
        ["craft_item"] = (a, n) => Text(a, "item") is { } i ? $"Craft {Amount(Int(a, "amount"), n(i))}"
            : Int(a, "recipe_id") is { } r ? $"Craft recipe {r}" : null,
        ["run_crafting_list"] = (a, _) => Text(a, "list") is { } l ? $"Craft the list {l}" : null,
        ["prepare_craft_plan"] = (a, n) => Items(a, "items", n, "Plan crafting", ""),
        ["gather_until"] = (a, n) => Items(a, "items", n, "Gather", ""),
        ["fish_until"] = (a, n) => Text(a, "fish") is { } f ? $"Catch {Amount(Int(a, "quantity"), n(f))}" : null,
        ["catch_fish"] = (a, n) => Text(a, "fish") is { } f ? $"Catch {Amount(Int(a, "quantity"), n(f))}" : null,
        ["fish_ocean_voyages"] = (a, _) => Int(a, "voyages") is { } v ? $"Ocean fishing: {Count(v, "voyage")}" : "Ocean fishing",
        ["go_ocean_fishing"] = (_, _) => "Ocean fishing",
        ["farm_monster_drops"] = (a, n) => Text(a, "item") is { } i ? $"Farm {Amount(Int(a, "quantity"), n(i))}" : null,
        ["restore_outfit"] = (_, _) => "Put the outfit back on",
        ["equip_items"] = (a, n) => Items(a, "items", n, "Equip", ""),
        ["edit_glamour_plate"] = (a, _) => a["looks"] is JsonArray looks ? $"Edit a glamour plate ({Count(looks.Count, "look")})" : "Edit a glamour plate",
        ["complete_fashion_report"] = (_, _) => "Complete the Fashion Report",
        ["present_fashion_report"] = (_, _) => "Present the Fashion Report",
        ["deliver_to_grand_company"] = (_, _) => "Deliver to the Grand Company",
        ["deliver_custom_delivery"] = (a, _) => Text(a, "client") is { } c ? $"Deliver to {c}" : null,
        ["do_custom_deliveries"] = (_, _) => "Do custom deliveries",
        ["turn_in_collectables"] = (_, _) => "Turn in collectables",
        ["open_retainer"] = (a, _) => Text(a, "retainer") is { } r ? $"Open {r}" : null,
        ["close_retainer"] = (_, _) => "Close the retainer",
        ["transfer_retainer_items"] = (a, _) => a["transfers"] is JsonArray t ? $"Move {Count(t.Count, "item")}" : null,
        ["assign_venture"] = (a, _) => Text(a, "retainer") is { } r ? $"Send {r} on a venture" : "Assign a venture",
        ["recall_venture"] = (a, _) => Text(a, "retainer") is { } r ? $"Recall {r}'s venture" : null,
        ["sell_item"] = (a, n) => Items(a, "items", n, "Sell", " on the market board"),
        ["sell_to_vendor"] = (a, n) => Items(a, "items", n, "Sell", " to a vendor"),
        ["reprice_listings"] = (_, _) => "Reprice your listings",
        ["refresh_market_prices"] = (a, n) => Items(a, "items", n, "Check the prices of", ""),
        ["desynthesize_items"] = (a, n) => Items(a, "items", n, "Desynthesize", ""),
        ["meld_materia"] = (a, n) => a["materia"] is JsonArray m
            ? $"Meld {Count(m.Count, "materia", "materia")}" + (Text(a, "item") is { } i ? $" into {n(i)}" : Text(a, "slot") is { } s ? $" into the {s}" : "")
            : null,
        ["visit_world"] = (a, _) => Text(a, "world") is { } w ? $"Visit {w}" : null,
        ["set_map_flag"] = (a, _) => Number(a, "x") is { } x && Number(a, "y") is { } y ? $"Flag the map at ({GameLocale.Current.Number(x, 1)}, {GameLocale.Current.Number(y, 1)})" : "Flag the map",
        ["wait_until_arrived"] = (_, _) => "Wait until you arrive",
        ["run_duty"] = (a, _) => Text(a, "duty") is { } d ? $"Run {d}" : a["leveling"] is not null ? "Level with duties" : null,
        ["farm_duty_item"] = (a, n) => Text(a, "item") is { } i ? $"Farm {n(i)} in duties" : null,
        ["play_triple_triad"] = (a, _) => Text(a, "npc") is { } npc ? $"Play Triple Triad against {npc}" : null,
        ["farm_triad_cards"] = (_, _) => "Farm Triple Triad cards",
        ["play_mini_cactpot"] = (_, _) => "Play the Mini Cactpot",
        ["play_jumbo_cactpot"] = (_, _) => "Buy Jumbo Cactpot tickets",
        ["run_autoretainer"] = (_, _) => "Run AutoRetainer",
        ["collect_submersible"] = (_, _) => "Collect the submersibles",
        ["deploy_submersible"] = (_, _) => "Send out the submersibles",
    };

    /// <summary>The tools this table titles.</summary>
    public static IEnumerable<string> Tools => Titles.Keys;

    /// <summary>The call in a few words, or null when this table has no title for it (then <see cref="Readable"/>).</summary>
    public static string? For(string tool, JsonObject? args, Func<string, string>? name = null)
    {
        if (!Titles.TryGetValue(tool, out var titler)) return null;
        try { return titler(args ?? [], name ?? (s => s)) is { Length: > 0 } t ? CallStatus.Clean(t) : null; }
        catch (Exception) { return null; } // arguments of an unexpected shape: no title, never a failed step
    }

    /// <summary>The tool's name made readable: "craft_item" → "Craft item".</summary>
    public static string Readable(string tool)
    {
        var words = tool.Replace('_', ' ').Trim();
        return words.Length == 0 ? tool : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string? Quests(JsonObject a, Func<string, string> _)
    {
        if (Strings(a, "tribes") is { Count: > 0 } tribes) return $"Do dailies: {string.Join(", ", tribes)}";
        if (Text(a, "tribe") is { } tribe) return $"Do dailies: {tribe}";
        if (Strings(a, "quests") is { Count: > 0 } quests)
            return quests.Count == 1 && !IsId(quests[0]) ? $"Do {quests[0]}" : $"Do {Count(quests.Count, "quest")}";
        if (Text(a, "quest") is { } quest) return IsId(quest) ? "Do a quest" : $"Do {quest}";
        return null;
    }

    /// <summary>A shopping list: "Buy 5 Grade 6 Dark Matter", "Buy Cordial up to 20", "Buy 3 items".</summary>
    private static string? Shopping(JsonObject a, Func<string, string> name, string verb, string where)
    {
        if (a["items"] is not JsonArray items || items.Count == 0) return Text(a, "item") is { } one ? $"{verb} {Amount(Int(a, "quantity"), name(one))}{where}" : null;
        if (items.Count > 1) return $"{verb} {Count(items.Count, "item")}{where}";
        return items[0] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => $"{verb} {name(s)}{where}",
            JsonObject o when Text(o, "item") is { } i => Int(o, "own") is { } own
                ? $"{verb} {name(i)} up to {GameLocale.Current.Number(own)}{where}"
                : $"{verb} {Amount(Int(o, "quantity"), name(i))}{where}",
            _ => null,
        };
    }

    /// <summary>A list of items: "Gather 20 Cobalt Ore", "Sell 4 items to a vendor".</summary>
    private static string? Items(JsonObject a, string key, Func<string, string> name, string verb, string where)
    {
        if (a[key] is not JsonArray items || items.Count == 0) return null;
        if (items.Count > 1) return $"{verb} {Count(items.Count, "item")}{where}";
        return items[0] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => $"{verb} {name(s)}{where}",
            JsonValue v when v.TryGetValue<long>(out var id) => $"{verb} {name(id.ToString(CultureInfo.InvariantCulture))}{where}",
            JsonObject o when Text(o, "item") is { } i => $"{verb} {Amount(Int(o, "quantity") is { } q and > 1 ? q : null, name(i))}{where}",
            _ => null,
        };
    }

    private static string Amount(int? quantity, string what) => quantity is { } q and > 1 ? $"{GameLocale.Current.Number(q)} {what}" : what;

    private static string Count(int n, string one, string? many = null) =>
        $"{GameLocale.Current.Number(n)} {(n == 1 ? one : many ?? one + "s")}";

    private static bool IsId(string s) => s.All(char.IsAsciiDigit);

    private static string? Text(JsonObject o, string key) => o[key] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) => s.Trim(),
        JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static int? Int(JsonObject o, string key) => o[key] switch
    {
        JsonValue v when v.TryGetValue<int>(out var n) => n,
        JsonValue v when v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
        _ => null,
    };

    private static double? Number(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static List<string>? Strings(JsonObject o, string key) =>
        o[key] is JsonArray array ? array.Select(n => n is JsonValue v ? v.ToString() : null).OfType<string>().Where(s => s.Length > 0).ToList() : null;
}

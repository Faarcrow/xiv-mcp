using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Inventory;

/// <summary>How a tool reads its list of items ('items', or another argument such as 'until').</summary>
/// <param name="Max">The most an entry's quantity or own may be.</param>
/// <param name="Quantity">The quantity of an entry that gives neither quantity nor own: 1, or null when the tool decides (all of a stack).</param>
/// <param name="Own">Entries may say how many to hold ('own') instead of, or as well as, how many.</param>
/// <param name="Fill">One entry may give quantity "fill" (as many as fit).</param>
/// <param name="Required">The list must be there and hold an entry; when not, a missing or empty list reads as empty.</param>
/// <param name="LeaveUnknown">An entry naming no item is kept with <see cref="ItemEntry.Unknown"/> for the tool to leave out, instead of refusing the list.</param>
/// <param name="PerQuality">The tool picks copies by quality: an item may come twice, once with hq true and once with hq false.</param>
/// <param name="HqDefault">What an entry without hq means for that (trade: normal quality); null: either quality.</param>
/// <param name="OwnMax">The most 'own' may be, when not <paramref name="Max"/> (a plan counts what the bags hold already).</param>
/// <param name="Name">The argument's name, for messages.</param>
public sealed record ItemListRules(int Max, int? Quantity = 1, bool Own = false, bool Fill = false, bool Required = true, bool LeaveUnknown = false,
                                   bool PerQuality = false, bool? HqDefault = null, int? OwnMax = null, string Name = "items");

/// <summary>One entry of an item list.</summary>
/// <param name="Index">Its place in the list as given (job steps remember finished entries by it).</param>
/// <param name="Query">The item as the entry names it.</param>
/// <param name="ItemId">The item; 0 when <see cref="Unknown"/>.</param>
/// <param name="Args">The entry itself, for the tool's own fields (price, keep, pay_with, ...).</param>
/// <param name="Unknown">Why no item has that name (only with <see cref="ItemListRules.LeaveUnknown"/>).</param>
public sealed record ItemEntry(int Index, string Query, uint ItemId, int? Quantity, int? Own, bool? Hq, bool Fill, ToolArgs Args, string? Unknown = null);

/// <summary>
/// Reads a tool's list of items, the same way for every tool: each entry is an item name or id, or an object with 'item' and the
/// amounts. A quantity is a whole number from 1 (own from 0) to the tool's most, hq is true or false; anything else is refused rather
/// than read as a default ("ten" is not 1). An item comes once (once per quality where the tool picks copies by it): a second entry
/// for it would plan the same stacks, listings or purchase twice, so the list is refused and asked again with the total.
/// </summary>
public static class ItemList
{
    /// <param name="resolve">The item an entry names (a <see cref="ToolException"/> when none).</param>
    /// <param name="name">An item's name, for messages.</param>
    public static List<ItemEntry> Parse(JsonNode? list, ItemListRules rules, Func<string, uint> resolve, Func<uint, string> name)
    {
        var shape = $"'{rules.Name}' is a list of items: names or ids, or objects such as {{ \"item\": \"Wahoo\", \"quantity\": 2 }}.";
        if (list is JsonValue text && text.TryGetValue<string>(out var json) && json.TrimStart().StartsWith('['))
        {
            // Clients whose copy of the schema predates the list send it as a JSON string.
            try { list = JsonNode.Parse(json); }
            catch (System.Text.Json.JsonException) { throw new ToolException(shape); }
        }
        if (list is null) return rules.Required ? throw new ToolException($"'{rules.Name}' is required.") : [];
        if (list is not JsonArray array) throw new ToolException(shape);
        if (array.Count == 0) return rules.Required ? throw new ToolException($"'{rules.Name}' is empty.") : [];

        var entries = new List<ItemEntry>();
        var seen = new Dictionary<uint, List<bool?>>();
        for (var index = 0; index < array.Count; index++)
        {
            var o = array[index] switch
            {
                JsonObject obj => obj,
                JsonValue v when v.TryGetValue<string>(out var s) => new JsonObject { ["item"] = s },
                JsonValue v when JsonNumber.UInt(v) is { } n => new JsonObject { ["item"] = n },
                _ => throw new ToolException(shape),
            };
            var args = new ToolArgs(o);
            var query = args.String("item") ?? throw new ToolException($"An entry of '{rules.Name}' has no 'item'.");
            uint id;
            string? unknown = null;
            try { id = resolve(query); }
            catch (ToolException e) when (rules.LeaveUnknown) { id = 0; unknown = e.Message; }
            var shown = id == 0 ? query : name(id);

            var fill = rules.Fill && o["quantity"] is JsonValue f && f.TryGetValue<string>(out var word) && word.Trim().Equals("fill", StringComparison.OrdinalIgnoreCase);
            var ownMax = rules.OwnMax ?? rules.Max;
            var own = rules.Own ? Whole(o["own"], 0, ownMax, $"'own' for {shown} must be a whole number from 0 to {ownMax:N0}.") : null;
            var quantity = fill ? null
                : Whole(o["quantity"], 1, rules.Max, $"'quantity' for {shown} must be a whole number from 1 to {rules.Max:N0}{(rules.Fill ? ", or \"fill\"" : "")}.")
                  ?? (own is null ? rules.Quantity : null);
            bool? hq = o["hq"] switch
            {
                null => null,
                JsonValue b when b.TryGetValue<bool>(out var x) => x,
                JsonValue b when b.TryGetValue<string>(out var s) && bool.TryParse(s.Trim(), out var x) => x,
                _ => throw new ToolException($"'hq' for {shown} must be true or false."),
            };
            if (id != 0)
            {
                if (!seen.TryGetValue(id, out var qualities)) seen[id] = qualities = [];
                // Once per quality: both entries say hq (or the tool reads none as one), and differently.
                var quality = hq ?? rules.HqDefault;
                if (qualities.Count > 0 && (!rules.PerQuality || quality is null || qualities.Contains(null) || qualities.Contains(quality)))
                    throw new ToolException($"{shown} is on the list more than once; give it once with the total" +
                                            (rules.PerQuality ? " (or once with \"hq\": true and once with \"hq\": false)." : "."));
                qualities.Add(quality);
            }
            entries.Add(new ItemEntry(index, query, id, quantity, own, hq, fill, args, unknown));
        }
        if (entries.Count(e => e.Fill) > 1) throw new ToolException("Only one item can use quantity \"fill\".");
        return entries;
    }

    /// <summary>
    /// A whole number from <paramref name="min"/> to <paramref name="max"/> (a number of any type, as the assistant sent it or a step
    /// built it, or digits in a string), null when absent; a fraction or anything else is refused, not rounded.
    /// </summary>
    private static int? Whole(JsonNode? node, int min, int max, string problem)
    {
        if (node is null) return null;
        if (JsonNumber.WholeLong(node) is not { } value) throw new ToolException(problem);
        return value >= min && value <= max ? (int)value : throw new ToolException(problem);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.ItemUses;
using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Inventory;

/// <summary>The stacks of an item to discard, or why none (<paramref name="Code"/>: a <see cref="LeftOutCodes"/> code, null when that is what was asked).</summary>
public sealed record DiscardPick(IReadOnlyList<int> Stacks, string? Why = null, string? Code = null);

/// <summary>
/// What the player may not mean to lose with an item: a gear set uses it, how many materia are in the copies that go, and whether one
/// of them is glamoured.
/// </summary>
public sealed record DiscardCare(bool InGearset = false, int Materia = 0, bool Glamoured = false)
{
    public bool Any => InGearset || Materia > 0 || Glamoured;
}

/// <summary>One item of a discard, as the approval window shows it: how many go (<paramref name="Hq"/> of them HQ), what it is worth and still used for.</summary>
public sealed record DiscardLine(string Name, uint ItemId, int Count, int Hq, DiscardCare Care, string Worth, string Uses);

/// <summary>Discarding items (discard_items): which stacks go, and what the player is asked. The game discards whole stacks.</summary>
public static class Discarding
{
    /// <summary>
    /// The stacks to discard of an item: all, at most <paramref name="quantity"/>, or all but <paramref name="keep"/>, small ones
    /// first. None when the game doesn't let it be discarded, when there is none in the bags or the armoury chest, or when even the
    /// smallest stack is more than was asked.
    /// </summary>
    public static DiscardPick Pick(bool discardable, IReadOnlyList<int> stacks, int inSaddlebag, int? quantity, int keep)
    {
        if (!discardable) return new([], "The game doesn't let it be discarded.", LeftOutCodes.Refused);
        if (stacks.Count == 0)
            return new([], "None in the bags or the armoury chest" +
                           (inSaddlebag > 0 ? $", but {inSaddlebag} in the saddlebag: open it (open_window \"Chocobo Saddlebag\") and move them to the bags (move_items) first." : "."),
                       LeftOutCodes.NotFound);
        var pick = WholeStacks.Pick(stacks, quantity, keep);
        if (pick.Count > 0) return new(pick);
        return stacks.Sum() <= keep
            ? new([], "All kept, as asked.")
            : new([], $"The game discards whole stacks, and the smallest holds {stacks.Min()}, more than should go. Split the part off first " +
                      "(move_items with its slot, 'quantity' and to_container \"bags\").", LeftOutCodes.Refused);
    }

    /// <summary>
    /// What the discarded copies would bring: the vendor's price or the market value, whichever is more. The market value is null when
    /// it isn't known (online lookups off, no answer, no sales), which counts only for an item the market board takes.
    /// </summary>
    public static string Worth(long vendor, long? market, bool marketable) => (marketable && market is null, Math.Max(vendor, market ?? 0)) switch
    {
        (true, 0) => "unknown",
        (true, var gil) => $"at least {PromptText.Gil(gil)}",
        (_, 0) => "nothing",
        (_, var gil) => PromptText.Gil(gil),
    };

    /// <summary>Kinds of use named in the window; the rest are only counted.</summary>
    private const int KindsNamed = 2;

    private static (string One, string Many) Words(ItemUseKind kind) => kind switch
    {
        ItemUseKind.Exchange => ("exchange", "exchanges"),
        ItemUseKind.GrandCompanyShop => ("seal exchange", "seal exchanges"),
        ItemUseKind.Recipe => ("recipe", "recipes"),
        ItemUseKind.FcWorkshop => ("workshop project", "workshop projects"),
        ItemUseKind.Collectable => ("collectable turn-in", "collectable turn-ins"),
        ItemUseKind.Leve => ("leve", "leves"),
        ItemUseKind.CustomDelivery => ("custom delivery", "custom deliveries"),
        ItemUseKind.Skybuilders => ("Skybuilders' delivery", "Skybuilders' deliveries"),
        ItemUseKind.GrandCompanySupply => ("Grand Company mission", "Grand Company missions"),
        ItemUseKind.Aquarium => ("aquarium", "aquariums"),
        ItemUseKind.Quest => ("quest", "quests"),
        ItemUseKind.RelicTrade => ("relic trade", "relic trades"),
        ItemUseKind.Desynthesis => ("desynthesis result", "desynthesis results"),
        ItemUseKind.Reduction => ("reduction result", "reduction results"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>What an item is still used for, in a few words: "2 exchanges, 5 recipes, 3 more"; empty without uses.</summary>
    public static string Uses(IEnumerable<ItemUseKind> uses)
    {
        var kinds = uses.GroupBy(k => k).OrderBy(g => g.Key).Select(g => (Kind: g.Key, Count: g.Count())).ToList();
        var parts = kinds.Take(KindsNamed).Select(k => $"{PromptText.Number(k.Count)} {(k.Count == 1 ? Words(k.Kind).One : Words(k.Kind).Many)}").ToList();
        if (kinds.Count > KindsNamed) parts.Add($"{PromptText.Number(kinds.Skip(KindsNamed).Sum(k => k.Count))} more");
        return string.Join(", ", parts);
    }

    /// <summary>What to be careful about, for the item's row: "gear set, 2 materia, glamour"; empty when nothing.</summary>
    private static string Care(DiscardCare care) =>
        string.Join(", ", new[] { care.InGearset ? "gear set" : "", care.Materia > 0 ? $"{PromptText.Number(care.Materia)} materia" : "", care.Glamoured ? "glamour" : "" }.Where(t => t.Length > 0));

    /// <summary>The window's highlighted warning about gear sets, materia and glamours that go with the items; null when there is nothing to warn about.</summary>
    public static string? Warning(IReadOnlyList<DiscardCare> items)
    {
        var sets = items.Count(i => i.InGearset);
        var melded = items.Any(i => i.Materia > 0);
        var glamoured = items.Any(i => i.Glamoured);
        var one = items.Count == 1;
        var lines = new List<string>();
        if (sets > 0) lines.Add(one ? "A gear set uses it." : sets == 1 ? "A gear set uses one of them." : $"Gear sets use {PromptText.Number(sets)} of them.");
        if (melded || glamoured)
            lines.Add($"The {(melded && glamoured ? "materia and glamour" : melded ? "materia" : "glamour")} on {(one ? "it" : "them")} will be lost too.");
        return lines.Count > 0 ? string.Join(" ", lines) : null;
    }

    /// <summary>
    /// The in-game question for the whole list. One item is named in the title; several are counted there, each with its own row, the
    /// ones to be careful about first (a long table scrolls).
    /// </summary>
    public static ApprovalPrompt Approval(IReadOnlyList<DiscardLine> items)
    {
        var prompt = new ApprovalPrompt
        {
            Title = $"Discard {PromptText.Number(items.Sum(i => i.Count))} items?",
            Warning = Warning(items.Select(i => i.Care).ToList()),
            Irreversible = true,
            Risk = RiskLevel.Critical,
        };
        if (items.Count == 1)
        {
            var i = items[0];
            var name = i.Name + (i.Hq == 0 ? "" : i.Hq == i.Count ? " (HQ)" : $" ({i.Hq} of them HQ)");
            return prompt with
            {
                Title = PromptParagraph.Of("Discard ", new PromptCell(name, i.ItemId, i.Hq == i.Count, i.Count), "?"),
                Facts = [new("Worth", i.Worth), .. i.Uses.Length > 0 ? new PromptFact[] { new("Still used for", i.Uses) } : []],
            };
        }
        var columns = new List<(PromptColumn Column, Func<DiscardLine, PromptCell> Cell)>
        {
            (new("Item"), i => new(i.Name, i.ItemId)),
            (new("Qty", PromptAlign.Right), i => PromptText.Number(i.Count)),
        };
        if (items.Any(i => i.Hq > 0)) columns.Add((new("HQ", PromptAlign.Right), i => i.Hq == 0 ? "" : PromptText.Number(i.Hq)));
        if (items.Any(i => i.Care.Any)) columns.Add((new("Careful"), i => Care(i.Care)));
        columns.Add((new("Worth", PromptAlign.Right), i => i.Worth));
        if (items.Any(i => i.Uses.Length > 0)) columns.Add((new("Still used for"), i => i.Uses));
        return prompt with
        {
            Sections = [new PromptTable(columns.Select(c => c.Column).ToList(),
                items.OrderByDescending(i => i.Care.Any).Select(i => (IReadOnlyList<PromptCell>)columns.Select(c => c.Cell(i)).ToList()).ToList())],
        };
    }
}

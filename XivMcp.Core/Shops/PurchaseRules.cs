using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A line of a shopping list as the approval question sees it: how it is paid, how many, and whether a standing approval pays it.</summary>
public readonly record struct AskedLine(PaymentOption Way, int Need, bool UsesApproval);

/// <summary>What buy_item decides about a shopping list before it travels.</summary>
public static class PurchaseRules
{
    /// <summary>
    /// A standing approval pays a line by itself, without a question, only when it covers the item and its currency is the line's only
    /// cost: a second cost (an item traded in, gear for an augmentation) is the player's to approve.
    /// </summary>
    public static bool UsesApproval(PaymentOption way, uint? approvalCurrency, bool approvalCoversItem) =>
        approvalCurrency is { } currency && approvalCoversItem && way.Costs.Count == 1 && way.Costs[0].ItemId == currency;

    /// <summary>
    /// Whether the player is asked in game before travelling: always when the tool must ask (its permission is Ask, or a rehearsal) or a
    /// line needs a choice of how to pay; else when a line is paid with something other than gil that no standing approval pays, or the
    /// gil not paid by an approval is above the gil limit (0: gil never asks).
    /// </summary>
    public static bool MustAsk(IReadOnlyList<AskedLine> lines, bool choices, bool toolAsks, long askAboveGil)
    {
        if (toolAsks || choices) return true;
        if (lines.Any(l => !l.Way.PaysGil && !l.UsesApproval)) return true;
        var gil = lines.Where(l => l.Way.PaysGil && !l.UsesApproval).Sum(l => (long)l.Way.Costs[0].Amount * l.Need);
        return askAboveGil > 0 && gil > askAboveGil;
    }

    /// <summary>
    /// A line whose way to pay the player still chooses, for counting stops: any NPC of any of its ways can sell it, so the stops counted
    /// with it are the fewest the list can take. Count again once the player has chosen.
    /// </summary>
    public static PlannedLine Choosing(int index, uint itemId, string name, int need, IReadOnlyList<PaymentOption> options) =>
        new(index, itemId, name, need, options[0] with { Npcs = options.SelectMany(o => o.Npcs).Distinct().ToList() });
}

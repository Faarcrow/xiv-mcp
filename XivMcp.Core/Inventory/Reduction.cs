using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Inventory;

/// <summary>A collectable copy in the bags, as reduction sees it: the item, where it is, and whether the item can be reduced at all.</summary>
public sealed record ReducibleCopy(uint ItemId, uint Container, int Slot, bool Reducible);

/// <summary>Aetherial reduction (reduce_items): which copies go, in what order, and what the approval says.</summary>
public static class Reduction
{
    /// <summary>The quest that unlocks aetherial reduction (row 67633, as WahTools checks it).</summary>
    public const uint UnlockQuest = 67633;

    /// <summary>
    /// The copies to reduce for each item asked: the reducible collectable copies in the bags, at most <c>quantity</c> of each (null:
    /// all), in bag order. Items asked that have no such copy come back with why.
    /// </summary>
    public static (List<ReducibleCopy> Copies, List<(uint ItemId, string Why)> Left) Pick(IReadOnlyList<(uint ItemId, int? Quantity)> asked,
                                                                                         IReadOnlyList<ReducibleCopy> bags)
    {
        var copies = new List<ReducibleCopy>();
        var left = new List<(uint, string)>();
        foreach (var (item, quantity) in asked)
        {
            var mine = bags.Where(b => b.ItemId == item).ToList();
            if (mine.Count == 0) { left.Add((item, "no collectable copy in the bags")); continue; }
            if (!mine[0].Reducible) { left.Add((item, "it can't be aetherially reduced")); continue; }
            copies.AddRange(mine.Take(quantity ?? int.MaxValue));
        }
        return (copies, left);
    }
}

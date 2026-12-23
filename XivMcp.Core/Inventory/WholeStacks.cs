using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Inventory;

/// <summary>What a slot of the bags or the armoury chest holds: the item (0 when empty), whether it is high quality, and how many.</summary>
public readonly record struct SlotContent(uint ItemId, bool Hq, int Quantity);

/// <summary>Picking stacks for what the game only does to whole stacks: selling them to a vendor, discarding them.</summary>
public static class WholeStacks
{
    /// <summary>
    /// Null when the slot still holds the planned stack (same item, quality and quantity); otherwise why it doesn't. The slots are
    /// read before the player is asked, which can take minutes, so they may have sorted, moved or used the stack meanwhile, and acting
    /// on the slot then would take something else.
    /// </summary>
    public static string? Changed(SlotContent planned, SlotContent? now)
    {
        if (now is not { ItemId: not 0, Quantity: > 0 } held) return "the slot is empty now";
        if (held.ItemId != planned.ItemId) return "another item is in the slot now";
        if (held.Hq != planned.Hq) return held.Hq ? "the slot holds the high-quality one now" : "the slot holds the normal-quality one now";
        if (held.Quantity != planned.Quantity) return $"the slot holds {held.Quantity} now, not {planned.Quantity}";
        return null;
    }

    /// <summary>
    /// The indexes of the stacks to take, smallest first (so the big stacks are what stays): all of them, at most
    /// <paramref name="quantity"/> items, and never so many that fewer than <paramref name="keep"/> remain.
    /// </summary>
    public static IReadOnlyList<int> Pick(IReadOnlyList<int> stacks, int? quantity, int keep)
    {
        if (quantity is <= 0) throw new ArgumentOutOfRangeException(nameof(quantity), "Take at least one.");
        if (keep < 0) throw new ArgumentOutOfRangeException(nameof(keep), "Cannot keep fewer than none.");
        var limit = Math.Min(quantity ?? int.MaxValue, stacks.Sum() - keep);
        var picked = new List<int>();
        var taken = 0;
        foreach (var i in Enumerable.Range(0, stacks.Count).OrderBy(i => stacks[i]).ThenBy(i => i))
        {
            if (taken + stacks[i] > limit) break;
            picked.Add(i);
            taken += stacks[i];
        }
        return picked;
    }
}

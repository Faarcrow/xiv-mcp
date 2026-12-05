using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Deliveries;

/// <summary>
/// One entry of the Expert Delivery list as the game's list agent (AgentGrandCompanySupply) holds it: the item, where the copy sits
/// (an InventoryType and slot), whether the game takes it now, and the seals it gives.
/// </summary>
public sealed record ExpertEntry(uint ItemId, uint Container, int Slot, bool TurnInAvailable, uint Seals)
{
    /// <summary>In the four bags (InventoryType Inventory1-4).</summary>
    public bool InBags => Container <= 3;

    /// <summary>In the armoury chest (InventoryType ArmoryOffHand 3200 to ArmoryMainHand 3500).</summary>
    public bool InArmoury => Container is >= 3200 and <= 3500;
}

/// <summary>An entry left out of a delivery, and why.</summary>
public sealed record LeftOut(ExpertEntry Entry, string Why);

/// <summary>
/// Expert delivery done by XIV MCP itself: which rows of the list the window shows, and which of them are handed in. Only items in the
/// bags that no gear set uses go, never armoury chest pieces, and never past the seal cap (spending seals is buy_item's).
/// </summary>
public static class ExpertDelivery
{
    /// <summary>The window's filter (AddonGrandCompanySupplyList.SelectedFilter), in the order of its Addon rows 4617-4619.</summary>
    public enum Filter { ShowAll = 0, HideGearSetItems = 1, HideArmouryChestItems = 2 }

    /// <summary>
    /// The rows the window shows, from the agent's expert entries in the window's order and its filter: all of them, those no gear set
    /// uses, or those not in the armoury chest. Null unless their items are exactly what the window lists (<paramref name="shownIds"/>),
    /// so a row index always means the copy XIV MCP checked.
    /// </summary>
    public static List<ExpertEntry>? Shown(IReadOnlyList<ExpertEntry> ordered, IReadOnlyList<uint> shownIds, int filter, IReadOnlySet<uint> gearsetItems)
    {
        IEnumerable<ExpertEntry>? rows = (Filter)filter switch
        {
            Filter.ShowAll => ordered,
            Filter.HideGearSetItems => ordered.Where(e => !gearsetItems.Contains(e.ItemId)),
            Filter.HideArmouryChestItems => ordered.Where(e => !e.InArmoury),
            _ => null,
        };
        var list = rows?.ToList();
        return list is not null && list.Select(e => e.ItemId).SequenceEqual(shownIds) ? list : null;
    }

    /// <summary>
    /// What to hand in, in the window's order: items in the bags that no gear set uses and the game takes now, while the seals stay at
    /// or below the cap; the rest with why.
    /// </summary>
    public static (List<ExpertEntry> HandIn, List<LeftOut> Left) Plan(IReadOnlyList<ExpertEntry> shown, IReadOnlySet<uint> gearsetItems, long seals, long maxSeals)
    {
        var handIn = new List<ExpertEntry>();
        var left = new List<LeftOut>();
        foreach (var e in shown)
        {
            var why = !e.InBags ? "not in the bags (XIV MCP hands in only items from the bags)"
                : gearsetItems.Contains(e.ItemId) ? "a gear set uses it"
                : !e.TurnInAvailable ? "the Grand Company doesn't take it now"
                : seals + e.Seals > maxSeals ? $"the seals would pass the cap ({seals:N0} + {e.Seals:N0} of {maxSeals:N0}): spend seals first"
                : null;
            if (why is not null) { left.Add(new LeftOut(e, why)); continue; }
            handIn.Add(e);
            seals += e.Seals;
        }
        return (handIn, left);
    }

    /// <summary>The row the window shows <paramref name="entry"/>'s copy in (same item, container and slot), or -1.</summary>
    public static int RowOf(IReadOnlyList<ExpertEntry> shown, ExpertEntry entry)
    {
        for (var i = 0; i < shown.Count; i++)
            if (shown[i].ItemId == entry.ItemId && shown[i].Container == entry.Container && shown[i].Slot == entry.Slot) return i;
        return -1;
    }
}

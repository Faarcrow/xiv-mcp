using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using XivMcp.Inventory;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>Item lookups shared by the planning, shop and venture tools.</summary>
internal static class Items
{
    /// <summary>The item names in the client's language and in English, built once off the game thread (<see cref="Warm"/>).</summary>
    private static readonly Lazy<ItemNameIndex> Index = new(() =>
    {
        var started = DateTime.UtcNow;
        var english = Svc.Data.GetExcelSheet<Item>(Dalamud.Game.ClientLanguage.English);
        var index = new ItemNameIndex(Svc.Data.GetExcelSheet<Item>()
            .Select(i => (i.RowId, i.Name.ExtractText(), english.GetRowOrDefault(i.RowId)?.Name.ExtractText() ?? "")));
        Svc.Log.Debug($"[MCP] Item names indexed in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms.");
        return index;
    });

    /// <summary>Builds the name index in the background (at plugin start), so the first lookup doesn't on the game thread.</summary>
    public static void Warm() => System.Threading.Tasks.Task.Run(() => Index.Value);

    /// <summary>The item names, for lookups other than <see cref="Resolve"/> (every item of a name, English names only).</summary>
    public static ItemNameIndex Names => Index.Value;

    /// <summary>
    /// An item the assistant names: by id, or by name in the client's language or English; a part of a name only with
    /// <see cref="ItemMatch.Partial"/>, which only tools that read may use. Any thread.
    /// </summary>
    public static Item Resolve(string query, ItemMatch match) => Svc.Data.GetExcelSheet<Item>().GetRow(Index.Value.Resolve(query, match));

    /// <summary>A tool's list of items read by the one rule for every tool (<see cref="ItemList"/>), its items found by <paramref name="match"/>. Any thread.</summary>
    public static List<ItemEntry> List(System.Text.Json.Nodes.JsonNode? list, ItemListRules rules, ItemMatch match) =>
        ItemList.Parse(list, rules, q => Index.Value.Resolve(q, match), Name);

    /// <summary>The item's name; the free company's credits (no item: <see cref="XivMcp.Shops.PaymentOption.CompanyCredits"/>) by the game's own word for them.</summary>
    public static string Name(uint itemId) => itemId == XivMcp.Shops.PaymentOption.CompanyCredits
        ? Svc.Data.GetExcelSheet<Addon>().GetRowOrDefault(CompanyCreditsText)?.Text.ExtractText() ?? "Company Credits"
        : Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ExtractText() ?? $"Item {itemId}";

    /// <summary>The name for <paramref name="count"/> of the item: the game's plural ("Storm Seals") for any count but one.</summary>
    public static string NameFor(uint itemId, long count) =>
        count != 1 && Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Plural.ExtractText() is { Length: > 0 } plural ? plural : Name(itemId);

    /// <summary>Addon row "Company Credits".</summary>
    private const uint CompanyCreditsText = 4791;

    public static bool IsCrystal(uint itemId) => itemId is >= 2 and <= 19;

    public static uint StackSize(uint itemId) => Math.Max(1, Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.StackSize ?? 1);

    /// <summary>Gil, the currencies shown in the currency window and other "items" that never take an inventory slot.</summary>
    public static bool IsCurrency(uint itemId) => itemId < 100 || Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.ItemUICategory.RowId == 100;

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    /// <summary>How many of an item are in the bags (+ crystal bag), NQ and HQ together. Framework thread.</summary>
    public static unsafe int CountInBags(uint itemId)
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        // Crystals live in their own container; everything else is counted slot by slot, because the game's item count
        // leaves collectables out.
        if (IsCrystal(itemId)) return im->GetInventoryItemCount(itemId, false, false, false);
        var count = 0;
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId) count += slot->Quantity;
            }
        }
        return count;
    }

    /// <summary>How many high-quality copies of an item are in the bags (crafts report how many came out HQ). Framework thread.</summary>
    public static unsafe int CountHqInBags(uint itemId)
    {
        var im = InventoryManager.Instance();
        if (im == null || IsCrystal(itemId)) return 0;
        var count = 0;
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId && slot->Flags.HasFlag(FFXIVClientStructs.FFXIV.Client.Game.InventoryItem.ItemFlags.HighQuality))
                    count += slot->Quantity;
            }
        }
        return count;
    }

    /// <summary>
    /// How many of an item are in the bags at <paramref name="minCollectability"/> or more, as the game's own count does with a
    /// minimum collectability. Framework thread.
    /// </summary>
    public static unsafe int CountInBags(uint itemId, int minCollectability)
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        var count = 0;
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId && slot->SpiritbondOrCollectability >= minCollectability) count += slot->Quantity;
            }
        }
        return count;
    }

    /// <summary>The armoury chest's containers, one per equipment slot.</summary>
    public static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];

    /// <summary>
    /// How many of an item the player has where a purchase can arrive: the bags and the armoury chest (not equipped), since gear bought
    /// from a vendor may go straight into the armoury chest; for currency items such as Ventures, the game's own count, as they are held
    /// without a slot any container lists (a Venture bought from the Hunt Billmaster on 2026-12-03 was not counted, so it looked
    /// refused). Framework thread.
    /// </summary>
    public static unsafe int CountReceived(uint itemId)
    {
        var count = CountInBags(itemId);
        var im = InventoryManager.Instance();
        if (im == null || IsCrystal(itemId)) return count;
        if (IsCurrency(itemId)) return Math.Max(count, im->GetInventoryItemCount(itemId));
        foreach (var box in Armoury)
        {
            var c = im->GetInventoryContainer(box);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId) count += slot->Quantity;
            }
        }
        return count;
    }

    /// <summary>Free slots in the four inventory bags. Framework thread.</summary>
    public static unsafe int FreeBagSlots()
    {
        var im = InventoryManager.Instance();
        return im == null ? 0 : (int)im->GetEmptySlotsInBag();
    }

    /// <summary>For an item already in the bags: how much more fits into its partly filled NQ (or HQ) stacks. Framework thread.</summary>
    public static unsafe int RoomInExistingStacks(uint itemId, bool hq = false)
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        var stack = (int)StackSize(itemId);
        var room = 0;
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId && slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == hq)
                    room += Math.Max(0, stack - slot->Quantity);
            }
        }
        return room;
    }

    /// <summary>
    /// Bag slots needed to receive <paramref name="quantity"/> more of an item, NQ or <paramref name="hq"/> (HQ and NQ never share a
    /// stack); crystals and currencies need none. Framework thread.
    /// </summary>
    public static int SlotsNeeded(uint itemId, int quantity, bool hq = false)
    {
        if (quantity <= 0 || IsCrystal(itemId) || IsCurrency(itemId)) return 0;
        if (Collectables.IsCollectable(itemId)) return quantity; // collectables never stack
        var rest = quantity - RoomInExistingStacks(itemId, hq);
        return rest <= 0 ? 0 : (int)Math.Ceiling(rest / (double)StackSize(itemId));
    }

    /// <summary>Bag slots needed without looking at the current bags (for planning items that are not there yet).</summary>
    public static int SlotsFor(uint itemId, int quantity) =>
        quantity <= 0 || IsCrystal(itemId) || IsCurrency(itemId) ? 0
        : Collectables.IsCollectable(itemId) ? quantity // collectables never stack
        : (int)Math.Ceiling(quantity / (double)StackSize(itemId));
}

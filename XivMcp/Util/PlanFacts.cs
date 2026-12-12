using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Planning;

namespace XivMcp.Util;

/// <summary>
/// The facts the crafting planner decides from (<see cref="SourcePlanner"/>), read now: for every item of the targets' recipe trees, the
/// bags, the armoury chest (gear no gear set uses), the saddlebag and the company chest (as last seen) and retainers (cached), the shops open to the character (<see cref="Shopping.ShopOffers"/>: a gil vendor's price, or why
/// none is open; the exchanges selling it for a currency alone, with what the player holds), the recipe the character would use and what
/// blocks it, gathering and fishing with what blocks them, and the market board's listings region-wide (Universalis, with 'Online lookups').
/// </summary>
internal static class PlanFacts
{
    /// <summary>Items in one tree at most (a gear set's tree is a few dozen).</summary>
    private const int MaxItems = 400;

    public static async Task<(Dictionary<uint, ItemFacts> Facts, string? MarketNote)> Read(IReadOnlyCollection<uint> targets, Configuration config, RetainerTracker retainers,
                                                                                         CancellationToken ct)
    {
        var shops = await ItemUseData.Get(ct).ConfigureAwait(false);
        var (facts, marketable) = await Game.RunLoggedIn(() => FromGame(targets, retainers, config.AllowOnlineData, shops)).ConfigureAwait(false);
        if (!config.AllowOnlineData || marketable.Count == 0) return (facts, config.AllowOnlineData ? null : "Market prices need 'Online lookups' in /xivmcp; the market board was left out.");
        var region = await Game.Run(() => Universalis.HomeScopes().Region).ConfigureAwait(false);
        Dictionary<uint, Universalis.ItemMarket> market;
        try { market = await Universalis.Get(marketable, region, 50, 0, ct).ConfigureAwait(false); }
        catch (Mcp.ToolException ex)
        {
            foreach (var id in marketable) facts[id] = facts[id] with { MarketBlocked = $"no prices: {ex.Message}" };
            return (facts, $"Universalis didn't answer ({ex.Message}); the market board was left out.");
        }
        foreach (var id in marketable)
            facts[id] = market.TryGetValue(id, out var m)
                ? facts[id] with { Market = m.Listings.Select(l => new ListingFacts(l.Quantity, l.PricePerUnit, l.World)).ToList() }
                : facts[id] with { MarketBlocked = "nobody sells it on the market board in your region" };
        return (facts, null);
    }

    private static (Dictionary<uint, ItemFacts>, List<uint>) FromGame(IReadOnlyCollection<uint> targets, RetainerTracker retainers, bool online, ItemUseData.Data shops)
    {
        var recipes = Svc.Data.GetExcelSheet<Recipe>();
        var byItem = recipes.Where(r => r.ItemResult.RowId != 0).GroupBy(r => r.ItemResult.RowId).ToDictionary(g => g.Key, g => g.ToList());
        var items = Svc.Data.GetExcelSheet<Item>();
        var jobs = Svc.Data.GetExcelSheet<ClassJob>();
        var stock = new Dictionary<uint, List<(string, int)>>();
        if (retainers.Get(Svc.PlayerState.ContentId) is { } character)
            foreach (var r in character.Retainers)
                foreach (var g in r.Items.Concat(r.Crystals).GroupBy(i => i.ItemId))
                {
                    if (!stock.TryGetValue(g.Key, out var list)) stock[g.Key] = list = [];
                    list.Add((r.Name, g.Sum(i => i.Quantity)));
                }

        var armoury = Armoury();
        var saddlebag = Stored("saddlebag");
        var chest = Stored("fc_chest");

        var facts = new Dictionary<uint, ItemFacts>();
        var marketable = new List<uint>();
        var queue = new Queue<uint>(targets);
        while (queue.Count > 0 && facts.Count < MaxItems)
        {
            var id = queue.Dequeue();
            if (facts.ContainsKey(id) || items.GetRowOrDefault(id) is not { } item) continue;
            RecipeFacts? recipe = null;
            if (CraftPlanner.ChooseRecipe(id, byItem) is { } r)
            {
                var ingredients = CraftPlanner.Ingredients(r).ToList();
                recipe = new RecipeFacts(r.RowId, jobs.GetRow(r.CraftType.RowId + 8).Abbreviation.ExtractText(), Math.Max(1, (int)r.AmountResult), ingredients,
                                         CraftPlanner.Blocked(r));
                foreach (var (ing, _) in ingredients) queue.Enqueue(ing);
            }
            var tradable = !item.IsUntradable && item.ItemSearchCategory.RowId > 0;
            if (tradable && online) marketable.Add(id);
            var (vendor, vendorBlocked, exchanges) = Shops(id, shops);
            facts[id] = new ItemFacts(
                id, Items.Name(id), Items.CountInBags(id), stock.GetValueOrDefault(id),
                Vendor: vendor, VendorBlocked: vendorBlocked, Exchanges: exchanges,
                MarketBlocked: tradable ? null : "it can't be sold on the market board",
                Recipe: recipe, Gather: GatherFacts(id), Fish: FishFacts(id), Crystal: Items.IsCrystal(id),
                InArmoury: armoury.GetValueOrDefault(id), InSaddlebag: saddlebag.GetValueOrDefault(id), InFcChest: chest.GetValueOrDefault(id));
        }
        return (facts, marketable);
    }

    /// <summary>A storage as last seen (saddlebag, FC chest; crystals left out), per item: each stack's container and quantity.</summary>
    private static Dictionary<uint, List<(string Container, int Quantity)>> Stored(string group) =>
        StorageTracker.Instance?.Get(group)?.Items.Where(i => !i.Container.Contains("Crystal", StringComparison.Ordinal))
            .GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.Select(i => (i.Container, i.Quantity)).ToList()) ?? [];

    /// <summary>The armoury chest's pieces no gear set uses, per item: each piece's container. Framework thread.</summary>
    private static unsafe Dictionary<uint, List<(string Container, int Quantity)>> Armoury()
    {
        var gearsets = Gearsets.ItemIds();
        var found = new Dictionary<uint, List<(string, int)>>();
        var im = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        if (im == null) return found;
        foreach (var box in Items.Armoury)
        {
            var c = im->GetInventoryContainer(box);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || gearsets.Contains(slot->ItemId)) continue;
                if (!found.TryGetValue(slot->ItemId, out var list)) found[slot->ItemId] = list = [];
                list.Add((((Dalamud.Game.Inventory.GameInventoryType)box).ToString(), (int)slot->Quantity));
            }
        }
        return found;
    }

    /// <summary>
    /// The shops that sell the item to the character now: the gil price at an open gil shop (or why the gil shops that sell it aren't
    /// open), and the exchanges that take a currency alone (seals, tomestones, scrips; not items traded in), with what the player holds.
    /// A shop is open when no quest, achievement or rank is missing and an NPC the story has put up runs it. Framework thread.
    /// </summary>
    private static (long? Vendor, string? VendorBlocked, List<CurrencyFacts>? Exchanges) Shops(uint id, ItemUseData.Data data)
    {
        var ways = Shopping.ShopOffers.For(id, data);
        var gil = ways.Where(w => w.Kind == XivMcp.Shops.ShopKind.Gil && w.Costs.Count == 1).ToList();
        var open = gil.Where(w => w.Locked is null && w.Npcs.Count > 0).Select(w => (long)Math.Ceiling(w.Costs[0].Amount / (double)Math.Max(1u, w.Units))).ToList();
        var blocked = open.Count == 0 && gil.Count > 0
            ? gil.Select(w => w.Locked ?? w.Absent?.FirstOrDefault().Why).FirstOrDefault(w => w is not null) is { } why ? $"its gil vendors aren't open to you: {why}" : "its gil vendors aren't open to you"
            : null;
        var exchanges = ways.Where(w => w.Kind != XivMcp.Shops.ShopKind.Gil && w.Locked is null && w.Npcs.Count > 0 && w.Costs.Count == 1 &&
                                        w.Costs[0].ItemId != XivMcp.Shops.PaymentOption.Gil && Items.IsCurrency(w.Costs[0].ItemId) && !Items.IsCrystal(w.Costs[0].ItemId))
            .Select(w => new CurrencyFacts(w.Costs[0].ItemId, Items.Name(w.Costs[0].ItemId), (long)Math.Ceiling(w.Costs[0].Amount / (double)Math.Max(1u, w.Units)), w.Costs[0].Held, w.Shop))
            .GroupBy(e => e.Currency).Select(g => g.OrderBy(e => e.Price).First()).ToList();
        return (open.Count > 0 ? open.Min() : null, blocked, exchanges.Count > 0 ? exchanges : null);
    }

    /// <summary>Gathering it with Gather &amp; Chill: the job and level it takes, and what blocks it now. Framework thread.</summary>
    private static GatherFacts? GatherFacts(uint id)
    {
        if (!Tools.CraftPlanTools.Gatherable.Value.TryGetValue(id, out var g) || g.Job is not ("MIN" or "BTN")) return null;
        var job = Svc.Data.GetExcelSheet<ClassJob>().FirstOrDefault(j => j.Abbreviation.ExtractText() == g.Job);
        var have = job.RowId == 0 ? 0 : Svc.PlayerState.GetClassJobLevel(job);
        string? blocked = have < g.Level ? $"{g.Job} is level {have}; its nodes need {g.Level}"
            : !GatherChillBridge.Loaded ? "Gather & Chill isn't loaded"
            : !GatherChillBridge.CanGather(id) ? "Gather & Chill has no route for it"
            : Reachability.GatheringZones(id) is { Count: > 0 } zones && zones.Select(Reachability.Why).ToList() is var why && why.All(w => w is not null)
                ? string.Join("; ", why.Distinct()) : null;
        return new GatherFacts(g.Job, g.Level, blocked);
    }

    /// <summary>Fishing it with WahTools; where it bites and whether WahTools reaches it are found when it runs.</summary>
    private static GatherFacts? FishFacts(uint id) =>
        Tools.CraftPlanTools.Fish.Value.Contains(id) ? new GatherFacts("FSH", 0, WahToolsBridge.Loaded ? null : "WahTools isn't loaded") : null;
}

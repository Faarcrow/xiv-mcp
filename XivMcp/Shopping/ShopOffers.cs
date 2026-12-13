using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Shopping;

/// <summary>
/// Every way to buy an item, from the shop catalog: gil shops, exchanges (paid with currencies or items), the player's own Grand
/// Company seal exchange and the free company credit exchanges, with what one trade costs, what the player holds, the NPCs that open
/// the shop and why a way can't be used yet (a quest, achievement, rank or company right). NPCs the story has not put up for the player
/// yet are left out of a way (<see cref="PaymentPlan.Present"/>; the Agora Merchant until Endwalker). Shops no NPC opens (retired ones,
/// Island Sanctuary's) are left out. A shop's festival is not
/// a lock: the Itinerant Moogle's "Newest" exchange (festival 88 in the data) sold Astronomy II on 2026-12-03 with festivals 257, 147,
/// 256 and 120 active. Framework thread, logged in.
/// </summary>
internal static class ShopOffers
{
    /// <param name="company">The character's free company (<see cref="CompanyStatus.Read"/>; null: none), for items a credit exchange sells.</param>
    /// <param name="needCredits">Credits that could not be read lock the credit exchanges (buy_item; find_vendors only reports).</param>
    public static List<PaymentOption> For(uint itemId, ItemUseData.Data data, CompanyStanding? company = null, bool needCredits = false)
    {
        var options = new List<PaymentOption>();
        var catalog = data.Catalog;
        var gc = Svc.PlayerState.GrandCompany.RowId;
        List<uint> Usable(IEnumerable<uint> npcs) => npcs.Where(n => GcExchange.GrandCompanyOf(n) is not { } own || own == gc).Distinct().ToList();

        if (Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is { } item && catalog.GilSales(itemId).Count > 0)
        {
            var shops = Svc.Data.GetExcelSheet<GilShop>();
            var gil = Held(PaymentOption.Gil, false, 0);
            foreach (var sale in catalog.GilSales(itemId))
            {
                var npcs = Usable(catalog.NpcsOf(sale.Shop));
                if (npcs.Count == 0) continue;
                var shop = shops.GetRowOrDefault(sale.Shop);
                var locked = QuestLock(sale.Quests) ?? AchievementLock(sale.Achievement)
                             ?? (shop is { } g ? QuestLock([g.Quest.RowId]) : null);
                options.Add(new PaymentOption(shop?.Name.ExtractText().Trim() is { Length: > 0 } n ? n : "a merchant", [sale.Shop], 1,
                                              [new PaymentCost(PaymentOption.Gil, Math.Max(1u, item.PriceMid), gil)], npcs, locked, ShopKind.Gil));
            }
        }

        var specials = Svc.Data.GetExcelSheet<SpecialShop>();
        foreach (var shopId in data.Index.ShopsSelling(itemId))
        {
            var npcs = Usable(catalog.NpcsOf(shopId));
            if (npcs.Count == 0) continue;
            var shop = specials.GetRow(shopId);
            foreach (var entry in shop.Item)
            {
                var units = entry.ReceiveItems.Where(r => r.Item.RowId == itemId).Select(r => r.ReceiveCount).FirstOrDefault();
                if (units == 0) continue;
                var costs = new List<PaymentCost>();
                foreach (var cost in entry.ItemCosts)
                {
                    if (cost.ItemCost.RowId == 0 || (cost.CurrencyCost == 0 && cost.CollectabilityCost == 0)) continue;
                    var id = ItemUseData.CostItem(cost.CostType, cost.ItemCost.RowId, data);
                    if (id == 0) { costs.Clear(); break; } // a currency the running game can't name: not offered
                    costs.Add(new PaymentCost(id, Math.Max(1u, cost.CurrencyCost), Held(id, ItemUses.ExchangeCosts.IsHq(cost.CostType), cost.CollectabilityCost)));
                }
                if (costs.Count == 0) continue;
                var locked = QuestLock([entry.Quest.RowId, shop.Quest.RowId]) ?? AchievementLock(entry.AchievementUnlock.RowId);
                options.Add(new PaymentOption(shop.Name.ExtractText().Trim() is { Length: > 0 } n ? n : $"{Items.Name(costs[0].ItemId)} exchange", [shopId], units, costs,
                                              npcs, locked));
            }
        }

        if (gc is >= 1 and <= 3)
        {
            var exchange = ShopCatalog.SealExchangeOf(gc);
            var rank = Svc.PlayerState.GetGrandCompanyRank(Svc.PlayerState.GrandCompany.Value);
            var seal = 19 + gc; // Storm, Serpent, Flame Seal
            foreach (var sale in catalog.SealSales(itemId).Where(s => s.GrandCompany == gc))
                options.Add(new PaymentOption("Grand Company seal exchange", [exchange], 1, [new PaymentCost(seal, Math.Max(1u, sale.Seals), Held(seal, false, 0))],
                                              catalog.NpcsOf(exchange), rank < sale.Rank ? $"needs Grand Company rank {sale.Rank}, you have {rank}" : null,
                                              ShopKind.GrandCompany));
        }

        var creditShops = Svc.Data.GetExcelSheet<FccShop>();
        foreach (var sale in catalog.CreditSales(itemId))
        {
            var npcs = CompanyStanding.Serving(catalog.NpcsOf(sale.Shop), company);
            if (npcs.Count == 0) continue;
            var inHouse = npcs.Contains(CreditShop.WorkshopMammet);
            var locked = CompanyStanding.Lock(company, sale.CompanyRank, inHouse, inHouse ? Navigation.HasFcHouse : null, needCredits);
            options.Add(new PaymentOption(creditShops.GetRowOrDefault(sale.Shop)?.Name.ExtractText().Trim() is { Length: > 0 } n ? n : "Company Credit Exchange", [sale.Shop], 1,
                                          [new PaymentCost(PaymentOption.CompanyCredits, Math.Max(1u, sale.Credits), company?.Credits ?? 0)], npcs, locked,
                                          ShopKind.CompanyCredits));
        }
        return PaymentPlan.Present(PaymentPlan.Group(options), n => Npcs.NotThere(n, Npcs.Quests));
    }

    /// <summary>
    /// Everything a shop NPC takes as payment, with what the player holds of it: gil, the Grand Company seals and every exchange's
    /// costs (tomestones, scrips, items). Framework thread (scrips are mapped by the running game).
    /// </summary>
    public static List<ReserveChoice> Payments(ItemUseData.Data data)
    {
        var ids = new HashSet<uint> { PaymentOption.Gil, 20, 21, 22 };
        foreach (var (type, id) in data.Catalog.ExchangeCosts)
            if (ItemUseData.CostItem(type, id, data) is var item and not 0) ids.Add(item);
        return ids.Select(id => new ReserveChoice(id, Items.Name(id), Held(id, false, 0))).ToList();
    }

    /// <summary>
    /// How much of a cost the player holds: gil, a currency, the item in the bags and armoury chest, or the company's credits (read from
    /// an open credit exchange; 0 while none is open).
    /// </summary>
    public static unsafe long Held(uint id, bool hq, ushort minCollectability)
    {
        if (id == PaymentOption.CompanyCredits) return CreditShopWindow.Credits() ?? 0;
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        if (id == PaymentOption.Gil) return im->GetGil();
        if (minCollectability > 0) return Items.CountInBags(id, minCollectability);
        if (hq) return im->GetInventoryItemCount(id, true);
        return Items.IsCurrency(id) ? Math.Max(im->GetInventoryItemCount(id), Collectables.CurrencyHeld(id)) : Items.CountReceived(id);
    }

    /// <summary>
    /// Whether a gil shop sells the item to this player at an NPC buy_item can go to, from the shop catalog buy_item buys with: what a
    /// plan may count on (stricter than <see cref="For"/>, where the shop decides at the counter). The shop's
    /// entry must ask for nothing, or for quests the player has done and an achievement they have (seasonal event shops only list an
    /// event's items to players who did it; an achievement only counts once the game has sent them), and the shop its own quest. And one
    /// of the NPCs carrying that shop must stand outside a house (NPCs players hire into their homes, like the Journeyman Salvager, carry
    /// shops no one else does) and be up for the player in the story. Framework thread.
    /// </summary>
    public static unsafe bool SoldToPlayerForGil(uint itemId, ShopCatalog catalog)
    {
        var achievements = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
        var territories = Svc.Data.GetExcelSheet<TerritoryType>();
        var shops = Svc.Data.GetExcelSheet<GilShop>();
        bool Outside(uint npc) =>
            Npcs.Locate(npc, "") is not { } spot || territories.GetRowOrDefault(spot.Territory)?.TerritoryIntendedUse.RowId != HouseInterior;
        return catalog.GilSales(itemId).Any(sale =>
            sale.Quests.All(q => QuestManager.IsQuestComplete(q))
            && (shops.GetRowOrDefault(sale.Shop)?.Quest.RowId ?? 0) is var shopQuest && (shopQuest == 0 || QuestManager.IsQuestComplete(shopQuest))
            && (sale.Achievement == 0 || achievements != null && achievements->IsLoaded() && achievements->IsComplete((int)sale.Achievement))
            && catalog.NpcsOf(sale.Shop).Any(n => Outside(n) && Npcs.Live(n, Npcs.Quests)));
    }

    /// <summary>TerritoryIntendedUse of house, apartment and company workshop interiors.</summary>
    private const uint HouseInterior = 14;

    private static string? QuestLock(IEnumerable<uint> quests)
    {
        foreach (var quest in quests)
            if (quest != 0 && !QuestManager.IsQuestComplete(quest))
                return $"needs the quest \"{Excel.QuestName(quest) ?? $"#{quest}"}\"";
        return null;
    }

    /// <summary>An achievement not done yet; unknown (achievements not loaded this session) counts as done, the shop then decides.</summary>
    private static unsafe string? AchievementLock(uint achievement)
    {
        if (achievement == 0) return null;
        var a = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
        if (a == null || !a->IsLoaded() || a->IsComplete((int)achievement)) return null;
        return $"needs the achievement \"{Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Achievement>().GetRowOrDefault(achievement)?.Name.ExtractText() ?? $"#{achievement}"}\"";
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using XivMcp.ItemUses;

namespace XivMcp.Util;

/// <summary>
/// What items are used for, read from the client's own game data into an <see cref="ItemUseIndex"/>: once per session (game data does
/// not change while the game runs), on a background thread, at the first call that needs it. Calls during the build wait for it.
/// </summary>
internal static class ItemUseData
{
    public sealed record Data(ItemUseIndex Index, IReadOnlyDictionary<uint, uint[]> ShopNpcs, IReadOnlyDictionary<uint, uint> Tomestones);

    private static readonly object Lock = new();
    private static Task<Data>? built;

    public static Task<Data> Get(CancellationToken ct)
    {
        lock (Lock)
        {
            if (built is null || built.IsFaulted || built.IsCanceled) built = Task.Run(Build);
            return built.WaitAsync(ct);
        }
    }

    /// <summary>
    /// The item an exchange cost stands for: a tomestone by its Tomestones row, a scrip by the special currency id the running game maps,
    /// or the item itself; 0 when it can't be told. Framework thread (special currencies).
    /// </summary>
    public static uint CostItem(byte costType, uint costId, Data data) => ExchangeCosts.Classify(costType, costId) switch
    {
        (CostCurrency.Tomestone, var t) => data.Tomestones.GetValueOrDefault(t),
        (CostCurrency.Special, var s) => ItemOfSpecialId(s),
        (_, var i) => i,
    };

    /// <summary>The item the game maps a special currency id (scrips) to; 0 when not known. Framework thread.</summary>
    public static uint ItemOfSpecialId(uint specialId) => SpecialCurrencies()?.GetValueOrDefault(specialId) ?? 0;

    private static Dictionary<uint, uint>? lastSpecialCurrencies;

    /// <summary>
    /// Special currency id → item (which scrip is which). Only the game of a logged-in character knows it, so the last one read is
    /// remembered for when nobody is logged in (it changes only with a patch); null when it was never read. Framework thread.
    /// </summary>
    public static unsafe IReadOnlyDictionary<uint, uint>? SpecialCurrencies()
    {
        var cm = FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager.Instance();
        if (cm != null && Svc.ClientState.IsLoggedIn)
        {
            var map = new Dictionary<uint, uint>();
            for (byte id = 1; id < 64; id++)
                if (cm->GetItemIdBySpecialId(id) is var item and not 0) map[id] = item;
            if (map.Count > 0) lastSpecialCurrencies = map;
        }
        return lastSpecialCurrencies;
    }

    /// <summary>SpecialShop row ids (the exchanges): the range ENpcData and talk scripts point into.</summary>
    public static bool IsSpecialShop(uint id) => id is >= 1769472 and < 1835008;

    private static readonly Regex QuestHandIn = new(@"^(RITEM\d*|QST_GATHERING_ITEM_[A-Z]+)$", RegexOptions.Compiled);

    private static Data Build()
    {
        var watch = Stopwatch.StartNew();
        var b = new ItemUseIndex.Builder();
        var items = Svc.Data.GetExcelSheet<Item>();
        bool IsItem(uint id) => id != 0 && items.GetRowOrDefault(id) is { } row && !row.Name.IsEmpty;

        // Tomestones rows → the tomestone item (exchange costs of type 2 name the row).
        var tomestones = Svc.Data.GetExcelSheet<TomestonesItem>().Where(t => t.Tomestones.RowId != 0 && t.Item.RowId != 0)
            .GroupBy(t => t.Tomestones.RowId).ToDictionary(g => g.Key, g => g.First().Item.RowId);

        foreach (var shop in Svc.Data.GetExcelSheet<SpecialShop>())
        {
            for (var i = 0; i < shop.Item.Count; i++)
            {
                var entry = shop.Item[i];
                if (!entry.ReceiveItems.Any(r => r.Item.RowId != 0)) continue;
                foreach (var r in entry.ReceiveItems) b.AddSells(r.Item.RowId, shop.RowId);
                foreach (var cost in entry.ItemCosts)
                {
                    if (cost.ItemCost.RowId == 0 || (cost.CurrencyCost == 0 && cost.CollectabilityCost == 0)) continue;
                    var flags = (ExchangeCosts.IsHq(cost.CostType) ? ItemUseFlags.Hq : 0) | (cost.CollectabilityCost > 0 ? ItemUseFlags.Collectability : 0);
                    var use = new ItemUse(ItemUseKind.Exchange, shop.RowId, (uint)i, cost.CurrencyCost, 0, flags);
                    switch (ExchangeCosts.Classify(cost.CostType, cost.ItemCost.RowId))
                    {
                        case (CostCurrency.Special, var id): b.AddSpecialCurrency(id, use); break;
                        case (CostCurrency.Tomestone, var id): if (tomestones.TryGetValue(id, out var tome)) b.Add(tome, use); break;
                        case (_, var id): if (id != 1) b.Add(id, use); break; // gil buys everything: left out
                    }
                }
            }
        }

        var gcCategories = Svc.Data.GetExcelSheet<GCScripShopCategory>();
        foreach (var rows in Svc.Data.GetSubrowExcelSheet<GCScripShopItem>())
        {
            if (gcCategories.GetRowOrDefault(rows.RowId) is not { } category || category.GrandCompany.RowId is 0 or > 3) continue;
            var seal = 19 + category.GrandCompany.RowId; // Storm, Serpent, Flame Seal
            foreach (var row in rows)
                if (row.Item.RowId != 0)
                    b.Add(seal, new ItemUse(ItemUseKind.GrandCompanyShop, rows.RowId, row.SubrowId, row.CostGCSeals, row.Item.RowId));
        }

        foreach (var recipe in Svc.Data.GetExcelSheet<Recipe>())
        {
            if (recipe.ItemResult.RowId == 0) continue;
            for (var i = 0; i < recipe.Ingredient.Count; i++)
                if (recipe.Ingredient[i].RowId != 0 && recipe.AmountIngredient[i] > 0)
                    b.Add(recipe.Ingredient[i].RowId, new ItemUse(ItemUseKind.Recipe, recipe.RowId, 0, recipe.AmountIngredient[i], recipe.ItemResult.RowId));
        }

        foreach (var project in Svc.Data.GetExcelSheet<CompanyCraftSequence>())
        {
            if (project.ResultItem.RowId == 0) continue;
            var amounts = new Dictionary<uint, uint>();
            foreach (var part in project.CompanyCraftPart)
            {
                if (part.ValueNullable is not { } p) continue;
                foreach (var phase in p.CompanyCraftProcess)
                {
                    if (phase.ValueNullable is not { } process) continue;
                    for (var i = 0; i < process.SupplyItem.Count; i++)
                        if (process.SupplyItem[i].ValueNullable?.Item.RowId is { } item and not 0)
                            amounts[item] = amounts.GetValueOrDefault(item) + (uint)process.SetQuantity[i] * process.SetsRequired[i];
                }
            }
            foreach (var (item, amount) in amounts)
                b.Add(item, new ItemUse(ItemUseKind.FcWorkshop, project.RowId, 0, amount, project.ResultItem.RowId));
        }
        foreach (var draft in Svc.Data.GetExcelSheet<CompanyCraftDraft>())
            for (var i = 0; i < draft.RequiredItem.Count; i++)
                if (draft.RequiredItem[i].RowId != 0 && draft.RequiredItemCount[i] > 0)
                    b.Add(draft.RequiredItem[i].RowId, new ItemUse(ItemUseKind.FcWorkshop, draft.RowId, 0, draft.RequiredItemCount[i], 0, ItemUseFlags.Draft));

        var collectableItems = Svc.Data.GetSubrowExcelSheet<CollectablesShopItem>();
        foreach (var shop in Svc.Data.GetExcelSheet<CollectablesShop>())
            foreach (var group in shop.ShopItems)
            {
                if (group.RowId == 0 || !collectableItems.TryGetRow(group.RowId, out var rows)) continue;
                foreach (var row in rows)
                    if (row.Item.RowId != 0) b.Add(row.Item.RowId, new ItemUse(ItemUseKind.Collectable, shop.RowId, group.RowId, 0, row.SubrowId));
            }

        foreach (var leve in Svc.Data.GetExcelSheet<CraftLeve>())
            for (var i = 0; i < leve.Item.Count; i++)
                if (leve.Item[i].RowId != 0 && leve.Leve.RowId != 0)
                    b.Add(leve.Item[i].RowId, new ItemUse(ItemUseKind.Leve, leve.Leve.RowId, 0, Math.Max(leve.ItemCount[i], (ushort)1)));

        var supplies = Svc.Data.GetSubrowExcelSheet<SatisfactionSupply>();
        foreach (var client in Svc.Data.GetExcelSheet<SatisfactionNpc>())
        {
            if (client.Npc.RowId == 0) continue;
            for (var rank = 0; rank < client.SatisfactionNpcParams.Count; rank++)
            {
                var supply = client.SatisfactionNpcParams[rank].SupplyIndex;
                if (supply <= 0 || !supplies.TryGetRow((uint)supply, out var rows)) continue;
                foreach (var row in rows)
                    if (row.Item.RowId != 0)
                        b.Add(row.Item.RowId, new ItemUse(ItemUseKind.CustomDelivery, client.RowId, (uint)rank, 0, 0, row.IsBonus ? ItemUseFlags.Bonus : 0));
            }
        }

        foreach (var crafter in Svc.Data.GetExcelSheet<HWDCrafterSupply>())
            for (var i = 0; i < crafter.HWDCrafterSupplyParams.Count; i++)
                if (crafter.HWDCrafterSupplyParams[i].ItemTradeIn.RowId is var item and not 0)
                    b.Add(item, new ItemUse(ItemUseKind.Skybuilders, crafter.RowId, (uint)i));

        foreach (var level in Svc.Data.GetExcelSheet<GCSupplyDuty>())
            for (var slot = 0; slot < level.SupplyData.Count; slot++)
            {
                var data = level.SupplyData[slot];
                for (var i = 0; i < data.Item.Count; i++)
                    if (data.Item[i].RowId != 0)
                        b.Add(data.Item[i].RowId, new ItemUse(ItemUseKind.GrandCompanySupply, level.RowId, (uint)slot, Math.Max(data.ItemCount[i], (byte)1)));
            }

        foreach (var fish in Svc.Data.GetExcelSheet<AquariumFish>())
            if (fish.Item.RowId != 0) b.Add(fish.Item.RowId, new ItemUse(ItemUseKind.Aquarium, fish.RowId, 0, fish.Size, fish.AquariumWater.RowId));

        foreach (var trade in Svc.Data.GetExcelSheet<AnimaWeapon5TradeItem>())
            if (trade.CrystalSand.RowId != 0)
                for (var i = 0; i < trade.Item.Count; i++)
                    if (trade.Item[i].RowId != 0)
                        b.Add(trade.Item[i].RowId, new ItemUse(ItemUseKind.RelicTrade, trade.RowId, 0, trade.Quantity[i], trade.CrystalSand.RowId));

        // Quest hand-ins, as the quest's script names them (best effort: the script, not the journal, lists them).
        foreach (var quest in Svc.Data.GetExcelSheet<Quest>())
        {
            if (quest.Name.IsEmpty) continue;
            foreach (var param in quest.QuestParams)
                if (param.ScriptArg != 0 && IsItem(param.ScriptArg) && QuestHandIn.IsMatch(param.ScriptInstruction.ExtractText()))
                    b.Add(param.ScriptArg, new ItemUse(ItemUseKind.Quest, quest.RowId));
        }

        var index = b.Build();
        var npcs = ShopNpcs();
        Svc.Log.Information($"[MCP] Item uses read from the game data in {watch.ElapsedMilliseconds} ms: {index.Count} uses of {index.Items} items, " +
                            $"{npcs.Count} exchanges with their NPCs.");
        return new Data(index, npcs, tomestones);
    }

    /// <summary>
    /// The NPCs behind each exchange (SpecialShop): an NPC reaches its shops directly or through pre-handlers, topic menus, talk scripts
    /// (and their nested handlers) and the multi-page exchanges.
    /// </summary>
    private static Dictionary<uint, uint[]> ShopNpcs()
    {
        var found = new Dictionary<uint, HashSet<uint>>();
        var nests = Svc.Data.GetSubrowExcelSheet<CustomTalkNestHandlers>();
        var series = Svc.Data.GetSubrowExcelSheet<InclusionShopSeries>();
        foreach (var npc in Svc.Data.GetExcelSheet<ENpcBase>())
            foreach (var entry in npc.ENpcData)
                Visit(npc.RowId, entry, 0);
        // The gemstone traders: a FateShop row is the NPC, listing the exchanges its stock grows through.
        foreach (var trader in Svc.Data.GetExcelSheet<FateShop>())
            foreach (var shop in trader.SpecialShop)
                if (IsSpecialShop(shop.RowId)) Add(shop.RowId, trader.RowId);
        return found.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());

        void Add(uint shop, uint npc)
        {
            if (!found.TryGetValue(shop, out var set)) found[shop] = set = [];
            set.Add(npc);
        }

        void Visit(uint npc, RowRef entry, int depth)
        {
            var id = entry.RowId;
            if (id == 0 || depth > 4) return;
            if (IsSpecialShop(id)) { Add(id, npc); return; }
            if (entry.Is<PreHandler>() && entry.GetValueOrDefault<PreHandler>() is { } pre) { Visit(npc, pre.Target, depth + 1); return; }
            if (entry.Is<TopicSelect>() && entry.GetValueOrDefault<TopicSelect>() is { } topic)
            {
                foreach (var shop in topic.Shop) Visit(npc, shop, depth + 1);
                return;
            }
            if (entry.Is<CustomTalk>() && entry.GetValueOrDefault<CustomTalk>() is { } talk)
            {
                if (nests.TryGetRow(talk.SpecialLinks.RowId, out var handlers))
                    foreach (var handler in handlers) Visit(npc, handler.NestHandler, depth + 1);
                else Visit(npc, talk.SpecialLinks, depth + 1);
                foreach (var s in talk.Script) if (IsSpecialShop(s.ScriptArg)) Add(s.ScriptArg, npc);
                return;
            }
            if (entry.Is<InclusionShop>() && entry.GetValueOrDefault<InclusionShop>() is { } inclusion)
                foreach (var category in inclusion.Category)
                    if (category.ValueNullable is { } c && c.InclusionShopSeries.RowId != 0 && series.TryGetRow(c.InclusionShopSeries.RowId, out var pages))
                        foreach (var page in pages) if (page.SpecialShop.RowId != 0) Add(page.SpecialShop.RowId, npc);
        }
    }
}

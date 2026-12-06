using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using XivMcp.Util;

namespace XivMcp.Shopping;

/// <summary>
/// How an NPC reaches a shop. <see cref="Entry"/> is the NPC's own handler, the one its first menu lists (0 when unknown, as for a
/// gemstone trader's script); <see cref="Window"/> the handler whose window sells (the shop itself, or the multi-page exchange that has
/// it as a page); <see cref="Path"/> the handlers from the entry down to the shop. Shop and handler ids are the same numbers: a shop's
/// row id carries its handler kind in the high 16 bits (4 gil shop, 0x1B exchange, 0x16 seal exchange, 0x2A credit exchange, 0x3B
/// collectables shop).
/// </summary>
internal sealed record ShopAccess(uint Npc, uint Entry, uint Window, IReadOnlyList<uint> Path);

/// <summary>An item a gil shop sells, with what that shop's entry needs (quests, an achievement).</summary>
internal sealed record GilSale(uint Shop, IReadOnlyList<uint> Quests, uint Achievement);

/// <summary>An item a Grand Company seal exchange sells: the company, seals and rank it needs.</summary>
internal sealed record SealSale(uint GrandCompany, uint Seals, uint Rank);

/// <summary>An item a free company credit exchange sells: the shop, its price in credits and the company rank it needs.</summary>
internal sealed record CreditSale(uint Shop, uint Credits, uint CompanyRank);

/// <summary>
/// Every shop in the game data that sells for gil, items, currencies, seals or company credits, every collectables shop (an appraiser's
/// trade for scrips), and the NPCs that open each. Built once (off the framework thread).
/// </summary>
internal sealed class ShopCatalog
{
    public const uint GilShopKind = 0x4, ExchangeKind = 0x1B, SealExchangeKind = 0x16, CreditExchangeKind = 0x2A, CollectablesKind = 0x3B;
    private const uint PreHandlerKind = 0x36, TopicSelectKind = 0x32, CustomTalkKind = 0xB, InclusionKind = 0x3A;

    /// <summary>The seal exchange handler of a Grand Company (1 Maelstrom, 2 Twin Adder, 3 Immortal Flames).</summary>
    public static uint SealExchangeOf(uint grandCompany) => 0x160000 + grandCompany;

    public static uint KindOf(uint handler) => handler >> 16;

    private readonly Dictionary<uint, List<ShopAccess>> access = new();
    private readonly Dictionary<uint, List<GilSale>> gil = new();
    private readonly Dictionary<uint, List<SealSale>> seals = new();
    private readonly Dictionary<uint, List<CreditSale>> credits = new();
    private readonly HashSet<(byte CostType, uint CostId)> exchangeCosts = [];

    /// <summary>What the exchanges NPCs open take as payment, as the data writes it (see <see cref="ItemUseData.CostItem"/>).</summary>
    public IReadOnlyCollection<(byte CostType, uint CostId)> ExchangeCosts => exchangeCosts;

    public IReadOnlyList<ShopAccess> AccessTo(uint shop) => access.GetValueOrDefault(shop) ?? [];

    public IReadOnlyList<uint> NpcsOf(uint shop) => access.TryGetValue(shop, out var list) ? list.Select(a => a.Npc).Distinct().ToList() : [];

    public IReadOnlyList<GilSale> GilSales(uint item) => gil.GetValueOrDefault(item) ?? [];

    public IReadOnlyList<SealSale> SealSales(uint item) => seals.GetValueOrDefault(item) ?? [];

    public IReadOnlyList<CreditSale> CreditSales(uint item) => credits.GetValueOrDefault(item) ?? [];

    /// <summary>How many exchanges some NPC opens.</summary>
    public int Exchanges => access.Keys.Count(k => KindOf(k) == ExchangeKind);

    public static ShopCatalog Build()
    {
        var catalog = new ShopCatalog();
        catalog.ReadAccess();
        var specials = Svc.Data.GetExcelSheet<SpecialShop>();
        foreach (var shop in catalog.access.Keys.Where(k => KindOf(k) == ExchangeKind))
            if (specials.GetRowOrDefault(shop) is { } row)
                foreach (var entry in row.Item)
                    foreach (var cost in entry.ItemCosts)
                        if (cost.ItemCost.RowId != 0 && (cost.CurrencyCost != 0 || cost.CollectabilityCost != 0))
                            catalog.exchangeCosts.Add((cost.CostType, cost.ItemCost.RowId));
        foreach (var rows in Svc.Data.GetSubrowExcelSheet<GilShopItem>())
            foreach (var row in rows)
                if (row.Item.RowId != 0)
                    Add(catalog.gil, row.Item.RowId, new GilSale(rows.RowId, row.QuestRequired.Select(q => q.RowId).Where(q => q != 0).ToList(), row.AchievementRequired.RowId));
        var categories = Svc.Data.GetExcelSheet<GCScripShopCategory>();
        foreach (var rows in Svc.Data.GetSubrowExcelSheet<GCScripShopItem>())
        {
            if (categories.GetRowOrDefault(rows.RowId) is not { } category || category.GrandCompany.RowId is 0 or > 3) continue;
            foreach (var row in rows)
                if (row.Item.RowId != 0)
                    Add(catalog.seals, row.Item.RowId, new SealSale(category.GrandCompany.RowId, row.CostGCSeals, row.RequiredGrandCompanyRank.RowId));
        }
        var creditShops = Svc.Data.GetExcelSheet<FccShop>();
        foreach (var shop in catalog.access.Keys.Where(k => KindOf(k) == CreditExchangeKind))
            if (creditShops.GetRowOrDefault(shop) is { } row)
                foreach (var entry in row.ItemData)
                    if (entry.Item.RowId != 0 && entry.Cost != 0)
                        Add(catalog.credits, entry.Item.RowId, new CreditSale(shop, entry.Cost, entry.FCRankRequired.RowId));
        return catalog;
    }

    private static void Add<T>(Dictionary<uint, List<T>> map, uint key, T value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }

    /// <summary>
    /// Walks every NPC's handlers down to its shops: directly, or through greetings (PreHandler), topic menus (TopicSelect), talk
    /// scripts (CustomTalk: their nested handlers and the shops their script names, the OIC Quartermasters' credit exchange and the
    /// appraisers' collectables shops among them)
    /// and multi-page exchanges (InclusionShop). Gemstone traders (FateShop, keyed by the NPC) open theirs through a script whose entry
    /// is not known.
    /// </summary>
    private void ReadAccess()
    {
        var nests = Svc.Data.GetSubrowExcelSheet<CustomTalkNestHandlers>();
        var series = Svc.Data.GetSubrowExcelSheet<InclusionShopSeries>();
        foreach (var npc in Svc.Data.GetExcelSheet<ENpcBase>())
            foreach (var entry in npc.ENpcData)
                Visit(npc.RowId, entry.RowId, entry, [], 0);
        foreach (var trader in Svc.Data.GetExcelSheet<FateShop>())
            foreach (var shop in trader.SpecialShop)
                if (KindOf(shop.RowId) == ExchangeKind) AddAccess(shop.RowId, new ShopAccess(trader.RowId, 0, shop.RowId, [shop.RowId]));

        void Visit(uint npc, uint entry, RowRef at, List<uint> path, int depth)
        {
            var id = at.RowId;
            if (id == 0 || depth > 4) return;
            List<uint> here = [.. path, id];
            switch (KindOf(id))
            {
                case GilShopKind or ExchangeKind or SealExchangeKind or CreditExchangeKind or CollectablesKind:
                    AddAccess(id, new ShopAccess(npc, entry, id, here));
                    return;
                case PreHandlerKind when at.GetValueOrDefault<PreHandler>() is { } pre:
                    Visit(npc, entry, pre.Target, here, depth + 1);
                    return;
                case TopicSelectKind when at.GetValueOrDefault<TopicSelect>() is { } topic:
                    foreach (var shop in topic.Shop) Visit(npc, entry, shop, here, depth + 1);
                    return;
                case CustomTalkKind when at.GetValueOrDefault<CustomTalk>() is { } talk:
                    if (nests.TryGetRow(talk.SpecialLinks.RowId, out var handlers))
                        foreach (var handler in handlers) Visit(npc, entry, handler.NestHandler, here, depth + 1);
                    else Visit(npc, entry, talk.SpecialLinks, here, depth + 1);
                    foreach (var s in talk.Script)
                        if (KindOf(s.ScriptArg) is ExchangeKind or CreditExchangeKind or CollectablesKind) AddAccess(s.ScriptArg, new ShopAccess(npc, entry, s.ScriptArg, [.. here, s.ScriptArg]));
                    return;
                case InclusionKind when at.GetValueOrDefault<InclusionShop>() is { } inclusion:
                    foreach (var category in inclusion.Category)
                        if (category.ValueNullable is { } c && c.InclusionShopSeries.RowId != 0 && series.TryGetRow(c.InclusionShopSeries.RowId, out var pages))
                            foreach (var page in pages)
                                if (page.SpecialShop.RowId != 0) AddAccess(page.SpecialShop.RowId, new ShopAccess(npc, entry, id, [.. here, page.SpecialShop.RowId]));
                    return;
            }
        }
    }

    private void AddAccess(uint shop, ShopAccess a)
    {
        if (!access.TryGetValue(shop, out var list)) access[shop] = list = [];
        if (!list.Any(x => x.Npc == a.Npc && x.Window == a.Window)) list.Add(a);
    }
}

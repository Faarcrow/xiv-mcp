using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.ItemUses;

/// <summary>What an item can be used for. The order is the order of an answer's groups.</summary>
public enum ItemUseKind : byte
{
    /// <summary>Paid to an exchange (SpecialShop): Source = shop, Index = its entry, Amount = the cost.</summary>
    Exchange,

    /// <summary>Grand Company seals paid at the seal exchange: Source = category, Index = subrow, Amount = seals, Other = the item.</summary>
    GrandCompanyShop,

    /// <summary>A crafting ingredient: Source = recipe, Amount = how many, Other = what it makes.</summary>
    Recipe,

    /// <summary>A Free Company workshop part: Source = project (sequence) or draft, Amount = how many, Other = the result.</summary>
    FcWorkshop,

    /// <summary>A collectable turned in for scrips or items: Source = CollectablesShop, Index = its item row, Other = subrow.</summary>
    Collectable,

    /// <summary>Handed in for a crafting levequest: Source = leve, Amount = how many.</summary>
    Leve,

    /// <summary>Asked for by a custom delivery client: Source = SatisfactionNpc, Index = rank.</summary>
    CustomDelivery,

    /// <summary>A Skybuilders' delivery: Source = HWDCrafterSupply row (one per crafter), Index = entry.</summary>
    Skybuilders,

    /// <summary>A Grand Company supply or provisioning mission may ask for it: Source = level, Index = job slot, Amount = how many.</summary>
    GrandCompanySupply,

    /// <summary>Fits a housing aquarium: Source = AquariumFish row, Amount = size (1-4), Other = water type.</summary>
    Aquarium,

    /// <summary>Handed in for a quest, read from the quest's script: Source = quest.</summary>
    Quest,

    /// <summary>Traded for Crystal Sand for the Heavensward relic (Anima) weapons: Source = AnimaWeapon5TradeItem row.</summary>
    RelicTrade,

    /// <summary>Desynthesizing it can give this item: Other = the result (FFXIV Teamcraft's data).</summary>
    Desynthesis,

    /// <summary>Aetherial reduction can give this item: Other = the result (FFXIV Teamcraft's data).</summary>
    Reduction,
}

[Flags]
public enum ItemUseFlags : byte
{
    None = 0,

    /// <summary>The cost has to be high quality.</summary>
    Hq = 1,

    /// <summary>The cost is a collectable with a minimum collectability.</summary>
    Collectability = 2,

    /// <summary>A Free Company workshop draft (the plan), not the project itself.</summary>
    Draft = 4,

    /// <summary>A custom delivery bonus request.</summary>
    Bonus = 8,
}

/// <summary>One use of an item; what the fields mean depends on <see cref="Kind"/>. Small on purpose: the index holds ~100k.</summary>
public readonly record struct ItemUse(ItemUseKind Kind, uint Source, uint Index = 0, uint Amount = 0, uint Other = 0, ItemUseFlags Flags = ItemUseFlags.None);

/// <summary>What an exchange cost names: an item, a tomestone by its Tomestones row, or a special currency (scrips) by its id.</summary>
public enum CostCurrency : byte
{
    Item,
    Tomestone,
    Special,
}

public static class ExchangeCosts
{
    /// <summary>
    /// What an exchange's cost id stands for, from its cost type (game data: 2 = a Tomestones row, 3 = a special currency id, which the
    /// running game turns into the scrip of the day; anything else = the item itself, 1 meaning high quality).
    /// </summary>
    public static (CostCurrency Currency, uint Id) Classify(byte costType, uint costId) => costType switch
    {
        2 => (CostCurrency.Tomestone, costId),
        3 => (CostCurrency.Special, costId),
        _ => (CostCurrency.Item, costId),
    };

    public static bool IsHq(byte costType) => costType == 1;
}

/// <summary>
/// Every recorded use of every item, built once from the game data: item id → uses. Costs paid in a special currency (scrips) are
/// kept by the currency's special id, since only the running game knows which item an id stands for.
/// Also the other way round for exchanges: item id → the shops that give it.
/// </summary>
public sealed class ItemUseIndex
{
    private readonly Dictionary<uint, ItemUse[]> byItem;
    private readonly Dictionary<uint, ItemUse[]> bySpecialCurrency;
    private readonly Dictionary<uint, uint[]> shopsSelling;

    private ItemUseIndex(Dictionary<uint, ItemUse[]> byItem, Dictionary<uint, ItemUse[]> bySpecialCurrency, Dictionary<uint, uint[]> shopsSelling)
    {
        this.byItem = byItem;
        this.bySpecialCurrency = bySpecialCurrency;
        this.shopsSelling = shopsSelling;
        Count = byItem.Values.Sum(u => u.Length) + bySpecialCurrency.Values.Sum(u => u.Length);
    }

    /// <summary>How many uses the index holds.</summary>
    public int Count { get; }

    /// <summary>How many items have at least one use.</summary>
    public int Items => byItem.Count;

    /// <summary>The item's uses, with those of the special currency ids that stand for it (none unless it is a scrip).</summary>
    public IReadOnlyList<ItemUse> For(uint itemId, IEnumerable<uint> specialIds)
    {
        var own = byItem.GetValueOrDefault(itemId) ?? [];
        var special = specialIds.SelectMany(id => bySpecialCurrency.GetValueOrDefault(id) ?? []).ToList();
        return special.Count == 0 ? own : [.. own, .. special];
    }

    /// <summary>The exchanges (SpecialShop ids) that give the item.</summary>
    public IReadOnlyList<uint> ShopsSelling(uint itemId) => shopsSelling.GetValueOrDefault(itemId) ?? [];

    public sealed class Builder
    {
        private readonly Dictionary<uint, List<ItemUse>> byItem = new();
        private readonly Dictionary<uint, List<ItemUse>> bySpecialCurrency = new();
        private readonly Dictionary<uint, List<uint>> shopsSelling = new();

        public void Add(uint itemId, ItemUse use)
        {
            if (itemId != 0) Bucket(byItem, itemId).Add(use);
        }

        public void AddSpecialCurrency(uint specialId, ItemUse use) => Bucket(bySpecialCurrency, specialId).Add(use);

        public void AddSells(uint itemId, uint shopId)
        {
            if (itemId == 0) return;
            var shops = Bucket(shopsSelling, itemId);
            if (shops.Count == 0 || shops[^1] != shopId) shops.Add(shopId);
        }

        public ItemUseIndex Build() => new(
            byItem.ToDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToArray()),
            bySpecialCurrency.ToDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToArray()),
            shopsSelling.ToDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToArray()));

        private static List<T> Bucket<T>(Dictionary<uint, List<T>> map, uint key)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            return list;
        }
    }
}

/// <summary>A kind's uses for one answer: how many there are, the ones shown, and how many more a later page holds.</summary>
public sealed record ItemUseGroup(ItemUseKind Kind, int Total, IReadOnlyList<ItemUse> Shown, int More);

public static class ItemUsePages
{
    private static readonly Dictionary<ItemUseKind, string> Names = new()
    {
        [ItemUseKind.Exchange] = "exchange",
        [ItemUseKind.GrandCompanyShop] = "grand_company_shop",
        [ItemUseKind.Recipe] = "recipe",
        [ItemUseKind.FcWorkshop] = "fc_workshop",
        [ItemUseKind.Collectable] = "collectable",
        [ItemUseKind.Leve] = "leve",
        [ItemUseKind.CustomDelivery] = "custom_delivery",
        [ItemUseKind.Skybuilders] = "skybuilders",
        [ItemUseKind.GrandCompanySupply] = "grand_company_supply",
        [ItemUseKind.Aquarium] = "aquarium",
        [ItemUseKind.Quest] = "quest",
        [ItemUseKind.RelicTrade] = "relic_trade",
        [ItemUseKind.Desynthesis] = "desynthesis",
        [ItemUseKind.Reduction] = "reduction",
    };

    public static string Name(ItemUseKind kind) => Names[kind];

    /// <summary>A kind by its name (also with an "s" at the end); null when no kind has that name.</summary>
    public static ItemUseKind? Parse(string name)
    {
        var n = name.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        foreach (var (kind, kindName) in Names)
            if (n == kindName || n == kindName + "s") return kind;
        return null;
    }

    /// <summary>Every kind's name, for the tool description and error messages.</summary>
    public static IEnumerable<string> AllNames => Names.Values;

    /// <summary>The kinds an answer looked at: all of them, but desynthesis and reduction only with online lookups.</summary>
    public static IReadOnlyList<string> Checked(bool online) =>
        Names.Where(kv => online || kv.Key is not (ItemUseKind.Desynthesis or ItemUseKind.Reduction)).Select(kv => kv.Value).ToList();

    /// <summary>
    /// What an answer did not look at, so that "no uses" is never read as "useless".
    /// </summary>
    public static IReadOnlyList<string> NotChecked(bool online, bool scripsKnown = true) =>
    [
        .. online ? Array.Empty<string>() : ["what it desynthesizes or reduces into (needs Online lookups)"],
        .. scripsKnown ? Array.Empty<string>() : ["exchanges paid in scrips (which scrip is which is only known once a character has logged in)"],
        "hand-ins that only an NPC's menu knows about (such as most relic weapon steps)",
        "quest hand-ins the quest's script does not name",
        "using it directly (see facts.usable) and selling it (see facts)",
    ];

    /// <summary>
    /// The uses grouped by kind, in the kinds' order, each cut to <paramref name="limit"/> entries after skipping
    /// <paramref name="offset"/>; <paramref name="kinds"/> (when not empty) keeps only those kinds. Kinds without uses are left out.
    /// </summary>
    public static List<ItemUseGroup> Page(IReadOnlyList<ItemUse> uses, IReadOnlyCollection<ItemUseKind> kinds, int limit, int offset)
    {
        var groups = new List<ItemUseGroup>();
        foreach (var kind in Names.Keys)
        {
            if (kinds.Count > 0 && !kinds.Contains(kind)) continue;
            var all = uses.Where(u => u.Kind == kind).ToList();
            if (all.Count == 0) continue;
            var shown = all.Skip(offset).Take(limit).ToList();
            groups.Add(new ItemUseGroup(kind, all.Count, shown, Math.Max(0, all.Count - offset - shown.Count)));
        }
        return groups;
    }
}

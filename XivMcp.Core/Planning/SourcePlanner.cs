using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Shops;

namespace XivMcp.Planning;

/// <summary>
/// Where an item comes from: what the player owns (bags, armoury chest, saddlebag, retainers, the free company's chest), then what is
/// bought or made. <see cref="Currency"/>: an exchange that takes a currency (seals, tomestones, scrips). <see cref="Hunt"/>: monsters
/// that drop it (reliable effort, after gathering and fishing); <see cref="Venture"/>: a retainer's venture (reliable, slow: an hour).
/// Random, the last resort with a limit: <see cref="Desynth"/> and <see cref="Reduce"/> (items the player owns with no other use,
/// desynthesized or aetherially reduced), <see cref="Duty"/> (a duty's chests).
/// </summary>
public enum ItemSource { Bags, Armoury, Saddlebag, Retainers, FcChest, Vendor, Currency, Market, Craft, Gather, Fish, Hunt, Duty, Desynth, Venture, Reduce }

/// <summary>How an item is crafted: the recipe, its job, what one craft makes and takes; <paramref name="Blocked"/> when the character can't.</summary>
public sealed record RecipeFacts(uint RecipeId, string Job, int Yield, IReadOnlyList<(uint Item, int Amount)> Ingredients, string? Blocked = null);

/// <summary>
/// Gathering, fishing, hunting or a duty for an item: the job and level it takes (for hunting and duties, the monster or duty), and
/// <paramref name="Blocked"/> when the character can't (level, reach, plugin).
/// </summary>
public sealed record GatherFacts(string Job, int Level, string? Blocked = null);

/// <summary>An exchange selling the item for a currency alone: the currency, its price per unit, how much the player holds, the shop.</summary>
public sealed record CurrencyFacts(uint Currency, string Name, long Price, long Held, string Shop);

/// <summary>
/// Items the player owns that desynthesize into the item and are used for nothing else (no recipe, exchange, hand-in or gear set):
/// each with how many the bags hold. <paramref name="Blocked"/> when desynthesis can't be used (not unlocked).
/// </summary>
public sealed record UsedUpFacts(IReadOnlyList<(uint Item, string Name, int Owned)> From, string? Blocked = null);

/// <summary>
/// A venture that brings the item, for a retainer free to take it (its venture done, its class and level fit): the retainer, the
/// venture (RetainerTask row), how many it brings at least, the venture tokens it costs and how many the player holds.
/// </summary>
public sealed record VentureFacts(string Retainer, uint VentureId, int Quantity, int Cost, long Held);

/// <summary>A market board listing as planning sees it (Universalis, region-wide).</summary>
public sealed record ListingFacts(long Quantity, long UnitPrice, string? World);

/// <summary>
/// What the game and the market say about one item, for planning. <paramref name="InArmoury"/> (gear no gear set uses),
/// <paramref name="InSaddlebag"/> and <paramref name="InFcChest"/> (as last seen): per stack, its container and quantity. <paramref name="Vendor"/>: the gil price at a gil shop open to the
/// character (null: none), <paramref name="VendorBlocked"/> why the gil shops that sell it aren't (a quest). <paramref name="Exchanges"/>:
/// the exchanges open to the character that sell it for a currency alone. <paramref name="Market"/>: null when the market can't be used
/// for it (untradable, online lookups off), with <paramref name="MarketBlocked"/> saying why.
/// </summary>
public sealed record ItemFacts(
    uint ItemId, string Name, int InBags = 0, IReadOnlyList<(string Retainer, int Quantity)>? OnRetainers = null,
    long? Vendor = null, IReadOnlyList<ListingFacts>? Market = null, string? MarketBlocked = null,
    RecipeFacts? Recipe = null, GatherFacts? Gather = null, GatherFacts? Fish = null, bool Crystal = false,
    IReadOnlyList<CurrencyFacts>? Exchanges = null, string? VendorBlocked = null,
    IReadOnlyList<(string Container, int Quantity)>? InArmoury = null, IReadOnlyList<(string Container, int Quantity)>? InSaddlebag = null,
    IReadOnlyList<(string Container, int Quantity)>? InFcChest = null, GatherFacts? Hunt = null, GatherFacts? Duty = null,
    UsedUpFacts? Desynth = null, IReadOnlyList<VentureFacts>? Ventures = null, UsedUpFacts? Reduce = null)
{
    /// <summary>What the player owns outside the bags that a plan may take: armoury chest, saddlebag, retainers and FC chest as the policy allows.</summary>
    public int Stored(PlanPolicy policy) => (InArmoury?.Sum(s => s.Quantity) ?? 0) + (InSaddlebag?.Sum(s => s.Quantity) ?? 0) +
                                            (policy.UseRetainers ? OnRetainers?.Sum(r => r.Quantity) ?? 0 : 0) +
                                            (policy.UseFcChest ? InFcChest?.Sum(s => s.Quantity) ?? 0 : 0);
}

/// <summary>
/// The player's rules for a plan (S75: decide by rules, not by time). <paramref name="Order"/>: the sources tried after the bags and
/// retainers, first allowed first; with <paramref name="Cheapest"/> the vendor, the market and crafting are ranked by gil instead.
/// <paramref name="MaxUnitPrice"/>: most gil per unit wanted, vendor and market alike (null: no cap). <paramref name="Excluded"/>: sources
/// not to use again for an item (an earlier pass tried them and the item is still missing). <paramref name="Declined"/>: currencies the
/// player said not to spend. <paramref name="UseFcChest"/>: taking from the free company's chest (the player's decision, asked).
/// <paramref name="Overflow"/>: per currency, how much would pass its cap at a hand-in later in the job (S79): that part is spent on
/// what is needed before any gil vendor, since it would be lost.
/// </summary>
public sealed record PlanPolicy(
    IReadOnlyList<ItemSource> Order, long? MaxUnitPrice = null, bool Cheapest = false, bool UseRetainers = true, bool CraftIntermediates = true,
    IReadOnlySet<uint>? Reserved = null, IReadOnlyDictionary<uint, ItemSource>? Pins = null,
    IReadOnlyDictionary<uint, IReadOnlySet<ItemSource>>? Excluded = null, IReadOnlySet<uint>? Declined = null, bool UseFcChest = true,
    IReadOnlyDictionary<uint, long>? Overflow = null)
{
    /// <summary>The sources at a fixed price now, in the order buy_first tries them.</summary>
    private static readonly ItemSource[] Fixed = [ItemSource.Vendor, ItemSource.Currency, ItemSource.Market, ItemSource.Craft];

    /// <summary>The random sources, the last resort with a limit: what the player owns used up first (quick), a duty last (long).</summary>
    private static readonly ItemSource[] Random = [ItemSource.Desynth, ItemSource.Reduce, ItemSource.Duty];

    /// <summary>Items used up per item and pass by a random source (desynthesis, reduction): 10 (the player's choice, 2026-12-12), then the next pass looks again.</summary>
    public const int UseUpLimit = 10;

    /// <summary>The presets, so a call doesn't need a dozen arguments.</summary>
    public static readonly IReadOnlyList<string> Presets = ["buy_first", "cheapest", "no_gil", "grand_company"];

    /// <summary>
    /// A preset: buy_first (a gil vendor, a currency exchange, then the market under the cap, then craft, gather, fish, hunt: fewest
    /// steps), cheapest (the least gil among vendor, market and crafting, a currency exchange right after the gil vendor; then gather,
    /// fish, hunt), no_gil (craft, gather, fish, hunt; then a currency exchange, gil vendors, no market), grand_company (buy_first with a
    /// 1,000 gil cap per unit unless given). A duty's chests come last in every preset. Throws on an unknown name.
    /// </summary>
    public static PlanPolicy Preset(string name, long? cap = null) => name switch
    {
        "buy_first" => new([.. Fixed, ItemSource.Gather, ItemSource.Fish, ItemSource.Hunt, ItemSource.Venture, .. Random], cap),
        "cheapest" => new([.. Fixed, ItemSource.Gather, ItemSource.Fish, ItemSource.Hunt, ItemSource.Venture, .. Random], cap, Cheapest: true),
        "no_gil" => new([ItemSource.Craft, ItemSource.Gather, ItemSource.Fish, ItemSource.Hunt, ItemSource.Venture, ItemSource.Currency, ItemSource.Vendor, .. Random], cap),
        "grand_company" => new([.. Fixed, ItemSource.Gather, ItemSource.Fish, ItemSource.Hunt, ItemSource.Venture, .. Random], cap ?? 1000),
        _ => throw new ArgumentException($"Unknown preset '{name}': {string.Join(", ", Presets)}."),
    };
}

/// <summary>
/// Part of an item's demand covered by one source: how many, the gil (market tax included), for crafts how many crafts, for stock
/// outside the bags where it is taken from (a retainer, an armoury or saddlebag container: whole stacks), and for an exchange the
/// currency and how much of it, and whether it is spent because it would pass the cap (<see cref="PlanPolicy.Overflow"/>).
/// </summary>
public sealed record Portion(ItemSource Source, int Quantity, long Gil = 0, int Crafts = 0, IReadOnlyList<(string Place, int Quantity)>? Places = null,
                             uint Currency = 0, long Spend = 0, bool Overflow = false)
{
    /// <summary>For a random source, the player's items it uses up: each and how many (desynthesized, reduced).</summary>
    public IReadOnlyList<(uint Item, int Count)>? Consumes { get; init; }

    /// <summary>For ventures, each retainer sent: the venture and how many it brings at least.</summary>
    public IReadOnlyList<(string Retainer, uint VentureId, int Quantity)>? Ventures { get; init; }

    public Portion(ItemSource source, int quantity, IReadOnlyList<(uint Item, int Count)> Consumes) : this(source, quantity) => this.Consumes = Consumes;
}

/// <summary>A source considered for an item and not (or only partly) used, with why: the plan's alternatives.</summary>
public sealed record Considered(ItemSource Source, string Why, long? Gil = null);

/// <summary>
/// One item of the plan: how many are needed, where they come from, what is still missing, and the sources considered with why (so the
/// assistant or the player can override it with a pin).
/// </summary>
public sealed record Decision(uint ItemId, string Name, int Needed, IReadOnlyList<Portion> From, int Missing, IReadOnlyList<Considered> Considered,
                              bool Target, int Depth)
{
    public long Gil => From.Sum(p => p.Gil);
}

/// <summary>A whole plan: one decision per item of the tree that is needed, deepest first for crafts.</summary>
public sealed record SourcePlan(IReadOnlyList<Decision> Decisions)
{
    public long Gil => Decisions.Sum(d => d.Gil);

    public IReadOnlyList<Decision> Missing => Decisions.Where(d => d.Missing > 0).ToList();

    public int Crafts => Decisions.SelectMany(d => d.From).Where(p => p.Source == ItemSource.Craft).Sum(p => p.Crafts);

    public int Units(ItemSource source) => Decisions.SelectMany(d => d.From).Where(p => p.Source == source).Sum(p => p.Quantity);

    /// <summary>Per currency, how much the plan spends: at exchanges, and the venture tokens ventures cost.</summary>
    public IReadOnlyDictionary<uint, long> Spends => Decisions.SelectMany(d => d.From).Where(p => p.Currency != 0 && p.Spend > 0)
        .GroupBy(p => p.Currency).ToDictionary(g => g.Key, g => g.Sum(p => p.Spend));

    /// <summary>Per currency, how much of what the plan spends it spends because it would pass the cap.</summary>
    public IReadOnlyDictionary<uint, long> OverflowSpends => Decisions.SelectMany(d => d.From).Where(p => p.Source == ItemSource.Currency && p.Overflow)
        .GroupBy(p => p.Currency).ToDictionary(g => g.Key, g => g.Sum(p => p.Spend));
}

/// <summary>
/// Decides where every item of a crafting tree comes from, by the player's rules (<see cref="PlanPolicy"/>): stock first (bags, then
/// retainers), then the sources in the policy's order, each only while it is allowed: the vendor and the market under the gil cap per
/// unit (the market by whole listings, stack-aware, <see cref="StackCover"/>; tax counted), crafting when the job can and the
/// ingredients can be had, gathering and fishing when the job's level and the place allow. An item's whole demand is known before it is
/// decided (items are walked from the targets down, deepest last), so shared ingredients and batch yields add up. Game-free: the
/// plugin gathers the <see cref="ItemFacts"/>.
/// </summary>
public static class SourcePlanner
{
    /// <summary>The venture token item: what a venture costs.</summary>
    public const uint VentureToken = 21072;

    /// <summary>The market tax a buyer pays on top of the listing (5%).</summary>
    public const double Tax = 1.05;

    /// <param name="targets">Items and how many to have in the bags.</param>
    /// <param name="facts">Facts for every item of the tree (targets, ingredients, their ingredients); an item without facts can't be had.</param>
    public static SourcePlan Plan(IReadOnlyList<(uint ItemId, int Quantity)> targets, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy)
    {
        var depth = Depths(targets.Select(t => t.ItemId), facts);
        var obtainable = new Dictionary<uint, string?>();
        var demand = new Dictionary<uint, int>();
        var targetIds = targets.Select(t => t.ItemId).ToHashSet();
        foreach (var (item, quantity) in targets)
            demand[item] = demand.GetValueOrDefault(item) + Math.Max(0, quantity - (facts.TryGetValue(item, out var f) ? f.InBags : 0));

        var decisions = new List<Decision>();
        // What each currency still pays for: shared by every item bought with it.
        var purse = new Dictionary<uint, long>();
        foreach (var e in facts.Values.SelectMany(f => f.Exchanges ?? [])) purse[e.Currency] = Math.Max(purse.GetValueOrDefault(e.Currency), e.Held);
        foreach (var v in facts.Values.SelectMany(f => f.Ventures ?? [])) purse[VentureToken] = Math.Max(purse.GetValueOrDefault(VentureToken), v.Held);
        // A retainer goes on one venture: shared by every item.
        var sent = new HashSet<string>();
        // What would pass a cap, still to spend: shared by every item bought with it.
        var overflow = policy.Overflow?.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value) ?? [];
        foreach (var item in depth.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => kv.Key))
        {
            var need = demand.GetValueOrDefault(item);
            var isTarget = targetIds.Contains(item);
            if (need <= 0)
            {
                // A target already in the bags: nothing to do, still reported.
                if (isTarget) decisions.Add(new Decision(item, Name(item, facts), 0, [], 0, [], true, depth[item]));
                continue;
            }
            if (!facts.TryGetValue(item, out var facts_))
            {
                decisions.Add(new Decision(item, $"item {item}", need, [], need, [new Considered(ItemSource.Bags, "nothing is known about this item")], isTarget, depth[item]));
                continue;
            }
            var (from, considered, left) = Decide(facts_, need, isTarget, facts, policy, obtainable, purse, overflow, sent);
            foreach (var p in from.Where(p => p.Source == ItemSource.Craft))
                foreach (var (ing, amount) in facts_.Recipe!.Ingredients)
                    demand[ing] = demand.GetValueOrDefault(ing) + amount * p.Crafts;
            decisions.Add(new Decision(item, facts_.Name, need, from, left, considered, isTarget, depth[item]));
        }
        UseUpOverflow(decisions, facts, policy, purse, overflow);
        return new SourcePlan(decisions);
    }

    /// <summary>A currency the item's exchange takes may be spent on it: exchanges allowed, not tried already, not pinned elsewhere, not declined.</summary>
    private static bool ExchangeAllowed(ItemFacts f, uint currency, PlanPolicy policy) =>
        policy.Order.Contains(ItemSource.Currency) && policy.Declined?.Contains(currency) != true &&
        !(policy.Excluded?.TryGetValue(f.ItemId, out var tried) == true && tried.Contains(ItemSource.Currency)) &&
        !(policy.Pins?.TryGetValue(f.ItemId, out var only) == true && only != ItemSource.Currency);

    /// <summary>
    /// What is left of an overflow after the whole units that fit: smaller than any price, it would still be lost. One unit of the
    /// cheapest item that takes the currency and comes from a gil vendor comes from its exchange instead (one ticket for 1,360 seals
    /// past the cap), while the currency held pays for it.
    /// </summary>
    private static void UseUpOverflow(List<Decision> decisions, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy,
                                      Dictionary<uint, long> purse, Dictionary<uint, long> overflow)
    {
        foreach (var currency in overflow.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToList())
        {
            var best = decisions.Select((d, i) => (d, i, f: facts.GetValueOrDefault(d.ItemId)))
                .Select(x => (x.d, x.i, x.f, e: x.f?.Exchanges?.Where(e => e.Currency == currency).MinBy(e => e.Price)))
                .Where(x => x.e is not null && x.f is not null && ExchangeAllowed(x.f, currency, policy) && purse.GetValueOrDefault(currency) >= x.e.Price &&
                            x.d.From.Any(p => p.Source == ItemSource.Vendor && p.Quantity > 0))
                .OrderBy(x => x.e!.Price).ThenBy(x => x.d.ItemId).FirstOrDefault();
            if (best.e is not { } exchange) continue;
            var from = best.d.From.ToList();
            var vendor = from.First(p => p.Source == ItemSource.Vendor && p.Quantity > 0);
            var at = from.IndexOf(vendor);
            if (vendor.Quantity == 1) from.RemoveAt(at);
            else from[at] = vendor with { Quantity = vendor.Quantity - 1, Gil = vendor.Gil - vendor.Gil / vendor.Quantity };
            var mine = from.FindIndex(p => p.Source == ItemSource.Currency && p.Overflow && p.Currency == currency);
            if (mine >= 0) from[mine] = from[mine] with { Quantity = from[mine].Quantity + 1, Spend = from[mine].Spend + exchange.Price };
            else from.Insert(0, new Portion(ItemSource.Currency, 1, Currency: currency, Spend: exchange.Price, Overflow: true));
            decisions[best.i] = best.d with { From = from };
            purse[currency] -= exchange.Price;
            overflow[currency] = Math.Max(0, overflow[currency] - exchange.Price);
        }
    }

    private static (List<Portion> From, List<Considered> Considered, int Left) Decide(
        ItemFacts f, int need, bool isTarget, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy, Dictionary<uint, string?> obtainable,
        Dictionary<uint, long> purse, Dictionary<uint, long> overflow, HashSet<string> sent)
    {
        var from = new List<Portion>();
        var considered = new List<Considered>();
        var left = need;
        var reserved = policy.Reserved?.Contains(f.ItemId) == true;

        // Stock first: the bags (a target's count in the bags is already netted), the armoury chest and the saddlebag (whole stacks,
        // the ones that cover the most first), then the retainers.
        if (!isTarget && f.InBags > 0)
        {
            if (reserved) considered.Add(new Considered(ItemSource.Bags, "kept: you keep this item for something else"));
            else
            {
                var take = Math.Min(left, f.InBags);
                from.Add(new Portion(ItemSource.Bags, take));
                left -= take;
            }
        }
        foreach (var (source, stacks) in new[] { (ItemSource.Armoury, f.InArmoury), (ItemSource.Saddlebag, f.InSaddlebag) })
        {
            if (left <= 0 || stacks is not { Count: > 0 }) continue;
            if (reserved) { considered.Add(new Considered(source, "kept: you keep this item for something else")); continue; }
            var taken = new List<(string, int)>();
            var units = 0;
            foreach (var (container, quantity) in stacks.OrderByDescending(s => s.Quantity))
            {
                if (units >= left) break;
                taken.Add((container, quantity));
                units += quantity;
            }
            from.Add(new Portion(source, Math.Min(units, left), Places: taken));
            left -= Math.Min(units, left);
        }
        if (left > 0 && f.OnRetainers is { Count: > 0 } stock)
        {
            if (!policy.UseRetainers) considered.Add(new Considered(ItemSource.Retainers, "retainers are not counted (use_retainers off)"));
            else if (reserved) considered.Add(new Considered(ItemSource.Retainers, "kept: you keep this item for something else"));
            else
            {
                var taken = new List<(string, int)>();
                foreach (var (retainer, quantity) in stock.OrderByDescending(s => s.Quantity))
                {
                    if (left <= 0) break;
                    var take = Math.Min(left, quantity);
                    taken.Add((retainer, take));
                    left -= take;
                }
                from.Add(new Portion(ItemSource.Retainers, taken.Sum(t => t.Item2), Places: taken));
            }
        }
        if (left > 0 && f.InFcChest is { Count: > 0 } chest)
        {
            if (!policy.UseFcChest) considered.Add(new Considered(ItemSource.FcChest, "not taking from the company chest this time"));
            else if (reserved) considered.Add(new Considered(ItemSource.FcChest, "kept: you keep this item for something else"));
            else
            {
                var taken = new List<(string, int)>();
                var units = 0;
                foreach (var (container, quantity) in chest.OrderByDescending(s => s.Quantity))
                {
                    if (units >= left) break;
                    taken.Add((container, quantity));
                    units += quantity;
                }
                from.Add(new Portion(ItemSource.FcChest, Math.Min(units, left), Places: taken));
                left -= Math.Min(units, left);
            }
        }

        // What would pass a cap at a later hand-in goes first, before any gil vendor: it would be lost. Whole units that fit in it,
        // within what is needed and held; a rest smaller than any price is used up at the end of the plan (UseUpOverflow).
        if (left > 0 && overflow.Count > 0 && f.Exchanges is { Count: > 0 })
            foreach (var e in f.Exchanges.Where(e => overflow.GetValueOrDefault(e.Currency) > 0 && ExchangeAllowed(f, e.Currency, policy))
                         .OrderByDescending(e => overflow[e.Currency]).ThenBy(e => e.Currency))
            {
                if (left <= 0) break;
                var units = (int)Math.Min(left, Math.Min(overflow[e.Currency], purse.GetValueOrDefault(e.Currency)) / Math.Max(1, e.Price));
                if (units <= 0) continue;
                from.Add(new Portion(ItemSource.Currency, units, Currency: e.Currency, Spend: units * e.Price, Overflow: true));
                purse[e.Currency] -= units * e.Price;
                overflow[e.Currency] = Math.Max(0, overflow[e.Currency] - units * e.Price);
                left -= units;
            }

        foreach (var source in Order(f, left, facts, policy))
        {
            if (left <= 0) break;
            var excluded = policy.Excluded?.TryGetValue(f.ItemId, out var ex) == true && ex.Contains(source);
            if (policy.Pins?.TryGetValue(f.ItemId, out var pin) == true && pin != source)
            {
                considered.Add(new Considered(source, $"pinned to {Words(pin)}"));
                continue;
            }
            if (excluded)
            {
                considered.Add(new Considered(source, "tried already and the item is still missing"));
                continue;
            }
            switch (source)
            {
                case ItemSource.Vendor:
                    if (f.Vendor is not { } price) { considered.Add(new Considered(source, f.VendorBlocked ?? "no gil vendor sells it")); break; }
                    if (policy.MaxUnitPrice is { } cap && price > cap)
                    {
                        considered.Add(new Considered(source, $"{price:N0} gil each, over your cap of {cap:N0}", price * left));
                        break;
                    }
                    from.Add(new Portion(source, left, price * left));
                    left = 0;
                    break;

                case ItemSource.Currency:
                    if (f.Exchanges is not { Count: > 0 } exchanges) break; // nothing to say: most items have none
                    foreach (var e in exchanges.OrderByDescending(e => purse.GetValueOrDefault(e.Currency) / Math.Max(1, e.Price)).ThenBy(e => e.Currency))
                    {
                        if (left <= 0) break;
                        if (policy.Declined?.Contains(e.Currency) == true) { considered.Add(new Considered(source, $"you said no to spending {e.Name}")); continue; }
                        var have = purse.GetValueOrDefault(e.Currency);
                        var afford = (int)Math.Min(left, have / Math.Max(1, e.Price));
                        if (afford <= 0) { considered.Add(new Considered(source, $"{e.Shop}: {e.Price:N0} {e.Name} each, you have {have:N0} left for it")); continue; }
                        from.Add(new Portion(source, afford, Currency: e.Currency, Spend: afford * e.Price));
                        purse[e.Currency] = have - afford * e.Price;
                        left -= afford;
                    }
                    break;

                case ItemSource.Market:
                    if (f.Market is not { } listings) { considered.Add(new Considered(source, f.MarketBlocked ?? "not on the market board")); break; }
                    var (units, gil, why) = Cover(listings, left, policy.MaxUnitPrice);
                    if (units == 0) { considered.Add(new Considered(source, why, gil > 0 ? gil : null)); break; }
                    from.Add(new Portion(source, units, gil));
                    if (units < left) considered.Add(new Considered(source, $"only {units} of {left} {why}"));
                    left -= units;
                    break;

                case ItemSource.Craft:
                    if (f.Recipe is not { } recipe) { considered.Add(new Considered(source, "no recipe makes it")); break; }
                    if (!isTarget && !policy.CraftIntermediates) { considered.Add(new Considered(source, "crafting intermediates is off")); break; }
                    if (recipe.Blocked is { } blocked) { considered.Add(new Considered(source, blocked)); break; }
                    if (recipe.Ingredients.Select(i => (i.Item, Why: Obtainable(i.Item, facts, policy, obtainable, []))).FirstOrDefault(x => x.Why is not null) is
                        { Item: not 0 } lacking)
                    {
                        considered.Add(new Considered(source, $"{Name(lacking.Item, facts)} can't be had: {lacking.Why}"));
                        break;
                    }
                    var crafts = (left + recipe.Yield - 1) / Math.Max(1, recipe.Yield);
                    from.Add(new Portion(source, left, Crafts: crafts));
                    left = 0;
                    break;

                case ItemSource.Venture:
                    if (f.Ventures is not { Count: > 0 } ventures) break;
                    var gone = new List<(string, uint, int)>();
                    var brought = 0;
                    var tokens = 0;
                    foreach (var v in ventures.Where(v => !sent.Contains(v.Retainer)).OrderByDescending(v => v.Quantity))
                    {
                        if (brought >= left) break;
                        if (purse.GetValueOrDefault(VentureToken) < tokens + v.Cost) { considered.Add(new Considered(source, $"not enough venture tokens for {v.Retainer}")); break; }
                        gone.Add((v.Retainer, v.VentureId, v.Quantity));
                        brought += v.Quantity;
                        tokens += v.Cost;
                    }
                    if (gone.Count == 0) { considered.Add(new Considered(source, "no retainer free to go")); break; }
                    foreach (var (r, _, _) in gone) sent.Add(r);
                    purse[VentureToken] -= tokens;
                    from.Add(new Portion(source, Math.Min(brought, left), Currency: VentureToken, Spend: tokens) { Ventures = gone });
                    left -= Math.Min(brought, left);
                    break;

                case ItemSource.Desynth or ItemSource.Reduce:
                    if ((source == ItemSource.Desynth ? f.Desynth : f.Reduce) is not { From.Count: > 0 } d) break;
                    if (d.Blocked is { } off) { considered.Add(new Considered(source, off)); break; }
                    // Random: what each gives isn't known, so up to the limit of what the player owns is used up, and the next pass looks again.
                    var uses = new List<(uint, int)>();
                    var budget = PlanPolicy.UseUpLimit;
                    foreach (var (item, _, owned) in d.From.Where(x => x.Owned > 0 && policy.Reserved?.Contains(x.Item) != true).OrderByDescending(x => x.Owned))
                    {
                        if (budget <= 0) break;
                        var n = Math.Min(budget, owned);
                        uses.Add((item, n));
                        budget -= n;
                    }
                    if (uses.Count == 0)
                    {
                        considered.Add(new Considered(source, $"you own nothing with no other use that {(source == ItemSource.Desynth ? "desynthesizes" : "reduces")} into it"));
                        break;
                    }
                    from.Add(new Portion(source, left, Consumes: uses));
                    left = 0;
                    break;

                case ItemSource.Gather or ItemSource.Fish or ItemSource.Hunt or ItemSource.Duty:
                    var g = source switch { ItemSource.Gather => f.Gather, ItemSource.Fish => f.Fish, ItemSource.Hunt => f.Hunt, _ => f.Duty };
                    if (g is null)
                    {
                        // Most items drop from nothing: only gathering and fishing are worth saying no to.
                        if (source is ItemSource.Gather or ItemSource.Fish) considered.Add(new Considered(source, source == ItemSource.Gather ? "not gathered" : "not fished"));
                        break;
                    }
                    if (g.Blocked is { } no) { considered.Add(new Considered(source, no)); break; }
                    from.Add(new Portion(source, left));
                    left = 0;
                    break;
            }
        }
        return (from, considered, left);
    }

    /// <summary>
    /// The sources to try for what stock doesn't cover: the policy's order, or for "cheapest" vendor, market and crafting by gil, a
    /// currency exchange right after the gil vendor (gil vendors come before currencies), first when no gil vendor
    /// can give it (it costs no gil).
    /// </summary>
    private static IEnumerable<ItemSource> Order(ItemFacts f, int left, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy)
    {
        if (!policy.Cheapest) return policy.Order;
        var priced = new[] { ItemSource.Vendor, ItemSource.Market, ItemSource.Craft }.Where(policy.Order.Contains)
            .Select(s => (Source: s, Gil: Gil(f, s, left, facts, policy, []))).OrderBy(x => x.Gil ?? long.MaxValue).ToList();
        var order = priced.Select(x => x.Source).ToList();
        if (policy.Order.Contains(ItemSource.Currency))
            order.Insert(priced.FindIndex(x => x.Source == ItemSource.Vendor && x.Gil is not null) is var v and >= 0 ? v + 1 : 0, ItemSource.Currency);
        return order.Concat(policy.Order.Where(s => s is not (ItemSource.Vendor or ItemSource.Currency or ItemSource.Market or ItemSource.Craft)));
    }

    /// <summary>
    /// What <paramref name="quantity"/> units cost in gil from a source, for ranking: the vendor's price, the whole listings that cover
    /// them with tax (a stack of 99 for 8 costs the stack), or a craft's ingredients for that many crafts at their cheapest (held or
    /// gathered ones count as no gil). Null when the source can't give them all.
    /// </summary>
    private static long? Gil(ItemFacts f, ItemSource source, int quantity, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy, HashSet<uint> path)
    {
        if (quantity <= 0) return 0;
        switch (source)
        {
            case ItemSource.Vendor:
                return f.Vendor is { } v && (policy.MaxUnitPrice is not { } cap || v <= cap) ? v * quantity : null;
            case ItemSource.Market:
                if (f.Market is not { } listings) return null;
                var (units, gil, _) = Cover(listings, quantity, policy.MaxUnitPrice);
                return units >= quantity ? gil : null;
            case ItemSource.Craft:
                if (f.Recipe is not { Blocked: null } r || !path.Add(f.ItemId)) return null;
                var crafts = (quantity + r.Yield - 1) / Math.Max(1, r.Yield);
                long total = 0;
                foreach (var (ing, amount) in r.Ingredients)
                {
                    var cost = facts.TryGetValue(ing, out var i) ? Cheapest(i, amount * crafts, facts, policy, path) : null;
                    if (cost is null) { path.Remove(f.ItemId); return null; }
                    total += cost.Value;
                }
                path.Remove(f.ItemId);
                return total;
            default:
                return null;
        }
    }

    /// <summary>The least gil for <paramref name="quantity"/> of an ingredient: what is held or gathered costs none, else the cheapest source.</summary>
    private static long? Cheapest(ItemFacts i, int quantity, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy, HashSet<uint> path)
    {
        var rest = Math.Max(0, quantity - i.InBags - i.Stored(policy));
        if (rest == 0 || i.Gather is { Blocked: null } || i.Fish is { Blocked: null } || i.Hunt is { Blocked: null }) return 0;
        return new[] { ItemSource.Vendor, ItemSource.Market, ItemSource.Craft }.Select(s => Gil(i, s, rest, facts, policy, path)).Where(x => x is not null).Min();
    }

    /// <summary>Why an item can't be had at all (no allowed source), or null when it can; for checking a craft's ingredients first.</summary>
    private static string? Obtainable(uint item, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy, Dictionary<uint, string?> known, HashSet<uint> path)
    {
        if (known.TryGetValue(item, out var why)) return why;
        if (!facts.TryGetValue(item, out var f)) return known[item] = "nothing is known about it";
        if (f.InBags > 0 || f.Stored(policy) > 0) return known[item] = null;
        if (!path.Add(item)) return "it takes itself";
        var reasons = new List<string>();
        foreach (var source in policy.Order)
        {
            if (policy.Excluded?.TryGetValue(item, out var ex) == true && ex.Contains(source)) continue;
            if (policy.Pins?.TryGetValue(item, out var pin) == true && pin != source) continue;
            var ok = source switch
            {
                ItemSource.Vendor => f.Vendor is { } v && (policy.MaxUnitPrice is not { } cap || v <= cap),
                ItemSource.Currency => f.Exchanges?.Any(e => policy.Declined?.Contains(e.Currency) != true && e.Held >= e.Price) == true,
                ItemSource.Market => f.Market?.Any(l => l.Quantity > 0 && (policy.MaxUnitPrice is not { } m || l.UnitPrice * Tax <= m)) == true,
                ItemSource.Gather => f.Gather is { Blocked: null },
                ItemSource.Fish => f.Fish is { Blocked: null },
                ItemSource.Hunt => f.Hunt is { Blocked: null },
                ItemSource.Duty => f.Duty is { Blocked: null },
                ItemSource.Desynth => f.Desynth is { Blocked: null } d && d.From.Any(x => x.Owned > 0),
                ItemSource.Reduce => f.Reduce is { Blocked: null } r2 && r2.From.Any(x => x.Owned > 0),
                ItemSource.Venture => f.Ventures is { Count: > 0 },
                ItemSource.Craft => policy.CraftIntermediates && f.Recipe is { Blocked: null } r &&
                                    r.Ingredients.All(i => Obtainable(i.Item, facts, policy, known, path) is null),
                _ => false,
            };
            if (ok) { path.Remove(item); return known[item] = null; }
            if (source == ItemSource.Gather && f.Gather?.Blocked is { } g) reasons.Add(g);
            if (source == ItemSource.Craft && f.Recipe?.Blocked is { } b) reasons.Add(b);
            if (source == ItemSource.Market && f.Market is { Count: > 0 } && policy.MaxUnitPrice is { } over) reasons.Add($"no listing under {over:N0} gil with tax");
        }
        path.Remove(item);
        return known[item] = reasons.Count > 0 ? string.Join("; ", reasons.Distinct()) : "no allowed source";
    }

    /// <summary>
    /// The cheapest whole listings for <paramref name="wanted"/> units with no more than <paramref name="cap"/> gil per unit wanted, tax
    /// included (a big stack for a few is refused, as the market buy does without 'extras'); gil with tax. Why it fell short, for the plan.
    /// </summary>
    public static (int Units, long Gil, string Why) Cover(IReadOnlyList<ListingFacts> listings, int wanted, long? cap)
    {
        var usable = listings.Where(l => l.Quantity > 0 && l.UnitPrice > 0).ToList();
        if (usable.Count == 0) return (0, 0, "nobody sells it on the market board");
        long work = 0;
        var pick = StackCover.Solve(usable.Select(l => (l.Quantity, l.Quantity * l.UnitPrice)).ToList(), wanted,
                                    (units, gil) => cap is not { } c || gil * Tax <= c * units, ref work);
        if (pick.Units == 0)
        {
            var cheapest = usable.OrderBy(l => l.UnitPrice).First();
            var stack = cheapest.Quantity > wanted ? $" as a stack of {cheapest.Quantity}" : "";
            return (0, 0, $"cheapest is {cheapest.UnitPrice:N0} gil each{stack} ({Math.Ceiling(cheapest.UnitPrice * Tax):N0} with tax), over your cap of {cap:N0}");
        }
        var why = pick.Units < wanted ? (cap is { } c2 ? $"are listed under your cap of {c2:N0}" : "are listed") : "";
        return (pick.Units, (long)Math.Ceiling(pick.Gil * Tax), why);
    }

    /// <summary>Longest path from a target to each item through recipes: crafts are ordered deepest first, demand walks shallowest first.</summary>
    private static Dictionary<uint, int> Depths(IEnumerable<uint> targets, IReadOnlyDictionary<uint, ItemFacts> facts)
    {
        var depth = new Dictionary<uint, int>();
        void Visit(uint item, int d, HashSet<uint> path)
        {
            if (depth.TryGetValue(item, out var known) && known >= d) return;
            if (!path.Add(item)) return;
            depth[item] = d;
            if (facts.TryGetValue(item, out var f) && f.Recipe is { } r)
                foreach (var (ing, _) in r.Ingredients) Visit(ing, d + 1, path);
            path.Remove(item);
        }
        foreach (var t in targets) Visit(t, 0, []);
        return depth;
    }

    private static string Name(uint item, IReadOnlyDictionary<uint, ItemFacts> facts) => facts.TryGetValue(item, out var f) ? f.Name : $"item {item}";

    /// <summary>A source in words: "the market board", "a vendor".</summary>
    public static string Words(ItemSource s) => s switch
    {
        ItemSource.Bags => "your bags",
        ItemSource.Armoury => "your armoury chest",
        ItemSource.Saddlebag => "your saddlebag",
        ItemSource.FcChest => "the company chest",
        ItemSource.Retainers => "your retainers",
        ItemSource.Vendor => "a gil vendor",
        ItemSource.Currency => "a currency exchange",
        ItemSource.Market => "the market board",
        ItemSource.Craft => "crafting",
        ItemSource.Gather => "gathering",
        ItemSource.Fish => "fishing",
        ItemSource.Hunt => "hunting",
        ItemSource.Desynth => "desynthesis",
        ItemSource.Reduce => "aetherial reduction",
        ItemSource.Venture => "a retainer's venture",
        _ => "a duty",
    };
}

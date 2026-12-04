using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A listing a market board trip can buy: on a world, from the live board or from Universalis. Bought whole.</summary>
public sealed record TripListing(uint ItemId, uint World, ulong Id, uint UnitPrice, uint Quantity, uint Tax, bool Hq)
{
    public long Cost => (long)UnitPrice * Quantity + Tax;
}

/// <summary>An item of the list: how many are still needed, the most gil to pay per wanted item, and NQ or HQ only (null: either).</summary>
public sealed record TripNeed(uint ItemId, int Wanted, int MaxUnitPrice, bool? Hq);

/// <summary>What one item comes to in a plan: the units it gets (up to the wanted ones) and the gil, tax included.</summary>
public sealed record TripItemOutcome(uint ItemId, int Wanted, int Units, long Gil)
{
    public int Missing => Math.Max(0, Wanted - Units);
}

/// <summary>
/// One way to buy the list: the worlds it visits besides the one the character is on and the base world, the listings it buys, and
/// what each item comes to.
/// </summary>
public sealed record TripOption(IReadOnlyList<uint> ExtraWorlds, IReadOnlyList<TripListing> Buys, IReadOnlyList<TripItemOutcome> Items)
{
    public long Gil => Items.Sum(i => i.Gil);
    public int Missing => Items.Sum(i => i.Missing);
}

/// <summary>
/// Plans buying a list on the market boards of several worlds. The world the character is on and the base world (where the trip ends)
/// are always part of it; other worlds are added only where they are worth the trip.
/// <list type="bullet">
/// <item>Per item, the listings of every world on the trip are pooled and the cheapest whole listings that get the wanted units are
/// taken (<see cref="StackCover"/>): a 3-stack on one world and a 2-stack on another make 5 when that is cheapest.</item>
/// <item>The price limit is per wanted item: no listing above it, and no purchase costing more than the units it gets at the limit,
/// tax included (<see cref="MarketPurchase.TooDear"/>), so a big stack is not bought for a few.</item>
/// <item>More units always beat less gil; then less gil.</item>
/// <item>An extra world is worth it only when, for at least one item, it gets more units, or saves more than the threshold, compared
/// with the same trip without it. Once on the trip, every item is bought wherever is cheapest, however small the saving.</item>
/// </list>
/// The options: no extra world; the best with exactly 1, 2 and 3 extra worlds, every such set judged whole (two worlds that only pay
/// off together are found), cheapest bound first so few are worked out in full; and the cheapest of all: every world that could help,
/// cut down to the ones that are worth it (exact when any saving counts; with a threshold, the world that matters least goes first).
/// Listings that can never be part of a cheapest purchase are dropped first. Worlds already visited and worlds that can't be reached
/// are left out: a trip never goes back.
/// </summary>
public sealed class MarketTrip
{
    /// <summary>Sets up to this many extra worlds are all judged; more worlds only for the cheapest plan of all.</summary>
    public const int ExactWorlds = 3;

    /// <summary>A missing unit outweighs any amount of gil.</summary>
    private const long MissingUnit = 10_000_000_000_000L;

    private readonly double threshold;
    private readonly ItemData[] items;
    private readonly uint[] candidates;
    private readonly Dictionary<uint, int> bit = [];
    private readonly Dictionary<ulong, List<int>> bestOf = [];
    private IReadOnlyList<TripOption>? options;
    private long work;

    /// <summary>Points the item programmes visited, as a measure of the work (tests bound it; time depends on the machine).</summary>
    public long Work => work;

    /// <summary>Sets of worlds worked out in full.</summary>
    public long Sets { get; private set; }

    /// <param name="needs">The items still needed (units still wanted).</param>
    /// <param name="listings">Every listing known: live ones for worlds read on this trip, Universalis' for the others.</param>
    /// <param name="baseWorld">Where the trip ends: always part of it.</param>
    /// <param name="currentWorld">Where the character is: always part of it.</param>
    /// <param name="excluded">Worlds the trip may not go to (already visited, unreachable).</param>
    /// <param name="threshold">The saving an extra world must bring on at least one item, as a fraction (0.05 = 5 %).</param>
    /// <param name="allowed">Only these extra worlds (null: any).</param>
    public MarketTrip(IReadOnlyList<TripNeed> needs, IReadOnlyList<TripListing> listings, uint baseWorld, uint currentWorld, IReadOnlySet<uint> excluded,
                      double threshold, IReadOnlySet<uint>? allowed = null)
    {
        this.threshold = Math.Clamp(threshold, 0, 1);
        var free = new HashSet<uint> { baseWorld, currentWorld };
        var byItem = listings.GroupBy(l => l.ItemId).ToDictionary(g => g.Key, g => g.ToList());
        items = needs.Where(n => n.Wanted > 0)
                     .Select(n => new ItemData(n, byItem.GetValueOrDefault(n.ItemId) ?? [], free, excluded, allowed)).ToArray();
        candidates = items.SelectMany(i => i.Usable).Select(l => l.World).Where(w => !free.Contains(w)).Distinct().OrderBy(w => w).ToArray();
        if (candidates.Length > 64) throw new ArgumentException("At most 64 worlds can be planned over.", nameof(listings));
        for (var i = 0; i < candidates.Length; i++) bit[candidates[i]] = i;
        foreach (var item in items) item.Index(bit);
    }

    /// <summary>The worlds that could be worth a visit (some item has a listing there that a cheapest purchase could use).</summary>
    public IReadOnlyList<uint> Candidates => candidates;

    /// <summary>
    /// The plans to choose from, from fewest extra worlds to most, each cheaper than every plan with fewer: no extra world first, the
    /// cheapest of all last.
    /// </summary>
    public IReadOnlyList<TripOption> Options() => options ??= Search();

    /// <summary>The cheapest plan (the last of <see cref="Options"/>).</summary>
    public TripOption Best() => Options()[^1];

    // ------------------------------------------------------------------ search

    private IReadOnlyList<TripOption> Search()
    {
        var found = new List<(ulong Mask, long Total)> { (0, Total(0, long.MaxValue)) };

        // Exactly 1..3 extra worlds: every set, cheapest bound first; worked out in full until the bound can't beat the best found.
        for (var k = 1; k <= Math.Min(ExactWorlds, candidates.Length); k++)
        {
            var sets = Combinations(candidates.Length, k).Select(m => (Mask: m, Bound: Bound(m))).OrderBy(s => s.Bound).ToList();
            var bestK = long.MaxValue;
            ulong bestMask = 0;
            foreach (var (mask, bound) in sets)
            {
                if (bound >= bestK) break;
                var total = Total(mask, bestK);
                if (total < bestK && Contributions(mask).All(c => c.Value.Pays)) { bestK = total; bestMask = mask; }
            }
            if (bestK != long.MaxValue) found.Add((bestMask, bestK));
        }

        // The cheapest of all: the worlds the best purchase over every world uses, then those not worth it left out, the one whose loss
        // costs least first (worlds no item buys from all at once).
        if (candidates.Length > ExactWorlds)
        {
            var all = candidates.Length == 64 ? ulong.MaxValue : (1UL << candidates.Length) - 1;
            var mask = Used(all);
            while (true)
            {
                var notWorth = Contributions(mask).Where(c => !c.Value.Pays).ToList();
                if (notWorth.Count == 0) break;
                var unused = notWorth.Where(c => !c.Value.Used).Aggregate(0UL, (m, c) => m | (1UL << c.Key));
                mask &= ~(unused != 0 ? unused : 1UL << notWorth.OrderBy(c => c.Value.Loss).First().Key);
            }
            found.Add((mask, Total(mask, long.MaxValue)));
        }

        // From fewest worlds up, each kept only when cheaper than every plan with fewer.
        var shown = new List<TripOption>();
        var cheapest = long.MaxValue;
        foreach (var (mask, total) in found.OrderBy(f => Count(f.Mask)).ThenBy(f => f.Total))
        {
            if (total >= cheapest) continue;
            cheapest = total;
            shown.Add(Build(mask));
        }
        return shown;
    }

    /// <summary>
    /// For each extra world of the set: whether an item's best purchase buys there; whether it pays off (one of those items gets
    /// more units, or saves more than the threshold, than without the world: an item that doesn't buy there gets nothing from it);
    /// and what leaving it out would cost.
    /// </summary>
    private Dictionary<int, (bool Used, bool Pays, long Loss)> Contributions(ulong mask)
    {
        var result = Worlds(mask).ToDictionary(w => w, _ => (Used: false, Pays: false, Loss: 0L));
        foreach (var item in items)
        {
            var best = item.Best(mask, ref work, this);
            foreach (var w in best.Worlds)
            {
                var with = item.Value(mask, ref work);
                var without = item.Value(mask & ~(1UL << w), ref work);
                var pays = with.Units > without.Units || (with.Units == without.Units && without.Gil > 0 && with.Gil < (1 - threshold) * without.Gil);
                var r = result[w];
                result[w] = (true, r.Pays || pays, r.Loss + without.Value - with.Value);
            }
        }
        return result;
    }

    /// <summary>The worlds the best purchase over the set uses.</summary>
    private ulong Used(ulong mask)
    {
        ulong used = 0;
        foreach (var item in items)
            foreach (var w in item.Best(mask, ref work, this).Worlds) used |= 1UL << w;
        return used;
    }

    /// <summary>What the set comes to; <see cref="long.MaxValue"/> as soon as it can't come below <paramref name="cutoff"/> (the items not yet worked out at their bound).</summary>
    private long Total(ulong mask, long cutoff)
    {
        Sets++;
        long rest = 0;
        if (cutoff != long.MaxValue)
            foreach (var item in items) rest += item.Bound(mask);
        long sum = 0;
        foreach (var item in items)
        {
            if (cutoff != long.MaxValue) rest -= item.Bound(mask);
            sum += item.Value(mask, ref work).Value;
            if (cutoff != long.MaxValue && sum + rest >= cutoff) return long.MaxValue;
        }
        return sum;
    }

    /// <summary>No plan over the set is worth less: per item, listings taken fractionally, cheapest gil per unit first.</summary>
    private long Bound(ulong mask)
    {
        long sum = 0;
        foreach (var item in items) sum += item.Bound(mask);
        return sum;
    }

    private static IEnumerable<int> Worlds(ulong mask)
    {
        for (var w = 0; w < 64; w++)
            if ((mask & (1UL << w)) != 0) yield return w;
    }

    private static int Count(ulong mask) => System.Numerics.BitOperations.PopCount(mask);

    private static IEnumerable<ulong> Combinations(int n, int k)
    {
        var pick = Enumerable.Range(0, k).ToArray();
        while (true)
        {
            ulong mask = 0;
            foreach (var p in pick) mask |= 1UL << p;
            yield return mask;
            var i = k - 1;
            while (i >= 0 && pick[i] == n - k + i) i--;
            if (i < 0) yield break;
            pick[i]++;
            for (var j = i + 1; j < k; j++) pick[j] = pick[j - 1] + 1;
        }
    }

    private TripOption Build(ulong mask)
    {
        var buys = new List<TripListing>();
        var outcomes = new List<TripItemOutcome>();
        foreach (var item in items)
        {
            var best = item.Best(mask, ref work, this);
            buys.AddRange(best.Buys);
            outcomes.Add(new TripItemOutcome(item.Need.ItemId, item.Need.Wanted, best.Units, best.Gil));
        }
        return new TripOption(Worlds(mask).Select(w => candidates[w]).OrderBy(w => w).ToList(), buys, outcomes);
    }

    // ------------------------------------------------------------------ per item

    /// <summary>An item's best purchase over a set of worlds: the pick, the listings it buys, the candidate worlds it buys on.</summary>
    private sealed record ItemBest(List<TripListing> Buys, int Units, long Gil, HashSet<int> Worlds, long Value);

    /// <summary>An item's best units and gil over a set of worlds (no listings: cheap to work out and keep).</summary>
    private readonly record struct ItemValue(int Units, long Gil, long Value);

    private sealed class ItemData
    {
        public ItemData(TripNeed need, List<TripListing> listings, IReadOnlySet<uint> free, IReadOnlySet<uint> excluded, IReadOnlySet<uint>? allowed)
        {
            Need = need;
            this.free = free;
            var limit = MarketPurchase.WithTax((long)need.Wanted * need.MaxUnitPrice);
            // Above the price limit, alone dearer than the wanted units at the limit, or on a world the trip can't go to: never bought.
            var usable = listings.Where(l => l.Quantity > 0 && l.UnitPrice <= need.MaxUnitPrice && (need.Hq is null || l.Hq == need.Hq) && l.Cost <= limit &&
                                             (free.Contains(l.World) || (!excluded.Contains(l.World) && (allowed is null || allowed.Contains(l.World)))))
                                 .ToList();
            usable = Undominated(usable, free, need.Wanted);
            // When the free worlds already get every unit, no plan costs more than they do: a listing that, with the rest taken as
            // cheaply as fractions allow, would cost more is never part of it.
            var start = usable.Where(l => free.Contains(l.World)).ToList();
            long ignored = 0;
            var startPick = StackCover.Solve(start.Select(l => ((long)l.Quantity, l.Cost)).ToList(), need.Wanted, Allowed, ref ignored);
            usable = usable.OrderBy(l => StackCover.Key(l.Quantity, l.Cost, need.Wanted)).ToList();
            if (startPick.Units >= need.Wanted)
                usable = usable.Where(l => free.Contains(l.World) || l.Cost + Fraction(usable, l, need.Wanted - Counted(l)) <= startPick.Gil).ToList();
            Usable = usable;
        }

        private readonly IReadOnlySet<uint> free;
        private readonly Dictionary<ulong, ItemBest> cache = [];
        private readonly Dictionary<ulong, ItemValue> values = [];
        private int[] bits = [];
        private ulong worldsMask;

        public TripNeed Need { get; }

        /// <summary>The listings that can matter, cheapest gil per counted unit first.</summary>
        public List<TripListing> Usable { get; }

        /// <summary>The units of a listing that count: no more than wanted.</summary>
        private long Counted(TripListing l) => Math.Min(Need.Wanted, (long)l.Quantity);

        /// <summary>A purchase may cost at most the units it gets at the price limit, tax included.</summary>
        public bool Allowed(int units, long gil) => gil <= MarketPurchase.WithTax((long)Math.Min(units, Need.Wanted) * Need.MaxUnitPrice);

        private long[] counted = [];

        /// <summary>Notes each listing's candidate bit (-1 on a free world).</summary>
        public void Index(Dictionary<uint, int> bit)
        {
            counted = Usable.Select(Counted).ToArray();
            bits = Usable.Select(l => free.Contains(l.World) ? -1 : bit[l.World]).ToArray();
            worldsMask = bits.Where(b => b >= 0).Aggregate(0UL, (m, b) => m | (1UL << b));
        }

        private bool In(int i, ulong mask) => bits[i] < 0 || (mask & (1UL << bits[i])) != 0;

        /// <summary>Whether the item has listings on candidate world <paramref name="w"/>.</summary>
        public bool Uses(int w) => (worldsMask & (1UL << w)) != 0;

        /// <summary>The exact best units and gil over the free worlds and the set; worked out once per set of this item's worlds.</summary>
        public ItemValue Value(ulong mask, ref long work)
        {
            var key = mask & worldsMask;
            if (values.TryGetValue(key, out var known)) return known;
            var n = Pool(key);
            var (units, gil) = StackCover.ValueSorted(poolQ, poolC, n, Need.Wanted, Allowed, ref work);
            return values[key] = new ItemValue(units, gil, MissingUnit * (Need.Wanted - units) + gil);
        }

        /// <summary>The exact best purchase over the free worlds and the set, with its listings; worked out once per set of this item's worlds.</summary>
        public ItemBest Best(ulong mask, ref long work, MarketTrip trip)
        {
            var key = mask & worldsMask;
            if (cache.TryGetValue(key, out var known)) return known;
            var n = Pool(key);
            var (picked, units, gil) = StackCover.SolveSorted(poolQ, poolC, n, Need.Wanted, Allowed, ref work);
            var chosen = picked.Select(i => Usable[poolAt[i]]).ToList();
            var worlds = chosen.Where(l => !free.Contains(l.World)).Select(l => trip.bit[l.World]).ToHashSet();
            var best = new ItemBest(chosen, units, gil, worlds, MissingUnit * (Need.Wanted - units) + gil);
            cache[key] = best;
            values.TryAdd(key, new ItemValue(units, gil, best.Value));
            return best;
        }

        private long[] poolQ = [], poolC = [];
        private int[] poolAt = [];

        /// <summary>Fills the pool arrays with the listings on the free worlds and the set, in their sorted order; returns how many.</summary>
        private int Pool(ulong key)
        {
            if (poolQ.Length < Usable.Count) { poolQ = new long[Usable.Count]; poolC = new long[Usable.Count]; poolAt = new int[Usable.Count]; }
            var n = 0;
            for (var i = 0; i < Usable.Count; i++)
            {
                if (!In(i, key)) continue;
                poolQ[n] = counted[i];
                poolC[n] = Usable[i].Cost;
                poolAt[n] = i;
                n++;
            }
            return n;
        }

        /// <summary>
        /// No purchase over the set is worth less: listings taken fractionally, cheapest gil per unit first. Whole listings and the
        /// price limit can only get fewer units or cost more.
        /// </summary>
        public long Bound(ulong mask)
        {
            var left = (long)Need.Wanted;
            double gil = 0;
            for (var i = 0; i < Usable.Count && left > 0; i++)
            {
                if (!In(i, mask)) continue;
                var l = Usable[i];
                var take = Math.Min(left, Counted(l));
                gil += (double)l.Cost * take / Counted(l);
                left -= take;
            }
            return MissingUnit * left + (long)Math.Floor(gil);
        }

        /// <summary>
        /// Leaves out a listing when enough kept others that are always there with it (same world, or a free one) give at least as many
        /// of the wanted units for no more gil: a cheapest purchase that uses it can use one of those instead, and when it uses all of
        /// them they already get every wanted unit. Listings are taken strongest first (cost, then units, free worlds, id), so every
        /// listing that dominates another comes before it and only kept ones are counted.
        /// </summary>
        private static List<TripListing> Undominated(List<TripListing> usable, IReadOnlySet<uint> free, int wanted)
        {
            long Units(TripListing l) => Math.Min(wanted, (long)l.Quantity);
            var ordered = usable.OrderBy(l => l.Cost).ThenByDescending(Units).ThenBy(l => free.Contains(l.World) ? 0 : 1).ThenBy(l => l.World).ThenBy(l => l.Id).ToList();
            var kept = new List<TripListing>(usable.Count);
            foreach (var b in ordered)
            {
                var q = Units(b);
                var needed = (wanted + q - 1) / q;
                var dominators = 0L;
                foreach (var a in kept)
                    if ((a.World == b.World || free.Contains(a.World)) && Units(a) >= q && ++dominators >= needed) break;
                if (dominators < needed) kept.Add(b);
            }
            return kept;
        }

        /// <summary>The least gil <paramref name="units"/> more could cost from the other listings (sorted cheapest per counted unit), taken fractionally.</summary>
        private long Fraction(List<TripListing> sorted, TripListing except, long units)
        {
            double gil = 0;
            foreach (var l in sorted)
            {
                if (units <= 0) break;
                if (ReferenceEquals(l, except)) continue;
                var take = Math.Min(units, Counted(l));
                gil += (double)l.Cost * take / Counted(l);
                units -= take;
            }
            return units > 0 ? long.MaxValue / 4 : (long)Math.Floor(gil);
        }
    }
}

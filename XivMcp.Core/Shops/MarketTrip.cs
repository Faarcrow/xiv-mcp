using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A listing a market board trip can buy: on a world, from the live board or from Universalis. Bought whole.</summary>
public sealed record TripListing(uint ItemId, uint World, ulong Id, uint UnitPrice, uint Quantity, uint Tax, bool Hq)
{
    public long Cost => (long)UnitPrice * Quantity + Tax;
}

/// <summary>
/// An item of the list: how many are still needed, the most gil to pay per wanted item, and NQ or HQ only (null: either). With
/// <paramref name="Extras"/> the limit is per item bought instead, so a listing bigger than needed may be bought whole (the spares stay).
/// </summary>
public sealed record TripNeed(uint ItemId, int Wanted, int MaxUnitPrice, bool? Hq, bool Extras = false);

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
/// are always part of it; every other world visited costs <c>worldCost</c> gil, the player's "travel when it saves more than" amount.
/// <list type="bullet">
/// <item>Per item, the listings of every world on the trip are pooled and the cheapest whole listings that get the wanted units are
/// taken (<see cref="StackCover"/>): a 3-stack on one world and a 2-stack on another make 5 when that is cheapest.</item>
/// <item>The price limit is per wanted item: no listing above it, and no purchase costing more than the units it gets at the limit,
/// tax included (<see cref="MarketPurchase.TooDear"/>), so a big stack is not bought for a few.</item>
/// <item>A plan is judged by its missing units first, then by its gil plus the world cost for each extra world: an extra world is worth
/// it when it gets more units, or saves more than the world cost over the whole list. Once on the trip, every item is bought wherever
/// is cheapest, however small the saving.</item>
/// </list>
/// This is the internet shopping optimization problem (Błażewicz et al. 2010) with a fixed cost per shop. The options: no extra world,
/// the best with exactly 1, 2 and 3 extra worlds (every set judged, cheapest estimate first), and the best plan of all (branch and
/// bound over the worlds: a branch is bounded by the exact purchase with every undecided world on the trip, since more worlds never
/// cost more, plus the cost of the worlds already in). Each is shown when it beats every plan with fewer worlds, so every extra world
/// in a shown plan pays its cost. Worlds already visited and worlds that can't be reached are left out: a trip never goes back.
/// </summary>
public sealed class MarketTrip
{
    /// <summary>The options list the best plan for each number of extra worlds up to this, then the best of all.</summary>
    public const int ExactWorlds = 3;

    /// <summary>
    /// The work (<see cref="Work"/>) the search may do before it settles for the best plans found: about a second on a desktop
    /// (measured 2026-12-04: Europe's 16 worlds with 20 items, crystals included, need 10 to 20 million at most). Every step counts,
    /// cached ones included, so the budget holds for the time, not only for the stack programmes.
    /// </summary>
    public const long Budget = 35_000_000;

    private readonly long budget;

    /// <summary>False when the search reached <see cref="Budget"/>: the plans are the best found, not proven best.</summary>
    public bool Exact { get; private set; } = true;

    private bool OverBudget()
    {
        if (work <= budget) return false;
        Exact = false;
        return true;
    }

    private readonly long worldCost;
    private readonly ItemData[] items;
    private readonly uint[] candidates;
    private readonly Dictionary<uint, int> bit = [];
    private readonly Dictionary<ulong, Score> totals = [];
    private Score[] best = [];
    private ulong[] bestMask = [];
    private int[] order = [];
    private ulong[] rest = [];
    private (Score Worth, int Size, ulong Set) top;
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
    /// <param name="worldCost">What an extra world must save, in gil over the whole list, to be worth the trip (0: any saving).</param>
    /// <param name="allowed">Only these extra worlds (null: any).</param>
    /// <param name="budget">The work the search may do (<see cref="Budget"/>; tests use less).</param>
    public MarketTrip(IReadOnlyList<TripNeed> needs, IReadOnlyList<TripListing> listings, uint baseWorld, uint currentWorld, IReadOnlySet<uint> excluded,
                      long worldCost, IReadOnlySet<uint>? allowed = null, long budget = Budget)
    {
        this.worldCost = Math.Max(0, worldCost);
        this.budget = budget;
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
    /// The plans to choose from, from fewest extra worlds to most: the best with none, 1, 2 and 3 extra worlds and the best of all, each
    /// when it beats every plan before it (missing units first, then gil plus the world cost per extra world). The last is the best.
    /// </summary>
    public IReadOnlyList<TripOption> Options() => options ??= Search();

    /// <summary>The best plan (the last of <see cref="Options"/>).</summary>
    public TripOption Best() => Options()[^1];

    // ------------------------------------------------------------------ search

    /// <summary>A plan's worth: missing units first (any of them outweighs any gil), then gil.</summary>
    private readonly record struct Score(long Missing, long Gil) : IComparable<Score>
    {
        public static readonly Score Max = new(long.MaxValue, long.MaxValue);
        public int CompareTo(Score other) => Missing != other.Missing ? Missing.CompareTo(other.Missing) : Gil.CompareTo(other.Gil);
        public static bool operator <(Score a, Score b) => a.CompareTo(b) < 0;
        public static bool operator >(Score a, Score b) => a.CompareTo(b) > 0;
        public Score Plus(long gil) => this == Max ? Max : this with { Gil = Gil + gil };
    }

    private IReadOnlyList<TripOption> Search()
    {
        var m = candidates.Length;
        best = Enumerable.Repeat(Score.Max, m + 1).ToArray();
        bestMask = new ulong[m + 1];
        top = (Score.Max, int.MaxValue, 0);
        Offer(0);
        Exactly(1);

        // The best plan of all first, as it is the one a standing approval takes: the worlds the best purchase over all of them
        // uses, less those that don't pay their cost, the one whose loss costs least first. Not stopped by the budget: it is what
        // makes every world of that plan pay.
        for (var k = 0; k <= Math.Min(1, m); k++)
            if (best[k] != Score.Max) Consider(bestMask[k]);
        if (m > 1)
        {
            var used = Used(m == 64 ? ulong.MaxValue : (1UL << m) - 1);
            while (true)
            {
                Consider(used);
                var drop = Worlds(used).Select(w => used & ~(1UL << w)).Where(s => !(Worth(used) < Worth(s))).OrderBy(s => Worth(s)).Cast<ulong?>().FirstOrDefault();
                if (drop is not { } smaller) break;
                used = smaller;
            }
        }

        // 2 and 3 extra worlds.
        for (var k = 2; k <= Math.Min(ExactWorlds, m); k++) Exactly(k);
        for (var k = 2; k <= Math.Min(ExactWorlds, m); k++)
            if (best[k] != Score.Max) Consider(bestMask[k]);

        if (m > ExactWorlds)
        {
            // Worlds added while one pays its cost, then the search, most helpful world alone first.
            var greedy = 0UL;
            while (!OverBudget())
            {
                var pick = -1;
                var pickWorth = Worth(greedy);
                for (var c = 0; c < m; c++)
                    if ((greedy & (1UL << c)) == 0 && Worth(greedy | (1UL << c)) is var w && w < pickWorth) { pick = c; pickWorth = w; }
                if (pick < 0) break;
                greedy |= 1UL << pick;
            }
            Consider(greedy);
            order = Enumerable.Range(0, m).OrderBy(c => Total(1UL << c)).ThenBy(c => candidates[c]).ToArray();
            rest = new ulong[m + 1];
            for (var i = m - 1; i >= 0; i--) rest[i] = rest[i + 1] | (1UL << order[i]);
            BestOfAll(0, 0);
            // Stopped by the budget, the best plan found may hold a world that doesn't pay its cost: left out, so it does.
            var tidy = top.Set;
            while (Worlds(tidy).Select(w => tidy & ~(1UL << w)).Where(s => !(Worth(tidy) < Worth(s))).OrderBy(s => Worth(s)).Cast<ulong?>().FirstOrDefault() is { } fewerWorlds)
                tidy = fewerWorlds;
            Consider(tidy);
        }

        var plans = Enumerable.Range(0, Math.Min(ExactWorlds, m) + 1).Where(k => best[k] != Score.Max).Select(k => (Size: k, Set: bestMask[k], Worth: Worth(k))).ToList();
        if (top.Size > ExactWorlds && top.Size != int.MaxValue) plans.Add((top.Size, top.Set, top.Worth));
        var shown = new List<TripOption>();
        var bestSoFar = Score.Max;
        foreach (var plan in plans.OrderBy(p => p.Size))
        {
            if (!(plan.Worth < bestSoFar)) continue;
            bestSoFar = plan.Worth;
            shown.Add(Build(plan.Set));
        }
        return shown;
    }

    /// <summary>The best set of exactly <paramref name="k"/> extra worlds: every set, cheapest estimate first, until none left could be shown.</summary>
    private void Exactly(int k)
    {
        if (k > candidates.Length) return;
        var fewer = Fewer(k);
        foreach (var (set, estimate) in Combinations(candidates.Length, k).Select(s => (s, Estimate(s))).OrderBy(s => s.Item2).ToList())
        {
            if (!(estimate < best[k]) || !(estimate.Plus(worldCost * k) < fewer) || OverBudget()) break;
            Offer(set);
        }
    }

    /// <summary>A set's missing units, then its gil plus the world cost for each of its worlds.</summary>
    private Score Worth(ulong set) => Total(set).Plus(worldCost * System.Numerics.BitOperations.PopCount(set));

    /// <summary>The best plan with exactly <paramref name="k"/> extra worlds found so far, with their cost.</summary>
    private Score Worth(int k) => best[k].Plus(worldCost * k);

    /// <summary>The best of the plans with fewer than <paramref name="k"/> extra worlds.</summary>
    private Score Fewer(int k)
    {
        var fewer = Score.Max;
        for (var j = 0; j < k; j++) if (Worth(j) < fewer) fewer = Worth(j);
        return fewer;
    }

    /// <summary>Branch and bound for the best plan of all: with the world <c>order[i]</c>, then without it.</summary>
    private void BestOfAll(int i, ulong set)
    {
        if (i == candidates.Length || OverBudget()) return;
        var bound = Total(set | rest[i]).Plus(worldCost * System.Numerics.BitOperations.PopCount(set));
        if (!(bound < top.Worth)) return;
        var with = set | (1UL << order[i]);
        Consider(with);
        BestOfAll(i + 1, with);
        BestOfAll(i + 1, set);
    }

    /// <summary>Keeps the set as the best of all when it is worth less, or as much with fewer worlds.</summary>
    /// <summary>
    /// Keeps the set as the best of all when it is worth less, or as much with fewer worlds; with up to <see cref="ExactWorlds"/>
    /// worlds also as the best of its size, so it is shown when the budget stopped the search for that size.
    /// </summary>
    private void Consider(ulong set)
    {
        var worth = Worth(set);
        var size = System.Numerics.BitOperations.PopCount(set);
        if (worth < top.Worth || (worth == top.Worth && size < top.Size)) top = (worth, size, set);
        if (size <= ExactWorlds) Offer(set);
    }

    private void Offer(ulong set)
    {
        var k = System.Numerics.BitOperations.PopCount(set);
        var t = Total(set);
        if (!(t < best[k])) return;
        best[k] = t;
        bestMask[k] = set;
    }

    /// <summary>The extra worlds the best purchase over the set buys on.</summary>
    private ulong Used(ulong set)
    {
        var used = 0UL;
        foreach (var item in items)
            foreach (var l in item.Best(set, ref work).Buys)
                if (bit.TryGetValue(l.World, out var b)) used |= 1UL << b;
        return used;
    }

    /// <summary>No plan over the set is worth less: per item, listings taken fractionally, cheapest gil per unit first.</summary>
    private Score Estimate(ulong set)
    {
        long missing = 0, gil = 0;
        foreach (var item in items)
        {
            var (left, g) = item.Fractional(set);
            missing += left;
            gil += g;
        }
        return new Score(missing, gil);
    }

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

    /// <summary>What the best purchase over the free worlds and the set comes to: missing units and gil.</summary>
    private Score Total(ulong set)
    {
        work++;
        if (totals.TryGetValue(set, out var known)) return known;
        Sets++;
        long missing = 0, gil = 0;
        foreach (var item in items)
        {
            var (units, g) = item.Value(set, ref work);
            missing += item.Need.Wanted - units;
            gil += g;
        }
        return totals[set] = new Score(missing, gil);
    }

    private static IEnumerable<int> Worlds(ulong mask)
    {
        for (var w = 0; w < 64; w++)
            if ((mask & (1UL << w)) != 0) yield return w;
    }

    private TripOption Build(ulong mask)
    {
        var buys = new List<TripListing>();
        var outcomes = new List<TripItemOutcome>();
        foreach (var item in items)
        {
            var best = item.Best(mask, ref work);
            buys.AddRange(best.Buys);
            outcomes.Add(new TripItemOutcome(item.Need.ItemId, item.Need.Wanted, best.Units, best.Gil));
        }
        return new TripOption(Worlds(mask).Select(w => candidates[w]).OrderBy(w => w).ToList(), buys, outcomes);
    }

    // ------------------------------------------------------------------ per item

    /// <summary>An item's best purchase over a set of worlds: the listings it buys, the units it gets and their gil.</summary>
    private sealed record ItemBest(List<TripListing> Buys, int Units, long Gil);

    private sealed class ItemData
    {
        public ItemData(TripNeed need, List<TripListing> listings, IReadOnlySet<uint> free, IReadOnlySet<uint> excluded, IReadOnlySet<uint>? allowed)
        {
            Need = need;
            this.free = free;
            var limit = need.Extras ? long.MaxValue : MarketPurchase.WithTax((long)need.Wanted * need.MaxUnitPrice);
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
        private readonly Dictionary<ulong, (int Units, long Gil)> values = [];
        private int[] bits = [];
        private ulong worldsMask;

        public TripNeed Need { get; }

        /// <summary>The listings that can matter, cheapest gil per counted unit first.</summary>
        public List<TripListing> Usable { get; }

        /// <summary>The units of a listing that count: no more than wanted.</summary>
        private long Counted(TripListing l) => Math.Min(Need.Wanted, (long)l.Quantity);

        /// <summary>
        /// A purchase may cost at most the units it gets at the price limit, tax included; with extras every listing is under the limit
        /// per unit already, so any purchase of them is.
        /// </summary>
        public bool Allowed(int units, long gil) => Need.Extras || gil <= MarketPurchase.WithTax((long)Math.Min(units, Need.Wanted) * Need.MaxUnitPrice);

        private long[] counted = [];

        /// <summary>Notes each listing's candidate bit (-1 on a free world).</summary>
        public void Index(Dictionary<uint, int> bit)
        {
            counted = Usable.Select(Counted).ToArray();
            bits = Usable.Select(l => free.Contains(l.World) ? -1 : bit[l.World]).ToArray();
            worldsMask = bits.Where(b => b >= 0).Aggregate(0UL, (m, b) => m | (1UL << b));
        }

        private bool In(int i, ulong mask) => bits[i] < 0 || (mask & (1UL << bits[i])) != 0;

        /// <summary>The exact best units and gil over the free worlds and the set; worked out once per set of this item's worlds.</summary>
        public (int Units, long Gil) Value(ulong mask, ref long work)
        {
            var key = mask & worldsMask;
            work++;
            if (values.TryGetValue(key, out var known)) return known;
            var n = Pool(key);
            work += Usable.Count;
            return values[key] = StackCover.ValueSorted(poolQ, poolC, n, Need.Wanted, Allowed, ref work);
        }

        /// <summary>The exact best purchase over the free worlds and the set, with its listings; worked out once per set of this item's worlds.</summary>
        public ItemBest Best(ulong mask, ref long work)
        {
            var key = mask & worldsMask;
            if (cache.TryGetValue(key, out var known)) return known;
            var n = Pool(key);
            var (picked, units, gil) = StackCover.SolveSorted(poolQ, poolC, n, Need.Wanted, Allowed, ref work);
            var best = new ItemBest(picked.Select(i => Usable[poolAt[i]]).ToList(), units, gil);
            cache[key] = best;
            values.TryAdd(key, (units, gil));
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
        /// Less than any purchase over the set: the wanted units still missing and the gil, with listings taken fractionally, cheapest
        /// gil per counted unit first. Whole listings and the price limit can only get fewer units or cost more.
        /// </summary>
        public (long Missing, long Gil) Fractional(ulong mask)
        {
            var left = (long)Need.Wanted;
            double gil = 0;
            for (var i = 0; i < Usable.Count && left > 0; i++)
            {
                if (!In(i, mask)) continue;
                var take = Math.Min(left, counted[i]);
                gil += (double)Usable[i].Cost * take / counted[i];
                left -= take;
            }
            return (left, (long)Math.Floor(gil));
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

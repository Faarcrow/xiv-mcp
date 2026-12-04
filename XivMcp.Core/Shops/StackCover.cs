using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>What <see cref="StackCover.Solve"/> picked: the listings (indexes), the units they get (up to the wanted ones) and their gil.</summary>
public sealed record StackPick(IReadOnlyList<int> Listings, int Units, long Gil);

/// <summary>
/// The cheapest whole listings for a wanted quantity. Exact: a dynamic programme over (units, gil) points, units counted up to the
/// wanted ones (a surplus counts for nothing), keeping only points no other beats on both. Listings are taken cheapest gil per counted
/// unit first, and a point is dropped once even the cheapest fractions of the listings still to come could not finish it for less than
/// a purchase quick rules already found (<see cref="Upper"/>); listings that could not be part of such a purchase are left out before.
/// This keeps the points few, so large quantities (9,999 crystals) stay fast.
/// <para>A filter <c>allowed(units, gil)</c> says which picks may be bought; it must accept any pick with as many or more units for
/// less gil than one it accepts (a price limit per unit does), and nothing bought. The pick is the one with the most units it accepts,
/// then the least gil.</para>
/// </summary>
public static class StackCover
{
    /// <summary>The pick, with the listings it takes (indexes into <paramref name="listings"/>).</summary>
    /// <param name="work">Points visited, added to (for measuring).</param>
    public static StackPick Solve(IReadOnlyList<(long Quantity, long Cost)> listings, int wanted, Func<int, long, bool> allowed, ref long work)
    {
        var (order, q, c) = Sorted(listings, wanted);
        var (picked, units, gil) = SolveSorted(q, c, q.Length, wanted, allowed, ref work);
        return new StackPick(picked.Select(i => order[i]).OrderBy(i => i).ToList(), units, gil);
    }

    /// <summary>The listings that get at least <paramref name="wanted"/> for the least gil, or all of them when fewer are listed (as indexes).</summary>
    public static List<int> Choose(IReadOnlyList<(long Quantity, long Cost)> listings, int wanted, Func<int, long, bool> allowed)
    {
        long work = 0;
        return [.. Solve(listings, wanted, allowed, ref work).Listings];
    }

    /// <summary>
    /// <see cref="Solve"/> without which listings: only the units and gil, worked out on plain arrays (no allocation per point), for
    /// searches that judge many sets of listings.
    /// </summary>
    public static (int Units, long Gil) Value(IReadOnlyList<(long Quantity, long Cost)> listings, int wanted, Func<int, long, bool> allowed, ref long work)
    {
        var (_, q, c) = Sorted(listings, wanted);
        return ValueSorted(q, c, q.Length, wanted, allowed, ref work);
    }

    /// <summary>
    /// The units of a listing that count (no more than wanted), the key listings are sorted by (gil per counted unit, cheapest first).
    /// Fractions of listings taken in this order are a true lower bound of what the remaining units cost.
    /// </summary>
    public static double Key(long quantity, long cost, int wanted) => (double)cost / Math.Min(wanted, quantity);

    private static (int[] Order, long[] Q, long[] C) Sorted(IReadOnlyList<(long Quantity, long Cost)> listings, int wanted)
    {
        var order = Enumerable.Range(0, listings.Count).Where(i => listings[i].Quantity > 0).ToArray();
        var keys = order.Select(i => Key(listings[i].Quantity, listings[i].Cost, wanted)).ToArray();
        Array.Sort(keys, order);
        return (order, order.Select(i => Math.Min(wanted, listings[i].Quantity)).ToArray(), order.Select(i => listings[i].Cost).ToArray());
    }

    /// <summary>
    /// <see cref="ValueSorted"/> with the listings it takes. The first <paramref name="n"/> entries of <paramref name="q"/> (counted
    /// units) and <paramref name="c"/> (gil) are listings sorted by <see cref="Key"/>; indexes returned are into them.
    /// </summary>
    public static (List<int> Picked, int Units, long Gil) SolveSorted(long[] q, long[] c, int n, int wanted, Func<int, long, bool> allowed, ref long work)
    {
        if (wanted <= 0 || n == 0) return ([], 0, 0);
        var (sumQ, sumC) = Sums(q, c, n);
        if (sumQ <= wanted && allowed((int)sumQ, sumC)) return (Enumerable.Range(0, n).ToList(), (int)sumQ, sumC);
        if (sumQ >= wanted)
        {
            var upper = Upper(q, c, n, wanted, ref work);
            var keep = Prune(q, c, n, wanted, upper);
            var pq = keep.Select(i => q[i]).ToArray();
            var pc = keep.Select(i => c[i]).ToArray();
            if (Run(pq, pc, wanted, upper, ref work) is { } r && r.Units >= wanted && allowed(r.Units, r.Gil))
                return (Path(r).Select(i => keep[i]).ToList(), r.Units, r.Gil);
        }
        var all = Run(q[..n], c[..n], wanted, null, ref work, allowed)!;
        return (Path(all), all.Units, all.Gil);
    }

    /// <summary>The most units <paramref name="allowed"/> accepts, then the least gil, from listings sorted by <see cref="Key"/> (see <see cref="SolveSorted"/>).</summary>
    public static (int Units, long Gil) ValueSorted(long[] q, long[] c, int n, int wanted, Func<int, long, bool> allowed, ref long work)
    {
        if (wanted <= 0 || n == 0) return (0, 0);
        var (sumQ, sumC) = Sums(q, c, n);
        if (sumQ <= wanted && allowed((int)sumQ, sumC)) return ((int)sumQ, sumC);
        if (sumQ >= wanted)
        {
            var upper = Upper(q, c, n, wanted, ref work);
            var keep = Prune(q, c, n, wanted, upper);
            var pq = new long[keep.Count];
            var pc = new long[keep.Count];
            for (var i = 0; i < keep.Count; i++) { pq[i] = q[keep[i]]; pc[i] = c[keep[i]]; }
            if (Fast(pq, pc, pq.Length, wanted, upper, null, ref work) is { } r && r.Units >= wanted && allowed(r.Units, r.Gil)) return r;
        }
        return Fast(q, c, n, wanted, null, allowed, ref work) ?? (0, 0);
    }

    private static (long Q, long C) Sums(long[] q, long[] c, int n)
    {
        long sq = 0, sc = 0;
        for (var i = 0; i < n; i++) { sq += q[i]; sc += c[i]; }
        return (sq, sc);
    }

    /// <summary>
    /// A purchase that gets every unit, as cheap as quick rules find (no pick needs to cost more): the cheapest gil per unit first,
    /// either up to the last few units and then the cheapest single listing that covers those, or until covered with the listings no
    /// longer needed dropped again, dearest per unit first. When the list is long, also the best purchase that keeps the cheapest
    /// listings well before that point and works out the rest exactly among the few around it (the "core": where cheapest purchases
    /// usually differ from taking listings in order). Many listings at nearly the same gil per unit (crystals) leave a lot of room
    /// between the quick rules and the best purchase, and the core closes most of it.
    /// </summary>
    private static long Upper(long[] q, long[] c, int n, int wanted, ref long work, bool core = true)
    {
        long got = 0, gil = 0;
        var k = 0;
        for (; k < n && got + q[k] < wanted; k++) { got += q[k]; gil += c[k]; }
        var rest = wanted - got;
        var finish = long.MaxValue;
        for (var j = k; j < n; j++)
            if (q[j] >= rest && c[j] < finish) finish = c[j];
        var best = finish == long.MaxValue ? long.MaxValue : gil + finish;
        if (k < n)
        {
            var covered = got + q[k];
            var total = gil + c[k];
            for (var t = k; t >= 0; t--)
                if (covered - q[t] >= wanted) { covered -= q[t]; total -= c[t]; }
            best = Math.Min(best, total);
        }
        const int Before = 4, After = 16;
        if (core && n > Before + After)
        {
            var from = Math.Max(0, k - Before);
            var to = Math.Min(n, k + After);
            long fixedQ = 0, fixedC = 0;
            for (var j = 0; j < from; j++) { fixedQ += q[j]; fixedC += c[j]; }
            var left = (int)(wanted - fixedQ);
            // Units capped lower than before can change the order a little: sort the few again by their own counted units.
            var idx = Enumerable.Range(from, to - from).ToArray();
            var keys = idx.Select(j => (double)c[j] / Math.Min(left, q[j])).ToArray();
            Array.Sort(keys, idx);
            var cq = idx.Select(j => Math.Min(left, q[j])).ToArray();
            var cc = idx.Select(j => c[j]).ToArray();
            if (cq.Sum() >= left && CoreValue(cq, cc, left, ref work) is { } coreGil) best = Math.Min(best, fixedC + coreGil);
        }
        return best;
    }

    /// <summary>The least gil to get <paramref name="wanted"/> from a few listings (the core of <see cref="Upper"/>), or null.</summary>
    private static long? CoreValue(long[] q, long[] c, int wanted, ref long work)
    {
        var upper = Upper(q, c, q.Length, wanted, ref work, core: false);
        if (upper == long.MaxValue) return null;
        var keep = Prune(q, c, q.Length, wanted, upper);
        var pq = keep.Select(i => q[i]).ToArray();
        var pc = keep.Select(i => c[i]).ToArray();
        return Fast(pq, pc, pq.Length, wanted, upper, null, ref work) is { } r && r.Units >= wanted ? r.Gil : null;
    }

    /// <summary>
    /// The listings that can be part of a purchase of every unit for at most <paramref name="upper"/>: not one whose gil, with the rest
    /// of the wanted units at the cheapest fractions of all listings (itself included, which only lowers the bound), already costs more.
    /// </summary>
    private static List<int> Prune(long[] q, long[] c, int n, int wanted, long upper)
    {
        var (sufQ, sufC) = Suffix(q, c, n);
        var keep = new List<int>(n);
        for (var j = 0; j < n; j++)
            if (Finishes((int)q[j], c[j], 0, upper, wanted, q, c, n, sufQ, sufC)) keep.Add(j);
        return keep;
    }

    private static (long[] Q, long[] C) Suffix(long[] q, long[] c, int n)
    {
        var sufQ = new long[n + 1];
        var sufC = new long[n + 1];
        for (var k = n - 1; k >= 0; k--) { sufQ[k] = sufQ[k + 1] + q[k]; sufC[k] = sufC[k + 1] + c[k]; }
        return (sufQ, sufC);
    }

    /// <summary>Whether a point can still get every unit for at most <paramref name="upper"/>, with the listings from <paramref name="from"/> on taken fractionally.</summary>
    private static bool Finishes(int units, long gil, int from, long upper, int wanted, long[] q, long[] c, int n, long[] sufQ, long[] sufC)
    {
        var left = (long)wanted - units;
        if (left <= 0) return gil <= upper;
        if (sufQ[from] < left) return false;
        int lo = from, hi = n - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sufQ[from] - sufQ[mid + 1] >= left) hi = mid; else lo = mid + 1;
        }
        var whole = sufC[from] - sufC[lo];
        var before = sufQ[from] - sufQ[lo];
        var part = (double)c[lo] * (left - before) / q[lo];
        return (double)(gil + whole - upper) + part <= 1e-6;
    }

    [ThreadStatic] private static int[]? unitsA, unitsB;
    [ThreadStatic] private static long[]? gilA, gilB;

    /// <summary>The programme on plain arrays, the units and gil of the result only (see <see cref="Run"/>).</summary>
    private static (int Units, long Gil)? Fast(long[] q, long[] c, int n, int wanted, long? upper, Func<int, long, bool>? allowed, ref long work)
    {
        var (sufQ, sufC) = Suffix(q, c, n);
        var size = wanted + 2;
        if (unitsA is null || unitsA.Length < size)
        {
            unitsA = new int[size]; unitsB = new int[size];
            gilA = new long[size]; gilB = new long[size];
        }
        int[] pu = unitsA, nu = unitsB!;
        long[] pg = gilA!, ng = gilB!;
        pu[0] = 0;
        pg[0] = 0;
        var count = 1;
        for (var j = 0; j < n; j++)
        {
            var k = 0;
            var best = long.MaxValue;
            // The points come from the most units down, so the units left grow and the listing where the fractions of the remaining
            // ones (from j + 1) cover them only moves on: followed with a pointer instead of a search per point.
            var from = j + 1;
            var cover = from;
            int i = count - 1, s = count - 1;
            while (i >= 0 || s >= 0)
            {
                int u;
                long g;
                var shifted = s >= 0 ? (int)Math.Min(wanted, pu[s] + q[j]) : -1;
                if (s >= 0 && (i < 0 || shifted > pu[i] || (shifted == pu[i] && pg[s] + c[j] <= pg[i])))
                {
                    u = shifted;
                    g = pg[s] + c[j];
                    s--;
                }
                else { u = pu[i]; g = pg[i]; i--; }
                work++;
                if (g >= best) continue;
                best = g;
                if (upper is { } up)
                {
                    var left = (long)wanted - u;
                    if (left <= 0)
                    {
                        if (g > up) continue;
                    }
                    else
                    {
                        if (sufQ[from] < left) continue;
                        while (sufQ[from] - sufQ[cover + 1] < left) cover++;
                        var part = (double)c[cover] * (left - (sufQ[from] - sufQ[cover])) / q[cover];
                        if ((double)(g + sufC[from] - sufC[cover] - up) + part > 1e-6) continue;
                    }
                }
                if (k > 0 && nu[k - 1] == u) { ng[k - 1] = g; continue; }
                nu[k] = u;
                ng[k] = g;
                k++;
            }
            // The points came out from the most units down: turn them round.
            Array.Reverse(nu, 0, k);
            Array.Reverse(ng, 0, k);
            (pu, nu) = (nu, pu);
            (pg, ng) = (ng, pg);
            count = k;
            if (count == 0) return null;
        }
        if (upper is not null) return pu[count - 1] >= wanted ? (pu[count - 1], pg[count - 1]) : null;
        (int Units, long Gil)? pick = null;
        for (var i = 0; i < count; i++)
            if (allowed!(pu[i], pg[i]) && (pick is null || pu[i] > pick.Value.Units || (pu[i] == pick.Value.Units && pg[i] < pick.Value.Gil))) pick = (pu[i], pg[i]);
        return pick ?? (0, 0);
    }

    /// <summary>
    /// The programme with a trail of how each point was reached. With <paramref name="upper"/>, only picks that get every unit for at
    /// most that much are followed, and the cheapest such pick is returned; without it, the best pick <paramref name="allowed"/> accepts.
    /// </summary>
    private static Node? Run(long[] q, long[] c, int wanted, long? upper, ref long work, Func<int, long, bool>? allowed = null)
    {
        var n = q.Length;
        var (sufQ, sufC) = Suffix(q, c, n);
        var points = new List<Node> { new(0, 0, null, -1) };
        var next = new List<Node>();
        for (var j = 0; j < n; j++)
        {
            next.Clear();
            var best = long.MaxValue;
            var from = j + 1;
            var cover = from;
            int i = points.Count - 1, s = points.Count - 1;
            while (i >= 0 || s >= 0)
            {
                // A point is made only once it is kept (most candidates are not).
                int u;
                long g;
                Node? parent = null;
                var shifted = s >= 0 ? (int)Math.Min(wanted, points[s].Units + q[j]) : -1;
                if (s >= 0 && (i < 0 || shifted > points[i].Units || (shifted == points[i].Units && points[s].Gil + c[j] <= points[i].Gil)))
                {
                    u = shifted;
                    g = points[s].Gil + c[j];
                    parent = points[s];
                    s--;
                }
                else { u = points[i].Units; g = points[i].Gil; i--; }
                work++;
                if (g >= best) continue;
                best = g;
                if (upper is { } up)
                {
                    var left = (long)wanted - u;
                    if (left <= 0)
                    {
                        if (g > up) continue;
                    }
                    else
                    {
                        if (sufQ[from] < left) continue;
                        while (sufQ[from] - sufQ[cover + 1] < left) cover++;
                        var part = (double)c[cover] * (left - (sufQ[from] - sufQ[cover])) / q[cover];
                        if ((double)(g + sufC[from] - sufC[cover] - up) + part > 1e-6) continue;
                    }
                }
                var p = parent is null ? points[i + 1] : new Node(u, g, parent, j);
                if (next.Count > 0 && next[^1].Units == p.Units) next[^1] = p;
                else next.Add(p);
            }
            next.Reverse();
            (points, next) = (next, points);
            if (points.Count == 0) return null;
        }
        if (upper is not null) return points.LastOrDefault(p => p.Units >= wanted);
        Node? pick = null;
        foreach (var p in points)
            if (allowed!(p.Units, p.Gil) && (pick is null || p.Units > pick.Units || (p.Units == pick.Units && p.Gil < pick.Gil))) pick = p;
        return pick ?? points[0];
    }

    private static List<int> Path(Node node)
    {
        var chosen = new List<int>();
        for (var p = node; p is { Via: >= 0 }; p = p.Prev) chosen.Add(p.Via);
        chosen.Reverse();
        return chosen;
    }

    private sealed class Node(int units, long gil, Node? prev, int via)
    {
        public int Units { get; } = units;
        public long Gil { get; } = gil;
        public Node? Prev { get; } = prev;
        public int Via { get; } = via;
    }
}

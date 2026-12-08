using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>
/// How a market board trip buys a plan, so what it does and what its windows say it will do come from one rule: world by world, item
/// by item in the plan's order, each item's listings cheapest first. An item stops at its first listing that would go past the gil
/// the trip may still spend, and is not bought further on; later items still are.
/// </summary>
public static class TripBuying
{
    /// <summary>The plan's listings on <paramref name="world"/>, per item in the order the trip buys them.</summary>
    public static IReadOnlyList<(uint ItemId, IReadOnlyList<TripListing> Listings)> Order(TripOption plan, uint world) =>
        plan.Buys.Where(b => b.World == world).GroupBy(b => b.ItemId)
            .Select(g => (g.Key, (IReadOnlyList<TripListing>)g.OrderBy(b => b.UnitPrice).ToList())).ToList();

    /// <summary>
    /// What would still be missing of each item in <paramref name="need"/> after buying <paramref name="plan"/> on
    /// <paramref name="worlds"/> (in that order) with at most <paramref name="gil"/>, the listings as they are now.
    /// </summary>
    public static Dictionary<uint, int> Left(TripOption plan, IReadOnlyList<uint> worlds, IReadOnlyDictionary<uint, int> need, long gil)
    {
        var left = need.ToDictionary(kv => kv.Key, kv => kv.Value);
        var stopped = new HashSet<uint>();
        long spent = 0;
        foreach (var world in worlds)
            foreach (var (item, listings) in Order(plan, world))
                foreach (var listing in listings)
                {
                    if (stopped.Contains(item) || left.GetValueOrDefault(item) <= 0) break;
                    if (spent + listing.Cost > gil)
                    {
                        stopped.Add(item);
                        break;
                    }
                    spent += listing.Cost;
                    left[item] = Math.Max(0, left.GetValueOrDefault(item) - (int)listing.Quantity);
                }
        return left;
    }
}

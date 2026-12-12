using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Deliveries;

/// <summary>A collectable in the bags as a turn-in sees it: the item, its collectability, and the scrip and how many it pays (0: none).</summary>
public sealed record CollectablePay(uint ItemId, int Collectability, uint Currency, int Scrips);

public static class CollectableTurnIn
{
    /// <summary>
    /// What an appraiser pays for a collectable: the reward of the highest tier its collectability reaches (a tier with no threshold
    /// doesn't count), or 0 below the lowest one.
    /// </summary>
    public static int Scrips(int collectability, int low, int mid, int high, int lowReward, int midReward, int highReward) =>
        high > 0 && collectability >= high ? highReward
        : mid > 0 && collectability >= mid ? midReward
        : low > 0 && collectability >= low ? lowReward
        : 0;

    /// <summary>The turn-ins in the order they go: the bags' order, one item's copies together, at most <paramref name="max"/>.</summary>
    public static List<(uint ItemId, List<CollectablePay> Copies)> Batches(IEnumerable<CollectablePay> bags, int max)
    {
        var batches = new List<(uint, List<CollectablePay>)>();
        var left = max;
        foreach (var group in bags.GroupBy(c => c.ItemId))
        {
            if (left <= 0) break;
            var copies = group.Take(left).ToList();
            left -= copies.Count;
            batches.Add((group.Key, copies));
        }
        return batches;
    }
}

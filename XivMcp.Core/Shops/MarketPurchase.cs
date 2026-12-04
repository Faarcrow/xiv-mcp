using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A market board listing: it can only be bought whole (all <see cref="Quantity"/> at once, plus <see cref="Tax"/>).</summary>
public sealed record MarketOffer(ulong Id, uint UnitPrice, uint Quantity, uint Tax)
{
    public long Cost => (long)UnitPrice * Quantity + Tax;
}

/// <summary>Which listings a market board purchase buys, and what one that fell short says.</summary>
public static class MarketPurchase
{
    /// <summary>
    /// The listings that get at least <paramref name="wanted"/> items for the least gil in total. Listings are bought whole,
    /// so the cheapest unit price isn't always cheapest: for 2 items a pair at 2,000 beats a stack of 96 at 1,897.
    /// When fewer than <paramref name="wanted"/> are listed, all of them.
    /// </summary>
    public static IReadOnlyList<MarketOffer> Cheapest(IReadOnlyList<MarketOffer> offers, int wanted)
    {
        var listed = offers.Where(o => o.Quantity > 0).ToList();
        if (listed.Count == 0 || wanted <= 0) return [];
        if (listed.Sum(o => (long)o.Quantity) <= wanted) return listed;
        // More than wanted is listed, so the most units is every wanted unit: the cheapest way to them.
        return StackCover.Choose(listed.Select(o => ((long)o.Quantity, o.Cost)).ToList(), wanted, (_, _) => true)
                         .Select(i => listed[i]).ToList();
    }

    /// <summary>Market board tax on purchases (5 %), rounded up like the game.</summary>
    public static long WithTax(long gil) => gil + (gil * 5 + 99) / 100;

    /// <summary>
    /// The limit is meant per WANTED item: a purchase must not cost more than the wanted quantity at the limit (plus tax).
    /// Listings are bought whole, so when only a big stack is left under the limit (20 at 480 for 4 wanted) the purchase would
    /// cost several times that; it is refused instead of buying the surplus.
    /// </summary>
    public static bool TooDear(long total, int wanted, int maxPrice) => total > WithTax((long)wanted * maxPrice);

    /// <summary>
    /// Null when at least <paramref name="wanted"/> were bought. Otherwise what was bought and why the rest wasn't:
    /// <paramref name="nextPrice"/> is the cheapest listing left (above the limit), null when nothing else is listed.
    /// </summary>
    public static string? Shortfall(string name, int wanted, int got, long spent, uint? nextPrice, int maxPrice)
    {
        if (got >= wanted) return null;
        var why = nextPrice is { } price
            ? $"the next listing costs {price:N0} gil each, above your limit of {maxPrice:N0}"
            : "nobody sells more on this world right now";
        var missing = wanted - got;
        return $"Bought only {got} of {wanted} {name} ({spent:N0} gil): {why}. {missing} {(missing == 1 ? "is" : "are")} still missing.";
    }
}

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
    /// Why an item isn't bought within its limit, for the message: the cheapest way to get the wanted items from these listings (bought
    /// whole), which can cost more per wanted item than any unit price: a stack of 2 at 1,999 for 1 wanted is 4,197 with tax.
    /// </summary>
    /// <param name="extras">The item already allows spares (a bigger listing under the limit per unit is fine).</param>
    public static string OverLimit(int wanted, int maxPrice, IReadOnlyList<TripListing> listings, Func<uint, string> worldName, bool extras = false)
    {
        var offers = listings.Where(l => l.Quantity > 0).ToList();
        if (offers.Count == 0) return "nobody sells it in your region right now";
        if (wanted <= 0) return "nothing more is wanted";
        var cover = Cheapest(offers.Select((l, i) => new MarketOffer((ulong)i, l.UnitPrice, l.Quantity, l.Tax)).ToList(), wanted)
                    .Select(o => offers[(int)o.Id]).ToList();
        var units = cover.Sum(l => (long)l.Quantity);
        var gil = cover.Sum(l => l.Cost);
        var counted = Math.Min(units, wanted);
        var each = (gil + counted - 1) / counted;
        var worlds = string.Join(", ", cover.Select(l => worldName(l.World)).Distinct());
        var limit = $"your limit is {maxPrice:N0} each";
        if (units < wanted) return $"only {units:N0} are listed in your region ({gil:N0} gil with tax on {worlds}); {limit}";
        // Within the limit in the region: price isn't what kept it out, the worlds this purchase could reach are.
        if (gil <= WithTax((long)wanted * maxPrice))
            return $"within your limit only on worlds this purchase didn't reach ({gil:N0} gil with tax on {worlds})";
        if (cover is [var one] && one.Quantity > wanted)
            return $"only as a stack of {one.Quantity:N0} at {one.UnitPrice:N0} gil on {worlds}: {gil:N0} gil with tax for the {wanted:N0} you want " +
                   $"({each:N0} each); {limit}" + (!extras && one.UnitPrice <= maxPrice ? " ('extras' buys it anyway)" : "");
        return $"the cheapest {wanted:N0} cost {gil:N0} gil with tax on {worlds} ({each:N0} each); {limit}";
    }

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

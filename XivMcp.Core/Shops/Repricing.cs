using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>One entry of reprice_listings' 'items': the listings of an item, an exact price or none (undercut), maybe one retainer's or one quality.</summary>
/// <param name="Name">The item as asked, for the report.</param>
public sealed record RepriceEntry(uint ItemId, string Name, int? Price = null, string? Retainer = null, bool? Hq = null)
{
    public bool Covers(uint itemId, bool hq, string retainer) =>
        itemId == ItemId && (Hq is not { } q || q == hq) && (Retainer is null || Retainer.Equals(retainer, StringComparison.OrdinalIgnoreCase));

    /// <summary>How narrow the entry is: one naming the retainer and the quality wins over one naming neither.</summary>
    public int Specificity => (Retainer is null ? 0 : 2) + (Hq is null ? 0 : 1);
}

/// <summary>Which listings a reprice_listings call touches, and how.</summary>
public static class Repricing
{
    /// <summary>
    /// The entry for a listing, or null when no entry covers it (then the listing is left alone). Of several covering it, the
    /// narrowest (see <see cref="RepriceEntry.Specificity"/>), then the first given.
    /// </summary>
    public static RepriceEntry? Match(IReadOnlyList<RepriceEntry> entries, uint itemId, bool hq, string retainer) =>
        entries.Where(e => e.Covers(itemId, hq, retainer)).OrderByDescending(e => e.Specificity).FirstOrDefault();

    /// <summary>The retainers to open: those with listings, narrowed to the ones every entry names when they all name one.</summary>
    public static IReadOnlyList<string> Retainers(IReadOnlyList<string> withListings, IReadOnlyList<RepriceEntry> entries)
    {
        if (entries.Count == 0 || entries.Any(e => e.Retainer is null)) return withListings;
        return withListings.Where(r => entries.Any(e => e.Retainer!.Equals(r, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>Why the entries can't run together, or null: the same listings twice with different prices.</summary>
    public static string? Problem(IReadOnlyList<RepriceEntry> entries)
    {
        foreach (var group in entries.GroupBy(e => (e.ItemId, Retainer: e.Retainer?.ToLowerInvariant(), e.Hq)))
            if (group.Select(e => e.Price).Distinct().Count() > 1)
                return $"{group.First().Name} is listed twice with different prices{(group.Key.Retainer is null ? "" : $" for {group.First().Retainer}")}.";
        return null;
    }
}

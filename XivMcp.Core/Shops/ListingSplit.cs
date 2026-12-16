using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>Listing a quantity as several equal listings (sell_item's 'split'), so buyers who want fewer find one.</summary>
public static class ListingSplit
{
    /// <summary>A retainer's market listings at most.</summary>
    public const int MaxListings = 20;

    /// <summary>
    /// The most one listing holds: 99 of an item (the sell window's quantity stops there; the server drops the connection for a
    /// listing over it), a whole stack of a crystal (9,999).
    /// </summary>
    public static int MostPerListing(bool crystal) => crystal ? 9999 : 99;

    /// <summary>
    /// The sizes of <paramref name="split"/> listings of <paramref name="quantity"/> in all, as equal as can be, the bigger ones first
    /// (20 in 3 is 7, 7, 6).
    /// </summary>
    public static IReadOnlyList<int> Sizes(int quantity, int split)
    {
        if (SplitProblem(quantity, split) is { } problem) throw new ArgumentOutOfRangeException(nameof(split), problem);
        return Enumerable.Range(0, split).Select(i => quantity / split + (i < quantity % split ? 1 : 0)).ToList();
    }

    /// <summary>Why <paramref name="quantity"/> can't be listed as <paramref name="split"/> listings of at most <paramref name="perListing"/>, or null.</summary>
    public static string? Problem(int quantity, int split, int perListing) =>
        SplitProblem(quantity, split) ?? (Ceiling(quantity, split) > perListing
            ? $"{quantity:N0} in {split} listing{(split == 1 ? "" : "s")} is more than the {perListing:N0} one listing holds; give 'split' {Ceiling(quantity, perListing)} or more."
            : null);

    private static string? SplitProblem(int quantity, int split) =>
        split < 1 ? "'split' is at least 1."
        : split > MaxListings ? $"'split' is at most {MaxListings} (a retainer's listings)."
        : split > quantity ? $"{quantity:N0} can't be split into {split} listings."
        : null;

    private static int Ceiling(int a, int b) => (a + b - 1) / b;

    /// <summary>Why <paramref name="wanted"/> more listings don't fit on a retainer that has <paramref name="listed"/>, or null.</summary>
    public static string? Room(string retainer, int listed, int wanted) =>
        listed + wanted > MaxListings
            ? $"{retainer} has {listed} of {MaxListings} listings, so {MaxListings - listed} more fit; this asks for {wanted}."
            : null;
}

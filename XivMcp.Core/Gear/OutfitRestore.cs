using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Fashion;

namespace XivMcp.Gear;

/// <summary>
/// Putting back the outfit worn when a job began (restore_outfit): the very copy of each piece, in an order the game accepts, and the
/// pieces the job wore that were not in the armoury chest before back into the bags.
/// </summary>
public static class OutfitRestore
{
    /// <summary>A piece as worn: its slot, the item, its quality, glamour and dyes, so that very copy can be found again.</summary>
    public sealed record Piece(int Slot, uint ItemId, bool Hq = false, uint Glamour = 0, byte Stain = 0, byte Stain2 = 0);

    /// <summary>
    /// The order the slots are put back in: the main hand first (its weapon decides the class), then the soul crystal (the job), then
    /// the others, as the game drops gear the class cannot wear.
    /// </summary>
    public static List<T> Order<T>(IEnumerable<T> slots, Func<T, int> slot) =>
        [.. slots.OrderBy(s => slot(s) switch { GearSlots.MainHand => 0, GearSlots.SoulCrystal => 1, _ => 2 }).ThenBy(slot)];

    /// <summary>Whether <paramref name="have"/> is the very piece <paramref name="want"/> describes: the same item, quality, glamour and dyes (in any slot).</summary>
    public static bool Same(Piece want, Piece? have) =>
        have is not null && have.ItemId == want.ItemId && have.Hq == want.Hq && have.Glamour == want.Glamour && have.Stain == want.Stain &&
        have.Stain2 == want.Stain2;

    /// <summary>
    /// The copy to put on for <paramref name="want"/> among those held (in their order): the very copy, else one of the same item and
    /// quality, else any of the item. Null when none is held.
    /// </summary>
    public static T? Best<T>(Piece want, IEnumerable<T> held, Func<T, Piece> piece) where T : class
    {
        var copies = held.Where(h => piece(h).ItemId == want.ItemId).ToList();
        return copies.FirstOrDefault(h => Same(want, piece(h)))
               ?? copies.FirstOrDefault(h => piece(h).Hq == want.Hq)
               ?? copies.FirstOrDefault();
    }

    /// <summary>
    /// How many copies of each item go into the bags once the outfit is back: those the armoury chest holds beyond what it and the worn
    /// gear held when the job began (<paramref name="before"/>). Pieces the job bought, or took from the bags, a retainer, the glamour
    /// dresser or the armoire, land in the armoury chest when they come off; the player's own armoury pieces stay.
    /// </summary>
    public static Dictionary<uint, int> ToBags(IReadOnlyDictionary<uint, int> before, IReadOnlyDictionary<uint, int> armouryNow,
                                               IReadOnlyDictionary<uint, int> wornNow)
    {
        var bags = new Dictionary<uint, int>();
        foreach (var (item, inArmoury) in armouryNow)
        {
            var extra = inArmoury + wornNow.GetValueOrDefault(item) - before.GetValueOrDefault(item);
            if (Math.Min(extra, inArmoury) is > 0 and var n) bags[item] = n;
        }
        return bags;
    }

    /// <summary>
    /// Why an outfit and <paramref name="before"/> cannot be a snapshot of what was worn, or null when they can. A snapshot always has
    /// the weapon (a character always wears one), and counts every worn item: anything else would strip slots left out, or send the
    /// player's own armoury pieces to the bags.
    /// </summary>
    public static string? SnapshotProblem(IReadOnlyCollection<Piece> outfit, IReadOnlyDictionary<uint, int>? before)
    {
        if (outfit.All(p => p.Slot != GearSlots.MainHand)) return "'outfit' has no weapon, so it is not the outfit the job began with.";
        if (before is null) return null;
        if (before.Count == 0) return "'held_before' is empty, so every armoury piece would go to the bags.";
        var missing = outfit.Where(p => before.GetValueOrDefault(p.ItemId) < 1).Select(p => p.ItemId).ToList();
        return missing.Count > 0 ? $"'held_before' does not count the worn item {string.Join(", ", missing)}, so it is not the snapshot the job took." : null;
    }

    /// <summary>A slot by the name tools report it with (<see cref="GearSlots.Names"/>, e.g. "MainHand", "SoulCrystal") or its number.</summary>
    public static int SlotOf(string name)
    {
        if (int.TryParse(name, out var n) && n >= 0 && n < GearSlots.Names.Length) return n;
        for (var i = 0; i < GearSlots.Names.Length; i++)
            if (GearSlots.Names[i].Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)) return i;
        return GearSlots.FromName(name);
    }
}

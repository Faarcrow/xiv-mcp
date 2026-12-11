using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Crafting;

/// <summary>
/// One entry of a crafting list for the pre-flight: the recipe, how many crafts, what one craft takes and makes, and why the character
/// can't craft it at all (<paramref name="Blocked"/>: no gear set for its job, the crafting log page not open), or null.
/// </summary>
public sealed record CoverageEntry(uint RecipeId, string Item, uint ItemId, int Crafts, int Yield, IReadOnlyList<(uint Item, int Amount)> Ingredients,
                                   string? Blocked = null);

/// <summary>What a list can start with: the crafts the bags cover per recipe, and the ones left with why.</summary>
public sealed record CoveragePlan(IReadOnlyList<RecipeCount> Covered, IReadOnlyList<CoverageGap> Left)
{
    public bool All => Left.Count == 0;
}

/// <summary>Crafts of a recipe left out of the run: how many, and why (the first ingredient short for its next craft, or what blocks it).</summary>
public sealed record CoverageGap(uint RecipeId, string Item, int Crafts, string Why, bool Blocked);

/// <summary>
/// The crafts of a list the bags cover now, in list order, with the products of earlier entries counted (an intermediate made first
/// feeds the craft after it). The crafting plugin skips a recipe whose next craft it can't make and goes on, so a list started
/// blind ends short (2026-12-11: four supply items crafted from what was there, the rest "insufficient materials"); starting only
/// what is covered crafts the same, and says up front what isn't, before anything is used up.
/// </summary>
public static class CraftCoverage
{
    public static CoveragePlan Plan(IReadOnlyList<CoverageEntry> entries, IReadOnlyDictionary<uint, int> bags)
    {
        var stock = new Dictionary<uint, int>(bags);
        var covered = new List<RecipeCount>();
        var left = new List<CoverageGap>();
        foreach (var e in entries)
        {
            if (e.Crafts <= 0) continue;
            if (e.Blocked is { } blocked)
            {
                left.Add(new CoverageGap(e.RecipeId, e.Item, e.Crafts, blocked, Blocked: true));
                continue;
            }
            var crafts = 0;
            string? short_ = null;
            while (crafts < e.Crafts)
            {
                var lacking = e.Ingredients.FirstOrDefault(i => stock.GetValueOrDefault(i.Item) < i.Amount);
                if (lacking.Item != 0)
                {
                    short_ = $"its next craft lacks {lacking.Amount - stock.GetValueOrDefault(lacking.Item)} of item {lacking.Item}";
                    break;
                }
                foreach (var (item, amount) in e.Ingredients) stock[item] = stock.GetValueOrDefault(item) - amount;
                stock[e.ItemId] = stock.GetValueOrDefault(e.ItemId) + Math.Max(1, e.Yield);
                crafts++;
            }
            if (crafts > 0) covered.Add(new RecipeCount(e.RecipeId, crafts));
            if (crafts < e.Crafts) left.Add(new CoverageGap(e.RecipeId, e.Item, e.Crafts - crafts, short_!, Blocked: false));
        }
        return new CoveragePlan(covered, left);
    }

    /// <summary>The ingredient a gap is short of, for naming it ("of item 5106" becomes its name).</summary>
    public static uint? ShortItem(CoverageGap gap) =>
        !gap.Blocked && gap.Why.LastIndexOf("of item ", StringComparison.Ordinal) is var at and >= 0 && uint.TryParse(gap.Why[(at + 8)..], out var id) ? id : null;
}

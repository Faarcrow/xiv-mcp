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
    /// <param name="skipIfEnough">
    /// The list's "skip items you already have enough of": Artisan crafts a recipe only until the bags hold what it wants of the product
    /// (and skips it when they do), so fewer crafts than the list says can be all of it (2026-12-11: 1 craft of a list of 4 with 3 held,
    /// then "Skipping Copper Ingot due to having enough"). What it wants: the list's quantity times the yield, or, for an item the list
    /// itself uses up, that use (unless <paramref name="skipLiteral"/>), as Artisan's ListPlan counts it.
    /// </param>
    public static CoveragePlan Plan(IReadOnlyList<CoverageEntry> entries, IReadOnlyDictionary<uint, int> bags, bool skipIfEnough = false, bool skipLiteral = false)
    {
        var stock = new Dictionary<uint, int>(bags);
        var covered = new List<RecipeCount>();
        var left = new List<CoverageGap>();
        var usedByList = new Dictionary<uint, int>();
        foreach (var e in entries)
            foreach (var (item, amount) in e.Ingredients)
                usedByList[item] = usedByList.GetValueOrDefault(item) + amount * e.Crafts;
        foreach (var e in entries)
        {
            if (e.Crafts <= 0) continue;
            var yield = Math.Max(1, e.Yield);
            var target = e.Crafts;
            if (skipIfEnough)
            {
                var wanted = !skipLiteral && usedByList.TryGetValue(e.ItemId, out var used) ? used : e.Crafts * yield;
                target = Math.Min(e.Crafts, Math.Max(0, (wanted - stock.GetValueOrDefault(e.ItemId) + yield - 1) / yield));
                if (target == 0) continue;
            }
            if (e.Blocked is { } blocked)
            {
                left.Add(new CoverageGap(e.RecipeId, e.Item, target, blocked, Blocked: true));
                continue;
            }
            var crafts = 0;
            string? short_ = null;
            while (crafts < target)
            {
                var lacking = e.Ingredients.FirstOrDefault(i => stock.GetValueOrDefault(i.Item) < i.Amount);
                if (lacking.Item != 0)
                {
                    short_ = $"its next craft lacks {lacking.Amount - stock.GetValueOrDefault(lacking.Item)} of item {lacking.Item}";
                    break;
                }
                foreach (var (item, amount) in e.Ingredients) stock[item] = stock.GetValueOrDefault(item) - amount;
                stock[e.ItemId] = stock.GetValueOrDefault(e.ItemId) + yield;
                crafts++;
            }
            if (crafts > 0) covered.Add(new RecipeCount(e.RecipeId, crafts));
            if (crafts < target) left.Add(new CoverageGap(e.RecipeId, e.Item, target - crafts, short_!, Blocked: false));
        }
        return new CoveragePlan(covered, left);
    }

    /// <summary>The ingredient a gap is short of, for naming it ("of item 5106" becomes its name).</summary>
    public static uint? ShortItem(CoverageGap gap) =>
        !gap.Blocked && gap.Why.LastIndexOf("of item ", StringComparison.Ordinal) is var at and >= 0 && uint.TryParse(gap.Why[(at + 8)..], out var id) ? id : null;
}

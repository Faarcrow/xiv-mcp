using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Crafting;

/// <summary>
/// What a prepared crafting macro achieves with the stats it will run with, simulated step by step under normal conditions:
/// whether it finishes the craft, the quality it ends with, and the recipe's collectability breakpoints in quality
/// (collectability × 10, lowest first; 0 = unused).
/// </summary>
public sealed record CraftOutcome(bool Finishes, int Quality, IReadOnlyList<int> TierQuality)
{
    private IReadOnlyList<int> Tiers => TierQuality.Where(q => q > 0).ToList();

    public int Collectability => Quality / 10;

    /// <summary>The highest collectability tier reached (0 = none, or the craft doesn't finish).</summary>
    public int Tier => Finishes ? Tiers.Count(q => Quality >= q) : 0;

    public string Describe() => Tiers.Count == 0 ? $"quality {Quality}" : $"tier {Tier} of {Tiers.Count} (collectability {Collectability})";

    /// <summary>The recipe's highest quality (HQ for certain at it).</summary>
    public int QualityMax { get; init; }

    /// <summary>The recipe can come out HQ at all.</summary>
    public bool CanHq { get; init; } = true;

    /// <summary>An expert recipe: its own conditions can go against the macro, so the simulation is no worst case.</summary>
    public bool Expert { get; init; }

    /// <summary>The solution's actions that can fail (Rapid Synthesis, Hasty Touch, Daring Touch), as Artisan names them.</summary>
    public IReadOnlyList<string> Risky { get; init; } = [];

    /// <summary>The food or potion Artisan crafts with (its stats count them) that isn't in the bags.</summary>
    public IReadOnlyList<string> ConsumablesMissing { get; init; } = [];

    /// <summary>
    /// Why the result isn't certain (null when it is). The simulation runs every action as a success under the Normal condition, the
    /// worst case of a normal recipe (Good and Excellent only add quality; Poor only follows Excellent, which more than makes up for
    /// it), with no HQ materials; it holds when the solution has no action that can fail and Artisan has its food and potion.
    /// </summary>
    public string? Uncertain =>
        !Finishes ? "the macro doesn't finish the craft with these stats"
        : Expert ? "an expert recipe, whose conditions can go against the macro"
        : Risky.Count > 0 ? $"the solution uses {string.Join(" and ", Risky)}, which can fail"
        : ConsumablesMissing.Count > 0 ? $"{string.Join(" and ", ConsumablesMissing)} isn't in the bags, and Artisan's stats count it"
        : null;

    /// <summary>Why the craft isn't certain to come out HQ, or null when it is (<see cref="Uncertain"/>, then the quality reached).</summary>
    public string? NotSureHq =>
        !CanHq ? "the recipe can't be HQ"
        : Uncertain ?? (Quality < QualityMax ? $"its solution reaches quality {Quality} of {QualityMax}" : null);

    /// <summary>The collectability a craft is certain to reach (0 when not certain or not a collectable).</summary>
    public int SureCollectability => Uncertain is null && Tiers.Count > 0 ? Collectability : 0;

    /// <summary>Why crafting with this macro would waste the materials, or null when it is fine.</summary>
    public string? Problem(bool collectable)
    {
        if (!Finishes)
            return "With these stats the macro doesn't finish the craft (progress falls short): better gear, food or a potion is needed.";
        if (collectable && Tiers.Count > 0 && Tier == 0)
            return $"With these stats the macro reaches collectability {Collectability}, below the lowest tier ({Tiers[0] / 10}): " +
                   "the collectables would not be accepted. Better gear, food or a potion is needed.";
        return null;
    }
}

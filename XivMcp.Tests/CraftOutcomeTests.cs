using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftOutcomeTests
{
    // Rarefied Tacos de Carne Asada: tiers at collectability 660 / 900 / 1140 (quality 6600 / 9000 / 11400).
    private static readonly int[] Tacos = [6600, 9000, 11400];

    [Fact]
    public void A_collectable_below_the_lowest_tier_is_a_problem()
    {
        var outcome = new CraftOutcome(Finishes: true, Quality: 5230, Tacos);
        Assert.Equal(0, outcome.Tier);
        Assert.Equal(523, outcome.Collectability);
        Assert.Contains("523", outcome.Problem(collectable: true));
        Assert.Contains("660", outcome.Problem(collectable: true));
    }

    [Theory]
    [InlineData(6600, 1)]
    [InlineData(8999, 1)]
    [InlineData(9000, 2)]
    [InlineData(12000, 3)]
    public void The_tier_is_the_highest_breakpoint_reached(int quality, int tier)
    {
        var outcome = new CraftOutcome(true, quality, Tacos);
        Assert.Equal(tier, outcome.Tier);
        Assert.Null(outcome.Problem(collectable: true));
    }

    [Fact]
    public void A_macro_that_does_not_finish_is_a_problem_for_any_recipe()
    {
        var outcome = new CraftOutcome(Finishes: false, Quality: 20000, Tacos);
        Assert.Equal(0, outcome.Tier);
        Assert.NotNull(outcome.Problem(collectable: false));
        Assert.NotNull(outcome.Problem(collectable: true));
    }

    [Fact]
    public void Quality_does_not_matter_for_an_ordinary_recipe()
    {
        Assert.Null(new CraftOutcome(true, 0, []).Problem(collectable: false));
    }

    [Fact]
    public void Unset_breakpoints_are_ignored()
    {
        // Some collectables have only two tiers; the game leaves the third at 0.
        var outcome = new CraftOutcome(true, 7000, [6000, 6500, 0]);
        Assert.Equal(2, outcome.Tier);
        Assert.Equal("tier 2 of 2 (collectability 700)", outcome.Describe());
    }

    [Fact]
    public void Hq_is_certain_only_at_max_quality_in_the_worst_case()
    {
        var sure = new CraftOutcome(true, 9_000, []) { QualityMax = 9_000 };
        Assert.Null(sure.NotSureHq);
        Assert.Equal("its solution reaches quality 7800 of 9000", (sure with { Quality = 7_800 }).NotSureHq);
        Assert.Equal("the recipe can't be HQ", (sure with { CanHq = false }).NotSureHq);
        Assert.Equal("the macro doesn't finish the craft with these stats", (sure with { Finishes = false }).NotSureHq);
        // The simulation is the worst case only for a normal recipe, with actions that can't fail and Artisan's food and potion at hand.
        Assert.Contains("expert recipe", (sure with { Expert = true }).NotSureHq);
        Assert.Equal("the solution uses HastyTouch, which can fail", (sure with { Risky = ["HastyTouch"] }).NotSureHq);
        Assert.Equal("HQ Tsai tou Vounou isn't in the bags, and Artisan's stats count it", (sure with { ConsumablesMissing = ["HQ Tsai tou Vounou"] }).NotSureHq);
    }

    [Fact]
    public void A_collectable_counts_only_the_collectability_it_is_certain_to_reach()
    {
        var c = new CraftOutcome(true, 8_200, [5_500, 6_500, 8_000]) { QualityMax = 11_000, CanHq = false };
        Assert.Equal(820, c.SureCollectability);
        Assert.Equal(0, (c with { Risky = ["RapidSynthesis"] }).SureCollectability);
        Assert.Equal(0, (new CraftOutcome(true, 8_200, []) { QualityMax = 8_200 }).SureCollectability);
    }
}

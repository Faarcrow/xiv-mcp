using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftLevelTests
{
    [Fact]
    public void A_crafter_can_try_recipes_up_to_five_levels_above_its_own()
    {
        // Starch Glue (recipe level 75) crafted at ALC 74 in game; Artisan skips only past five levels.
        Assert.True(CraftLevel.CanAttempt(74, 74));
        Assert.True(CraftLevel.CanAttempt(74, 75));
        Assert.True(CraftLevel.CanAttempt(75, 80));
        Assert.False(CraftLevel.CanAttempt(75, 81));
    }

    [Fact]
    public void A_job_not_unlocked_can_try_nothing()
    {
        Assert.False(CraftLevel.CanAttempt(0, 1));
        Assert.Contains("isn't unlocked", CraftLevel.Problem("CUL", 0, 1));
    }

    [Fact]
    public void The_problem_names_the_level_needed()
    {
        Assert.Null(CraftLevel.Problem("ALC", 74, 75));
        Assert.Equal("GSM is level 75 and the recipe is level 81: a crafter can try recipes up to 5 levels above its own, so GSM needs level 76.",
                     CraftLevel.Problem("GSM", 75, 81));
    }

    [Fact]
    public void Only_a_recipe_above_the_job_within_reach_gets_a_note()
    {
        Assert.NotNull(CraftLevel.Note("ALC", 74, 75));
        Assert.Null(CraftLevel.Note("ALC", 75, 75));
        Assert.Null(CraftLevel.Note("GSM", 75, 81));
    }
}

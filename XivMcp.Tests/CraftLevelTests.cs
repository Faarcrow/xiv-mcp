using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftLevelTests
{
    [Theory]
    [InlineData(74, 75, true)]   // Starch Glue at ALC 74, crafted in game (2026-12-08)
    [InlineData(76, 81, false)]  // Chloroschist Whetstone at GSM 76: "You have not unlocked this recipe." (2026-12-11)
    [InlineData(76, 80, true)]
    [InlineData(75, 76, false)]  // the 76-80 bracket opens at 76
    [InlineData(80, 80, true)]
    [InlineData(1, 5, true)]
    public void A_crafter_opens_recipes_up_to_the_top_of_its_five_level_bracket(int job, int recipe, bool can) =>
        Assert.Equal(can, CraftLevel.CanAttempt(job, recipe));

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
        Assert.Equal("GSM is level 76 and the recipe is level 81: the crafting log opens recipes up to the top of the job's five-level bracket (80), " +
                     "so GSM needs level 81.", CraftLevel.Problem("GSM", 76, 81));
        Assert.EndsWith("so LTW needs level 76.", CraftLevel.Problem("LTW", 72, 78));
    }

    [Fact]
    public void Only_a_recipe_above_the_job_within_reach_gets_a_note()
    {
        Assert.NotNull(CraftLevel.Note("ALC", 74, 75));
        Assert.Null(CraftLevel.Note("ALC", 75, 75));
        Assert.Null(CraftLevel.Note("GSM", 76, 81));
    }
}

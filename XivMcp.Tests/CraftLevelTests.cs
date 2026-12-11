using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftLevelTests
{
    [Theory]
    // NotebookDivision.CraftOpeningLevel (2026-12-11): 1-5 at 0, 6-10 at 3, 71-75 at 68, 76-80 at 73, 81-85 at 78, 96-100 at 93.
    [InlineData(1, 0)]
    [InlineData(5, 0)]
    [InlineData(6, 3)]
    [InlineData(75, 68)]
    [InlineData(76, 73)]
    [InlineData(80, 73)]
    [InlineData(81, 78)]
    [InlineData(100, 93)]
    public void A_page_opens_three_levels_before_its_first_recipe(int recipe, int opening) =>
        Assert.Equal(opening, CraftLevel.OpeningLevel(recipe));

    [Theory]
    [InlineData(74, 75, true)]   // Starch Glue at ALC 74, crafted in game (2026-12-08)
    [InlineData(76, 81, false)]  // Chloroschist Whetstone at GSM 76: "You have not unlocked this recipe." (2026-12-11)
    [InlineData(75, 76, true)]   // Titanbronze Ingot at BSM 75: its page (76-80) opened at 73
    [InlineData(72, 78, false)]  // Sea Swallow Leather at LTW 72
    [InlineData(78, 85, true)]
    public void A_crafter_can_attempt_a_recipe_once_its_page_is_open(int job, int recipe, bool can) =>
        Assert.Equal(can, CraftLevel.CanAttempt(job, CraftLevel.OpeningLevel(recipe)));

    [Fact]
    public void A_job_not_unlocked_can_try_nothing()
    {
        Assert.False(CraftLevel.CanAttempt(0, 0));
        Assert.Contains("isn't unlocked", CraftLevel.Problem("CUL", 0, 1, 0));
    }

    [Fact]
    public void The_problem_names_the_page_and_when_it_opens()
    {
        Assert.Null(CraftLevel.Problem("ALC", 74, 75, 68, "71-75"));
        Assert.Equal("GSM is level 76: the crafting log page 81-85 with this level 81 recipe opens at level 78.",
                     CraftLevel.Problem("GSM", 76, 81, 78, "81-85"));
    }

    [Fact]
    public void Only_a_recipe_above_the_job_whose_page_is_open_gets_a_note()
    {
        Assert.NotNull(CraftLevel.Note("ALC", 74, 75, 68));
        Assert.Null(CraftLevel.Note("ALC", 75, 75, 68));
        Assert.Null(CraftLevel.Note("GSM", 76, 81, 78));
    }
}

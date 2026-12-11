using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftStopCauseTests
{
    [Theory]
    [InlineData("[Artisan] Insufficient materials for Sandteak Cane. Moving on.", "Insufficient materials for Sandteak Cane. Moving on.")]
    [InlineData("[Artisan] Insufficient level for Ametrine. Moving on.", "Insufficient level for Ametrine. Moving on.")]
    [InlineData("You haven't unlocked the recipe book Master Alchemist VII for this recipe. Moving on.",
                "You haven't unlocked the recipe book Master Alchemist VII for this recipe. Moving on.")]
    [InlineData("[Lifestream] Teleporting.", null)]
    [InlineData("[Artisan] ", null)]
    public void Only_Artisan_s_lines_are_kept(string chat, string? line) => Assert.Equal(line, CraftStopCause.ArtisanLine(chat));

    [Fact]
    public void The_cause_names_what_the_next_craft_lacks_and_what_Artisan_said()
    {
        // 2026-12-05: the list stopped at Sandteak Cane, missing the Growth Formula Kappa.
        var cause = CraftStopCause.Describe(false, [new Shortage("Growth Formula Kappa", 1)], null,
                                            ["Insufficient materials for Sandteak Cane. Moving on.", "Insufficient materials for Sandteak Cane. Moving on."]);
        Assert.Equal("its next craft lacks 1 Growth Formula Kappa; Artisan said: \"Insufficient materials for Sandteak Cane. Moving on.\"", cause);
    }

    [Fact]
    public void The_game_s_own_error_is_named_before_Artisan_s()
    {
        // 2026-12-11: a GSM 81 recipe at GSM 76; Artisan only said it paused after errors.
        var cause = CraftStopCause.Describe(false, [], null, ["Current crafting mode has been paused due to too many errors in succession."],
                                            ["Unable to display. You have not unlocked this recipe.", "Unable to display. You have not unlocked this recipe."]);
        Assert.Equal("the game said: \"Unable to display. You have not unlocked this recipe.\"; Artisan said: " +
                     "\"Current crafting mode has been paused due to too many errors in succession.\"", cause);
    }

    [Fact]
    public void Full_bags_and_the_level_come_first_and_the_guess_only_without_evidence()
    {
        Assert.StartsWith("the bags are full", CraftStopCause.Describe(true, [], null, []));
        Assert.Equal("GSM needs level 76", CraftStopCause.Describe(false, [], "GSM needs level 76.", []));
        Assert.Contains("gave no reason", CraftStopCause.Describe(false, [], null, []));
    }
}

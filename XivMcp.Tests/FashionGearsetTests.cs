using XivMcp.Fashion;

namespace XivMcp.Tests;

public class FashionGearsetTests
{
    private sealed record Option(string Name, FashionOutfit Outfit, bool Current);

    private static Option Set(string name, long cost, int score = 80, int target = 80, bool current = false) =>
        new(name, new FashionOutfit([new FashionChoice(GearSlots.Body, null, DyeChange.None, score, cost)], score, score >= target), current);

    private static List<string> Order(params Option[] options) =>
        FashionPlanner.Order(options, o => o.Outfit, o => o.Current).Select(o => o.Name).ToList();

    [Fact]
    public void The_cheapest_outfit_that_reaches_the_target_comes_first()
    {
        Assert.Equal(["Dancer", "Sage", "Paladin"], Order(Set("Sage", 2_100, current: true), Set("Dancer", 1_100), Set("Paladin", 14_000)));
    }

    [Fact]
    public void A_tie_stays_on_the_current_gear_set()
    {
        Assert.Equal(["Sage", "Dancer"], Order(Set("Dancer", 1_100), Set("Sage", 1_100, current: true)));
        Assert.Equal(["Sage", "Dancer"], Order(Set("Dancer", 1_100 - FashionPlanner.Switch + 1), Set("Sage", 1_100, current: true)));
        Assert.Equal(["Dancer", "Sage"], Order(Set("Dancer", 1_100 - FashionPlanner.Switch - 1), Set("Sage", 1_100, current: true)));
    }

    [Fact]
    public void Outfits_that_fall_short_come_last_the_highest_score_first()
    {
        Assert.Equal(["Paladin", "Dancer", "Sage"],
            Order(Set("Sage", 0, score: 70, current: true), Set("Dancer", 0, score: 76), Set("Paladin", 90_000)));
    }

    [Fact]
    public void An_outfit_costs_what_its_choices_cost()
    {
        var outfit = new FashionOutfit(
            [new FashionChoice(GearSlots.Body, null, DyeChange.None, 10, FashionPlanner.Buy + 100), new FashionChoice(GearSlots.Feet, null, DyeChange.Dye, 12, 1_216)], 22, false);
        Assert.Equal(FashionPlanner.Buy + 100 + 1_216, outfit.Cost);
    }

    [Fact]
    public void The_step_after_a_gear_set_change_leaves_out_the_set_it_just_tried_so_the_changes_end()
    {
        (int?, bool)[] planned = [(4, true), (10, false), (1, false), (null, false)];
        // Starting the job: every gear set stays a choice, the one worn at the start too.
        Assert.Equal([4, 10, 1], FashionPlanner.NextGearsets(planned, replanning: false));
        // In the step, after changing to 10: it is the one worn now, and fell short if the step changes again.
        (int?, bool)[] afterChange = [(10, true), (4, false), (1, false)];
        Assert.Equal([4, 1], FashionPlanner.NextGearsets(afterChange, replanning: true));
        Assert.Equal([1], FashionPlanner.NextGearsets([(4, true), (1, false)], replanning: true));
        Assert.Empty(FashionPlanner.NextGearsets([(1, true)], replanning: true));
    }
}

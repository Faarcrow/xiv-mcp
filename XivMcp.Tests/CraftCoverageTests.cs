using XivMcp.Crafting;

namespace XivMcp.Tests;

public class CraftCoverageTests
{
    // 2026-12-11's list, simplified: lumber from logs (missing), then the rod from lumber + an ingot (both in the bags), then glue.
    private const uint Log = 1, Lumber = 2, Ingot = 3, Rod = 4, Vine = 5, Sap = 6, Glue = 7, Crystal = 8;

    private static CoverageEntry Entry(uint recipe, uint item, int crafts, int yield, params (uint, int)[] ingredients) =>
        new(recipe, $"item {item}", item, crafts, yield, ingredients);

    [Fact]
    public void Crafts_the_bags_cover_start_and_the_rest_is_named()
    {
        var entries = new[]
        {
            Entry(10, Lumber, 1, 1, (Log, 4), (Crystal, 1)),
            Entry(11, Rod, 1, 1, (Lumber, 2), (Ingot, 1), (Crystal, 1)),
            Entry(12, Glue, 1, 1, (Vine, 2), (Sap, 2), (Crystal, 1)),
        };
        var plan = CraftCoverage.Plan(entries, new Dictionary<uint, int> { [Lumber] = 2, [Ingot] = 1, [Crystal] = 10, [Sap] = 2 });
        // The lumber lacks its logs; the rod uses the lumber already there; the glue lacks the vines.
        Assert.Equal([new RecipeCount(11, 1)], plan.Covered);
        Assert.Equal([10u, 12u], plan.Left.Select(g => g.RecipeId));
        Assert.Contains("lacks 4 of item 1", plan.Left[0].Why);
        Assert.Equal(Vine, CraftCoverage.ShortItem(plan.Left[1]));
    }

    [Fact]
    public void An_intermediate_made_earlier_feeds_the_craft_after_it()
    {
        var entries = new[]
        {
            Entry(10, Lumber, 1, 2, (Log, 4)),              // one craft makes 2
            Entry(11, Rod, 1, 1, (Lumber, 2), (Ingot, 1)),
        };
        var plan = CraftCoverage.Plan(entries, new Dictionary<uint, int> { [Log] = 4, [Ingot] = 1 });
        Assert.True(plan.All);
        Assert.Equal([new RecipeCount(10, 1), new RecipeCount(11, 1)], plan.Covered);
    }

    [Fact]
    public void Part_of_an_entry_can_be_covered()
    {
        var plan = CraftCoverage.Plan([Entry(10, Lumber, 5, 1, (Log, 4))], new Dictionary<uint, int> { [Log] = 13 });
        Assert.Equal([new RecipeCount(10, 3)], plan.Covered);
        Assert.Equal(2, plan.Left.Single().Crafts);
    }

    [Fact]
    public void A_blocked_recipe_is_left_out_whatever_the_bags_hold()
    {
        var blocked = Entry(10, Lumber, 1, 1, (Log, 4)) with { Blocked = "no gear set for CRP" };
        var plan = CraftCoverage.Plan([blocked], new Dictionary<uint, int> { [Log] = 99 });
        Assert.Empty(plan.Covered);
        Assert.True(plan.Left.Single().Blocked);
        Assert.Equal("no gear set for CRP", plan.Left.Single().Why);
        Assert.Null(CraftCoverage.ShortItem(plan.Left.Single()));
    }

    [Fact]
    public void Skip_if_enough_crafts_only_up_to_what_the_list_wants_held()
    {
        // 2026-12-11: a list of 4 Copper Ingots with 3 held and "skip items you already have enough of": Artisan made 1.
        const uint Ore = 20, Ingot = 21, Shard = 22;
        var list = new[] { Entry(30, Ingot, 4, 1, (Ore, 3), (Shard, 1)) };
        var bags = new Dictionary<uint, int> { [Ingot] = 3, [Ore] = 57, [Shard] = 99 };
        Assert.Equal([new RecipeCount(30, 1)], CraftCoverage.Plan(list, bags, skipIfEnough: true).Covered);
        Assert.Equal([new RecipeCount(30, 4)], CraftCoverage.Plan(list, bags).Covered);
        // Holding enough already: nothing to craft, and nothing left out.
        var plan = CraftCoverage.Plan(list, new Dictionary<uint, int> { [Ingot] = 9 }, skipIfEnough: true);
        Assert.Empty(plan.Covered);
        Assert.True(plan.All);
    }

    [Fact]
    public void Skip_if_enough_wants_of_an_intermediate_what_the_list_uses_up()
    {
        // 2 rods take 4 lumber: with 3 lumber held, one lumber craft (yield 1) is wanted, not the list's 4; literally, 4 - 3 = 1 as well,
        // so make it a list of 2 lumber where the use (4) is more than the quantity.
        var entries = new[] { Entry(10, Lumber, 2, 1, (Log, 4)), Entry(11, Rod, 2, 1, (Lumber, 2), (Ingot, 1)) };
        var bags = new Dictionary<uint, int> { [Lumber] = 3, [Log] = 40, [Ingot] = 2 };
        Assert.Equal(1, CraftCoverage.Plan(entries, bags, skipIfEnough: true).Covered.Single(c => c.RecipeId == 10).Crafts);
        // Literal: the list's own quantity (2) is held already: no lumber crafted.
        Assert.DoesNotContain(CraftCoverage.Plan(entries, bags, skipIfEnough: true, skipLiteral: true).Covered, c => c.RecipeId == 10);
    }
}

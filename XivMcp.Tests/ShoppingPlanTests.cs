using XivMcp.Shops;

namespace XivMcp.Tests;

public class ShoppingPlanTests
{
    private const uint Purple = 33913, Poetics = 28, Gil = PaymentOption.Gil;
    private const uint ScripUldah = 1001, ScripGridania = 1002, Hismena = 1012228, Auriana = 1008119, Merchant = 1003;

    private static string Name(uint id) => id switch { Purple => "Purple Crafters' Scrip", Poetics => "Allagan Tomestone of Poetics", Gil => "Gil", _ => $"item {id}" };

    private static PlannedLine Line(int index, uint cost, uint amount, long held, int need, params uint[] npcs) =>
        new(index, 1000u + (uint)index, $"Item {index}", need, new PaymentOption("Shop", [1], 1, [new PaymentCost(cost, amount, held)], npcs));

    [Fact]
    public void Lines_spend_in_order_and_one_that_no_longer_fits_is_left_out()
    {
        var lines = new[] { Line(0, Purple, 225, 1000, 3), Line(1, Purple, 225, 1000, 2), Line(2, Purple, 75, 1000, 1) };
        var (kept, skipped) = ShoppingPlan.Fit(lines, _ => 0, upTo: false, Name);
        Assert.Equal([0, 2], kept.Select(l => l.Index));
        var miss = Assert.Single(skipped);
        Assert.Equal(1, miss.Index);
        Assert.Equal("It needs 450 Purple Crafters' Scrip: you have 1,000 and the items before it take the rest.", miss.Reason);
    }

    [Fact]
    public void A_reserve_is_never_spent()
    {
        var (kept, skipped) = ShoppingPlan.Fit([Line(0, Poetics, 375, 720, 1)], id => id == Poetics ? 400 : 0, upTo: false, Name);
        Assert.Empty(kept);
        Assert.Equal("It needs 375 Allagan Tomestone of Poetics: you have 720, you keep 400.", Assert.Single(skipped).Reason);
    }

    [Fact]
    public void Up_to_cuts_a_line_to_what_still_fits()
    {
        var (kept, skipped) = ShoppingPlan.Fit([Line(0, Purple, 200, 1085, 17)], _ => 0, upTo: true, Name);
        Assert.Empty(skipped);
        Assert.Equal(5, Assert.Single(kept).Need);
    }

    [Fact]
    public void Totals_add_up_per_currency()
    {
        var totals = ShoppingPlan.Totals([Line(0, Purple, 225, 9999, 2), Line(1, Purple, 75, 9999, 1), Line(2, Gil, 3, 9999, 10)]);
        Assert.Equal(525, totals[Purple]);
        Assert.Equal(30, totals[Gil]);
    }

    [Fact]
    public void One_npc_selling_everything_is_one_stop_and_the_nearest_one_is_taken()
    {
        // The Handking set: every scrip exchange sells all of it; Gridania is nearer by the order given.
        var lines = Enumerable.Range(0, 5).Select(i => Line(i, Purple, 75, 3570, 1, ScripUldah, ScripGridania)).ToList();
        var visit = Assert.Single(ShoppingPlan.Visits(lines, [ScripGridania, ScripUldah]));
        Assert.Equal(ScripGridania, visit.Npc);
        Assert.Equal(5, visit.Lines.Count);
    }

    [Fact]
    public void Fewest_stops_beat_the_nearest_npc_for_each_item()
    {
        // The merchant is nearest for line 0, but the Poetics vendors sell lines 0 and 1 together.
        var lines = new[] { Line(0, Gil, 10, 999, 1, Merchant, Hismena), Line(1, Poetics, 375, 720, 1, Hismena, Auriana) };
        var visit = Assert.Single(ShoppingPlan.Visits(lines, [Merchant, Auriana, Hismena]));
        Assert.Equal(Hismena, visit.Npc);
    }

    [Fact]
    public void Several_stops_go_nearest_first()
    {
        var lines = new[] { Line(0, Purple, 75, 3570, 1, ScripUldah), Line(1, Poetics, 375, 720, 1, Hismena), Line(2, Gil, 3, 999, 1, Merchant) };
        Assert.Equal([Merchant, ScripUldah, Hismena], ShoppingPlan.Visits(lines, [Merchant, ScripUldah]).Select(v => v.Npc));
    }

    [Theory]
    [InlineData(5, null, 2, 5)]
    [InlineData(1, 5, 2, 3)]
    [InlineData(1, 5, 7, 0)]
    public void Need_is_more_or_up_to_an_owned_total(int quantity, int? own, int held, int need) =>
        Assert.Equal(need, ShoppingPlan.Need(quantity, own, held));

    [Theory]
    [InlineData(3, null, 0, 1)]  // three Timeworn Peisteskin Maps asked: one can be held
    [InlineData(1, null, 1, 0)]  // one held already
    [InlineData(1, 3, 0, 1)]
    public void A_unique_item_needs_at_most_the_one_not_held(int quantity, int? own, int held, int need) =>
        Assert.Equal(need, ShoppingPlan.Need(quantity, own, held, unique: true));

    [Theory]
    [InlineData(58, 54, 1)]  // the Venture: exactly what is above the reserve
    [InlineData(54, 54, 0)]  // after it: not one more
    [InlineData(50, 54, -1)] // already below the reserve
    [InlineData(58, 0, 14)]
    public void Trades_stop_at_the_reserve(long held, long keep, long trades) =>
        Assert.Equal(trades, ShoppingPlan.TradesAbove([new PaymentCost(27, 4, held)], [held], _ => keep));

    [Fact]
    public void Trades_with_two_costs_are_limited_by_the_scarcer_one()
    {
        PaymentCost[] costs = [new(28, 100, 345), new(7228, 1, 1)];
        Assert.Equal(1, ShoppingPlan.TradesAbove(costs, [345, 1], _ => 0));
        Assert.Equal(0, ShoppingPlan.TradesAbove(costs, [345, 1], id => id == 28 ? 300 : 0));
    }
}

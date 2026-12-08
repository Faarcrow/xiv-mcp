using XivMcp.Shops;

namespace XivMcp.Tests;

public class ExchangeRowsTests
{
    private const uint Philosophy = 24909, Mythology = 26536, Mendacity = 39365;

    [Fact]
    public void The_row_paid_with_a_tomestone_the_player_has_is_picked()
    {
        // The Past Irregular Tomestone Exchange: Magicked Prisms (Job Mastery) for each old irregular tomestone.
        var rows = new[]
        {
            new ExchangeRow(0, [new(Philosophy, 1, 0)]),
            new ExchangeRow(1, [new(Mythology, 1, 0)]),
            new ExchangeRow(9, [new(Mendacity, 1, 49)]),
        };
        Assert.Equal(9, ExchangeRows.Pick(rows)!.Index);
    }

    [Fact]
    public void The_chosen_way_to_pay_picks_its_row_even_when_another_comes_first()
    {
        // The Newest exchange: Astronomy II first, Astronomy I second; the player chose Astronomy I.
        var rows = new[] { new ExchangeRow(0, [new(51751, 1, 10)]), new ExchangeRow(1, [new(51750, 1, 3)]) };
        Assert.Equal(1, ExchangeRows.Pick(rows, [51750u])!.Index);
        Assert.Null(ExchangeRows.Pick(rows, [Mendacity]));
    }

    [Fact]
    public void Rows_whose_costs_could_not_be_read_are_taken_as_the_chosen_way()
    {
        // A window that keeps its costs elsewhere: the payment was approved from the game data.
        Assert.Equal(4, ExchangeRows.Pick([new ExchangeRow(4, [])], [28u])!.Index);
        // But a row read with another currency is not.
        Assert.Null(ExchangeRows.Pick([new ExchangeRow(4, [new(48, 375, 0)])], [28u]));
    }

    [Fact]
    public void Every_cost_of_a_row_must_be_held()
    {
        var rows = new[]
        {
            new ExchangeRow(0, [new(7228, 1, 1), new(28, 100, 50)]), // the old piece, but not enough Poetics
            new ExchangeRow(1, [new(7228, 1, 1), new(28, 100, 720)]),
        };
        Assert.Equal(1, ExchangeRows.Pick(rows)!.Index);
    }

    [Fact]
    public void An_hq_cost_is_the_item_paid_with()
    {
        // Talan's Master Crafting Tomes: Master Alchemist I for an HQ Growth Formula Delta Concentrate (agent id 1005474).
        var cost = ExchangeCost.FromAgent(1_005_474, 1, 1);
        Assert.Equal(new ExchangeCost(5474, 1, 1, true), cost);
        Assert.Equal(0, ExchangeRows.Pick([new ExchangeRow(0, [cost])], [5474u])!.Index);
        Assert.False(ExchangeCost.FromAgent(28, 100, 720).Hq);
    }

    [Fact]
    public void Without_an_affordable_row_the_first_is_taken_and_none_without_rows()
    {
        var rows = new[] { new ExchangeRow(3, [new(Philosophy, 1, 0)]), new ExchangeRow(4, []) };
        Assert.Equal(3, ExchangeRows.Pick(rows)!.Index);
        Assert.False(rows[1].Affordable); // costs not read: not known to be affordable
        Assert.Null(ExchangeRows.Pick([]));
    }
}

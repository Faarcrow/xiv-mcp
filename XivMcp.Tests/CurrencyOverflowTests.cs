using XivMcp.Shops;

namespace XivMcp.Tests;

/// <summary>What to do with a currency past its cap (S79): the saved answer, how many to buy, the items offered.</summary>
public class CurrencyOverflowTests
{
    [Theory]
    [InlineData("buy:21069", OverflowWay.Buy, 21069u)]
    [InlineData("lose", OverflowWay.Lose, 0u)]
    [InlineData("leave", OverflowWay.Leave, 0u)]
    public void An_overflow_choice_reads_back_as_saved(string saved, OverflowWay way, uint item)
    {
        var choice = OverflowChoice.Parse(saved);
        Assert.Equal(new OverflowChoice(way, item), choice);
        Assert.Equal(saved, choice!.Saved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("buy:")]
    [InlineData("buy:0")]
    [InlineData("always")]
    public void An_unknown_overflow_choice_is_asked_again(string? saved) => Assert.Null(OverflowChoice.Parse(saved));

    [Fact]
    public void Enough_is_bought_to_make_room_for_the_seals_past_the_cap()
    {
        Assert.Equal(8, CurrencyOverflow.ToBuy(1_600, 200));
        Assert.Equal(9, CurrencyOverflow.ToBuy(1_601, 200));
        Assert.Equal(0, CurrencyOverflow.ToBuy(0, 200));
    }

    [Fact]
    public void Overflow_options_are_items_that_sell_within_a_day_by_gil_per_seal_then_items_the_player_keeps()
    {
        OverflowBuy[] shop =
        [
            new(21800, 200, true, 12, GilEach: 145, SoldADay: 4_902), // Glamour Prism: 0.73 gil a seal, 8 sell in a day
            new(6141, 500, true, 0, GilEach: 330, SoldADay: 92),      // Cordial: 0.66 gil a seal
            new(6662, 1100, true, 0, GilEach: 3_000, SoldADay: 1),    // Eorzean Map: 2.7 gil a seal, but 2 wouldn't sell in a day
            new(5598, 230, true, 0, GilEach: 9, SoldADay: 14),        // Grade 5 Dark Matter: 0.04 gil a seal
            new(1619, 1060, true, 0),                                 // no sales on the home world
            new(21069, 2000, false, 40),                              // Maelstrom Aetheryte Tickets: kept
            new(21072, 200, false, 3_000),                            // ventures: kept
            new(6017, 200, false, 0),                                 // a chocobo issuance: none kept
            new(4567, 1710, false, 2),
            new(4374, 5000, false, 1, Stacks: false),                 // spectacles worn: gear, not used up
        ];
        var options = CurrencyOverflow.Options(shop, 1_600, sellable: 3);
        Assert.Equal([21800u, 6141u, 5598u, 21072u, 4567u, 21069u], options.Select(o => o.ItemId));
    }

    [Fact]
    public void Past_the_cap_is_what_the_gains_take_over_it()
    {
        Assert.Equal(400, CurrencyOverflow.PastCap(3_900, 500, 4_000));
        Assert.Equal(0, CurrencyOverflow.PastCap(3_000, 500, 4_000));
    }

    [Fact]
    public void Spending_answers_name_the_currency_so_a_lasting_one_reads_as_about_it_not_the_item()
    {
        Assert.Equal(["Yes, this time", "Yes, and let jobs spend Storm Seals without asking", "No, plan it without Storm Seals",
                      "No, and never let jobs spend Storm Seals"], SpendChoice.Options("Storm Seals"));
        Assert.Equal((true, false), SpendChoice.Read(0));
        Assert.Equal((true, true), SpendChoice.Read(1));
        Assert.Equal((false, false), SpendChoice.Read(2));
        Assert.Equal((false, true), SpendChoice.Read(3));
    }

    [Fact]
    public void Two_hand_ins_paying_the_same_currency_add_up_against_its_cap()
    {
        HandInGain[] gains =
        [
            new("deliver_to_grand_company", 20, 88_000, 90_000, 1_500),
            new("deliver_to_grand_company", 20, 88_000, 90_000, 1_210),
            new("turn_in_collectables", 33913, 3_000, 4_000, 600),
        ];
        var past = HandInGains.PastCap(gains);
        Assert.Equal(710, past[20]);
        Assert.False(past.ContainsKey(33913));
    }
}

using System;
using XivMcp.Shops;

namespace XivMcp.Tests;

public class BuybackLedgerTests
{
    private static readonly DateTime T0 = new(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Shop = BuybackPlace.Shop;
    private static readonly string Wyn = BuybackPlace.Retainer("Wyn");

    private static BuybackSale Sale(int quantity, long? unitValue, uint id = 5, bool hq = false) => new(id, $"Item {id}", hq, quantity, unitValue);

    [Fact]
    public void Nothing_sold_never_asks()
    {
        var ledger = new BuybackLedger();
        Assert.False(ledger.Check(Shop, 15_000).Ask);
    }

    [Fact]
    public void Sales_worth_more_than_the_threshold_ask()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(10, 1_000));
        ledger.Add(Shop, Sale(1, 6_000, id: 7));
        var check = ledger.Check(Shop, 15_000);
        Assert.True(check.Ask);
        Assert.Equal(16_000, check.Total);
        Assert.Equal(2, check.Sales.Count);
    }

    [Fact]
    public void Sales_worth_the_threshold_or_less_close_without_asking()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(15, 1_000));
        var check = ledger.Check(Shop, 15_000);
        Assert.False(check.Ask);
        Assert.Equal(15_000, check.Total);
    }

    [Fact]
    public void An_unknown_value_asks()
    {
        // Online lookups off, Universalis down, or an untradable item: XIV MCP can't tell what would be lost.
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, 10));
        ledger.Add(Shop, Sale(1, null, id: 9));
        var check = ledger.Check(Shop, 15_000);
        Assert.True(check.Ask);
        Assert.Null(check.Total);
    }

    [Fact]
    public void A_threshold_of_zero_never_asks()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, null));
        ledger.Add(Wyn, Sale(99, 1_000_000));
        Assert.False(ledger.Check(Shop, 0).Ask);
        Assert.False(ledger.Check(Wyn, 0).Ask);
        Assert.False(ledger.Check(BuybackPlace.Retainer("Other"), 0, gameShowsBuyback: true).Ask);
    }

    [Fact]
    public void A_retainer_whose_buyback_xiv_mcp_did_not_fill_asks()
    {
        // The player sold things through the retainer themselves: their value is unknown.
        var ledger = new BuybackLedger();
        var check = ledger.Check(Wyn, 15_000, gameShowsBuyback: true);
        Assert.True(check.Ask);
        Assert.Null(check.Total);
        Assert.Empty(check.Sales);
    }

    [Fact]
    public void A_retainer_with_cheap_sales_of_xiv_mcp_is_dismissed_without_asking()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Wyn, Sale(3, 20));
        Assert.False(ledger.Check(Wyn, 15_000, gameShowsBuyback: true).Ask);
    }

    [Fact]
    public void Places_are_kept_apart()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Wyn, Sale(1, 50_000));
        Assert.False(ledger.Check(Shop, 15_000).Ask);
        Assert.False(ledger.Check(BuybackPlace.Retainer("Other"), 15_000).Ask);
        Assert.True(ledger.Check(Wyn, 15_000).Ask);
    }

    [Fact]
    public void A_place_closed_for_a_moment_is_cleared()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, 50_000));
        ledger.Seen(Shop, open: false, T0);
        Assert.NotEmpty(ledger.At(Shop));
        ledger.Seen(Shop, open: false, T0 + BuybackLedger.ClosedFor);
        Assert.Empty(ledger.At(Shop));
    }

    [Fact]
    public void A_place_that_flickers_keeps_its_sales()
    {
        // A window can be hidden for a frame while another opens over it; only a place closed for a while has lost its buyback.
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, 50_000));
        ledger.Seen(Shop, open: false, T0);
        ledger.Seen(Shop, open: true, T0 + TimeSpan.FromMilliseconds(100));
        ledger.Seen(Shop, open: false, T0 + BuybackLedger.ClosedFor);
        Assert.NotEmpty(ledger.At(Shop));
    }

    [Fact]
    public void Clearing_a_place_forgets_its_sales_only()
    {
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, 50_000));
        ledger.Add(Wyn, Sale(1, 50_000));
        ledger.Clear(Wyn);
        Assert.Empty(ledger.At(Wyn));
        Assert.NotEmpty(ledger.At(Shop));
        Assert.Equal([Shop], ledger.Places);
    }

    [Fact]
    public void A_shop_keeps_its_last_10_sales()
    {
        var ledger = new BuybackLedger();
        for (var i = 1; i <= 11; i++) ledger.Add(Shop, Sale(i, 1_000, id: (uint)i));
        var kept = ledger.At(Shop);
        Assert.Equal(10, kept.Count);
        Assert.Equal(2, kept[0].Quantity);
        Assert.Equal(11, kept[^1].Quantity);
    }

    [Fact]
    public void A_retainer_keeps_its_last_20_sales()
    {
        // As in game: 21 stacks of 1 to 21 sold through a retainer left 2 to 21 in her "Item buyback".
        var ledger = new BuybackLedger();
        for (var i = 1; i <= 21; i++) ledger.Add(Wyn, Sale(i, 1));
        var kept = ledger.At(Wyn);
        Assert.Equal(20, kept.Count);
        Assert.Equal(2, kept[0].Quantity);
        Assert.Equal(21, kept[^1].Quantity);
    }

    [Fact]
    public void A_dropped_sale_no_longer_asks()
    {
        // The one worth asking about was pushed out by ten cheap ones: the game can't sell it back any more.
        var ledger = new BuybackLedger();
        ledger.Add(Shop, Sale(1, 50_000, id: 99));
        for (var i = 0; i < 10; i++) ledger.Add(Shop, Sale(1, 10));
        Assert.False(ledger.Check(Shop, 15_000).Ask);
    }

    [Fact]
    public void Retainer_places_are_recognised()
    {
        Assert.True(BuybackPlace.IsRetainer(Wyn));
        Assert.False(BuybackPlace.IsRetainer(Shop));
        Assert.Equal("Wyn", BuybackPlace.RetainerName(Wyn));
    }

    [Theory]
    [InlineData(false, 100.0, 300.0, 150.0, 100L)]
    [InlineData(true, 100.0, 300.0, 150.0, 300L)]
    [InlineData(true, 100.0, null, 150.0, 150L)]
    [InlineData(false, null, null, null, null)]
    public void The_market_value_is_the_average_sale_price_of_that_quality(bool hq, double? nq, double? hqAverage, double? any, long? expected)
    {
        Assert.Equal(expected, BuybackRule.UnitValue(hq, nq, hqAverage, any));
    }

    // The summaries are read as plain text (logs, the assistant): the gil symbol reads "gil" there.
    private const string G = "gil";

    [Fact]
    public void The_question_says_how_many_items_and_what_they_are_worth()
    {
        Assert.Equal($"XIV MCP sold 2 items here, worth 10,500 {G} on the market board.",
                     BuybackRule.Summary([Sale(10, 1_000), Sale(1, 500, id: 9)], "here").Plain);
        // Two sales of one item are one item.
        Assert.Equal($"XIV MCP sold 2 items through Aria, worth 12,500 {G} on the market board.",
                     BuybackRule.Summary([Sale(10, 1_000), Sale(1, 500, id: 9), Sale(2, 1_000)], "through Aria").Plain);
    }

    [Fact]
    public void One_item_is_named_with_its_count_and_icon()
    {
        var line = BuybackRule.Summary([Sale(4, 100, id: 9, hq: true), Sale(6, 100, id: 9, hq: true)], "here");
        Assert.Equal($"XIV MCP sold 10x Item 9 (HQ) here, worth 1,000 {G} on the market board.", line.Plain);
        Assert.Contains(new Permissions.PromptCell("Item 9 (HQ)", 9, true, 10), line.Runs);
    }

    [Fact]
    public void Items_without_a_market_price_make_the_value_a_floor()
    {
        Assert.Equal($"XIV MCP sold 3 items here, worth at least 10,000 {G} (2 have no market price).",
                     BuybackRule.Summary([Sale(10, 1_000), Sale(1, null, id: 9), Sale(1, null, id: 8)], "here").Plain);
        Assert.Equal("XIV MCP sold 2 items here, none with a market price.", BuybackRule.Summary([Sale(1, null), Sale(1, null, id: 9)], "here").Plain);
        Assert.Equal("XIV MCP sold 1x Item 5 here, which has no market price.", BuybackRule.Summary([Sale(1, null)], "here").Plain);
    }
}

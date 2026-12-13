using XivMcp.Shops;

namespace XivMcp.Tests;

public class MarketPurchaseTests
{
    private static MarketOffer Offer(ulong id, uint price, uint quantity, uint tax = 0) => new(id, price, quantity, tax);

    private static ulong[] Ids(IEnumerable<MarketOffer> offers) => offers.Select(o => o.Id).OrderBy(i => i).ToArray();

    [Fact]
    public void A_small_dearer_listing_beats_a_cheap_big_stack()
    {
        // 96 at 1,897 would cost 182k for 2 wanted; the pair at 2,000 costs 4k.
        var offers = new[] { Offer(1, 1897, 96), Offer(2, 1998, 35), Offer(3, 2000, 2), Offer(4, 2000, 2) };
        var chosen = MarketPurchase.Cheapest(offers, wanted: 2);
        Assert.Single(chosen);
        Assert.Equal(2u, chosen[0].Quantity);
        Assert.Equal(2000u, chosen[0].UnitPrice);
    }

    [Fact]
    public void Combines_small_listings_when_that_is_cheapest()
    {
        var offers = new[] { Offer(1, 100, 50), Offer(2, 150, 1), Offer(3, 160, 2) };
        Assert.Equal([2ul, 3ul], Ids(MarketPurchase.Cheapest(offers, wanted: 3)));
    }

    [Fact]
    public void Takes_the_cheap_stack_when_it_is_cheapest_in_total()
    {
        var offers = new[] { Offer(1, 1, 99), Offer(2, 500, 1) };
        Assert.Equal([1ul], Ids(MarketPurchase.Cheapest(offers, wanted: 1)));
    }

    [Fact]
    public void Counts_the_tax()
    {
        var offers = new[] { Offer(1, 100, 1, tax: 50), Offer(2, 120, 1, tax: 6) };
        Assert.Equal([2ul], Ids(MarketPurchase.Cheapest(offers, wanted: 1)));
    }

    [Fact]
    public void Not_enough_listed_takes_everything()
    {
        var offers = new[] { Offer(1, 10, 2), Offer(2, 20, 3) };
        Assert.Equal([1ul, 2ul], Ids(MarketPurchase.Cheapest(offers, wanted: 10)));
    }

    [Fact]
    public void Nothing_listed_is_empty()
    {
        Assert.Empty(MarketPurchase.Cheapest([], wanted: 3));
    }
}

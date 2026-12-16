using System;
using XivMcp.Shops;

namespace XivMcp.Tests;

public class ListingSplitTests
{
    [Fact]
    public void AnEvenSplitIsEqual() => Assert.Equal([6, 6, 6], ListingSplit.Sizes(18, 3));

    [Fact]
    public void TheRestGoesToTheFirstListings() => Assert.Equal([7, 7, 6], ListingSplit.Sizes(20, 3));

    [Fact]
    public void OneListingIsTheWholeQuantity() => Assert.Equal([95], ListingSplit.Sizes(95, 1));

    [Fact]
    public void ImpossibleSplitsAreRefused()
    {
        Assert.NotNull(ListingSplit.Problem(5, 0, 99));
        Assert.NotNull(ListingSplit.Problem(5, 6, 99));
        Assert.NotNull(ListingSplit.Problem(100, 21, 99));
        Assert.Null(ListingSplit.Problem(5, 5, 99));
        Assert.Throws<ArgumentOutOfRangeException>(() => ListingSplit.Sizes(2, 3));
    }

    [Fact]
    public void AListingHoldsAt99OrACrystalStack()
    {
        Assert.Equal(99, ListingSplit.MostPerListing(crystal: false));
        Assert.Equal(9999, ListingSplit.MostPerListing(crystal: true));
        Assert.Null(ListingSplit.Problem(99, 1, 99));
        Assert.Null(ListingSplit.Problem(500, 6, 99));
        Assert.Equal("500 in 5 listings is more than the 99 one listing holds; give 'split' 6 or more.", ListingSplit.Problem(500, 5, 99));
        Assert.NotNull(ListingSplit.Problem(999, 1, 99));
        Assert.Null(ListingSplit.Problem(9999, 1, 9999));
    }

    [Fact]
    public void ListingsMustFitOnTheRetainer()
    {
        Assert.Null(ListingSplit.Room("Vesper", 14, 6));
        Assert.Equal("Vesper has 16 of 20 listings, so 4 more fit; this asks for 5.", ListingSplit.Room("Vesper", 16, 5));
    }
}

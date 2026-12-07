using XivMcp.Shops;

namespace XivMcp.Tests;

public class RepricingTests
{
    private const uint Lizard = 23345, Wahoo = 4904;

    [Fact]
    public void ListingsNoEntryCoversAreLeftAlone() =>
        Assert.Null(Repricing.Match([new RepriceEntry(Lizard, "Lizard Tail", 146)], Wahoo, hq: false, "Bram"));

    [Fact]
    public void AnEntryCoversTheItemOnEveryRetainerAndBothQualities()
    {
        var entry = new RepriceEntry(Lizard, "Lizard Tail", 146);
        Assert.Same(entry, Repricing.Match([entry], Lizard, hq: false, "Ada"));
        Assert.Same(entry, Repricing.Match([entry], Lizard, hq: true, "Bram"));
    }

    [Fact]
    public void RetainerAndQualityNarrowAnEntry()
    {
        var entry = new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Bram", Hq: false);
        Assert.Same(entry, Repricing.Match([entry], Wahoo, hq: false, "bram"));
        Assert.Null(Repricing.Match([entry], Wahoo, hq: true, "Bram"));
        Assert.Null(Repricing.Match([entry], Wahoo, hq: false, "Ada"));
    }

    [Fact]
    public void TheNarrowestEntryWins()
    {
        var any = new RepriceEntry(Wahoo, "Wahoo");
        var bram = new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Bram");
        Assert.Same(bram, Repricing.Match([any, bram], Wahoo, hq: false, "Bram"));
        Assert.Same(any, Repricing.Match([any, bram], Wahoo, hq: false, "Ada"));
    }

    [Fact]
    public void OnlyTheNamedRetainersAreOpenedWhenEveryEntryNamesOne()
    {
        string[] withListings = ["Ada", "Bram"];
        Assert.Equal(["Bram"], Repricing.Retainers(withListings, [new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "bram")]));
        Assert.Equal(withListings, Repricing.Retainers(withListings, [new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Bram"), new RepriceEntry(Lizard, "Lizard Tail")]));
        Assert.Equal(withListings, Repricing.Retainers(withListings, []));
    }

    [Fact]
    public void TheSameListingsWithTwoPricesAreRefused()
    {
        Assert.NotNull(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 150)]));
        Assert.Null(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 150, Retainer: "Bram")]));
        Assert.Null(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 146)]));
    }
}

using XivMcp.Shops;

namespace XivMcp.Tests;

public class RepricingTests
{
    private const uint Lizard = 23345, Wahoo = 4904;

    [Fact]
    public void ListingsNoEntryCoversAreLeftAlone() =>
        Assert.Null(Repricing.Match([new RepriceEntry(Lizard, "Lizard Tail", 146)], Wahoo, hq: false, "Kestrel"));

    [Fact]
    public void AnEntryCoversTheItemOnEveryRetainerAndBothQualities()
    {
        var entry = new RepriceEntry(Lizard, "Lizard Tail", 146);
        Assert.Same(entry, Repricing.Match([entry], Lizard, hq: false, "Vesper"));
        Assert.Same(entry, Repricing.Match([entry], Lizard, hq: true, "Kestrel"));
    }

    [Fact]
    public void RetainerAndQualityNarrowAnEntry()
    {
        var entry = new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Kestrel", Hq: false);
        Assert.Same(entry, Repricing.Match([entry], Wahoo, hq: false, "kestrel"));
        Assert.Null(Repricing.Match([entry], Wahoo, hq: true, "Kestrel"));
        Assert.Null(Repricing.Match([entry], Wahoo, hq: false, "Vesper"));
    }

    [Fact]
    public void TheNarrowestEntryWins()
    {
        var any = new RepriceEntry(Wahoo, "Wahoo");
        var kestrel = new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Kestrel");
        Assert.Same(kestrel, Repricing.Match([any, kestrel], Wahoo, hq: false, "Kestrel"));
        Assert.Same(any, Repricing.Match([any, kestrel], Wahoo, hq: false, "Vesper"));
    }

    [Fact]
    public void OnlyTheNamedRetainersAreOpenedWhenEveryEntryNamesOne()
    {
        string[] withListings = ["Vesper", "Kestrel"];
        Assert.Equal(["Kestrel"], Repricing.Retainers(withListings, [new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "kestrel")]));
        Assert.Equal(withListings, Repricing.Retainers(withListings, [new RepriceEntry(Wahoo, "Wahoo", 749, Retainer: "Kestrel"), new RepriceEntry(Lizard, "Lizard Tail")]));
        Assert.Equal(withListings, Repricing.Retainers(withListings, []));
    }

    [Fact]
    public void TheSameListingsWithTwoPricesAreRefused()
    {
        Assert.NotNull(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 150)]));
        Assert.Null(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 150, Retainer: "Kestrel")]));
        Assert.Null(Repricing.Problem([new RepriceEntry(Lizard, "Lizard Tail", 146), new RepriceEntry(Lizard, "Lizard Tail", 146)]));
    }
}

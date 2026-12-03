using XivMcp.Shops;

namespace XivMcp.Tests;

public class ReserveChoicesTests
{
    private static readonly ReserveChoice[] All =
    [
        new(28, "Allagan Tomestone of Poetics", 345),
        new(27, "Allied Seal", 58),
        new(1, "Gil", 9_104_079),
        new(33913, "Purple Crafters' Scrip", 1085),
        new(39366, "Irregular Tomestone of Philosophy", 0),
        new(20, "Storm Seal", 41_545),
    ];

    [Fact]
    public void ListsOnlyWhatIsHeldByName()
    {
        var names = ReserveChoices.Filter(All, "", []).Select(c => c.Name).ToList();
        Assert.Equal(["Allagan Tomestone of Poetics", "Allied Seal", "Gil", "Purple Crafters' Scrip", "Storm Seal"], names);
    }

    [Fact]
    public void LeavesOutCurrenciesThatAlreadyHaveAReserve()
    {
        var ids = ReserveChoices.Filter(All, "", [27, 1]).Select(c => c.Id).ToList();
        Assert.DoesNotContain(27u, ids);
        Assert.DoesNotContain(1u, ids);
        Assert.Contains(28u, ids);
    }

    [Theory]
    [InlineData("seal", new uint[] { 27, 20 })]
    [InlineData("  POETICS ", new uint[] { 28 })]
    [InlineData("philosophy", new uint[0])]
    public void FiltersByAnyPartOfTheNameInAnyCase(string filter, uint[] expected)
    {
        Assert.Equal(expected, ReserveChoices.Filter(All, filter, []).Select(c => c.Id).ToArray());
    }

    [Fact]
    public void ListsACurrencyOnceEvenWhenSeveralShopsTakeIt()
    {
        var twice = All.Append(new ReserveChoice(28, "Allagan Tomestone of Poetics", 345));
        Assert.Single(ReserveChoices.Filter(twice, "poetics", []));
    }
}

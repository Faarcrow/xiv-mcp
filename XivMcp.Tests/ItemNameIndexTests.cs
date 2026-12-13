using XivMcp.Inventory;
using XivMcp.Mcp;

namespace XivMcp.Tests;

/// <summary>Items named by the assistant, found in a German client (names as the game data has them).</summary>
public class ItemNameIndexTests
{
    private static readonly ItemNameIndex German = new([
        (5, "Blitzkristall", "Lightning Crystal"),
        (5594, "Lavendel", "Lavender"),
        (12546, "Roher Sternrubin", "Raw Star Ruby"),
        (12547, "Sternrubin", "Star Ruby"),
        (28, "Allagische Steine der Poesie", "Allagan Tomestone of Poetics"),
        (30, "Dunkelmaterie-Cluster", "Dark Matter Cluster"),
        (31, "Dunkelmaterie-Cluster", "Dark Matter Cluster"),
        (40, "Garlond-Werkzeug", "Garlond Tool"),
        (41, "Garlond Tool", "Garlond Gizmo"), // its name in the client's language is another item's English one
        (0, "", ""),
    ]);

    [Theory]
    [InlineData("Sternrubin", 12547u)]
    [InlineData("sternrubin", 12547u)]
    [InlineData("  Sternrubin ", 12547u)]
    [InlineData("Star Ruby", 12547u)]
    [InlineData("Allagan Tomestone of Poetics", 28u)]
    [InlineData("12546", 12546u)]
    public void Exact_names_in_either_language_and_ids_resolve(string query, uint id)
    {
        Assert.Equal(id, German.Resolve(query, ItemMatch.Exact));
        Assert.Equal(id, German.Resolve(query, ItemMatch.Partial));
    }

    [Fact]
    public void A_part_of_a_name_only_resolves_for_reading()
    {
        Assert.Equal(5594u, German.Resolve("Lavend", ItemMatch.Partial));
        Assert.Equal(5594u, German.Resolve("Lavender", ItemMatch.Exact)); // the English name is exact
        var e = Assert.Throws<ToolException>(() => German.Resolve("Lavend", ItemMatch.Exact));
        Assert.Contains("did you mean Lavendel", e.Message);
    }

    [Fact]
    public void An_English_part_also_finds_the_item_for_reading() =>
        Assert.Equal(5u, German.Resolve("Lightning", ItemMatch.Partial));

    [Fact]
    public void A_part_several_items_have_is_refused_with_them()
    {
        var e = Assert.Throws<ToolException>(() => German.Resolve("rubin", ItemMatch.Partial));
        Assert.Contains("Roher Sternrubin", e.Message);
        Assert.Contains("Sternrubin", e.Message);
    }

    [Theory]
    [InlineData("Einhorn")]
    [InlineData("99999")]
    [InlineData("0")]
    [InlineData("")]
    public void Unknown_names_and_ids_are_refused(string query) =>
        Assert.Throws<ToolException>(() => German.Resolve(query, ItemMatch.Partial));

    [Fact]
    public void Items_sharing_a_name_resolve_to_the_lowest_id_and_are_all_listed()
    {
        Assert.Equal(30u, German.Resolve("Dunkelmaterie-Cluster", ItemMatch.Exact));
        Assert.Equal([30u, 31u], German.Exact("Dark Matter Cluster"));
    }

    [Fact]
    public void The_client_languages_name_comes_before_an_English_one()
    {
        Assert.Equal(41u, German.Resolve("Garlond Tool", ItemMatch.Exact));
        Assert.Equal(41u, German.Resolve("Garlond Gizmo", ItemMatch.Exact));
        Assert.Equal(40u, German.English("Garlond Tool"));
        Assert.Null(German.English("Garlond-Werkzeug"));
    }

    [Fact]
    public void A_kind_of_item_is_found_among_its_own()
    {
        static bool Crystal(uint id) => id == 5;
        Assert.Equal(5u, German.Resolve("Blitz", ItemMatch.Partial, Crystal, "crystal"));
        Assert.Contains("is not a crystal", Assert.Throws<ToolException>(() => German.Resolve("12547", ItemMatch.Exact, Crystal, "crystal")).Message);
        Assert.Contains("No crystal is named", Assert.Throws<ToolException>(() => German.Resolve("Sternrubin", ItemMatch.Exact, Crystal, "crystal")).Message);
    }

    [Fact]
    public void Names_are_in_the_clients_language() => Assert.Equal("Sternrubin", German.Name(12547));
}

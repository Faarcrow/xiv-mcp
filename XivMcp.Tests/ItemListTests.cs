using System.Text.Json.Nodes;
using XivMcp.Inventory;
using XivMcp.Mcp;

namespace XivMcp.Tests;

public class ItemListTests
{
    private static readonly ItemNameIndex Names = new([(5, "Lightning Crystal", "Lightning Crystal"), (5111, "Cobalt Ingot", "Cobalt Ingot"), (12547, "Star Ruby", "Star Ruby")]);

    private static List<ItemEntry> Parse(string json, ItemListRules rules) =>
        ItemList.Parse(JsonNode.Parse(json), rules, q => Names.Resolve(q, ItemMatch.Exact), id => Names.Name(id)!);

    private static string Refused(string json, ItemListRules rules) => Assert.Throws<ToolException>(() => Parse(json, rules)).Message;

    [Fact]
    public void Entries_are_names_ids_or_objects()
    {
        var list = Parse("""["Star Ruby", 5111, { "item": "5", "quantity": 3, "hq": true, "price": 900 }]""", new(9999));
        Assert.Equal([12547u, 5111u, 5u], list.Select(e => e.ItemId));
        Assert.Equal([1, 1, 3], list.Select(e => e.Quantity!.Value));
        Assert.Equal(true, list[2].Hq);
        Assert.Equal(900, list[2].Args.Int("price", 0));
        Assert.Equal([0, 1, 2], list.Select(e => e.Index));
    }

    [Fact]
    public void A_list_sent_as_a_string_is_read() =>
        Assert.Equal(5111u, Assert.Single(ItemList.Parse(JsonValue.Create("""[{ "item": "Cobalt Ingot" }]"""), new(9999), q => Names.Resolve(q, ItemMatch.Exact), id => "")).ItemId);

    [Theory]
    [InlineData("""[{ "item": "Star Ruby", "quantity": "ten" }]""")]
    [InlineData("""[{ "item": "Star Ruby", "quantity": 0 }]""")]
    [InlineData("""[{ "item": "Star Ruby", "quantity": 2.5 }]""")]
    [InlineData("""[{ "item": "Star Ruby", "quantity": 10000 }]""")]
    [InlineData("""[{ "item": "Star Ruby", "quantity": "fill" }]""")]
    public void A_quantity_that_is_not_a_whole_number_in_range_is_refused_not_defaulted(string json) =>
        Assert.Contains("'quantity' for Star Ruby must be a whole number from 1 to 9,999", Refused(json, new(9999)));

    [Fact]
    public void Numbers_a_step_built_in_code_are_read_whatever_their_type()
    {
        // Regression: a value set from code keeps its type (a uint reads back as no long), so a planner's buy step was refused.
        var list = ItemList.Parse(new JsonArray(new JsonObject { ["item"] = 12547u, ["quantity"] = (ushort)3, ["own"] = 5u }, JsonValue.Create(5111u)),
                                  new(9999, Own: true), q => Names.Resolve(q, ItemMatch.Exact), id => Names.Name(id)!);
        Assert.Equal([12547u, 5111u], list.Select(e => e.ItemId));
        Assert.Equal(3, list[0].Quantity);
        Assert.Equal(5, list[0].Own);
    }

    [Fact]
    public void Numbers_written_as_text_are_read() =>
        Assert.Equal(12, Assert.Single(Parse("""[{ "item": "Star Ruby", "quantity": "12", "hq": "false" }]""", new(9999))).Quantity);

    [Fact]
    public void An_item_listed_twice_is_refused_with_the_total_asked_for()
    {
        Assert.Contains("Star Ruby is on the list more than once; give it once with the total", Refused("""["Star Ruby", { "item": "12547", "quantity": 2 }]""", new(9999)));
        Assert.Contains("Star Ruby is on the list more than once", Refused("""[{ "item": "Star Ruby", "hq": true }, { "item": "Star Ruby", "hq": false }]""", new(9999)));
    }

    [Fact]
    public void A_tool_that_reads_no_hq_as_normal_quality_takes_it_beside_an_hq_entry()
    {
        // Found in review 2026-12-13: trade's hq defaults to normal quality, so 5 NQ and 2 HQ are two lines.
        var rules = new ItemListRules(9999, PerQuality: true, HqDefault: false);
        Assert.Equal(2, Parse("""[{ "item": "Star Ruby", "quantity": 5 }, { "item": "Star Ruby", "quantity": 2, "hq": true }]""", rules).Count);
        Assert.Contains("more than once", Refused("""[{ "item": "Star Ruby" }, { "item": "Star Ruby", "hq": false }]""", rules));
    }

    [Fact]
    public void A_bare_number_is_an_item_id_only_when_whole() =>
        Assert.Contains("'items' is a list of items", Refused("""[5111.6]""", new(9999)));

    [Fact]
    public void Own_may_have_its_own_limit()
    {
        Assert.Equal(15000, Assert.Single(Parse("""[{ "item": "Star Ruby", "own": 15000 }]""", new(9999, Own: true, OwnMax: 999_999))).Own);
        Assert.Contains("from 0 to 9,999", Refused("""[{ "item": "Star Ruby", "own": 15000 }]""", new(9999, Own: true)));
    }

    [Fact]
    public void Where_copies_are_picked_by_quality_an_item_may_come_once_per_quality()
    {
        var rules = new ItemListRules(9999, PerQuality: true);
        Assert.Equal(2, Parse("""[{ "item": "Star Ruby", "hq": true }, { "item": "Star Ruby", "hq": false }]""", rules).Count);
        Assert.Contains("once with \"hq\": true", Refused("""[{ "item": "Star Ruby", "hq": true }, { "item": "Star Ruby" }]""", rules));
        Assert.Contains("more than once", Refused("""[{ "item": "Star Ruby", "hq": true }, { "item": "Star Ruby", "hq": "true" }]""", rules));
    }

    [Fact]
    public void Own_says_how_many_to_hold()
    {
        var e = Assert.Single(Parse("""[{ "item": "Star Ruby", "own": 0 }]""", new(9999, Own: true)));
        Assert.Equal(0, e.Own);
        Assert.Null(e.Quantity);
        Assert.Contains("'own' for Star Ruby must be a whole number from 0 to 9,999", Refused("""[{ "item": "Star Ruby", "own": -1 }]""", new(9999, Own: true)));
    }

    [Fact]
    public void Without_a_default_a_missing_quantity_is_left_to_the_tool() =>
        Assert.Null(Assert.Single(Parse("""[{ "item": "Star Ruby" }]""", new(9999, Quantity: null))).Quantity);

    [Fact]
    public void One_entry_may_fill()
    {
        var list = Parse("""[{ "item": "Star Ruby", "quantity": "fill" }, { "item": "Cobalt Ingot", "quantity": 3 }]""", new(99999, Fill: true));
        Assert.True(list[0].Fill);
        Assert.Null(list[0].Quantity);
        Assert.Contains("Only one item", Refused("""[{ "item": "Star Ruby", "quantity": "fill" }, { "item": "Cobalt Ingot", "quantity": "FILL" }]""", new(99999, Fill: true)));
    }

    [Theory]
    [InlineData("""[{ "item": "Star Ruby", "hq": "yes" }]""", "'hq' for Star Ruby must be true or false")]
    [InlineData("""[{ "quantity": 2 }]""", "has no 'item'")]
    [InlineData("""[]""", "'items' is empty")]
    [InlineData("""{ "item": "Star Ruby" }""", "'items' is a list of items")]
    [InlineData("""[["Star Ruby"]]""", "'items' is a list of items")]
    [InlineData("""["Raw Star Ruby"]""", "No item is named")]
    public void Bad_lists_are_refused(string json, string problem) => Assert.Contains(problem, Refused(json, new(9999)));

    [Fact]
    public void A_missing_list_is_refused_only_when_required()
    {
        Assert.Contains("'until' is required", Assert.Throws<ToolException>(() => ItemList.Parse(null, new(9999, Name: "until"), _ => 0, _ => "")).Message);
        Assert.Empty(ItemList.Parse(null, new(9999, Required: false), _ => 0, _ => ""));
        Assert.Empty(ItemList.Parse(new JsonArray(), new(9999, Required: false), _ => 0, _ => ""));
    }

    [Fact]
    public void Unknown_names_can_be_left_for_the_tool_to_leave_out()
    {
        var list = Parse("""["Raw Star Ruby", "Star Ruby"]""", new(9999, LeaveUnknown: true));
        Assert.Equal(0u, list[0].ItemId);
        Assert.Contains("No item is named", list[0].Unknown);
        Assert.Equal(12547u, list[1].ItemId);
    }
}

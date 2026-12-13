using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Tests;

public class ToolArgsTests
{
    private static ToolArgs Args(string json) => new(JsonNode.Parse(json)!.AsObject());

    [Fact]
    public void An_array_is_read_as_sent()
    {
        Assert.Equal([3800, 3801], Args("""{ "items": [3800, 3801] }""").Array("items")!.Select(n => n!.GetValue<int>()));
    }

    [Fact]
    public void An_array_sent_as_a_JSON_string_is_read_too()
    {
        // Some clients send arrays as text when their copy of the schema predates the parameter.
        Assert.Equal([3800], Args("""{ "items": "[3800]" }""").Array("items")!.Select(n => n!.GetValue<int>()));
    }

    [Fact]
    public void A_missing_or_unreadable_value_is_null()
    {
        Assert.Null(Args("{}").Array("items"));
        Assert.Null(Args("""{ "items": "shoes" }""").Array("items"));
    }

    [Fact]
    public void Numbers_a_step_built_in_code_are_read_whatever_their_type()
    {
        // Regression: a value set from code keeps its type, so a uint read as no int and the default was used instead.
        var args = new ToolArgs(new JsonObject { ["quantity"] = 40u, ["id"] = (ushort)7, ["scale"] = 1.5f, ["ids"] = new JsonArray(JsonValue.Create(5111u), JsonValue.Create(-1)) });
        Assert.Equal(40, args.Int("quantity", 1, 1, 99));
        Assert.Equal(7u, args.UInt("id"));
        Assert.Equal(1.5f, args.Float("scale"));
        Assert.Equal([5111u], args.UIntList("ids"));
    }

    [Fact]
    public void Numbers_sent_as_text_are_read_and_others_fall_back()
    {
        var args = Args("""{ "quantity": "12", "bad": "many", "fraction": 2.5, "negative": -3 }""");
        Assert.Equal(12, args.Int("quantity", 1));
        Assert.Equal(1, args.Int("bad", 1));
        Assert.Equal(3, args.Int("fraction", 1));
        Assert.Null(args.UInt("negative"));
        Assert.Equal(5, args.Int("missing", 5));
    }
}

using System.Linq;
using XivMcp.Mcp;
using XivMcp.Permissions;
using Xunit;

namespace XivMcp.Tests;

public class PluginApprovalTests
{
    [Fact]
    public void Every_part_is_read()
    {
        var (capability, prompt) = PluginApproval.Parse("""
            {
              "capability": "spend_gil",
              "title": "Buy 3 Hi-Potions?",
              "context": "Your potions ran out.\nThe nearest vendor is in Limsa.",
              "facts": [{ "label": "Cost", "value": "1,200 gil" }],
              "list": { "heading": "Also", "items": ["Repairs first"] },
              "table": { "heading": "Basket", "columns": [{ "name": "Item" }, { "name": "Gil", "align": "right" }],
                         "rows": [["Hi-Potion", "1,200"]], "total": ["Total", "1,200"] },
              "ifApproved": "Buys them now.",
              "ifDeclined": "Nothing is bought."
            }
            """);
        Assert.Equal("spend_gil", capability);
        Assert.Equal("Buy 3 Hi-Potions?", prompt.Title.Plain);
        Assert.Equal("Your potions ran out.\nThe nearest vendor is in Limsa.", prompt.Context?.Plain);
        Assert.Equal(new PromptFact("Cost", "1,200 gil"), Assert.Single(prompt.Facts));
        Assert.Equal(["Repairs first"], Assert.IsType<PromptList>(prompt.Sections[0]).Items);
        var table = Assert.IsType<PromptTable>(prompt.Sections[1]);
        Assert.Equal([PromptAlign.Left, PromptAlign.Right], table.Columns.Select(c => c.Align));
        Assert.Equal(["Total", "1,200"], table.Total);
        Assert.Equal("Buys them now.", prompt.IfApproved);
        Assert.Equal("Nothing is bought.", prompt.IfDeclined);
        prompt.Check();
    }

    [Fact]
    public void Button_labels_stay_xiv_mcps_own()
    {
        var e = Assert.Throws<ToolException>(() => PluginApproval.Parse("""{ "capability": "spend_gil", "title": "Buy?", "approveLabel": "Cancel" }"""));
        Assert.Contains("Unknown key 'approveLabel'", e.Message);
        var (_, prompt) = PluginApproval.Parse("""{ "capability": "spend_gil", "title": "Buy?" }""");
        Assert.Equal("Approve once", prompt.ApproveText);
        Assert.Equal("Decline", prompt.DeclineText);
        Assert.Empty(prompt.Choices);
    }

    [Fact]
    public void An_api_2_request_is_told_what_changed() =>
        Assert.Contains("API 3 asks with 'title'",
            Assert.Throws<ToolException>(() => PluginApproval.Parse("""{ "capability": "spend_gil", "summary": "Buy it" }""")).Message);

    [Fact]
    public void A_plugin_cant_show_another_plugins_icon_or_a_swatch()
    {
        Assert.Contains("can't have 'plugin' or 'swatch'", Assert.Throws<ToolException>(() => PluginApproval.Parse("""
            { "capability": "spend_gil", "title": "Buy?", "list": { "items": [{ "text": "XIV MCP", "plugin": "XivMcp" }] } }
            """)).Message);
        Assert.Throws<ToolException>(() => PluginApproval.Parse("""
            { "capability": "spend_gil", "title": "Buy?", "table": { "columns": [{ "name": "Dye" }], "rows": [[{ "text": "Red", "swatch": "#FF0000" }]] } }
            """));
        // Items with their icons stay.
        PluginApproval.Parse("""{ "capability": "spend_gil", "title": "Buy?", "list": { "items": [{ "text": "Hi-Potion", "item": 4552, "count": 3 }] } }""");
    }

    [Fact]
    public void Control_characters_become_spaces()
    {
        var (_, prompt) = PluginApproval.Parse("{ \"capability\": \"spend_gil\", \"title\": \"Buy\\u0007 it\\r\\nnow?\", \"context\": \"a\\u001bb\" }");
        Assert.Equal("Buy  it  now?", prompt.Title.Plain);
        Assert.Equal("a b", prompt.Context?.Plain);
    }

    [Theory]
    [InlineData("""{ "capability": "spend_gil" }""", "needs a 'title'")]
    [InlineData("""{ "title": "Buy?" }""", "needs 'capability'")]
    [InlineData("""{ "capability": "spend_gil", "title": "Buy?", "table": { "columns": [{ "name": "A" }, { "name": "B" }], "rows": [["x"]] } }""", "1 cells for 2 columns")]
    [InlineData("""{ "capability": "spend_gil", "title": "Buy?", "table": { "columns": [{ "name": "A", "align": "center" }], "rows": [["x"]] } }""", "\"left\" or \"right\"")]
    [InlineData("""{ "capability": "spend_gil", "title": "Buy?", "list": { "items": [""] } }""", "list item is empty")]
    [InlineData("""{ "capability": "spend_gil", "title": 3 }""", "must be a string")]
    [InlineData("""[1]""", "must be a JSON object")]
    public void Malformed_requests_say_what_is_wrong(string json, string message) =>
        Assert.Contains(message, Assert.Throws<ToolException>(() => PluginApproval.Parse(json)).Message);

    [Fact]
    public void Context_keeps_its_lines_but_not_blank_ones_and_has_few()
    {
        var (_, prompt) = PluginApproval.Parse("{ \"capability\": \"spend_gil\", \"title\": \"Buy?\", \"context\": \"a\\n\\n\\n  b \\n\" }");
        Assert.Equal("a\nb", prompt.Context?.Plain);
        var tall = string.Concat(Enumerable.Repeat("x\\n", PluginApproval.ContextLinesMax + 1));
        Assert.Contains($"{PluginApproval.ContextLinesMax + 1} lines; at most {PluginApproval.ContextLinesMax}",
            Assert.Throws<ToolException>(() => PluginApproval.Parse($$"""{ "capability": "spend_gil", "title": "Buy?", "context": "{{tall}}" }""")).Message);
    }

    [Fact]
    public void Limits_are_refused_not_cut()
    {
        var rows = string.Join(", ", Enumerable.Range(0, PluginApproval.RowsMax + 1).Select(i => $"[\"{i}\"]"));
        var e = Assert.Throws<ToolException>(() => PluginApproval.Parse(
            $$"""{ "capability": "spend_gil", "title": "Buy?", "table": { "columns": [{ "name": "A" }], "rows": [{{rows}}] } }"""));
        Assert.Contains($"{PluginApproval.RowsMax + 1} rows; 1 to {PluginApproval.RowsMax}", e.Message);
        var title = new string('x', PluginApproval.TitleMax + 1);
        Assert.Contains("at most", Assert.Throws<ToolException>(() => PluginApproval.Parse($$"""{ "capability": "spend_gil", "title": "{{title}}" }""")).Message);
    }
}

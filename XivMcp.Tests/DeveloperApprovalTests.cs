using System;
using System.Linq;
using XivMcp.Mcp;
using XivMcp.Permissions;
using Xunit;

namespace XivMcp.Tests;

public class DeveloperApprovalTests
{
    [Fact]
    public void Every_part_is_read_and_sections_keep_their_order()
    {
        var prompt = DeveloperApproval.Parse("""
            {
              "title": "Spend 524 gil more than you approved?",
              "context": "Two listings on Odin sold.",
              "facts": [{ "label": "Approved", "value": "14,805 gil" }],
              "sections": [
                { "type": "table", "heading": "Still to buy", "columns": [{ "name": "Item" }, { "name": "Gil", "align": "right" }],
                  "rows": [["Lignum Vitae Log", "3,120"]], "total": ["Total", "3,120"] },
                { "type": "list", "heading": "Worlds", "items": ["Zodiark", "Cerberus"] },
                { "type": "facts", "heading": "From Hello MCP", "facts": [{ "label": "Basket", "value": "3 items" }] }
              ],
              "choices": [{ "label": "Which plan?", "options": ["Only Odin", "Also Zodiark"] }],
              "irreversible": true, "warning": "Prices are 7 h old.", "risk": "high",
              "ifApproved": "Visits Zodiark.", "ifDeclined": "Buys what fits. These likely won't be bought:",
              "ifDeclinedItems": ["4 Lignum Vitae Log", "5 Grade 4 Dark Matter"],
              "approveLabel": "Visit Zodiark", "declineLabel": "Stay on Odin",
              "offerSession": true, "offerAlways": true, "source": "a reviewer", "timeoutSeconds": 300
            }
            """);
        Assert.Equal("Spend 524 gil more than you approved?", prompt.Title.Plain);
        Assert.Equal("Two listings on Odin sold.", prompt.Context?.Plain);
        Assert.Equal(new PromptFact("Approved", "14,805 gil"), Assert.Single(prompt.Facts));
        Assert.IsType<PromptTable>(prompt.Sections[0]);
        Assert.Equal(["Zodiark", "Cerberus"], Assert.IsType<PromptList>(prompt.Sections[1]).Items);
        Assert.Equal("From Hello MCP", Assert.IsType<PromptFacts>(prompt.Sections[2]).Heading);
        Assert.Equal(["Only Odin", "Also Zodiark"], Assert.Single(prompt.Choices).Options);
        Assert.True(prompt.Irreversible);
        Assert.Equal(RiskLevel.High, prompt.Risk);
        Assert.Equal("Visit Zodiark", prompt.ApproveText);
        Assert.Equal("Stay on Odin", prompt.DeclineText);
        Assert.Equal(["4 Lignum Vitae Log", "5 Grade 4 Dark Matter"], prompt.IfDeclinedItems);
        Assert.True(prompt.OfferSession && prompt.OfferAlways);
        Assert.Equal("a reviewer", prompt.Asker);
        Assert.Equal(TimeSpan.FromMinutes(5), prompt.Timeout);
        Assert.False(prompt.Preview); // the tool sets it, not the window's JSON
    }

    [Fact]
    public void A_choice_can_list_its_options_as_table_rows()
    {
        var c = Assert.Single(DeveloperApproval.Parse("""
            { "title": "Buy?", "choices": [{ "label": "Which worlds?", "columns": [{ "name": "Extra worlds" }, { "name": "Cost", "align": "right" }],
              "rows": [["none", "6,497"], ["Zodiark", "5,617"]] }] }
            """).Choices);
        Assert.Equal(["none, 6,497", "Zodiark, 5,617"], c.Options);
        Assert.Equal(2, c.Rows!.Count);
        Assert.Contains("1 cells for 2 columns", Assert.Throws<ToolException>(() => DeveloperApproval.Parse("""
            { "title": "Buy?", "choices": [{ "label": "Which?", "columns": [{ "name": "A" }, { "name": "B" }], "rows": [["x"]] }] }
            """)).Message);
    }

    [Fact]
    public void The_context_can_name_items_with_their_icons()
    {
        var p = DeveloperApproval.Parse("""
            { "title": "Buy?", "context": ["The Odin listing of ", { "text": "Lignum Vitae Log", "item": 27687, "count": 5 }, " is gone."] }
            """);
        Assert.Equal("The Odin listing of 5x Lignum Vitae Log is gone.", p.Context!.Plain);
        Assert.Equal(27687u, p.Context.Runs[1].Item);
    }

    [Fact]
    public void A_cell_can_name_a_plugin_with_its_icon()
    {
        var p = DeveloperApproval.Parse("""
            { "title": ["Reload the plugin ", { "text": "Questionable", "plugin": "Questionable" }, "?"] }
            """);
        Assert.Equal("Reload the plugin Questionable?", p.Title.Plain);
        Assert.Equal(PromptCell.OfPlugin("Questionable", "Questionable"), p.Title.Runs[1]);
        Assert.Null(p.Title.Runs[1].Item);
    }

    [Fact]
    public void A_cell_can_show_a_dye_color()
    {
        var p = DeveloperApproval.Parse("""
            { "title": ["Dye it ", { "text": "Snow White", "swatch": "#E4DFD0" }, "?"] }
            """);
        Assert.Equal(PromptCell.OfDye("Snow White", 0xE4DFD0), p.Title.Runs[1]);
        Assert.Contains("#RRGGBB", Assert.Throws<ToolException>(() => DeveloperApproval.Parse("""
            { "title": [{ "text": "x", "swatch": "white" }] }
            """)).Message);
    }

    [Fact]
    public void A_pick_table_adds_a_choice_for_each_item_with_several_ways()
    {
        var p = DeveloperApproval.Parse("""
            { "title": "Buy 2 items?", "sections": [{ "type": "picks",
                "columns": [{ "name": "Item" }, { "name": "Qty", "align": "right" }, { "name": "Pay with" }, { "name": "Cost", "align": "right" }],
                "items": [
                  { "lead": [{ "text": "Grade 8 Dark Matter", "item": 10386 }, "3"], "ways": [[{ "text": "Gil", "item": 1 }, "840"]] },
                  { "lead": ["Glamour Prism", "20"], "question": "20x Glamour Prism: how to pay?",
                    "ways": [["Irregular Tomestone of Mendacity", "2"], ["Gil", "10,000"]], "hints": ["Past exchange", null] }] }] }
            """);
        var picks = Assert.IsType<PromptPicks>(Assert.Single(p.Sections));
        Assert.Null(picks.Items[0].Choice);
        Assert.Equal(0, picks.Items[1].Choice);
        var c = Assert.Single(p.Choices);
        Assert.Equal("20x Glamour Prism: how to pay?", c.Label);
        Assert.Equal(["Irregular Tomestone of Mendacity, 2", "Gil, 10,000"], c.Options);
    }

    [Fact]
    public void A_title_alone_is_a_window_with_the_defaults()
    {
        var prompt = DeveloperApproval.Parse("""{ "title": "Buy it?" }""");
        Assert.Equal(RiskLevel.Medium, prompt.Risk);
        Assert.Equal(ApprovalPrompt.DefaultTimeout, prompt.Timeout);
        Assert.Empty(prompt.Sections);
    }

    [Fact]
    public void There_are_no_limits_so_extremes_can_be_tried()
    {
        var rows = string.Join(", ", Enumerable.Range(0, 40).Select(i => $"[\"Item {i}\", \"{i}\"]"));
        var prompt = DeveloperApproval.Parse($$"""
            { "title": "Buy 40 items?", "context": "1\n2\n3\n4\n5\n6\n7",
              "sections": [{ "type": "table", "columns": [{ "name": "Item" }, { "name": "Qty", "align": "right" }], "rows": [{{rows}}] }] }
            """);
        Assert.Equal(40, Assert.IsType<PromptTable>(Assert.Single(prompt.Sections)).Rows.Count);
        Assert.Equal(7, prompt.Context!.Plain.Split('\n').Length);
    }

    [Fact]
    public void An_unknown_key_names_the_ones_a_window_has()
    {
        var e = Assert.Throws<ToolException>(() => DeveloperApproval.Parse("""{ "title": "Buy?", "preview": true }"""));
        Assert.Contains("Unknown key 'preview'", e.Message);
        Assert.Contains("approveLabel", e.Message);
    }

    [Theory]
    [InlineData("""{ "context": "x" }""", "needs a 'title'")]
    [InlineData("""{ "title": "Buy?", "risk": "extreme" }""", "low, medium, high or critical")]
    [InlineData("""{ "title": "Buy?", "timeoutSeconds": 2 }""", "from 5 to 600")]
    [InlineData("""{ "title": "Buy?", "irreversible": "yes" }""", "true or false")]
    [InlineData("""{ "title": "Buy?", "sections": [{ "type": "chart" }] }""", "not \"chart\"")]
    [InlineData("""{ "title": "Buy?", "sections": [{ "type": "list", "items": [] }] }""", "sections[0] has no items")]
    [InlineData("""{ "title": "Buy?", "choices": [{ "label": "Which?", "options": [] }] }""", "has no options")]
    [InlineData("""{ "title": "Buy?", "declineLabel": "No##approve" }""", "'##'")]
    [InlineData("""{ "title": "Buy?", "ifDeclinedItems": ["4 logs"] }""", "need its line")]
    public void Broken_windows_say_why(string json, string message) =>
        Assert.Contains(message, Assert.Throws<ToolException>(() => DeveloperApproval.Parse(json)).Message);

    [Fact]
    public void A_plugin_still_cant_ask_for_a_preview_or_the_developer_parts()
    {
        foreach (var key in new[] { "preview", "sections", "choices", "risk", "approveLabel" })
            Assert.Contains($"Unknown key '{key}'",
                Assert.Throws<ToolException>(() => PluginApproval.Parse($$"""{ "capability": "spend_gil", "title": "Buy?", "{{key}}": 1 }""")).Message);
    }

    [Fact]
    public void Preview_is_a_dev_tool_with_a_summary()
    {
        Assert.Contains("preview_approval", PermissionCatalog.DevTools);
        Assert.NotNull(ToolSummaries.For("preview_approval"));
    }
}

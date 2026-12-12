using System;
using XivMcp.Mcp;
using XivMcp.Permissions;
using Xunit;

namespace XivMcp.Tests;

public class ApprovalPromptTests
{
    private static readonly ApprovalPrompt Plain = new() { Title = "Buy 3 items?" };

    [Theory]
    [InlineData(0.2, "1 min")]
    [InlineData(42, "42 min")]
    [InlineData(89, "89 min")]
    [InlineData(17 * 60 + 50, "17 h")]
    [InlineData(3 * 24 * 60, "3 days")]
    public void Durations_are_written_short_and_cut_down(double minutes, string text) =>
        Assert.Equal(text, PromptText.Duration(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void A_calls_arguments_are_one_fact_each()
    {
        var args = System.Text.Json.Nodes.JsonNode.Parse("""
            { "collection": "Questionable", "enabled": false, "items": [{ "item": "Hi-Potion", "quantity": 3 }], "note": null, "long": "%LONG%",
              "lines": "one\ntwo\tthree", "%KEY%": 1 }
            """.Replace("%LONG%", new string('a', 300)).Replace("%KEY%", new string('k', 60)))!.AsObject();
        var facts = PromptText.Arguments(args);
        Assert.Equal(["collection", "enabled", "items", "note", "long", "lines"], facts.Take(6).Select(f => f.Label));
        // Strings as they are, anything else as compact JSON.
        Assert.Equal(["Questionable", "false", """[{"item":"Hi-Potion","quantity":3}]""", "null"], facts.Take(4).Select(f => f.Value));
        Assert.Equal(PromptText.ArgumentMax, facts[4].Value.Length);
        Assert.EndsWith("…", facts[4].Value);
        // The call writes them: no line breaks or tabs in the window, and no name wider than the window.
        Assert.Equal("one two three", facts[5].Value);
        Assert.Equal(PromptText.ArgumentNameMax, facts[6].Label.Length);
    }

    [Fact]
    public void Defaults_say_who_asks_and_name_the_buttons()
    {
        Assert.Equal("your AI assistant", Plain.Asker);
        Assert.Equal("Approve", Plain.ApproveText);
        // "Once" only beside the buttons that approve for longer.
        Assert.Equal("Approve once", (Plain with { OfferSession = true }).ApproveText);
        Assert.Equal("Approve once", (Plain with { OfferAlways = true }).ApproveText);
        Assert.Equal("Decline", Plain.DeclineText);
        Assert.Equal(TimeSpan.FromMinutes(2), Plain.Timeout);
    }

    [Fact]
    public void Custom_labels_only_change_the_words()
    {
        var p = Plain with { ApproveLabel = "Visit Zodiark + Cerberus", DeclineLabel = "Stay on Ragnarok" };
        Assert.Equal("Visit Zodiark + Cerberus", p.ApproveText);
        Assert.Equal("Stay on Ragnarok", p.DeclineText);
        // The outcome lines are led by the labels, so they match the buttons.
        Assert.Equal("Stay on Ragnarok:", p.DeclinedLead);
        Assert.Equal("If you approve:", Plain.ApprovedLead);
        // A "no" under any label is still a refusal, with the standard message.
        var answer = new PromptAnswer(ApprovalDecision.Denied, [], PromptEnd.Declined, p);
        Assert.False(answer.Approved);
        Assert.Equal("The player clicked Stay on Ragnarok in game; nothing was done.", Assert.Throws<ToolException>(() => answer.OrThrow()).Message);
    }

    [Fact]
    public void No_answer_says_how_long_it_waited_and_what_was_left_undone()
    {
        var answer = new PromptAnswer(ApprovalDecision.Denied, [], PromptEnd.TimedOut, Plain with { Timeout = TimeSpan.FromSeconds(90) });
        Assert.Equal("No answer in game within 90 s; the shop stays open. Ask the player to watch for the XIV MCP approval window. It holds 3 items.",
            Assert.Throws<ToolException>(() => answer.OrThrow("the shop stays open", "It holds 3 items.")).Message);
    }

    [Theory]
    [InlineData(PromptEnd.Declined, "The player clicked Decline in game; nothing was bought.", "declined (clicked Decline)")]
    [InlineData(PromptEnd.Closed, "The player closed the approval window without answering; nothing was bought.", "window closed without an answer")]
    [InlineData(PromptEnd.Stopped, "XIV MCP stopped (reloaded or closed) before the player answered; nothing was bought. Ask again.", "XIV MCP stopped before an answer")]
    public void A_no_says_how_it_came(PromptEnd how, string refusal, string words)
    {
        var answer = new PromptAnswer(ApprovalDecision.Denied, [], how, Plain);
        Assert.Equal(refusal, Assert.Throws<ToolException>(() => answer.OrThrow("nothing was bought")).Message);
        Assert.Equal(words, PromptEnds.Words(how));
    }

    [Fact]
    public void An_approval_passes_through_with_its_picks()
    {
        var answer = new PromptAnswer(ApprovalDecision.ApprovedOnce, [1], PromptEnd.Approved, Plain);
        Assert.Same(answer, answer.OrThrow());
        Assert.Equal([1], answer.OrThrow().Picks);
    }

    [Fact]
    public void A_table_row_with_the_wrong_number_of_cells_is_refused()
    {
        var p = Plain with
        {
            Sections = [new PromptTable([new("Item"), new("Qty", PromptAlign.Right)], [["Lignum Vitae Log", "10"], ["Manganese Ore"]], "Still to buy")],
        };
        Assert.Contains("1 cells for 2 columns", Assert.Throws<ArgumentException>(p.Check).Message);
    }

    [Fact]
    public void A_total_must_fill_the_columns_too()
    {
        var p = Plain with { Sections = [new PromptTable([new("Item"), new("Gil", PromptAlign.Right)], [["Ore", "10"]], Total: ["Total"])] };
        Assert.Throws<ArgumentException>(p.Check);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void A_prompt_needs_a_title(string title) => Assert.Throws<ArgumentException>((Plain with { Title = title }).Check);

    [Fact]
    public void A_choice_needs_options() =>
        Assert.Throws<ArgumentException>((Plain with { Choices = [new PromptChoice("How to pay?", [])] }).Check);

    [Fact]
    public void A_default_pick_is_one_of_the_options()
    {
        (Plain with { Choices = [new PromptChoice("Next time?", ["Ask me again", "Every time"]) { Default = 0 }] }).Check();
        Assert.Contains("option 2", Assert.Throws<ArgumentException>((Plain with { Choices = [new PromptChoice("Next time?", ["a", "b"]) { Default = 2 }] }).Check).Message);
    }

    [Fact]
    public void A_choice_table_has_a_row_per_option()
    {
        var c = new PromptChoice("Which?", ["a", "b"]) { Columns = [new("Worlds")], Rows = [["a"]] };
        Assert.Contains("1 rows for 2 options", Assert.Throws<ArgumentException>((Plain with { Choices = [c] }).Check).Message);
        Assert.Throws<ArgumentException>((Plain with { Choices = [new PromptChoice("Which?", ["a"]) { Columns = [new("Worlds")] }] }).Check);
    }

    [Fact]
    public void A_pick_table_item_with_several_ways_answers_one_choice()
    {
        PromptColumn[] columns = [new("Item"), new("Qty"), new("Pay with"), new("Cost")];
        var one = new PromptPickItem(["Dark Matter", "3"], [["Gil", "840"]]);
        var two = new PromptPickItem(["Prism", "20"], [["Mendacity", "2"], ["Gil", "10,000"]], Choice: 0);
        var ok = Plain with { Sections = [new PromptPicks(columns, [one, two])], Choices = [new PromptChoice("How to pay?", ["a", "b"])] };
        ok.Check();
        Assert.Contains("needs one of the window's choices",
            Assert.Throws<ArgumentException>((ok with { Sections = [new PromptPicks(columns, [one, two with { Choice = null }])] }).Check).Message);
        Assert.Contains("1 options for 2 ways",
            Assert.Throws<ArgumentException>((ok with { Choices = [new PromptChoice("How to pay?", ["a"])] }).Check).Message);
        Assert.Contains("3 cells for 4 columns",
            Assert.Throws<ArgumentException>((ok with { Sections = [new PromptPicks(columns, [one with { Ways = [["Gil"]] }])] }).Check).Message);
        Assert.Contains("picked in two places",
            Assert.Throws<ArgumentException>((ok with { Sections = [new PromptPicks(columns, [two, two])] }).Check).Message);
        // Rows are laid out by the first item's lead cells: every item has as many.
        var shortLead = new PromptPickItem(["Dark Matter"], [["3", "Gil", "840"]]);
        Assert.Contains("different numbers of lead cells",
            Assert.Throws<ArgumentException>((ok with { Sections = [new PromptPicks(columns, [one, shortLead])] }).Check).Message);
    }

    [Fact]
    public void A_facts_section_has_facts() =>
        Assert.Contains("have none", Assert.Throws<ArgumentException>((Plain with { Sections = [new PromptFacts([], "Arguments")] }).Check).Message);

    [Fact]
    public void Button_labels_cant_carry_an_imgui_id() =>
        Assert.Throws<ArgumentException>((Plain with { DeclineLabel = "Decline##approve" }).Check);

    [Fact]
    public void Described_as_plain_text_in_window_order()
    {
        var p = new ApprovalPrompt
        {
            Title = "Spend 524 gil more than you approved?",
            Context = "Two listings on Ragnarok sold.",
            // The window's gil symbol reads "gil" for the assistant.
            Facts = [new("Spent so far", PromptText.Gil(7_372)), new("Left", "7,433 gil")],
            Sections =
            [
                new PromptTable([new("Item"), new("Qty", PromptAlign.Right)], [["Lignum Vitae Log", "10"]], "Still to buy", ["Total", ""]),
                new PromptList(["Zodiark", "Cerberus"], "Worlds"),
            ],
            Irreversible = true,
            IfApproved = "Also visits Zodiark.",
            DeclineLabel = "Stay on Ragnarok",
        };
        p.Check();
        Assert.Equal("Spend 524 gil more than you approved? Two listings on Ragnarok sold. Spent so far: 7,372 gil. Left: 7,433 gil. " +
                     "Still to buy: Lignum Vitae Log, 10; Total. Worlds: Zodiark; Cerberus. This can't be undone. If you approve: Also visits Zodiark.", p.Describe());
    }
}

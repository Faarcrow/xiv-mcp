using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Jobs;
using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Tests;

public class ToolOutcomeTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly LeftOut Koromo = new("Koromo Octopus, bags to Ada", "Koromo Octopus is not in your bags.", LeftOutCodes.NotFound);

    [Fact]
    public void Nothing_left_is_the_plain_result()
    {
        var data = new { completed = 34 };
        Assert.Same(data, ToolOutcome.Of(data, [], () => throw new InvalidOperationException("no summary without a shortfall")));
    }

    [Fact]
    public void A_shortfall_is_partial_with_outcome_summary_and_left_first()
    {
        var result = ToolOutcome.Of(new { completed = 33, requested = 34 }, [Koromo], () => "Moved 33 of 34: Koromo Octopus (not in your bags).");
        var partial = Assert.IsType<PartialResult>(result);
        var json = JsonSerializer.SerializeToNode(partial, Options)!.AsObject();
        Assert.Equal(["outcome", "summary", "left", "completed", "requested"], json.Select(kv => kv.Key));
        Assert.Equal("partial", json["outcome"]!.GetValue<string>());
        Assert.Equal("not_found", json["left"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(33, json["completed"]!.GetValue<int>());
    }

    [Fact]
    public void Data_that_is_not_an_object_goes_under_data()
    {
        var json = new PartialResult("Done in part.", [Koromo], new[] { 1, 2 }).ToJson(Options);
        Assert.Equal(2, json["data"]!.AsArray().Count);
    }

    [Fact]
    public void A_partial_result_names_what_is_left()
    {
        Assert.Throws<ArgumentException>(() => new PartialResult("Moved 34 of 34.", [], null));
        Assert.Throws<ArgumentException>(() => new PartialResult(" ", [Koromo], null));
    }

    [Fact]
    public void The_list_names_the_first_few()
    {
        var left = Enumerable.Range(1, 6).Select(i => new LeftOut($"Item {i}", "gone.", LeftOutCodes.NotFound)).ToList();
        Assert.Equal("Item 1 (gone); Item 2 (gone); and 4 more", ToolOutcome.List(left, shown: 2));
    }

    [Theory]
    [InlineData("The Grand Company mission list didn't open.", FailureCause.NoAnswer)]
    [InlineData("The market board did not send the listings.", FailureCause.NoAnswer)]
    [InlineData("Timed out getting to Ada's inventory at the summoning bell (open: none).", FailureCause.NoAnswer)]
    [InlineData("No character is currently logged in.", FailureCause.NoAnswer)]
    [InlineData("The retainer list is not open and no summoning bell is nearby: navigate_to summoning_bell first.", FailureCause.Precondition)]
    [InlineData("A step of this job is running; pause_job first to retry it.", FailureCause.Precondition)]
    [InlineData("'buy_item' is turned off in /xivmcp → Modules.", FailureCause.Precondition)]
    [InlineData("The player declined in game; nothing was bought.", FailureCause.Declined)]
    [InlineData("The player clicked Stay on Ragnarok in game; nothing was bought.", FailureCause.Declined)]
    [InlineData("The player closed the approval window without answering; nothing was bought.", FailureCause.Declined)]
    [InlineData("XIV MCP stopped (reloaded or closed) before the player answered; nothing was bought. Ask again.", FailureCause.Declined)]
    [InlineData("No answer in game within 120 s; nothing was bought. Ask the player to watch for the XIV MCP approval window.", FailureCause.Declined)]
    [InlineData("Retainer Bram opened instead of Ada; stopped.", FailureCause.Unknown)]
    [InlineData("", FailureCause.Unknown)]
    public void Common_messages_say_their_cause(string message, FailureCause cause) =>
        Assert.Equal(cause, FailureCauses.Classify(message));

    [Fact]
    public void A_given_cause_wins_over_the_message()
    {
        var ex = new ToolException("The Grand Company mission list didn't open.") { Cause = FailureCause.GameRefused };
        Assert.Equal(FailureCause.GameRefused, FailureCauses.Of(ex));
        Assert.Equal(FailureCause.NoAnswer, FailureCauses.Of(new ToolException("The Grand Company mission list didn't open.")));
    }

    [Fact]
    public void Causes_round_trip_through_their_codes()
    {
        foreach (var cause in Enum.GetValues<FailureCause>())
            Assert.Equal(cause, FailureCauses.FromCode(FailureCauses.Code(cause)));
    }

    [Fact]
    public void A_failure_s_text_is_its_line_then_its_details()
    {
        Assert.Equal("Bought 2 of 3.", new ToolException("Bought 2 of 3.").Text(Options));
        var text = new ToolException("Bought 2 of 3.") { Details = new { gilSpent = 1724 } }.Text(Options);
        Assert.Equal("Bought 2 of 3.\nDetails: {\"gilSpent\":1724}", text);
    }

    [Fact]
    public void The_gil_symbol_reads_as_gil_outside_the_game()
    {
        // 2026-12-11: the mid-trip approval reached the job's log as "spend 481  more than you approved?".
        Assert.Equal("Mid-trip: spend 481 gil more than you approved?", PlainText.Of($"Mid-trip: spend 481 {PromptText.GilIcon} more than you approved?"));
        Assert.Equal("481 gil", new PromptCell(PromptText.Gil(481)).Plain);
        Assert.Equal("Spend 481 gil?", PromptParagraph.Of("Spend ", PromptText.Gil(481), "?").Plain);
    }

    [Fact]
    public void Other_game_symbols_are_dropped()
    {
        Assert.Equal("a b", PlainText.Of("a \uE03C b"));
        Assert.Equal("Rubber", PlainText.Of("\uE03CRubber"));
        Assert.Equal("plain", PlainText.Of("plain"));
    }

    [Fact]
    public void Serialized_answers_lose_the_symbols_raw_or_escaped()
    {
        Assert.Equal("{\"title\":\"spend 481 gil more\"}", PlainText.OfJson("{\"title\":\"spend 481 \\uE049 more\"}"));
        Assert.Equal("{\"title\":\"spend 481 gil more\"}", PlainText.OfJson("{\"title\":\"spend 481 \uE049 more\"}"));
        Assert.Equal("{\"a\":\"x y\"}", PlainText.OfJson("{\"a\":\"x \\ue03c y\"}"));
        // An escaped backslash before "uE049" is text, not a symbol.
        Assert.Equal("{\"path\":\"C:\\\\uE049\"}", PlainText.OfJson("{\"path\":\"C:\\\\uE049\"}"));
    }

    [Fact]
    public void No_game_symbol_survives_plain_text()
    {
        var all = new string(Enumerable.Range(0xE000, 0xF8FF - 0xE000 + 1).Select(i => (char)i).ToArray());
        Assert.DoesNotContain(PlainText.Of("x" + all + "y"), c => PlainText.IsGameSymbol(c));
    }

    [Fact]
    public void A_retry_goes_on_with_the_entries_not_done_before()
    {
        var list = JsonNode.Parse("""[{"item":"Copper Ore","from":"player","to":"Ada"},{"item":"Koromo Octopus","from":"player","to":"Ada"}]""");
        var memory = ListMemory.For(list, [0, 0]);
        Assert.Equal([0], ListMemory.DoneBefore(memory, list).Order());
        // Another list (the assistant changed it) starts over.
        var other = JsonNode.Parse("""[{"item":"Copper Ore","from":"player","to":"Bram"}]""");
        Assert.Empty(ListMemory.DoneBefore(memory, other));
        Assert.Empty(ListMemory.DoneBefore(null, list));
    }
}

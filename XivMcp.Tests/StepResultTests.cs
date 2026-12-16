using System.Text.Json.Nodes;
using XivMcp.Jobs;

namespace XivMcp.Tests;

/// <summary>A step's result in the job file: whole when it fits, else without its narrative, cut text only as a last resort.</summary>
public class StepResultTests
{
    private static JsonObject Purchase(int lines) => new()
    {
        ["items"] = new JsonArray(new JsonObject { ["item"] = "Wind Crystal", ["itemId"] = 10, ["bought"] = 9000, ["gil"] = 420_000 }),
        ["gilSpent"] = 420_000,
        ["steps"] = new JsonArray(Enumerable.Range(0, lines).Select(i => (JsonNode)$"Bought 999 Wind Crystal at 45 on Moogle ({i}).").ToArray()),
        ["replans"] = new JsonArray("Moogle: the listing of 999 Wind Crystal at 45 could not be bought (sold or refused); planning again."),
    };

    [Fact]
    public void A_result_that_fits_stays_whole()
    {
        var result = Purchase(10);
        Assert.Same(result, StepResult.Compact(result));
    }

    [Fact]
    public void A_big_result_loses_its_lines_and_keeps_its_data()
    {
        var compact = StepResult.Compact(Purchase(2000))!.AsObject();

        Assert.Equal(9000, compact["items"]![0]!["bought"]!.GetValue<int>());
        Assert.Equal(420_000, compact["gilSpent"]!.GetValue<int>());
        Assert.StartsWith("2000 lines left out", compact["steps"]!.GetValue<string>());
        Assert.StartsWith("1 line left out", compact["replans"]!.GetValue<string>());
        Assert.True(compact.ToJsonString().Length <= StepResult.Limit);
    }

    [Fact]
    public void Data_too_big_by_itself_becomes_cut_text()
    {
        var huge = new JsonObject { ["items"] = new JsonArray(Enumerable.Range(0, 3000).Select(i => (JsonNode)new JsonObject { ["item"] = $"Item {i}" }).ToArray()) };

        var cut = StepResult.Compact(huge)!.GetValue<string>();

        Assert.Equal(StepResult.Limit + 1, cut.Length);
        Assert.EndsWith("…", cut);
    }
}

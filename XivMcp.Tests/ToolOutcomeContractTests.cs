using System.Text.RegularExpressions;

namespace XivMcp.Tests;

/// <summary>
/// The outcome contract, read from the plugin's source (the tools need the game): a tool that acts in the game completes, falls short
/// (a PartialResult saying what is left) or fails; a shortfall never hides in a success, and a failure's data travels as its details,
/// not as JSON in its message. Found on 2026-12-11: transfer_retainer_items returned 14 of 34 as a success, and one missing Rubber
/// made a 6 KB job reason out of a result serialized into an error message.
/// </summary>
public partial class ToolOutcomeContractTests
{
    /// <summary>Files where such a field is a read tool's report (paging, a preview), with why. Keep it short.</summary>
    private static readonly Dictionary<string, string> Reports = new()
    {
        [Path.Combine("XivMcp", "Tools", "UnlockTools.cs")] = "leftOut counts quests left out of a page (get_quests)",
    };

    [Fact]
    public void Failure_data_travels_as_details_not_in_the_message()
    {
        foreach (var (file, source) in Sources())
            foreach (Match m in JsonInMessage().Matches(source).Concat(DataAppended().Matches(source)))
                Assert.Fail($"{file}: a ToolException message carries serialized data ({m.Value.Trim()}…); put it in Details.");
    }

    [Fact]
    public void A_write_tool_reports_a_shortfall_through_the_outcome_contract()
    {
        var checkedFiles = 0;
        foreach (var (file, source) in Sources().Where(s => s.File.Contains($"{Path.DirectorySeparatorChar}Tools{Path.DirectorySeparatorChar}")))
        {
            if (!source.Contains("ReadOnly = false") || Reports.ContainsKey(file)) continue;
            var fields = ShortfallField().Matches(source).Select(m => m.Groups[1].Value).Distinct().ToList();
            if (fields.Count == 0) continue;
            checkedFiles++;
            Assert.True(source.Contains("ToolOutcome."),
                        $"{file}: a write tool's result names a shortfall ({string.Join(", ", fields)}) without ToolOutcome: return ToolOutcome.Of(data, left, summary) " +
                        "so a job step waits instead of going on, or list the file in Reports if the field is a read tool's report.");
        }
        Assert.True(checkedFiles >= 5, $"only {checkedFiles} files with shortfall fields found; the scan may be broken");
    }

    [Fact]
    public void The_scan_finds_the_plugin()
    {
        var all = Sources().ToList();
        Assert.True(all.Count > 100, $"only {all.Count} source files found");
        Assert.Contains(all, s => s.Source.Contains("ToolOutcome.Of("));
    }

    // A ToolException whose message serializes data, or appends "Details:" / "Done so far:" text.
    [GeneratedRegex("""new ToolException\([^;]*?(JsonSerializer\.Serialize|"[^"]*(Details|Done so far): )""", RegexOptions.Singleline)]
    private static partial Regex JsonInMessage();

    // A message part ending in "Details: " or "Done so far: " with data concatenated after it (semicolons in the message's own strings
    // keep the pattern above from reaching the data).
    [GeneratedRegex(@"(Details|Done so far): ""\s*\+")]
    private static partial Regex DataAppended();

    // Result fields that say what a call didn't do.
    [GeneratedRegex(@"\b(leftOut|stillMissing|notBought|notPutOn|keptInArmoury|notListed|acceptedButUnfinished|notTried)\s*=\s*[^=>]")]
    private static partial Regex ShortfallField();

    private static IEnumerable<(string File, string Source)> Sources()
    {
        var root = Root();
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "XivMcp"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}"))
            .Select(f => (Path.GetRelativePath(root, f), File.ReadAllText(f)));
    }

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "XivMcp.slnx"))) return dir.FullName;
        throw new InvalidOperationException("XivMcp.slnx not found above the test folder.");
    }
}

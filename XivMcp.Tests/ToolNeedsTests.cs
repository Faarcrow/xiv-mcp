using System.Text.RegularExpressions;
using XivMcp.Ui;

namespace XivMcp.Tests;

/// <summary>Every XIV MCP tool that acts in the game says what state it needs the character in (ToolNeeds), read from the source.</summary>
public partial class ToolNeedsTests
{
    [Fact]
    public void Every_tool_that_acts_says_what_it_needs()
    {
        var acting = ActingTools();
        Assert.True(acting.Count >= 100, $"only {acting.Count} acting tools found; the scan may be broken");
        var missing = acting.Where(t => !ToolNeeds.Listed.Contains(t)).ToList();
        Assert.True(missing.Count == 0, $"Say in XivMcp.Core/Ui/ToolNeeds.cs what these tools need the character in (Free, AtBell or Any): {string.Join(", ", missing)}");
    }

    [Fact]
    public void The_table_names_only_tools_that_exist()
    {
        var acting = ActingTools();
        var stale = ToolNeeds.Listed.Where(t => !acting.Contains(t)).ToList();
        Assert.True(stale.Count == 0, $"ToolNeeds lists tools that don't act (or no longer exist): {string.Join(", ", stale)}");
    }

    [Fact]
    public void Crafting_needs_a_free_character_and_retainer_work_a_bell()
    {
        // 2026-12-11: run_crafting_list started at the bell and the game refused every job change; mounted, every craft.
        Assert.Equal(CharacterNeed.OnFoot, ToolNeeds.Of("run_crafting_list"));
        Assert.Equal(CharacterNeed.AtBell, ToolNeeds.Of("transfer_retainer_items"));
        Assert.Equal(CharacterNeed.Any, ToolNeeds.Of("move_items"));
        Assert.Equal(CharacterNeed.Any, ToolNeeds.Of("get_inventory"));
    }

    /// <summary>The tools defined with ReadOnly = false (each tool's block runs to the next tool's name).</summary>
    private static HashSet<string> ActingTools()
    {
        var root = Root();
        var found = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "XivMcp", "Tools"), "*.cs"))
        {
            var src = File.ReadAllText(file);
            var names = ToolName().Matches(src).Cast<Match>().ToList();
            for (var i = 0; i < names.Count; i++)
            {
                var end = i + 1 < names.Count ? names[i + 1].Index : src.Length;
                var block = src[names[i].Index..end];
                if (block[..Math.Min(block.Length, 6000)].Contains("ReadOnly = false")) found.Add(names[i].Groups[1].Value);
            }
        }
        return found;
    }

    [GeneratedRegex("""\bName\s*=\s*"([a-z][a-z0-9_]*)"\s*,""")]
    private static partial Regex ToolName();

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "XivMcp.slnx"))) return dir.FullName;
        throw new InvalidOperationException("XivMcp.slnx not found above the test folder.");
    }
}

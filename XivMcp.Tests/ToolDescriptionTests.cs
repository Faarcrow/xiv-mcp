using System.Text;
using System.Text.RegularExpressions;

namespace XivMcp.Tests;

/// <summary>
/// The shape of XIV MCP's own tool descriptions, read from the plugin's source (the tools themselves need the game). AI apps show
/// the model a tool's name and at most the first line of its description, then search names and descriptions by keyword, where
/// a long description ranks lower: the first line says what the tool does, the details follow, and what to call before or
/// after belongs in the guide (XivMcp.Core/Guide/Topics), not here.
/// </summary>
public partial class ToolDescriptionTests
{
    private sealed record Found(string Tool, string Text, bool Complete, string File);

    private static readonly Lazy<List<Found>> Descriptions = new(Scan);

    [Fact]
    public void The_scan_finds_the_tools() =>
        // Tools made in a loop over tuples (pause_job, resume_job, cancel_job) are not found; everything else is.
        Assert.True(Descriptions.Value.Count >= 150, $"only {Descriptions.Value.Count} descriptions found in XivMcp/");

    [Fact]
    public void The_first_line_says_what_the_tool_does_in_120_characters() =>
        Assert.All(Descriptions.Value, d =>
        {
            var first = d.Text.Split('\n')[0].TrimEnd();
            Assert.True(first.Length <= 120, $"{d.Tool} ({d.File}): first line {first.Length} characters; break the line after the first sentence");
            Assert.True(first.EndsWith('.'), $"{d.Tool} ({d.File}): the first line is one sentence ending in a period");
            Assert.True(char.IsUpper(first[0]), $"{d.Tool} ({d.File}): the first line starts with a capital letter");
        });

    [Fact]
    public void Descriptions_stay_under_1500_characters() =>
        Assert.All(Descriptions.Value.Where(d => d.Complete), d =>
            Assert.True(d.Text.Length <= 1500, $"{d.Tool} ({d.File}): {d.Text.Length} characters; move how-to advice into the guide topic"));

    [Fact]
    public void Descriptions_have_no_em_dashes() =>
        Assert.All(Descriptions.Value, d => Assert.False(d.Text.Contains('\u2014'), $"{d.Tool} ({d.File}): em dash; use a colon, comma or parentheses"));

    [Fact]
    public void Jobs_are_watched_with_wait_for_job_not_by_polling()
    {
        Assert.All(Descriptions.Value, d => Assert.False(PollingAdvice().IsMatch(d.Text), $"{d.Tool} ({d.File}): polling advice; say \"Watch it with wait_for_job.\""));
        foreach (var (file, source) in PluginSources())
            Assert.False(PollField().IsMatch(source), $"{file}: a result tells the assistant to poll get_job; use next = $\"wait_for_job id=...\"");
    }

    [GeneratedRegex(@"\b(Poll|Follow|Watch) (it|the job) with get_job\b")]
    private static partial Regex PollingAdvice();

    [GeneratedRegex("""\bpoll\s*=\s*\$?"get_job""")]
    private static partial Regex PollField();

    [GeneratedRegex("""\bName\s*=\s*"([a-z][a-z0-9_]*)"\s*,""")]
    private static partial Regex ToolName();

    [GeneratedRegex(@"\bDescription\s*=\s*")]
    private static partial Regex DescriptionStart();

    [GeneratedRegex(@"\bName\s*=")]
    private static partial Regex AnyName();

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "XivMcp.slnx"))) return dir.FullName;
        throw new InvalidOperationException("XivMcp.slnx not found above the test folder.");
    }

    private static IEnumerable<(string File, string Source)> PluginSources()
    {
        var root = RepoRoot();
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "XivMcp"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}"))
            .Select(f => (Path.GetRelativePath(root, f), File.ReadAllText(f)));
    }

    /// <summary>Every <c>Name = "tool", ... Description = "..." + "..."</c> in the plugin, with the string literals joined.</summary>
    private static List<Found> Scan()
    {
        var found = new List<Found>();
        foreach (var (file, src) in PluginSources())
            foreach (Match name in ToolName().Matches(src))
            {
                var start = DescriptionStart().Match(src, name.Index + name.Length);
                var next = AnyName().Match(src, name.Index + name.Length);
                if (!start.Success || next.Success && next.Index < start.Index) continue;
                var text = new StringBuilder();
                var i = start.Index + start.Length;
                var complete = false;
                while (Literal(src, i) is { } literal)
                {
                    text.Append(literal.Text);
                    i = SkipSpace(src, literal.End);
                    if (i < src.Length && src[i] == '+') { i = SkipSpace(src, i + 1); continue; }
                    complete = i < src.Length && src[i] is ',' or '}';
                    break;
                }
                // Built in code (a list joined from data) counts for its first line only.
                if (text.Length > 0) found.Add(new Found(name.Groups[1].Value, text.ToString(), complete, file));
            }
        return found;
    }

    private static int SkipSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    /// <summary>One C# string literal at <paramref name="i"/> (regular, $ interpolated, @ verbatim); interpolation holes read as "{…}".</summary>
    private static (string Text, int End)? Literal(string s, int i)
    {
        var quote = s.IndexOf('"', i);
        if (quote < 0 || s.AsSpan(i, quote - i).ToString() is not ("" or "$" or "@" or "$@" or "@$") || s.AsSpan(quote).StartsWith("\"\"\"")) return null;
        var prefix = s[i..quote];
        bool interpolated = prefix.Contains('$'), verbatim = prefix.Contains('@');
        var text = new StringBuilder();
        for (var j = quote + 1; j < s.Length;)
        {
            var c = s[j];
            if (verbatim && c == '"' && j + 1 < s.Length && s[j + 1] == '"') { text.Append('"'); j += 2; continue; }
            if (c == '"') return (text.ToString(), j + 1);
            if (!verbatim && c == '\\')
            {
                var e = s[j + 1];
                if (e == 'u') { text.Append((char)Convert.ToInt32(s.Substring(j + 2, 4), 16)); j += 6; continue; }
                text.Append(e switch { 'n' => "\n", 't' => "\t", 'r' => "", '"' => "\"", '\\' => "\\", _ => "\\" + e });
                j += 2;
                continue;
            }
            if (interpolated && c == '{')
            {
                if (j + 1 < s.Length && s[j + 1] == '{') { text.Append('{'); j += 2; continue; }
                var depth = 1;
                j++;
                while (depth > 0 && j < s.Length)
                {
                    if (s[j] == '"' && Literal(s, j) is { } inner) { j = inner.End; continue; }
                    depth += s[j] == '{' ? 1 : s[j] == '}' ? -1 : 0;
                    j++;
                }
                text.Append("{…}");
                continue;
            }
            if (interpolated && c == '}' && j + 1 < s.Length && s[j + 1] == '}') { text.Append('}'); j += 2; continue; }
            text.Append(c);
            j++;
        }
        return null;
    }
}

using XivMcp.Guide;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Tests;

public class GuideTests
{
    private static readonly HashSet<string> Known =
        [.. PermissionCatalog.CoreTools.Keys, .. IntegrationCatalog.All.SelectMany(i => i.Tools.Keys)];

    private static IEnumerable<(string Where, string Tool)> NamedTools() =>
        AssistantGuide.Topics.SelectMany(t => t.Tools.Concat(AssistantGuide.MentionedTools(t.Body)).Select(n => ($"topic {t.Id}", n)))
            .Concat(AssistantGuide.MentionedTools(AssistantGuide.InstructionsTemplate).Select(n => ("instructions.md", n)));

    [Fact]
    public void Every_tool_the_guide_names_exists() =>
        // A renamed or removed tool must be renamed in the guide too, or the assistant is sent after a tool it can't find.
        Assert.All(NamedTools(), x => Assert.True(Known.Contains(x.Tool), $"{x.Where} names {x.Tool}, which is not a tool"));

    [Fact]
    public void Topics_have_unique_ids_and_short_front_matter()
    {
        Assert.NotEmpty(AssistantGuide.Topics);
        Assert.Equal(AssistantGuide.Topics.Count, AssistantGuide.Topics.Select(t => t.Id).Distinct().Count());
        Assert.All(AssistantGuide.Topics, t =>
        {
            Assert.Matches("^[a-z][a-z-]*$", t.Id);
            Assert.True(t.Title.Length <= 60, $"{t.Id}: title {t.Title.Length} chars");
            Assert.True(t.When.Length <= 160, $"{t.Id}: when {t.When.Length} chars");
            Assert.InRange(t.Tools.Count, 1, 4);
            Assert.True(t.Body.Length <= 2600, $"{t.Id}: body {t.Body.Length} chars");
        });
    }

    [Fact]
    public void Guide_text_has_no_em_dashes() =>
        Assert.All(AssistantGuide.Topics.Select(t => t.Body).Append(AssistantGuide.InstructionsTemplate), text => Assert.DoesNotContain("—", text));

    [Fact]
    public void Instructions_stay_within_what_apps_show()
    {
        foreach (var app in Enum.GetValues<ClientApp>())
        {
            var text = ServerInstructions.Build(Known.Contains, app);
            Assert.True(text.Length <= 3600, $"{app}: {text.Length} chars (Claude Code cuts at {ServerInstructions.Limit})");
            var firstLine = text.Split('\n')[0];
            Assert.True(firstLine.Length <= ServerInstructions.FirstLineLimit, $"first line {firstLine.Length} chars");
            Assert.DoesNotContain("{", text);
        }
    }

    [Fact]
    public void Instructions_name_only_listed_tools()
    {
        var listed = new HashSet<string> { "get_game_status", "get_guide", "search_inventory" };
        var text = ServerInstructions.Build(listed.Contains, ClientApp.Unknown);
        Assert.All(AssistantGuide.MentionedTools(text), n => Assert.Contains(n, listed));
        Assert.Contains("`search_inventory`", text);
        Assert.DoesNotContain("start_job", text);
    }

    [Fact]
    public void Waiting_advice_fits_the_app()
    {
        Assert.Contains("background", ServerInstructions.Waiting(ClientApp.ClaudeCode));
        Assert.Contains("end your turn", ServerInstructions.Waiting(ClientApp.Codex));
        Assert.Contains("wait_for_job", ServerInstructions.Waiting(ClientApp.Opencode));
        Assert.Contains("25 seconds", ServerInstructions.Waiting(ClientApp.CopilotCli));
        // An app that runs wait_for_job as an MCP task is told it goes to the background, whatever app it is.
        Assert.Contains("in the background", ServerInstructions.Waiting(ClientApp.Codex, tasks: true));
        Assert.Contains("in the background", ServerInstructions.Build(Known.Contains, ClientApp.Unknown, tasks: true));
    }

    [Fact]
    public void A_topic_without_front_matter_is_refused() =>
        Assert.Throws<FormatException>(() => AssistantGuide.Parse("# Items\nno front matter"));
}

using XivMcp.Guide;

namespace XivMcp.Tests;

public class ClientAppTests
{
    [Theory]
    [InlineData("claude-code", ClientApp.ClaudeCode)]
    [InlineData("claude-ai", ClientApp.ClaudeDesktop)]
    [InlineData("local-agent-mode-xiv-mcp", ClientApp.ClaudeDesktop)]
    [InlineData("codex-mcp-client", ClientApp.Codex)]
    [InlineData("Visual Studio Code - Insiders", ClientApp.VsCode)]
    [InlineData("copilot-cli 1.0.120", ClientApp.CopilotCli)]
    [InlineData("cursor-vscode", ClientApp.Cursor)]
    [InlineData("grok-shell-xiv-mcp", ClientApp.Grok)]
    [InlineData("opencode 2.4.3", ClientApp.Opencode)]
    [InlineData("xivmcp-wait-job 1", ClientApp.Unknown)]
    [InlineData(null, ClientApp.Unknown)]
    public void Apps_are_told_apart_by_the_name_they_send(string? name, ClientApp app) => Assert.Equal(app, ClientApps.FromName(name));

    [Fact]
    public void Waits_stay_below_each_apps_limit_for_one_call()
    {
        Assert.True(ClientApps.Waiting(ClientApp.ClaudeCode).Backgrounds);
        Assert.True(ClientApps.Waiting(ClientApp.CopilotCli).Limit < TimeSpan.FromSeconds(30));
        Assert.True(ClientApps.Waiting(ClientApp.ClaudeDesktop).Limit < TimeSpan.FromSeconds(240));
        Assert.True(ClientApps.Waiting(ClientApp.Unknown).Limit < TimeSpan.FromSeconds(60));
    }
}

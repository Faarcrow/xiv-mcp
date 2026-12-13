using XivMcp.Connect;

namespace XivMcp.Tests;

public class SetupStatusTests
{
    [Theory]
    [InlineData(new[] { "local.mcpb.individualgather.xiv-mcp" }, null, true)]
    [InlineData(new[] { "local.mcpb.individualgather.xiv-mcp" }, """{ "isEnabled": true }""", true)]
    [InlineData(new[] { "local.mcpb.individualgather.xiv-mcp" }, """{ "isEnabled": false }""", false)]
    [InlineData(new[] { "local.mcpb.someone.else" }, null, false)]
    public void Claude_Desktop_counts_an_installed_enabled_extension(string[] folders, string? settings, bool expected) =>
        Assert.Equal(expected, SetupStatus.ClaudeExtensionEnabled(folders, settings));
}

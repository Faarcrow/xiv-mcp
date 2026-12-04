using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Tests;

public class AlwaysLoadTests
{
    private static McpTool Tool(string name, ToolProvider provider) =>
        new() { Name = name, Description = "Does it.", Provider = provider, Handler = (_, _) => Task.FromResult<object?>(null) };

    [Fact]
    public void Core_tools_to_start_with_ask_to_stay_loaded()
    {
        var entry = Tool("wait_for_job", ToolProvider.Core).ToListEntry();
        Assert.True(entry["_meta"]!["anthropic/alwaysLoad"]!.GetValue<bool>());
        Assert.Null(Tool("get_inventory", ToolProvider.Core).ToListEntry()["_meta"]);
    }

    [Fact]
    public void A_plugin_cannot_claim_a_core_tools_place() =>
        Assert.Null(Tool("get_game_status", new ToolProvider("HelloMcp", "Hello MCP", ProviderTrust.ThirdParty)).ToListEntry()["_meta"]);

    [Fact]
    public void Only_a_few_tools_ask_to_stay_loaded() =>
        // Anthropic's tool search advice: keep the 3 to 5 most used tools loaded and defer the rest; each costs every request.
        Assert.InRange(McpTool.AlwaysLoaded.Count, 1, 5);

    [Fact]
    public void Every_always_loaded_tool_is_a_core_tool() =>
        Assert.All(McpTool.AlwaysLoaded, n => Assert.True(PermissionCatalog.CoreTools.ContainsKey(n), n));
}

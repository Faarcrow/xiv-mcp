using System.Collections.Generic;
using System.Linq;
using XivMcp.Permissions;

namespace XivMcp.Mcp;

/// <summary>
/// XIV MCP's own tools that were renamed or merged into another: old name to the name now. The player's per-tool settings
/// (<see cref="CorePolicy.Tools"/>) and saved job steps move to the new name when they load, so nothing set before is lost. AI apps'
/// own per-tool allow-lists keep the old name: XIV MCP can't reach them. A merged tool may take other arguments: an unfinished job
/// step saved under the old name then stops with the new tool's argument error, like any wrong step.
/// </summary>
public static class ToolRenames
{
    public static IReadOnlyDictionary<string, string> Map { get; } = new Dictionary<string, string>
    {
        ["get_active_quests"] = "get_quests",
        ["check_quests"] = "get_quests",
        ["buy_with_company_credits"] = "buy_item",
        ["buy_ceruleum_tanks"] = "buy_item",
    };

    /// <summary>The name a tool has now.</summary>
    public static string Current(string name) => Map.TryGetValue(name, out var now) ? now : name;

    /// <summary>
    /// Moves per-tool settings from old names to the current ones. Settings that land on one name keep the strictest (Deny over Ask
    /// over Allow); a setting already on the current name stays. True if anything changed.
    /// </summary>
    public static bool Migrate(Dictionary<string, PolicyMode> tools)
    {
        var old = tools.Keys.Where(Map.ContainsKey).ToList();
        foreach (var name in old)
        {
            var now = Map[name];
            var mode = tools[name];
            tools.Remove(name);
            if (!tools.TryGetValue(now, out var existing) || mode > existing) tools[now] = mode;
        }
        return old.Count > 0;
    }
}

using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Tests;

public class ToolRenamesTests
{
    [Fact]
    public void Old_names_resolve_to_the_tool_now()
    {
        Assert.Equal("get_quests", ToolRenames.Current("get_active_quests"));
        Assert.Equal("get_quests", ToolRenames.Current("check_quests"));
        Assert.Equal("buy_item", ToolRenames.Current("buy_ceruleum_tanks"));
        Assert.Equal("get_item_uses", ToolRenames.Current("get_item_uses"));
    }

    [Fact]
    public void Per_tool_settings_move_to_the_new_name_and_the_strictest_wins()
    {
        var tools = new Dictionary<string, PolicyMode> { ["get_active_quests"] = PolicyMode.Allow, ["check_quests"] = PolicyMode.Ask, ["dye_item"] = PolicyMode.Deny };
        Assert.True(ToolRenames.Migrate(tools));
        Assert.Equal(new Dictionary<string, PolicyMode> { ["get_quests"] = PolicyMode.Ask, ["dye_item"] = PolicyMode.Deny }, tools);
        Assert.False(ToolRenames.Migrate(tools)); // nothing left to move
    }

    [Fact]
    public void A_setting_already_on_the_new_name_is_only_made_stricter()
    {
        var tools = new Dictionary<string, PolicyMode> { ["get_quests"] = PolicyMode.Ask, ["check_quests"] = PolicyMode.Allow };
        ToolRenames.Migrate(tools);
        Assert.Equal(PolicyMode.Ask, tools["get_quests"]);
    }

    [Fact]
    public void Renamed_tools_point_to_tools_that_exist_and_old_names_are_gone()
    {
        var registered = ToolSummaries.All.Keys.ToHashSet();
        Assert.All(ToolRenames.Map, r =>
        {
            Assert.Contains(r.Value, registered);
            Assert.DoesNotContain(r.Key, registered);
        });
    }
}

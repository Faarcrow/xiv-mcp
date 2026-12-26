using XivMcp.Api;
using XivMcp.Integrations;

namespace XivMcp.Tests;

public class PluginGuideTests
{
    private static Func<string, PluginPresence?> World(params (string Id, string Version, bool Loaded)[] plugins) =>
        id => plugins.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { Id: not null } p
            ? new PluginPresence(p.Id, p.Id, new Version(p.Version), p.Loaded)
            : null;

    [Fact]
    public void Every_plugin_in_the_window_is_one_xiv_mcp_knows_how_to_install()
    {
        Assert.All(PluginGuide.Groups.SelectMany(g => g.Plugins), id => Assert.NotNull(PluginCatalog.Find(id)));
        Assert.All(PluginGuide.Needs.Values.SelectMany(n => n).SelectMany(n => n.Any), id => Assert.NotNull(PluginCatalog.Find(id)));
    }

    [Fact]
    public void Each_plugin_shows_once_in_one_group()
    {
        var all = PluginGuide.Groups.SelectMany(g => g.Plugins).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void A_plugin_is_used_for_what_the_tools_say_and_for_the_plugins_that_need_it()
    {
        var mtr = PluginGuide.UsedFor("MappingTheRealm");
        Assert.Contains(mtr, p => p.StartsWith("Takes you there"));
        Assert.Contains("Questionable needs it.", mtr);
        Assert.Contains("WahTools needs it for hunting.", PluginGuide.UsedFor("WrathCombo"));
    }

    [Theory]
    [InlineData(null, false, PluginShape.NotInstalled)]
    [InlineData("2.0.0.2", false, PluginShape.Off)]
    [InlineData("1.0.0.24", true, PluginShape.TooOld)]
    [InlineData("2.0.0.0", true, PluginShape.Ready)]
    public void A_plugin_is_ready_once_installed_on_and_new_enough(string? version, bool loaded, PluginShape expected)
    {
        var presence = version is null ? null : new PluginPresence("MappingTheRealm", "MappingTheRealm", new Version(version), loaded);
        Assert.Equal(expected, PluginGuide.Shape(presence, PluginGuide.MinVersions["MappingTheRealm"]));
    }

    // 1.0.0.24's API number was 10, 2.0.0.0's is 1: only the plugin's version tells them apart. 1.9.9.9 only moves the player to 2.
    [Theory]
    [InlineData("MappingTheRealm", null, false)]
    [InlineData("MappingTheRealm", "", false)]
    [InlineData("MappingTheRealm", "1.0.0.24", false)]
    [InlineData("MappingTheRealm", "1.9.9.9", false)]
    [InlineData("MappingTheRealm", "2.0.0.0", true)]
    [InlineData("MappingTheRealm", "2.0", true)]
    [InlineData("MappingTheRealm", "2.0.0.2", true)]
    [InlineData("Lifestream", "1.0", true)]
    public void Only_versions_xiv_mcp_drives_are_driven(string plugin, string? version, bool drives) =>
        Assert.Equal(drives, PluginGuide.Drives(plugin, version));

    [Fact]
    public void Vnavmesh_is_only_needed_by_the_plugins_that_still_walk_with_it()
    {
        Assert.Equal(["AutoDuty", "GatherChill", "vsatisfy"], PluginGuide.Needs.Where(n => n.Value.Any(need => need.Any.Contains("vnavmesh"))).Select(n => n.Key).Order(StringComparer.Ordinal));
        Assert.False(PluginGuide.Needs.ContainsKey("MappingTheRealm"));
    }

    [Fact]
    public void Questionable_15_is_too_old()
    {
        var entry = PluginGuide.Entries(World(("Questionable", "15.756.3.64", true))).Single(e => e.Plugin.InternalName == "Questionable");
        Assert.Equal(PluginShape.TooOld, entry.Shape);
    }

    [Fact]
    public void What_a_plugin_needs_is_shown_with_where_it_stands_and_either_of_two_will_do()
    {
        var entries = PluginGuide.Entries(World(("WahTools", "20.0.0.126", true), ("MappingTheRealm", "2.0.0.2", true), ("WrathCombo", "1.0.0.0", true)));
        var wah = entries.Single(e => e.Plugin.InternalName == "WahTools");
        Assert.Equal(PluginShape.Ready, wah.Shape);
        Assert.Equal(PluginShape.NotInstalled, wah.Needs.Single(n => n.Need.PluginId == "Lifestream").Shape);
        Assert.Equal(PluginShape.Ready, wah.Needs.Single(n => n.Need.PluginId == "BossMod").Shape);
        Assert.False(wah.AllReady);
    }

    [Fact]
    public void A_plugin_another_ready_one_stands_in_for_is_not_needed()
    {
        var entries = PluginGuide.Entries(World(("WahTools", "20.0.0.126", true), ("BossMod", "7.5.8.5", true)));
        Assert.Equal(["Boss Mod"], entries.Single(e => e.Plugin.InternalName == "WrathCombo").CoveredBy);
        Assert.Null(entries.Single(e => e.Plugin.InternalName == "BossMod").CoveredBy);
        // Nothing stands in for MappingTheRealm.
        Assert.Null(entries.Single(e => e.Plugin.InternalName == "MappingTheRealm").CoveredBy);
    }

    [Fact]
    public void A_plugin_s_own_work_comes_first()
    {
        Assert.StartsWith("Fishing, ocean fishing voyages and hunting", PluginGuide.UsedFor("WahTools")[0]);
    }
}

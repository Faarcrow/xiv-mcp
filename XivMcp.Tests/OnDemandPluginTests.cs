using System;
using System.Collections.Generic;
using XivMcp.Integrations;

namespace XivMcp.Tests;

public class OnDemandPluginTests
{
    private static Func<string, PluginInstall> Presence(Dictionary<string, PluginInstall> plugins) =>
        id => plugins.TryGetValue(id, out var p) ? p : PluginInstall.Missing;

    [Fact]
    public void A_needed_plugin_that_is_off_is_turned_on()
    {
        var off = Presence(new() { ["vsatisfy"] = PluginInstall.Off });
        Assert.Contains("vsatisfy", OnDemandPlugins.ToTurnOn("do_custom_deliveries", off));
    }

    [Fact]
    public void Loaded_and_missing_plugins_are_left_alone()
    {
        var plugins = Presence(new() { ["vsatisfy"] = PluginInstall.Loaded });
        Assert.DoesNotContain("vsatisfy", OnDemandPlugins.ToTurnOn("do_custom_deliveries", plugins));
        Assert.Empty(OnDemandPlugins.ToTurnOn("do_custom_deliveries", Presence([])));
    }

    [Fact]
    public void Helpers_are_turned_on_too()
    {
        // A delivery crafts with Artisan and walks with vnavmesh: the task runs by itself only with them.
        var plugins = Presence(new() { ["vsatisfy"] = PluginInstall.Loaded, ["Artisan"] = PluginInstall.Off, ["vnavmesh"] = PluginInstall.Off });
        Assert.Equal(["Artisan", "vnavmesh"], OnDemandPlugins.ToTurnOn("do_custom_deliveries", plugins));
    }

    [Fact]
    public void One_of_several_alternatives_is_enough()
    {
        // Reading Triple Triad cards works with Saucy or TriadBuddy.
        var oneLoaded = Presence(new() { ["Saucy"] = PluginInstall.Off, ["TriadBuddy"] = PluginInstall.Loaded });
        Assert.Empty(OnDemandPlugins.ToTurnOn("list_triad_cards", oneLoaded));
        var bothOff = Presence(new() { ["Saucy"] = PluginInstall.Off, ["TriadBuddy"] = PluginInstall.Off });
        Assert.Equal(["Saucy"], OnDemandPlugins.ToTurnOn("list_triad_cards", bothOff));
    }

    [Fact]
    public void Core_tools_that_drive_another_plugins_automation_turn_it_on()
    {
        Assert.Equal(["AutoRetainer"], OnDemandPlugins.ToTurnOn("run_autoretainer", Presence(new() { ["AutoRetainer"] = PluginInstall.Off })));
    }

    [Fact]
    public void Tools_without_plugins_turn_nothing_on()
    {
        Assert.Empty(OnDemandPlugins.ToTurnOn("get_inventory", Presence(new() { ["vnavmesh"] = PluginInstall.Off })));
    }
}

public class PluginLeaseTests
{
    private static readonly DateTime T0 = new(2026, 10, 30, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Plugins_go_off_once_nothing_has_run_for_a_while()
    {
        var leases = new PluginLeases();
        leases.Add("vsatisfy", T0);
        Assert.Empty(leases.Due(busy: false, T0 + PluginLeases.IdleBefore - TimeSpan.FromSeconds(1)));
        Assert.Equal(["vsatisfy"], leases.Due(busy: false, T0 + PluginLeases.IdleBefore));
        Assert.Empty(leases.Due(busy: false, T0 + PluginLeases.IdleBefore * 2));
    }

    [Fact]
    public void A_running_job_keeps_them_on()
    {
        var leases = new PluginLeases();
        leases.Add("Questionable", T0);
        Assert.Empty(leases.Due(busy: true, T0.AddHours(1)));
        // The wait starts over when the job ends.
        Assert.Empty(leases.Due(busy: false, T0.AddHours(1).AddSeconds(30)));
        Assert.Equal(["Questionable"], leases.Due(busy: false, T0.AddHours(1) + PluginLeases.IdleBefore));
    }

    [Fact]
    public void Only_what_XIV_MCP_turned_on_is_turned_off()
    {
        var leases = new PluginLeases();
        Assert.Empty(leases.Due(busy: false, T0.AddHours(1)));
        leases.Add("Artisan", T0);
        leases.Add("artisan", T0);
        Assert.Equal(["Artisan"], leases.Due(busy: false, T0.AddHours(1)));
    }
}

public class PluginCollectionTests
{
    private static readonly PluginCollection Default = new("Default", Enabled: true, IsDefault: true, ["XivMcp", "SimpleTweaks"]);
    private static readonly PluginCollection Automate = new("Automate", Enabled: false, IsDefault: false, ["AutoRetainer", "Questionable", "vnavmesh"]);

    [Fact]
    public void A_collection_is_found_by_name()
    {
        Assert.Same(Automate, PluginCollection.Find([Default, Automate], "automate"));
        Assert.Throws<ArgumentException>(() => PluginCollection.Find([Default, Automate], "Raids"));
    }

    // Default (always on) wants SimpleTweaks and XIV MCP; Automate (off) wants AutoRetainer, Questionable and vnavmesh, which
    // Gathering (on) shares; Raids is on but limited to another character.
    private static readonly CollectionState[] States =
        [new("Default", true, true), new("Automate", false, true), new("Gathering", true, true), new("Raids", true, false)];

    private static CollectionPlugin Plugin(string name, bool loaded, params string[] wantedBy) => new(name, name, name, loaded, Loadable: true, wantedBy);

    private static readonly CollectionPlugin[] Installed =
    [
        Plugin("XivMcp", true, "Default"), Plugin("SimpleTweaks", true, "Default"),
        Plugin("AutoRetainer", false, "Automate"), Plugin("Questionable", false, "Automate"), Plugin("vnavmesh", true, "Automate", "Gathering"),
        Plugin("BossMod", false, "Raids"),
    ];

    private static string[] Names(IEnumerable<CollectionPlugin> plugins) => plugins.Select(p => p.Name).ToArray();

    [Fact]
    public void Turning_a_collection_on_loads_only_what_is_not_loaded_yet()
    {
        var change = CollectionChange.Of(States, Installed, "Automate", enable: true);
        Assert.Equal(["AutoRetainer", "Questionable"], Names(change.Loads));
        Assert.Empty(change.Unloads);
        Assert.Null(PluginCollection.Refusal(Automate, true, change, self: "XivMcp"));
    }

    [Fact]
    public void Turning_a_collection_off_unloads_only_what_no_other_collection_keeps()
    {
        var on = States.Select(c => c.Name == "Automate" ? c with { Enabled = true } : c).ToArray();
        var loaded = Installed.Select(p => p.WantedBy.Contains("Automate") ? p with { Loaded = true } : p).ToArray();
        var change = CollectionChange.Of(on, loaded, "Automate", enable: false);
        Assert.Equal(["AutoRetainer", "Questionable"], Names(change.Unloads));
        Assert.Equal(1, change.Kept);
        Assert.Equal(["Gathering"], change.KeptBy);
    }

    [Fact]
    public void The_lists_go_by_name()
    {
        var change = CollectionChange.Of(States, [Plugin("Saucy", false, "Automate"), Plugin("artisan", false, "Automate"), Plugin("Boss Mod", false, "Automate")], "Automate", true);
        Assert.Equal(["artisan", "Boss Mod", "Saucy"], Names(change.Loads));
    }

    [Fact]
    public void A_collection_for_other_characters_changes_nothing_here()
    {
        var change = CollectionChange.Of(States.Select(c => c.Name == "Automate" ? c with { ForThisCharacter = false } : c).ToArray(), Installed, "Automate", true);
        Assert.True(change.Nothing);
        Assert.False(change.ForThisCharacter);
    }

    [Fact]
    public void What_Dalamud_will_not_load_by_itself_is_said_apart()
    {
        var installed = Installed.Select(p => p.Name == "Questionable" ? p with { Loadable = false } : p).ToArray();
        var change = CollectionChange.Of(States, installed, "Automate", true);
        Assert.Equal(["AutoRetainer"], Names(change.Loads));
        Assert.Equal(["Questionable"], Names(change.WontLoad));
    }

    [Fact]
    public void A_loaded_plugin_nothing_wants_unloads_whatever_collection_is_switched()
    {
        // Applying collections settles every plugin, not just the switched collection's.
        var change = CollectionChange.Of(States, [.. Installed, Plugin("Stray", true)], "Automate", true);
        Assert.Equal(["Stray"], Names(change.Unloads));
    }

    [Fact]
    public void Installs_with_one_internal_name_are_told_apart()
    {
        // A dev build of XIV MCP (loaded, wanted by Default) next to the released one (in no collection, not loaded).
        CollectionPlugin[] installed = [new("dev", "XIV MCP", "XivMcp", true, true, ["Default"]), new("release", "XIV MCP", "XivMcp", false, true, [])];
        Assert.True(CollectionChange.Of(States, installed, "Automate", true).Nothing);
    }

    [Fact]
    public void The_default_collection_is_always_on()
    {
        Assert.NotNull(PluginCollection.Refusal(Default, false, CollectionChange.Of(States, Installed, "Default", false), self: "XivMcp"));
    }

    [Fact]
    public void A_change_that_unloads_XIV_MCP_is_refused()
    {
        var mine = new PluginCollection("Mine", Enabled: true, IsDefault: false, ["XivMcp"]);
        CollectionState[] states = [new("Default", true, true), new("Mine", true, true)];
        var change = CollectionChange.Of(states, [Plugin("XivMcp", true, "Mine")], "Mine", false);
        Assert.Contains("unload XIV MCP itself", PluginCollection.Refusal(mine, false, change, self: "XivMcp"));
        // Also in the default collection: switching this one off doesn't unload it.
        Assert.Null(PluginCollection.Refusal(mine, false, CollectionChange.Of(states, [Plugin("XivMcp", true, "Mine", "Default")], "Mine", false), self: "XivMcp"));
    }
}

public class PluginInstallStateTests
{
    [Fact]
    public void Two_installs_of_one_plugin_count_as_loaded_when_either_is()
    {
        // A dev build that fails to load next to the released one with the same internal name (a fork of vnavmesh, say).
        Assert.Equal(PluginInstall.Loaded, PluginInstallState.Of([false, true]));
        Assert.Equal(PluginInstall.Loaded, PluginInstallState.Of([true, false]));
    }

    [Fact]
    public void Installed_but_none_loaded_is_off_and_none_installed_is_missing()
    {
        Assert.Equal(PluginInstall.Off, PluginInstallState.Of([false, false]));
        Assert.Equal(PluginInstall.Missing, PluginInstallState.Of([]));
    }
}

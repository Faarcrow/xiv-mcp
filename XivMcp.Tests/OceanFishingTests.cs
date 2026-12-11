using System.Collections.Generic;
using System.Linq;
using XivMcp.Integrations;
using XivMcp.Permissions;
using XivMcp.OceanFishing;

namespace XivMcp.Tests;

public class OceanScheduleTests
{
    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso + "Z");

    [Theory]
    [InlineData("2026-10-05T20:00:00", true)]
    [InlineData("2026-10-05T20:14:59", true)]
    [InlineData("2026-10-05T20:15:00", false)]
    [InlineData("2026-10-05T21:05:00", false)] // odd hours never board
    [InlineData("2026-10-05T19:59:59", false)]
    public void Boarding_is_open_for_15_minutes_from_every_even_UTC_hour(string at, bool open)
    {
        Assert.Equal(open, OceanSchedule.BoardingOpen(Utc(at)));
    }

    [Theory]
    [InlineData("1970-01-01T16:00:00", 0)]
    [InlineData("1970-01-01T18:10:00", 1)]
    [InlineData("1970-01-13T16:00:00", 0)] // 144 slots of 2 hours = 12 days
    [InlineData("1970-01-01T14:00:00", 143)]
    public void The_route_table_row_advances_every_two_hours_from_the_epoch(string at, int row)
    {
        Assert.Equal(row, OceanSchedule.Row(Utc(at), 144));
    }

    [Fact]
    public void Upcoming_voyages_start_with_the_open_one()
    {
        var voyages = OceanSchedule.Upcoming(Utc("2026-10-05T20:05:00"), 3, 144);
        Assert.Equal([Utc("2026-10-05T20:00:00"), Utc("2026-10-05T22:00:00"), Utc("2026-10-06T00:00:00")], voyages.Select(v => v.Boarding));
        Assert.True(voyages[0].Open);
        Assert.False(voyages[1].Open);
        Assert.Equal(OceanSchedule.Row(Utc("2026-10-05T22:00:00"), 144), voyages[1].Row);
    }

    [Fact]
    public void Between_windows_the_next_even_hour_comes_first()
    {
        var next = OceanSchedule.Upcoming(Utc("2026-10-05T18:53:00"), 1, 144)[0];
        Assert.Equal(Utc("2026-10-05T20:00:00"), next.Boarding);
        Assert.Equal(Utc("2026-10-05T20:15:00"), next.Departure);
        Assert.False(next.Open);
    }
}

public class OceanTargetTests
{
    [Fact]
    public void Without_a_target_one_voyage_is_done()
    {
        var target = new OceanTarget();
        Assert.False(target.Reached(new OceanProgress(0, 0, new Dictionary<uint, int>())));
        Assert.True(target.Reached(new OceanProgress(1, 0, new Dictionary<uint, int>())));
    }

    [Fact]
    public void A_voyage_count_is_reached_after_that_many_voyages()
    {
        var target = new OceanTarget(Voyages: 3);
        Assert.False(target.Reached(new OceanProgress(2, 9999, new Dictionary<uint, int>())));
        Assert.True(target.Reached(new OceanProgress(3, 0, new Dictionary<uint, int>())));
    }

    [Fact]
    public void Points_add_up_over_voyages()
    {
        var target = new OceanTarget(Points: 5000);
        Assert.False(target.Reached(new OceanProgress(2, 4999, new Dictionary<uint, int>())));
        Assert.True(target.Reached(new OceanProgress(3, 5200, new Dictionary<uint, int>())));
    }

    [Fact]
    public void A_fish_target_counts_that_fish()
    {
        var target = new OceanTarget(Fish: 29788, FishCount: 2);
        Assert.False(target.Reached(new OceanProgress(5, 0, new Dictionary<uint, int> { [29788] = 1 })));
        Assert.True(target.Reached(new OceanProgress(6, 0, new Dictionary<uint, int> { [29788] = 2 })));
    }

    [Fact]
    public void Several_targets_stop_at_the_first_one_reached_and_max_voyages_caps_a_fish_hunt()
    {
        var target = new OceanTarget(Points: 100000, Fish: 29788, MaxVoyages: 4);
        Assert.True(target.Reached(new OceanProgress(1, 0, new Dictionary<uint, int> { [29788] = 1 })));
        Assert.True(target.Reached(new OceanProgress(4, 0, new Dictionary<uint, int>())));
        Assert.False(target.Reached(new OceanProgress(3, 0, new Dictionary<uint, int>())));
        // Stopping at max_voyages without the fish falls short of the target.
        Assert.False(target.Met(new OceanProgress(4, 0, new Dictionary<uint, int>())));
        Assert.True(target.Met(new OceanProgress(1, 0, new Dictionary<uint, int> { [29788] = 1 })));
    }
}

public class OceanFishingModuleTests
{
    [Theory]
    [InlineData("get_ocean_fishing_schedule")]
    [InlineData("get_ocean_fishing_status")]
    [InlineData("board_ocean_fishing")]
    public void Reading_the_schedule_and_boarding_need_no_plugin(string tool)
    {
        Assert.True(IntegrationCatalog.IsAvailable(tool, _ => false));
    }

    [Theory]
    [InlineData("go_ocean_fishing")]
    [InlineData("fish_ocean_voyages")]
    public void Fishing_a_voyage_needs_WahTools(string tool)
    {
        Assert.False(IntegrationCatalog.IsAvailable(tool, _ => false));
        Assert.True(IntegrationCatalog.IsAvailable(tool, id => id == "WahTools"));
        Assert.Contains(ToolRequirements.For(tool), r => r.PluginId == "WahTools" && r.Need == Need.Needed);
    }

    [Fact]
    public void Ocean_fishing_is_part_of_the_fishing_and_hunting_module_and_shows_without_its_plugin()
    {
        var group = PermissionCatalog.Find("wahtools")!;
        Assert.Equal("Fishing and hunting", group.Title);
        Assert.True(group.Standalone);
    }
}

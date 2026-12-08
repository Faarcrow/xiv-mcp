using System.Numerics;
using XivMcp.Maps;

namespace XivMcp.Tests;

public class GroundRetryTests
{
    // Mor Dhona, 2026-12-08: a route to Tataroga landed on the ledge above him and failed there.
    private static readonly Vector3 Tataroga = new(35.78f, 29.00f, -735.01f);
    private static readonly Vector3 OnTheLedge = new(37.70f, 33.25f, -736.33f);
    private static readonly Vector3 ByTheAetheryte = new(39.65f, 20.29f, -676.72f);

    [Fact]
    public void A_route_that_failed_on_the_ledge_above_the_npc_is_tried_again()
    {
        Assert.True(GroundRetry.Worth(OnTheLedge, Tataroga));
        // The height between them does not count.
        Assert.True(GroundRetry.Worth(Tataroga with { Y = 80 }, Tataroga));
    }

    [Fact]
    public void A_route_that_failed_far_from_the_npc_is_not()
    {
        Assert.False(GroundRetry.Worth(ByTheAetheryte, Tataroga));
        Assert.False(GroundRetry.Worth(Tataroga with { X = Tataroga.X + GroundRetry.NearTarget + 0.1f }, Tataroga));
    }

    [Fact]
    public void It_goes_back_to_where_it_came_into_the_zone_unless_it_is_there()
    {
        Assert.True(GroundRetry.GoBackFirst(OnTheLedge, ByTheAetheryte));
        Assert.False(GroundRetry.GoBackFirst(ByTheAetheryte with { X = ByTheAetheryte.X + 3 }, ByTheAetheryte));
    }

    [Fact]
    public void The_first_spot_in_each_zone_is_kept()
    {
        var entries = new ZoneEntries();
        entries.Seen(131, new Vector3(145.6f, 4f, -23.3f)); // the start, in Ul'dah
        entries.Seen(131, new Vector3(150f, 4f, -20f));
        entries.Seen(156, ByTheAetheryte); // after the teleport
        entries.Seen(156, OnTheLedge);

        Assert.Equal(new Vector3(145.6f, 4f, -23.3f), entries.Of(131));
        Assert.Equal(ByTheAetheryte, entries.Of(156));
        Assert.Null(entries.Of(140));
    }
}

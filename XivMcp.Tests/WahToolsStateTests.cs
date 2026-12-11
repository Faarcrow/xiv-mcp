using XivMcp.Fishing;

namespace XivMcp.Tests;

public class WahToolsStateTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 16, 20, 0, DateTimeKind.Utc);

    private const string Feesh = """
        { "AutoTrip": true, "Mode": 5,
          "Schedule": [
            { "DepartsUtc": "2026-12-05T18:00:00Z", "Ruby": true, "FishId": 0, "Mode": 7 },
            { "DepartsUtc": "2026-12-05T20:00:00Z", "Ruby": false, "FishId": 0, "Mode": null },
            { "DepartsUtc": "2026-12-05T14:00:00Z", "Ruby": false, "FishId": 0, "Mode": 1 } ] }
        """;

    [Fact]
    public void The_voyages_still_to_leave_are_read_with_their_mode()
    {
        var bookings = WahToolsState.Bookings(Feesh, Now);
        Assert.Equal(2, bookings.Count);
        Assert.Equal("the Ruby voyage leaving 2026-12-05 18:00 UTC (Achievement mode)", WahToolsState.Describe(bookings[0]));
        // No mode of its own: WahTools' default.
        Assert.Equal("Auto log", bookings[1].Mode);
        Assert.True(WahToolsState.RepeatsVoyages(Feesh));
        Assert.Empty(WahToolsState.Bookings("not json", Now));
    }

    [Fact]
    public void The_latest_refusal_since_the_call_gives_the_reason()
    {
        string[] log =
        [
            "2026-12-05 16:23:36.300 +00:00 [INF] [WahTools] [Feesh] WahTools.Feesh.Catch refused: already fishing for Harlequin Lancer",
            "2026-12-05 16:23:58.493 +00:00 [INF] [WahTools] [Feesh] WahTools.Feesh.Catch refused: Turali Beaded Lizard: no attuned aetheryte in Yak T'el (2 identical repeats since the last report)",
            "2026-12-05 16:23:58.500 +00:00 [INF] [Other] WahTools.Feesh.Catch refused: not WahTools",
        ];
        Assert.Equal("Turali Beaded Lizard: no attuned aetheryte in Yak T'el", WahToolsState.Refusal(log, "Catch", Now.AddMinutes(3).AddSeconds(50)));
        Assert.Null(WahToolsState.Refusal(log, "Catch", Now.AddMinutes(5)));
        Assert.Null(WahToolsState.Refusal(log, "CatchCollectable", Now));
    }
}

using XivMcp.Timers;

namespace XivMcp.Tests;

public class GameTimersTests
{
    // Saturday 2026-12-05 18:10 UTC, when the Timers window showed custom deliveries resetting at "8/12 8:00".
    private static readonly DateTime Now = new(2026, 12, 5, 18, 10, 0, DateTimeKind.Utc);

    [Fact]
    public void The_week_resets_on_tuesday_at_8_utc()
    {
        Assert.Equal(new DateTime(2026, 12, 8, 8, 0, 0), GameTimers.NextWeeklyReset(Now));
        Assert.Equal(new DateTime(2026, 12, 15, 8, 0, 0), GameTimers.NextWeeklyReset(new DateTime(2026, 12, 8, 8, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 8, 8, 0, 0), GameTimers.NextWeeklyReset(new DateTime(2026, 12, 8, 7, 59, 0)));
    }

    [Fact]
    public void A_moment_reads_as_ready_waiting_or_none()
    {
        // The map allowance the game held at 17:5x UTC: 17:24:50, so "Available Now" in the Timers window.
        var map = GameTimers.Moment("Map allowance", 1796491490, Now, "available now", "next allowance at 'at'", "unknown");
        Assert.Equal("available now", map.Status);
        Assert.Equal(new DateTime(2026, 12, 5, 17, 24, 50), map.At);
        Assert.Equal("next allowance at 'at'", GameTimers.Moment("Map allowance", 1796500000, Now, "available now", "next allowance at 'at'", "unknown").Status);
        Assert.Equal("unknown", GameTimers.Moment("Map allowance", 0, Now, "available now", "next allowance at 'at'", "unknown").Status);
    }

    [Fact]
    public void Ventures_count_the_retainers_out_and_back()
    {
        (ushort, uint)[] retainers = [(712, 1796480000), (395, 1796520000), (0, 0), (380, 1796510000)];
        var (back, out_, next) = GameTimers.Ventures(retainers, Now);
        Assert.Equal((1, 3), (back, out_));
        Assert.Equal(GameTimers.FromUnix(1796510000), next);
    }
}

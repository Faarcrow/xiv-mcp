using XivMcp.Timers;

namespace XivMcp.Tests;

public class GameResetsTests
{
    [Theory]
    [InlineData("2026-12-02T14:40:05Z", "2026-12-02T15:00:00Z")]
    [InlineData("2026-12-02T15:00:00Z", "2026-12-03T15:00:00Z")]
    [InlineData("2026-12-02T23:59:00Z", "2026-12-03T15:00:00Z")]
    [InlineData("2026-12-31T16:00:00Z", "2027-01-01T15:00:00Z")]
    public void The_next_reset_is_the_first_15_00_UTC_after(string now, string expected)
    {
        var at = DateTime.Parse(now, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var reset = DateTime.Parse(expected, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(reset, GameResets.NextDaily(at));
    }
}

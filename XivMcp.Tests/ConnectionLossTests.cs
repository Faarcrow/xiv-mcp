using XivMcp.Jobs;

namespace XivMcp.Tests;

public class ConnectionLossTests
{
    private static readonly DateTime T0 = new(2026, 12, 8, 23, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void The_game_s_code_tells_a_logout_from_a_lost_connection()
    {
        Assert.Equal(ConnectionLoss.Kind.LoggedOut, ConnectionLoss.Of(10000, deliberate: false));
        Assert.Equal(ConnectionLoss.Kind.ConnectionLost, ConnectionLoss.Of(90002, deliberate: false));
        // Switching characters or travelling to another data center logs out on purpose: nothing to pause.
        Assert.Equal(ConnectionLoss.Kind.Deliberate, ConnectionLoss.Of(10000, deliberate: true));
        Assert.Equal(ConnectionLoss.Kind.Deliberate, ConnectionLoss.Of(90002, deliberate: true));
    }

    [Fact]
    public void A_step_that_failed_just_before_the_logout_failed_because_of_it()
    {
        // 2026-12-08: the hand-in failed at 23:30:19.6 ("the mission list didn't open"), the connection was reported lost after.
        Assert.True(ConnectionLoss.FailedBecause(T0.AddSeconds(19.6), T0.AddSeconds(21)));
        Assert.True(ConnectionLoss.FailedBecause(T0, T0.AddSeconds(60)));
        Assert.False(ConnectionLoss.FailedBecause(T0, T0.AddSeconds(61)));
        Assert.False(ConnectionLoss.FailedBecause(T0.AddSeconds(5), T0));
    }

    [Fact]
    public void Only_the_same_character_resumes_a_job()
    {
        Assert.True(ConnectionLoss.ResumesAfterLogin(42, 42));
        Assert.False(ConnectionLoss.ResumesAfterLogin(42, 43));
        Assert.False(ConnectionLoss.ResumesAfterLogin(0, 0));
    }

    [Fact]
    public void The_reasons_say_what_happens_next()
    {
        Assert.Contains("resumes by itself", ConnectionLoss.Reason(ConnectionLoss.Kind.ConnectionLost, 90002, "deliver"));
        Assert.Contains("during step deliver", ConnectionLoss.Reason(ConnectionLoss.Kind.ConnectionLost, 90002, "deliver"));
        Assert.Equal("Paused: the player logged out; resume_job once they are back in.", ConnectionLoss.Reason(ConnectionLoss.Kind.LoggedOut, 10000, null));
        Assert.StartsWith("The connection to the game server was lost during this call (logout code 90002): ",
                          ConnectionLoss.DuringCall(ConnectionLoss.Kind.ConnectionLost, 90002, "x"));
    }
}

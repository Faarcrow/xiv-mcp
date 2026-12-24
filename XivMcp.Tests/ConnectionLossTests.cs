using XivMcp.Jobs;
using XivMcp.Mcp;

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
    public void Only_the_code_of_a_logout_somebody_asked_for_is_no_lost_connection()
    {
        Assert.True(ConnectionLoss.Lost(90002));
        Assert.False(ConnectionLoss.Lost(10000));
    }

    [Fact]
    public void A_step_that_failed_just_before_the_logout_failed_because_of_it()
    {
        // 2026-12-08: the hand-in failed at 23:30:19.6 ("the mission list didn't open"), the connection was reported lost after.
        var noAnswer = FailureCauses.Classify("The Grand Company mission list didn't open.");
        Assert.Equal(FailureCause.NoAnswer, noAnswer);
        Assert.True(ConnectionLoss.FailedBecause(T0.AddSeconds(19.6), T0.AddSeconds(21), noAnswer));
        Assert.True(ConnectionLoss.FailedBecause(T0, T0.AddSeconds(60), noAnswer));
        Assert.False(ConnectionLoss.FailedBecause(T0, T0.AddSeconds(61), noAnswer));
        Assert.False(ConnectionLoss.FailedBecause(T0.AddSeconds(5), T0, noAnswer));
    }

    [Fact]
    public void A_step_that_failed_for_its_own_reason_stays_failed()
    {
        // 2026-12-11: the bell step failed 16 s before a real disconnect, because no summoning bell was near.
        var precondition = FailureCauses.Classify("The retainer list is not open and no summoning bell is nearby: navigate_to summoning_bell first.");
        Assert.Equal(FailureCause.Precondition, precondition);
        Assert.False(ConnectionLoss.FailedBecause(T0.AddSeconds(12), T0.AddSeconds(28), precondition));
        Assert.False(ConnectionLoss.FailedBecause(T0.AddSeconds(12), T0.AddSeconds(28), FailureCause.Unknown));
        Assert.False(ConnectionLoss.FailedBecause(T0.AddSeconds(12), T0.AddSeconds(28), FailureCause.Declined));
        // An exception the tool didn't expect, with the game going away under it, counts as the connection's.
        Assert.True(ConnectionLoss.FailedBecause(T0.AddSeconds(12), T0.AddSeconds(28), FailureCause.Internal));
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
        Assert.Contains("log_back_in", ConnectionLoss.Reason(ConnectionLoss.Kind.ConnectionLost, 90002, "deliver"));
        Assert.Contains("during step deliver", ConnectionLoss.Reason(ConnectionLoss.Kind.ConnectionLost, 90002, "deliver"));
        Assert.Equal("Paused: the player logged out; resume_job once they are back in.", ConnectionLoss.Reason(ConnectionLoss.Kind.LoggedOut, 10000, null));
        // The overlay's words are told from the reason's text.
        Assert.Equal("Paused: connection lost, goes on when you log back in", JobWords.Paused(ConnectionLoss.Reason(ConnectionLoss.Kind.ConnectionLost, 90002, "deliver")));
        Assert.Equal("Paused: connection lost, then another character", JobWords.Paused(ConnectionLoss.OtherCharacter(null)));
        Assert.Equal("Paused: you logged out", JobWords.Paused(ConnectionLoss.Reason(ConnectionLoss.Kind.LoggedOut, 10000, "gather")));
        Assert.StartsWith("The connection to the game server was lost during this call (logout code 90002): ",
                          ConnectionLoss.DuringCall(ConnectionLoss.Kind.ConnectionLost, 90002, "x"));
    }
}

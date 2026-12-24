using System;

namespace XivMcp.Jobs;

/// <summary>
/// What a logout means for the jobs. The game reports a code with every logout (LogoutCallbackInterface.LogoutParams): 10000 for a
/// logout the player asked for, an error for a lost connection (90002), which sends the game back to the title screen. A job a lost
/// connection paused goes on by itself only when the player logs back into the same character; every other case (a logout the
/// player asked for, another character next, a game restart) leaves it paused until someone resumes it. Logouts XIV MCP makes itself
/// (switching characters, data center travel) don't count.
/// </summary>
public static class ConnectionLoss
{
    /// <summary>The game's code for a logout the player asked for.</summary>
    public const int NormalLogout = 10000;

    /// <summary>
    /// A step that failed this long before a lost connection, of a cause a lost connection explains (the game stopped answering: a window
    /// didn't open), failed because of it: the game stops answering before it reports the lost connection.
    /// </summary>
    public static readonly TimeSpan FailedJustBefore = TimeSpan.FromSeconds(60);

    /// <summary>How long after the character is back in the world before a paused job goes on (plugins load their data first).</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    public enum Kind { Deliberate, LoggedOut, ConnectionLost }

    /// <summary>Whether the connection was lost, from the game's code alone (XIV MCP's own logout can lose it too).</summary>
    public static bool Lost(int code) => code != NormalLogout;

    /// <summary>The kind of a logout from the game's code, and whether XIV MCP itself was logging out.</summary>
    public static Kind Of(int code, bool deliberate) =>
        deliberate ? Kind.Deliberate : Lost(code) ? Kind.ConnectionLost : Kind.LoggedOut;

    /// <summary>
    /// Whether a step that failed at <paramref name="failedAt"/> with <paramref name="cause"/> failed because of a lost connection at
    /// <paramref name="logoutAt"/>: shortly before, and a failure the game not answering explains. A step that failed for its own
    /// reason (no summoning bell nearby, 16 s before a disconnect on 2026-12-11) stays failed.
    /// </summary>
    public static bool FailedBecause(DateTime failedAt, DateTime logoutAt, XivMcp.Mcp.FailureCause cause) =>
        failedAt <= logoutAt && logoutAt - failedAt <= FailedJustBefore && XivMcp.Mcp.FailureCauses.LostConnectionExplains(cause);

    /// <summary>The paused job's reason, for the assistant (<see cref="JobWords.Paused"/> words it for the player).</summary>
    public static string Reason(Kind kind, int code, string? step) => kind == Kind.ConnectionLost
        ? $"Paused: the connection to the game server was lost (logout code {code}){During(step)}. It resumes by itself once the " +
          "same character is logged in again, which log_back_in does; otherwise resume_job."
        : $"Paused: the player logged out{During(step)}; resume_job once they are back in.";

    /// <summary>The reason once the player logged in as someone else after a lost connection: the job waits for a resume.</summary>
    public static string OtherCharacter(string? character) =>
        $"Paused: the connection to the game server was lost, and the player logged in as {character ?? "another character"} next; " +
        "resume_job once the job's character is back in.";

    /// <summary>Whether a job paused by a lost connection goes on after this login: the same character, and known.</summary>
    public static bool ResumesAfterLogin(ulong lostAs, ulong loggedInAs) => lostAs != 0 && lostAs == loggedInAs;

    /// <summary>A direct call's error when the game logged out while it ran.</summary>
    public static string DuringCall(Kind kind, int code, string error) =>
        (kind == Kind.ConnectionLost ? $"The connection to the game server was lost during this call (logout code {code}): "
                                     : "The player logged out during this call: ") + error;

    private static string During(string? step) => step is null ? "" : $" during step {step}";
}

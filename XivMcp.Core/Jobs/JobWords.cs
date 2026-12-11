using System;

namespace XivMcp.Jobs;

/// <summary>
/// A job's state in the player's words, the same on the overlay and in the Jobs tab. The job tools keep their own words (queued,
/// pending…) and a job's reason is written for the assistant ("resume_job to continue"): these are what the player reads instead.
/// </summary>
public static class JobWords
{
    public const string Queued = "Waiting for its turn";
    public const string Pending = "Stopped, waiting for your assistant";
    public const string Told = "Your assistant has been told.";
    public const string NotTold = "Your assistant hasn't been told yet.";

    /// <summary>Who or what paused a job, from the reason the job keeps (written for the assistant by the code that paused it).</summary>
    public static string Paused(string? reason) => reason switch
    {
        null => "Paused",
        _ when Has(reason, "from the overlay") || Has(reason, "in game") => "Paused by you",
        _ when Has(reason, "You stopped Questionable") => "Paused: you stopped Questionable",
        _ when Has(reason, "stop_questing") => "Paused when Questionable was stopped",
        _ when Has(reason, "by the agent") => "Paused by your assistant",
        _ when Has(reason, "by a plugin") => "Paused by a plugin",
        _ when Has(reason, "plugin was reloaded") => "Paused when XIV MCP was reloaded",
        _ when Has(reason, "plugin was unloaded") => "Paused when XIV MCP stopped",
        _ when Has(reason, "logged in as") => "Paused: connection lost, then another character",
        _ when Has(reason, "connection to the game server was lost") => "Paused: connection lost, goes on when you log back in",
        _ when Has(reason, "player logged out") => "Paused: you logged out",
        _ => "Paused",
    };

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
}

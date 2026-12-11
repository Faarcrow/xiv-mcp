using System;

namespace XivMcp.Jobs;

/// <summary>
/// Which failed job steps are worth running again by themselves: failures that only mean the game was briefly busy (a zone
/// still loading after travel, the market board not answering, a short logout during world travel, a cast such as a teleport
/// still running when the next step wants to change gear). Everything else stops the
/// job for the agent, like before.
/// </summary>
public static class StepRetry
{
    /// <summary>Automatic retries per step (on top of the first attempt).</summary>
    public const int MaxAutoRetries = 2;

    /// <summary>How long to wait before an automatic retry.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    private static readonly string[] PassingStates =
    [
        "BetweenAreas",
        "loading a zone",
        "did not send the listings",
        "The market board did not open",
        // Universalis answers 502 now and then for a moment; its own retries didn't get through.
        "Universalis did not answer",
        "Can't log out in combat",
        "No character is currently logged in",
        "Can't change gear right now",
        "The character is casting",
        "character state: Casting",
        // A meld right after a crafting list: the crafting window is still closing.
        "Can't meld right now",
        "Artisan's solver hung",
        // A gearset switch right after a fight: the game equips the set but changes the job only once combat is over.
        "but the job did not change",
        // Questionable often gives up right after a teleport or a craft and goes on fine when started again; a real stop
        // (a duty, a level) still parks the job once the retries are used up.
        "Questionable stopped on its own",
    ];

    /// <param name="attempts">How many times the step ran so far, the failed run included.</param>
    public static bool ShouldRetry(string error, int attempts)
    {
        if (attempts > MaxAutoRetries) return false;
        // A purchase step that already bought part of its list says so first, and a listing step what it listed: running it again as it
        // was would buy or list that part again.
        if (error.StartsWith("Bought ", StringComparison.Ordinal) || error.StartsWith("Listed ", StringComparison.Ordinal)) return false;
        foreach (var s in PassingStates)
            if (error.Contains(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

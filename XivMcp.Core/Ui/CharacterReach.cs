using System.Collections.Generic;

namespace XivMcp.Ui;

/// <summary>
/// What state a tool needs the character in before it acts. A tool declares it; the job runner gets the character there before each
/// step instead of each tool checking (or not) on its own.
/// </summary>
public enum CharacterNeed
{
    /// <summary>No need: the tool works with whatever is open (a window the step before opened, a shop the player opened), or reads.</summary>
    Any,

    /// <summary>Nothing holds the character: no conversation, menu, shop or summoning bell, no zone loading, no fight, no cutscene.</summary>
    Free,

    /// <summary>At a summoning bell: the retainer list open, or a bell within reach the tool uses itself.</summary>
    AtBell,

    /// <summary>
    /// Free, and off the mount: the game refuses crafting while mounted ("Unable to execute command while mounted."; Artisan retries that
    /// every 4 s for ever, seen 2026-12-08 and 2026-12-11).
    /// </summary>
    OnFoot,

    /// <summary>No character in game: the tool works at the title screen and brings one in.</summary>
    NotInGame,
}

/// <summary>
/// What holds the character now, as the plugin reads it. <paramref name="AtBell"/>: the retainer list or a retainer is open.
/// <paramref name="Held"/>: another conversation, menu or shop holds the character (a condition flag); <paramref name="HeldBy"/> names
/// it. <paramref name="SystemMenu"/>: the system menu is open (an Escape with nothing to close opens it). <paramref name="BellInReach"/>:
/// a summoning bell within reach to use. <paramref name="CanTravel"/>: the player lets XIV MCP move the character ('Game &amp;
/// navigation'). <paramref name="Mounted"/>: on a mount (flying too).
/// </summary>
public sealed record CharacterSituation(
    bool Loading = false, bool InCombat = false, bool Cutscene = false, bool AtBell = false, bool Held = false, string? HeldBy = null,
    bool SystemMenu = false, bool BellInReach = false, bool CanTravel = false, bool Mounted = false);

public enum ReachStep
{
    /// <summary>The character is where the tool needs it.</summary>
    Done,

    /// <summary>Something passes by itself (a zone loading, a fight, a cutscene): look again in a moment.</summary>
    Wait,

    /// <summary>Leave the summoning bell (the retainer navigator: asks first when a retainer still holds what it sold).</summary>
    LeaveBell,

    /// <summary>Get out of the conversation, menu or shop that holds the character (recovery).</summary>
    Free,

    /// <summary>Go to the nearest summoning bell.</summary>
    GoToBell,

    /// <summary>Get off the mount (the game's Dismount; while flying it lands first).</summary>
    Dismount,

    /// <summary>It can't get there: the reason says why and what the player or assistant can do.</summary>
    Fail,
}

public sealed record ReachAction(ReachStep Step, string? Reason = null);

/// <summary>
/// The next move to get the character into the state a tool needs (<see cref="CharacterNeed"/>), one decision per look; the plugin acts
/// and looks again. A move that was already made <see cref="MaxTries"/> times without the state changing fails, saying what still holds.
/// </summary>
public static class CharacterReach
{
    public const int MaxTries = 2;

    /// <param name="tries">How often each move was made already in this attempt to reach the need.</param>
    public static ReachAction Next(CharacterSituation s, CharacterNeed need, IReadOnlyDictionary<ReachStep, int>? tries = null)
    {
        int Tried(ReachStep step) => tries is not null && tries.TryGetValue(step, out var n) ? n : 0;
        ReachAction Try(ReachStep step, string what) =>
            Tried(step) < MaxTries ? new(step, what) : new(ReachStep.Fail, $"The character is still {what} after trying {MaxTries} times.");

        if (need == CharacterNeed.NotInGame) return new(ReachStep.Done);
        // A zone loading passes; every other tool that acts waits for it.
        if (s.Loading) return new(ReachStep.Wait, "loading a zone");
        if (need == CharacterNeed.Any) return new(ReachStep.Done);
        if (s.InCombat) return new(ReachStep.Wait, "in combat");
        if (s.Cutscene) return new(ReachStep.Wait, "watching a cutscene");

        if (need is CharacterNeed.Free or CharacterNeed.OnFoot)
        {
            if (s.AtBell) return Try(ReachStep.LeaveBell, "at the summoning bell");
            if (s.Held || s.SystemMenu) return Try(ReachStep.Free, s.Held ? $"held ({s.HeldBy ?? "a conversation or menu"})" : "in the system menu");
            if (need == CharacterNeed.OnFoot && s.Mounted) return Try(ReachStep.Dismount, "mounted");
            return new(ReachStep.Done);
        }

        // At the bell: a retainer window open there, or a bell within reach the tool uses itself.
        if (s.AtBell) return new(ReachStep.Done);
        if (s.Held || s.SystemMenu) return Try(ReachStep.Free, s.Held ? $"held ({s.HeldBy ?? "a conversation or menu"})" : "in the system menu");
        if (s.BellInReach) return new(ReachStep.Done);
        if (!s.CanTravel)
            return new(ReachStep.Fail, "No summoning bell is within reach, and 'Game & navigation' is off in /xivmcp, so XIV MCP can't go to one: " +
                                       "the player walks to a bell, or turns that module on.");
        return Try(ReachStep.GoToBell, "away from a summoning bell");
    }
}

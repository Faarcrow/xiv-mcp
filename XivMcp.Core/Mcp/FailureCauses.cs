using System;
using System.Text.RegularExpressions;

namespace XivMcp.Mcp;

/// <summary>
/// The cause of a failed call: the one the tool gave (<see cref="ToolException.Cause"/>), else recognised from its message. Most of the
/// plugin's errors are plain messages, so the common shapes are read here, in one place, instead of at every throw.
/// </summary>
public static partial class FailureCauses
{
    public static FailureCause Of(ToolException ex) => ex.Cause != FailureCause.Unknown ? ex.Cause : Classify(ex.Message);

    /// <summary>The cause a message says, or <see cref="FailureCause.Unknown"/>.</summary>
    public static FailureCause Classify(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return FailureCause.Unknown;
        if (Declined().IsMatch(message)) return FailureCause.Declined;
        if (NoAnswer().IsMatch(message)) return FailureCause.NoAnswer;
        if (Precondition().IsMatch(message)) return FailureCause.Precondition;
        return FailureCause.Unknown;
    }

    /// <summary>Whether a step that failed like this, shortly before a lost connection, failed because of it: the game stops answering first.</summary>
    public static bool LostConnectionExplains(FailureCause cause) => cause is FailureCause.NoAnswer or FailureCause.Internal;

    /// <summary>The cause as job steps keep and report it ("no_answer").</summary>
    public static string Code(FailureCause cause) => cause switch
    {
        FailureCause.Precondition => "precondition",
        FailureCause.GameRefused => "game_refused",
        FailureCause.NoAnswer => "no_answer",
        FailureCause.Missing => "missing",
        FailureCause.Declined => "declined",
        FailureCause.Internal => "internal",
        _ => "unknown",
    };

    public static FailureCause FromCode(string? code) => code switch
    {
        "precondition" => FailureCause.Precondition,
        "game_refused" => FailureCause.GameRefused,
        "no_answer" => FailureCause.NoAnswer,
        "missing" => FailureCause.Missing,
        "declined" => FailureCause.Declined,
        "internal" => FailureCause.Internal,
        _ => FailureCause.Unknown,
    };

    // The approval window's own words (ApprovalPrompt.Refusal).
    [GeneratedRegex(@"^(The player (declined in game|clicked .+ in game;|closed the approval window)|No answer in game within|XIV MCP stopped \(reloaded or closed\) before the player answered)",
                    RegexOptions.CultureInvariant)]
    private static partial Regex Declined();

    // A window or list that didn't come, a wait that ran out, the character gone from the world.
    [GeneratedRegex(@"\b(did not|didn't|never) (open|answer|load|appear|send|come up|arrive)|\btimed? ?out\b|\bno answer\b|\bdid not respond\b|" +
                    @"\bNo character is (currently )?logged in\b|\bBetweenAreas\b|\bloading a zone\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoAnswer();

    // What has to be true first: "navigate_to summoning_bell first", "pause_job first", "is not in your bags", "turned off in /xivmcp".
    [GeneratedRegex(@"\bfirst\b[.:]|\b\w+ first\.?$|\b[a-z]+_[a-z_]+ first\b|\bis not open\b|\bisn't open\b|\bnot in your bags\b|\bturned off\b|\bis not unlocked\b|\bisn't unlocked\b|" +
                    @"\bnot nearby\b|\bno summoning bell is nearby\b|\bwalk within\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Precondition();
}

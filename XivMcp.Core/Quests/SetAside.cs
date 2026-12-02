using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Quests;

/// <summary>
/// Quests Questionable 16 set aside: at a duty step that AutoDuty won't run, it moves on to its other quests and leaves that one until
/// the player has done the duty (its "Set aside quests that wait on a duty" setting, on by default). It tells no plugin which quests,
/// so a run sees it from the outside: Questionable was at a Duty step of the quest (its StepChanged, then GetCurrentStepData), and is
/// no longer on the quest while the quest is still at that sequence. A duty it does run keeps the quest current until the sequence
/// moves on. Questionable keeps its list until the character logs out, so one watch runs for the plugin's lifetime and is cleared
/// then. Framework thread (the step comes from Questionable's framework update).
/// </summary>
public sealed class SetAsideWatch
{
    public const string DutyStep = "Duty";

    private readonly Dictionary<string, (byte Sequence, string? Comment)> atDuty = [];

    /// <summary>Questionable's step changed: the quest and sequence it is on now, and the new step's interaction type and comment.</summary>
    public void Step(string quest, byte sequence, string? interactionType, string? comment)
    {
        if (interactionType == DutyStep) atDuty[quest] = (sequence, comment);
        else atDuty.Remove(quest);
    }

    /// <summary>
    /// Whether Questionable set the quest aside: it was at a duty step of the quest's current sequence, and is not on the quest now.
    /// </summary>
    /// <param name="sequenceNow">The quest's sequence in the game's journal now.</param>
    /// <param name="questionableOn">The quest Questionable is on now (none when it stopped).</param>
    public bool IsSetAside(string quest, byte sequenceNow, string? questionableOn) =>
        questionableOn != quest && atDuty.TryGetValue(quest, out var duty) && duty.Sequence == sequenceNow;

    /// <summary>Forgets every quest, as Questionable empties its list when the character logs out.</summary>
    public void Clear() => atDuty.Clear();

    /// <summary>The duty step's comment in Questionable's path, when it has one.</summary>
    public string? Comment(string quest) => atDuty.TryGetValue(quest, out var duty) ? duty.Comment : null;

    /// <summary>What to tell the player about quests set aside: each with its duty, and what to do.</summary>
    /// <param name="quests">Each set-aside quest's name and its duty (its name from the game data, or the step's comment; null when unknown).</param>
    public static string Message(IReadOnlyList<(string Quest, string? Duty)> quests)
    {
        var each = quests.Select(q => q.Duty is { Length: > 0 } duty ? $"{q.Quest} (the duty: {duty})" : q.Quest).ToList();
        var list = each.Count == 1 ? each[0] : string.Join(", ", each.Take(each.Count - 1)) + " and " + each[^1];
        return $"Questionable set {list} aside: {(quests.Count == 1 ? "its next step is a duty" : "their next steps are duties")} that AutoDuty " +
               "does not run, so Questionable went on without " + (quests.Count == 1 ? "it" : "them") + ". Run the duty yourself (or have " +
               "AutoDuty run it), then start again.";
    }
}

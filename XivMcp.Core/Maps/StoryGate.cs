using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Maps;

/// <summary>A quest that has to be in the journal at <paramref name="Sequence"/> or a later step (255: ready to turn in).</summary>
public readonly record struct QuestAtStep(uint Quest, byte Sequence);

/// <summary>
/// One step of a story (the Story sheet's StoryDefine): the place <paramref name="Sequence"/> the story reaches once its conditions
/// hold. <paramref name="Completed"/> quests done and <paramref name="Accepted"/> quests in the journal, each part with its operator
/// (<see cref="StoryGate.All"/> or <see cref="StoryGate.Any"/>); an empty part holds. Quests are Quest sheet rows (65536 and up).
/// </summary>
public sealed record StoryStep(ushort Sequence, IReadOnlyList<uint> Completed, byte CompletedOperator, IReadOnlyList<QuestAtStep> Accepted, byte AcceptedOperator);

/// <summary>Where in a story an NPC stands: from <paramref name="Begin"/> up to, not including, <paramref name="End"/>.</summary>
public readonly record struct StoryRange(ushort Begin, ushort End);

/// <summary>One story an NPC belongs to: the story's steps (as <see cref="StoryGate.Usable"/> keeps them) and the NPC's ranges in it.</summary>
public sealed record StoryPart(IReadOnlyList<StoryStep> Steps, IReadOnlyList<StoryRange> Ranges);

/// <summary>The player's quests, as a story asks about them.</summary>
public interface IQuestProgress
{
    bool IsComplete(uint quest);

    /// <summary>The step the quest is on in the journal; 0 when it is not accepted.</summary>
    byte Sequence(uint quest);
}

/// <summary>Quests read at one moment, for deciding away from the game's own thread.</summary>
public sealed record QuestSnapshot(IReadOnlySet<uint> Completed, IReadOnlyDictionary<uint, byte> Sequences) : IQuestProgress
{
    public bool IsComplete(uint quest) => Completed.Contains(quest);

    public byte Sequence(uint quest) => Sequences.GetValueOrDefault(quest);
}

/// <summary>
/// Whether the story has put an NPC up for the player, as the game decides it (read from the client, 2026.11.25). An NPC with a story
/// handler (its own ENpcBase row lists a Story row) is shown while the player's place in that story falls in one of its ranges; outside
/// them it still stands in the world, but cannot be targeted. The place is the highest step whose conditions hold. With several stories,
/// one is enough. New Game+ chapters change how quests count; they are not followed here.
/// </summary>
public static class StoryGate
{
    /// <summary>Step operators: every listed quest, or any of them.</summary>
    public const byte All = 1, Any = 2;

    /// <summary>
    /// The steps the game uses, in order: those that name a quest, each placed above the one before (a step that does not is passed over).
    /// </summary>
    public static List<StoryStep> Usable(IEnumerable<StoryStep> steps)
    {
        var kept = new List<StoryStep>();
        foreach (var step in steps)
        {
            if (step.Completed.Count == 0 && step.Accepted.Count == 0) continue;
            if (kept.Count > 0 && step.Sequence <= kept[^1].Sequence) continue;
            kept.Add(step);
        }
        return kept;
    }

    /// <summary>Whether a step's conditions hold: both parts, each by its operator (another operator never holds).</summary>
    public static bool Holds(StoryStep step, IQuestProgress quests) =>
        Part(step.Completed, step.CompletedOperator, quests.IsComplete) &&
        Part(step.Accepted, step.AcceptedOperator, a => quests.Sequence(a.Quest) is var on && on != 0 && on >= a.Sequence);

    private static bool Part<T>(IReadOnlyList<T> listed, byte op, Func<T, bool> met) =>
        listed.Count == 0 || op switch { All => listed.All(met), Any => listed.Any(met), _ => false };

    /// <summary>The player's place in a story: the highest step whose conditions hold, 0 when none does.</summary>
    public static ushort Place(IReadOnlyList<StoryStep> steps, IQuestProgress quests)
    {
        for (var i = steps.Count - 1; i >= 0; i--)
            if (Holds(steps[i], quests)) return steps[i].Sequence;
        return 0;
    }

    /// <summary>Whether the NPC is shown: it belongs to no story, or one of its stories has the player inside one of its ranges.</summary>
    public static bool Live(IReadOnlyList<StoryPart> parts, IQuestProgress quests) =>
        parts.Count == 0 || parts.Any(p => InRange(Place(p.Steps, quests), p.Ranges));

    public static bool InRange(ushort place, IEnumerable<StoryRange> ranges) => ranges.Any(r => r.Begin <= place && place < r.End);

    /// <summary>
    /// Why the NPC is not there, said after its name ("is there only after you finish "Endwalker""): the step that puts it up next,
    /// or that it has left. Null when it is there.
    /// </summary>
    public static string? Why(IReadOnlyList<StoryPart> parts, IQuestProgress quests, Func<uint, string> questName)
    {
        if (Live(parts, quests)) return null;
        var opening = parts.Select(p => Opening(p, Place(p.Steps, quests))).Where(s => s is not null).MinBy(s => s!.Sequence);
        return opening is null ? "is no longer there at this point of your story" : $"is there only {Condition(opening, questName)}";
    }

    /// <summary>
    /// The step that puts the NPC up next after <paramref name="place"/>: the first step inside the nearest range above it that has one;
    /// null when none does.
    /// </summary>
    public static StoryStep? Opening(StoryPart part, ushort place) =>
        part.Ranges.Where(r => r.Begin > place && r.Begin < r.End).OrderBy(r => r.Begin)
            .Select(r => part.Steps.FirstOrDefault(s => s.Sequence >= r.Begin && s.Sequence < r.End))
            .FirstOrDefault(s => s is not null);

    /// <summary>"after you finish "A"", "while you are on "B"", or both.</summary>
    public static string Condition(StoryStep step, Func<uint, string> questName)
    {
        var parts = new List<string>();
        if (step.Completed.Count > 0)
            parts.Add($"after you finish {Join(step.Completed.Select(q => $"\"{questName(q)}\"").ToList(), step.CompletedOperator)}");
        if (step.Accepted.Count > 0)
            parts.Add(step.Accepted.Count == 1
                ? $"while {OnQuest(step.Accepted[0], questName)}"
                : $"while {Join(step.Accepted.Select(a => OnQuest(a, questName)).ToList(), step.AcceptedOperator)}");
        return string.Join(" and ", parts);
    }

    private static string OnQuest(QuestAtStep a, Func<uint, string> questName) => a.Sequence switch
    {
        255 => $"\"{questName(a.Quest)}\" is ready to turn in",
        <= 1 => $"you are on \"{questName(a.Quest)}\"",
        _ => $"you are on \"{questName(a.Quest)}\" (from its step {a.Sequence})",
    };

    private static string Join(IReadOnlyList<string> names, byte op) =>
        names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} {(op == All ? "and" : "or")} {names[^1]}";
}

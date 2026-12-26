using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XivMcp.Quests;

/// <summary>How a quest's list of quests combines (the Quest sheet's PreviousQuestJoin and QuestLockJoin).</summary>
public enum QuestJoin : byte { None = 0, All = 1, Any = 2 }

/// <summary>What XIV MCP needs to know of a quest from the game's Quest sheet. <see cref="Id"/> is the sheet row (65536 and up).</summary>
public sealed record QuestInfo(uint Id, string Name)
{
    /// <summary>The quests to complete first, and whether all of them or one is needed.</summary>
    public IReadOnlyList<uint> Previous { get; init; } = [];
    public QuestJoin PreviousJoin { get; init; } = QuestJoin.All;

    /// <summary>Quests that shut this one out once completed (such as the other Grand Companies' quests).</summary>
    public IReadOnlyList<uint> Locks { get; init; } = [];
    public QuestJoin LockJoin { get; init; } = QuestJoin.Any;

    public int Level { get; init; }
    public bool MainScenario { get; init; }

    /// <summary>The allied society (beast tribe) the quest belongs to, 0 for none, and the rank it is for.</summary>
    public byte Society { get; init; }
    public byte SocietyRank { get; init; }

    /// <summary>A quest that can be done again (allied society dailies).</summary>
    public bool Repeatable { get; init; }

    /// <summary>Its kind, as the game's journal sorts it; null for levequests and quests the journal does not list.</summary>
    public QuestKind? Kind { get; init; }

    /// <summary>The NPC who gives it (an ENpcResident row) and the Level row of where they stand; 0 when not known.</summary>
    public uint Issuer { get; init; }
    public uint IssuerLevel { get; init; }

    /// <summary>The id Questionable uses: the quest number without the sheet's offset.</summary>
    public string QuestionableId => (Id & 0xFFFF).ToString();
}

/// <summary>The quests to do, in order, and why some cannot be done.</summary>
public sealed record QuestPlan(IReadOnlyList<QuestInfo> Quests, IReadOnlyList<string> Problems);

/// <summary>A quest and everything it needs first.</summary>
public static class QuestChain
{
    /// <summary>
    /// The quests that are not complete yet, prerequisites before the quests that need them, the target last. Where one of several
    /// quests is enough, a <paramref name="preferred"/> one is picked (such as one Questionable knows), else the first.
    /// </summary>
    public static QuestPlan Plan(uint target, Func<uint, QuestInfo?> find, Func<uint, bool> isComplete, Func<uint, bool>? preferred = null) =>
        Plan([target], find, isComplete, preferred);

    /// <summary>
    /// Several quests in the order given, each with the quests it needs first in front of it, every quest once: a prerequisite shared
    /// by two comes before the first that needs it. Complete quests are left out.
    /// </summary>
    public static QuestPlan Plan(IEnumerable<uint> targets, Func<uint, QuestInfo?> find, Func<uint, bool> isComplete, Func<uint, bool>? preferred = null)
    {
        var order = new List<QuestInfo>();
        var problems = new List<string>();
        var seen = new HashSet<uint>();

        void Visit(uint id)
        {
            if (id == 0 || !seen.Add(id) || isComplete(id)) return;
            if (find(id) is not { } quest)
            {
                problems.Add($"Quest {id} is not in the game data.");
                return;
            }

            var locks = quest.Locks.Where(l => l != 0).ToList();
            var locked = locks.Count > 0 && (quest.LockJoin == QuestJoin.All ? locks.All(isComplete) : locks.Any(isComplete));
            if (locked)
                problems.Add($"{quest.Name} can no longer be done: {string.Join(" and ", locks.Where(isComplete).Select(l => find(l)?.Name ?? l.ToString()))} was completed instead.");

            var previous = quest.Previous.Where(p => p != 0).ToList();
            if (quest.PreviousJoin == QuestJoin.Any && previous.Count > 1)
            {
                if (!previous.Any(isComplete))
                    Visit(previous.FirstOrDefault(q => preferred?.Invoke(q) == true) is var pick and not 0 ? pick : previous[0]);
            }
            else
            {
                foreach (var p in previous) Visit(p);
            }

            order.Add(quest);
        }

        foreach (var target in targets) Visit(target);
        return new QuestPlan(order, problems);
    }
}

/// <summary>Questionable's priority list as it exports and imports it: "qst:priority:" and the ids, separated by ';', in base64.</summary>
public static class QuestionablePriority
{
    private const string Prefix = "qst:priority:";
    private const string LegacyPrefix = "qst:v1:";

    public static string Encode(IEnumerable<string> ids) => Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join(';', ids)));

    public static IReadOnlyList<string> Decode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var body = text.StartsWith(Prefix, StringComparison.Ordinal) ? text[Prefix.Length..]
                 : text.StartsWith(LegacyPrefix, StringComparison.Ordinal) ? text[LegacyPrefix.Length..]
                 : null;
        if (string.IsNullOrEmpty(body)) return [];
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(body)).Split(';', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (FormatException)
        {
            return [];
        }
    }
}

/// <summary>Picking one quest out of a list by what the player calls it.</summary>
public static class QuestMatch
{
    /// <summary>
    /// The accepted quest meant by a name or id (the sheet row, or the quest number): an exact name first, else the one name that
    /// contains the text. Throws <see cref="ArgumentException"/> with what to say when none or several fit.
    /// </summary>
    public static QuestInfo Accepted(string query, IReadOnlyList<QuestInfo> accepted)
    {
        query = query.Trim();
        if (uint.TryParse(query, out var id))
            return accepted.FirstOrDefault(q => q.Id == id || (q.Id & 0xFFFF) == id && id < 65536)
                   ?? throw new ArgumentException($"Quest {id} is not in your journal.");
        if (accepted.FirstOrDefault(q => q.Name.Equals(query, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        var partial = accepted.Where(q => q.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        return partial.Count switch
        {
            1 => partial[0],
            0 => throw new ArgumentException($"'{query}' is not in your journal."),
            _ => throw new ArgumentException($"'{query}' fits several quests in your journal: {string.Join(", ", partial.Select(q => q.Name))}."),
        };
    }
}

/// <summary>
/// Notices when automation stopped making progress: the character stood in the same spot, not busy (talking, fighting, a
/// cutscene, a zone change), for longer than the limit. After reporting a stall it starts counting again; <see cref="StillStalled"/>
/// stays true until the character moves away from where it stalled or gets busy.
/// </summary>
public sealed class StallWatch(TimeSpan limit, float distance = 2f)
{
    private System.Numerics.Vector3? anchor;
    private System.Numerics.Vector3? stalledAt;
    private DateTime since;

    /// <summary>A stall was reported and the character hasn't moved or been busy since.</summary>
    public bool StillStalled => stalledAt is not null;

    public bool Stalled(DateTime now, System.Numerics.Vector3 position, bool busy)
    {
        if (busy || stalledAt is { } s && System.Numerics.Vector3.Distance(s, position) > distance) stalledAt = null;
        if (busy || anchor is not { } a || System.Numerics.Vector3.Distance(a, position) > distance)
        {
            anchor = position;
            since = now;
            return false;
        }
        if (now - since <= limit) return false;
        anchor = null;
        stalledAt = position;
        return true;
    }
}

/// <summary>
/// XIV MCP drives Questionable 16.1 and newer, the first that moves with MappingTheRealm 2 alone, through the IPC calls 16 added (stop
/// kind, step data, skip, stop flag, settings profiles, accept-only, Do dailies' preview and result).
/// </summary>
public static class QuestionableVersion
{
    public static Version Required { get; } = new(16, 1, 0, 0);

    /// <summary>Whether the loaded version ("16.1.0.1") is one XIV MCP drives.</summary>
    public static bool Supported(string? version) =>
        Version.TryParse(version, out var v) && new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0)) >= Required;
}

public enum QuestionableStopAction { Wait, Pause, Fail }

/// <summary>
/// What a run does once Questionable stopped while the run's quests are not done, from the stop kind it reports (its IPC's
/// GetStopKind): "PlayerStopped" when the player stopped it (Esc, its Stop button, moving the character) pauses the run; any other
/// stop ("Finished" short of the run's quests, a problem such as "Stuck", or "") fails it with Questionable's reason. It waits until
/// Questionable has been stopped for a few looks in a row with the character free first: a stop as the run's last quest completes is
/// seen as done in the meantime, and the player may be finishing something.
/// </summary>
public sealed class QuestionableStop(int looks = 3)
{
    public const string PlayerStopped = "PlayerStopped";
    private int stopped;

    public QuestionableStopAction Next(bool running, bool busy, string? kind)
    {
        if (running || busy)
        {
            stopped = 0;
            return QuestionableStopAction.Wait;
        }
        if (++stopped < looks) return QuestionableStopAction.Wait;
        stopped = 0;
        return kind == PlayerStopped ? QuestionableStopAction.Pause : QuestionableStopAction.Fail;
    }
}

/// <summary>Steps Questionable leaves to the player.</summary>
public static class QuestionableWait
{
    /// <summary>
    /// Whether the player has to do the current step: Questionable says it waits for them (its IPC's IsWaitingOnPlayer, at a step to
    /// do by hand), or it stands still at a duty or a quest battle, which it leaves to the player when it can't run them itself (or
    /// have AutoDuty or Boss Mod run them).
    /// </summary>
    /// <param name="interactionType">The current step's interaction type (its IPC's GetCurrentStepData).</param>
    /// <param name="stalled">The character stood still, not busy, for the run's stall limit.</param>
    public static bool ForPlayer(bool waitingOnPlayer, string? interactionType, bool stalled) =>
        waitingOnPlayer || stalled && interactionType is "Duty" or "SinglePlayerDuty";
}

/// <summary>When a quest of a run counts as done.</summary>
public static class QuestDone
{
    /// <summary>
    /// Done means turned in: out of the journal, and completed (a daily: completed today; an earlier day's completion does not
    /// count). Only the game's own quest state decides (QuestManager), never a cache of it.
    /// </summary>
    public static bool Finished(bool repeatable, bool complete, bool completedToday, bool accepted) =>
        !accepted && (repeatable ? completedToday : complete);
}

/// <summary>
/// Trusts a reading of the game only once it was the same several times in a row, so one odd frame (the journal in flux during a
/// turn-in, a zone change) is not taken for a result. Nothing read (null) is never confirmed.
/// </summary>
public sealed class SteadyReading<T>(int times)
{
    private T? last;
    private int seen;

    /// <summary>The reading once it was seen <c>times</c> times in a row, else default.</summary>
    public T? Confirm(T? value)
    {
        if (value is null)
        {
            seen = 0;
            last = default;
            return default;
        }
        seen = EqualityComparer<T>.Default.Equals(value, last) ? seen + 1 : 1;
        last = value;
        return seen >= times ? value : default;
    }
}

/// <summary>Several quests at once.</summary>
public static class QuestBatch
{
    /// <summary>
    /// The quests to accept together before doing any of them: those ready to accept now from the giver of the first ready one, when
    /// there are at least two (several side quests in one hub, a society's dailies). One giver at a time: Questionable accepts every
    /// quest flagged accept-only before any other work, wherever it is, so flagging all would send the character round the world
    /// collecting quests first. One quest alone is simply done. Quests with no known giver are never grouped.
    /// </summary>
    public static IReadOnlyList<QuestInfo> AcceptTogether(IReadOnlyList<QuestInfo> batch, Func<QuestInfo, bool> ready)
    {
        if (batch.FirstOrDefault(ready) is not { Issuer: not 0 } first) return [];
        var together = batch.Where(q => q.Issuer == first.Issuer && ready(q)).ToList();
        return together.Count >= 2 ? together : [];
    }
}

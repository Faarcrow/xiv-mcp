using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Quests;

/// <summary>Something a quest unlocks, from the Quest sheet: a duty, an action, an emote, a general action, a class or job, or other.</summary>
public sealed record QuestUnlock(string Kind, string Name)
{
    public static readonly IReadOnlyList<string> Kinds = ["duty", "action", "emote", "general_action", "class_job", "other"];
}

/// <summary>What find_quests knows of a quest: the Quest sheet's facts, and the character's state of it.</summary>
public sealed record QuestFacts(QuestInfo Quest)
{
    public string Expansion { get; init; } = "";

    /// <summary>The quest's area as the journal names it (Quest.PlaceName), and the zone its giver stands in.</summary>
    public string Area { get; init; } = "";
    public string Zone { get; init; } = "";

    public string Giver { get; init; } = "";
    public int Gil { get; init; }

    /// <summary>The items it rewards, those to choose from included.</summary>
    public IReadOnlyList<string> Items { get; init; } = [];

    public IReadOnlyList<QuestUnlock> Unlocks { get; init; } = [];
    public bool Complete { get; init; }
    public bool Accepted { get; init; }
}

/// <summary>
/// The filters of find_quests, each backed by the Quest sheet: text in the name, the journal's kind, the expansion, the area or the
/// giver's zone, the level, the character's state of it, what it unlocks and what it rewards. Every filter given has to match.
/// "Available now" and "Questionable has a path" need Questionable and are checked by the tool on what these leave.
/// </summary>
public sealed record QuestFilter
{
    public string? Name { get; init; }
    public QuestKind? Kind { get; init; }
    public string? Expansion { get; init; }
    public string? Zone { get; init; }
    public int? MinLevel { get; init; }
    public int? MaxLevel { get; init; }

    /// <summary>"not_complete", "accepted" or "complete"; for "available" the sheet's part is "neither", Questionable says the rest.</summary>
    public string? State { get; init; }

    /// <summary>"any", a kind of unlock (<see cref="QuestUnlock.Kinds"/>), or text in what it unlocks.</summary>
    public string? Unlocks { get; init; }

    /// <summary>"gil", or text in a reward item's name.</summary>
    public string? Reward { get; init; }

    public static readonly IReadOnlyList<string> States = ["not_complete", "accepted", "complete", "available"];

    public bool Matches(QuestFacts f) => MatchesData(f) && MatchesState(f);

    /// <summary>The filters the Quest sheet answers alone (all but <see cref="State"/>): no game state needed.</summary>
    public bool MatchesData(QuestFacts f) =>
        Has(f.Quest.Name, Name) &&
        (Kind is null || f.Quest.Kind == Kind) &&
        Has(f.Expansion, Expansion) &&
        (Zone is null || Has(f.Area, Zone) || Has(f.Zone, Zone)) &&
        (MinLevel is null || f.Quest.Level >= MinLevel) &&
        (MaxLevel is null || f.Quest.Level <= MaxLevel) &&
        (Unlocks is null || UnlocksMatch(f.Unlocks)) &&
        (Reward is null || (Reward.Equals("gil", StringComparison.OrdinalIgnoreCase) ? f.Gil > 0 : f.Items.Any(i => Has(i, Reward))));

    /// <summary>
    /// The character's state of the quest. For "available" only what the sheet's state rules out: in the journal, or done for good (a
    /// daily done on an earlier day counts as complete, and can be taken again).
    /// </summary>
    public bool MatchesState(QuestFacts f) => State switch
    {
        null => true,
        "available" => !f.Accepted && (f.Quest.Repeatable || !f.Complete),
        "complete" => f.Complete,
        "accepted" => f.Accepted,
        _ => !f.Complete,
    };

    private bool UnlocksMatch(IReadOnlyList<QuestUnlock> unlocks) =>
        Unlocks!.Equals("any", StringComparison.OrdinalIgnoreCase) ? unlocks.Count > 0
        : QuestUnlock.Kinds.Contains(Unlocks, StringComparer.OrdinalIgnoreCase) ? unlocks.Any(u => u.Kind.Equals(Unlocks, StringComparison.OrdinalIgnoreCase))
        : unlocks.Any(u => Has(u.Name, Unlocks));

    private static bool Has(string value, string? wanted) => wanted is null || value.Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase);
}

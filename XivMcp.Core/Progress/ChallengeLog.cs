using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Progress;

/// <summary>A Challenge Log reward, by the ContentsNote sheet's reward codes.</summary>
public enum ChallengeRewardKind { Exp, CompanionExp, ElementalExp, Gil, CompanySeals, Mgp, WolfMarks, Other }

/// <summary>A reward of an entry: its kind, the amount (EXP: the most it gives), and the sheet's code (for one this doesn't name).</summary>
public sealed record ChallengeReward(ChallengeRewardKind Kind, long Amount, int Code);

/// <summary>
/// A Challenge Log entry (ContentsNote row): its category (ContentsNoteCategory row), how many it takes, how far the player is
/// (null: not read), whether it is done this week, and its rewards.
/// </summary>
public sealed record ChallengeEntry(uint Id, string Name, string Description, uint Category, int Required, int? Progress, bool Complete,
                                    IReadOnlyList<ChallengeReward> Rewards)
{
    /// <summary>How many are still needed (0 when done; null when the progress isn't known).</summary>
    public int? Left => Complete ? 0 : Progress is { } p ? Math.Max(0, Required - p) : null;
}

/// <summary>
/// The Challenge Log as XIV MCP reads and counts it (S84): what each reward code means, which activities its entries count (and the
/// tools that do them), and what an activity done a number of times would complete.
/// </summary>
public static class ChallengeLog
{
    /// <summary>
    /// A reward code of the ContentsNote sheet: Reward0 goes with the EXP columns (ExpMultiplier, ExpCap), Reward1 with GilRward (named
    /// so, whatever it pays). Read 2026-12-12 from every row and the window: 5 EXP, 7 companion EXP, 10 elemental EXP; 3 gil, 6 the
    /// player's Grand Company seals, 8 MGP, 9 Wolf Marks.
    /// </summary>
    public static ChallengeRewardKind Kind(int code) => code switch
    {
        5 => ChallengeRewardKind.Exp,
        7 => ChallengeRewardKind.CompanionExp,
        10 => ChallengeRewardKind.ElementalExp,
        3 => ChallengeRewardKind.Gil,
        6 => ChallengeRewardKind.CompanySeals,
        8 => ChallengeRewardKind.Mgp,
        9 => ChallengeRewardKind.WolfMarks,
        _ => ChallengeRewardKind.Other,
    };

    /// <summary>The window's tab of a category: its SortKey less one (the Complete tab last).</summary>
    public static int Tab(int sortKey) => sortKey - 1;

    /// <summary>An activity XIV MCP's tools do, as the Challenge Log counts it.</summary>
    public sealed record Activity(string Key, IReadOnlyList<string> Tools);

    public static readonly Activity Dungeons = new("dungeons", ["run_duty", "farm_duty_item"]);
    public static readonly Activity GcMissions = new("supply and provisioning missions", ["deliver_to_grand_company"]);
    public static readonly Activity CustomDeliveries = new("custom deliveries", ["do_custom_deliveries", "deliver_custom_delivery"]);
    public static readonly Activity Desynthesis = new("desynthesis", ["desynthesize_items"]);
    public static readonly Activity Ventures = new("ventures", ["assign_venture"]);
    public static readonly Activity Fish = new("fish caught", ["catch_fish", "fish_until"]);
    public static readonly Activity Gathering = new("gathering", ["gather_until"]);
    public static readonly Activity Crafts = new("crafts", ["run_crafting_list", "craft_item"]);
    public static readonly Activity AlliedDailies = new("allied society dailies", ["do_tribe_dailies"]);
    public static readonly Activity TripleTriad = new("Triple Triad matches", ["play_triple_triad", "farm_triad_cards"]);

    /// <summary>
    /// The entries an XIV MCP tool counts toward, by ContentsNote row (descriptions read 2026-12-12): 2 "Complete 5 dungeons", 13 and 14
    /// "Complete 10/5 supply and provisioning missions", 51 "Complete 6 custom deliveries", 72 "Successfully desynthesize 5 items",
    /// 33 "Have a retainer complete 10 ventures", 28 "Catch 30 fish", 26 "Successfully gather items ... 100 times", 30 "Craft 30
    /// items", 19 and 20 "Complete 5/15 allied society daily quests", 45 "Play Triple Triad 10 times".
    /// </summary>
    public static readonly IReadOnlyDictionary<uint, Activity> CountedBy = new Dictionary<uint, Activity>
    {
        [2] = Dungeons,
        [13] = GcMissions,
        [14] = GcMissions,
        [51] = CustomDeliveries,
        [72] = Desynthesis,
        [33] = Ventures,
        [28] = Fish,
        [26] = Gathering,
        [30] = Crafts,
        [19] = AlliedDailies,
        [20] = AlliedDailies,
        [45] = TripleTriad,
    };

    /// <summary>
    /// The entries counting <paramref name="activity"/> that <paramref name="count"/> more of it would complete, with how many of
    /// them each needs (its Left): not done yet, progress known.
    /// </summary>
    public static List<ChallengeEntry> CompletedBy(IEnumerable<ChallengeEntry> entries, Activity activity, int count) =>
        entries.Where(e => CountedBy.GetValueOrDefault(e.Id) == activity && e is { Complete: false, Left: > 0 } && e.Left <= count).ToList();

    /// <summary>
    /// The rewards of a kind that completing entries brings, as (after how many of the activity, amount): Give 'Em What They Want I at
    /// the 5th mission still to do, II at the 10th. The entries still open with their progress known.
    /// </summary>
    public static List<(int After, long Amount)> Bonuses(IEnumerable<ChallengeEntry> entries, Activity activity, ChallengeRewardKind kind) =>
        entries.Where(e => CountedBy.GetValueOrDefault(e.Id) == activity && e is { Complete: false, Left: > 0 })
            .SelectMany(e => e.Rewards.Where(r => r.Kind == kind && r.Amount > 0).Select(r => (e.Left!.Value, r.Amount)))
            .OrderBy(b => b.Value).Select(b => (b.Value, b.Amount)).ToList();

    /// <summary>What the bonuses that land within the first <paramref name="count"/> of the activity add up to.</summary>
    public static long BonusWithin(IEnumerable<(int After, long Amount)> bonuses, int count) => bonuses.Where(b => b.After <= count).Sum(b => b.Amount);
}

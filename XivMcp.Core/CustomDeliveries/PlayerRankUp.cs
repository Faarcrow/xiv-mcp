using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace XivMcp.CustomDeliveries;

/// <summary>
/// The delivery that ranks a client up, with the client's story left to the player so they can watch it (player_ranks_up): XIV MCP
/// makes the item, takes the character to the client and hands it in, then waits without touching the story. When its hand-in cannot
/// get to Hand Over, the player is asked to hand it in.
/// </summary>
public static class PlayerRankUp
{
    /// <summary>How long XIV MCP waits for the player's hand-in (longer while they are in a conversation they started).</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    /// <summary>How long XIV MCP waits at most, also while the player is in a conversation.</summary>
    public static readonly TimeSpan HardLimit = TimeSpan.FromHours(2);

    /// <summary>
    /// How long the game gets to count a delivery after XIV MCP pressed Hand Over while no story plays: the hand-over window still open,
    /// or the player out of any conversation. A story that starts means the game took the item; it may count it only partway into
    /// the story (Adkiragh, 2026-12-02: not within 10 seconds, counted during the story; Kai-Shirr, 2026-11-24: at Hand Over).
    /// </summary>
    public static readonly TimeSpan HandOverLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long the game may hold the character after the rank changed with no window and no cutscene left.</summary>
    public static readonly TimeSpan HeldWithoutWindowLimit = TimeSpan.FromMinutes(1);

    public static string Ask(string item, string client) =>
        $"Hand in {item} to {client} yourself to watch the rank-up story: it is in your bags. XIV MCP waits up to " +
        $"{Limit.TotalMinutes:0} minutes and does not touch the conversation.";

    /// <param name="inBags">The item is still in the bags.</param>
    /// <param name="inConversation">The player is still in a conversation they started, which XIV MCP leaves alone.</param>
    public static string TimedOut(string item, string client, bool inBags, bool inConversation) =>
        $"{client} did not rank up within {(inConversation ? HardLimit.TotalHours + " hours" : Limit.TotalMinutes + " minutes")}" +
        (inBags
            ? $", and {item} is still in your bags. Hand it in to {client} yourself and then skip this step, or retry it: XIV MCP takes you " +
              $"back to {client} and asks again."
            : $", and {item} is not in your bags any more. Retry this step to have it made again and be asked again, or skip it.") +
        (inConversation ? " You are still in a conversation, which XIV MCP leaves alone." : "");

    /// <param name="windowOpen">The hand-over window is still open: the click did not land, and no story started.</param>
    public static string NotCounted(string item, string client, bool windowOpen) =>
        $"XIV MCP pressed Hand Over for {item}, but {client}'s deliveries left did not go down within {HandOverLimit.TotalSeconds:0} seconds, " +
        (windowOpen
            ? "and the hand-over window was still open, so the click did not land. Retry this step to hand it in again."
            : "and no story followed. Check get_custom_deliveries: when the delivery went in after all, skip this step; otherwise " +
              "retry it.");

    public static string WentInShort(string item, string client) =>
        $"{item} went in, but {client} did not reach the next rank: a delivery below the top collectability tier gives less " +
        "satisfaction. The delivery counts.";

    public static string HeldWithoutWindow(string client) =>
        $"{client}'s delivery went in, but the game still holds the character with no window left. The delivery is done: " +
        "recover_game_state gets the character free, then skip this step to go on.";

    /// <summary>
    /// What the hand-in came to, judged once the player is out of the client's story: the game counts the delivery at Hand Over, but
    /// changes the rank only later, in the story, so a delivery that went in ranked the client up when the rank has changed by then.
    /// </summary>
    public static HandIn AfterStory(HandIn outcome, bool rankChanged) =>
        outcome == HandIn.WentIn ? rankChanged ? HandIn.RankedUp : HandIn.WentInShort : outcome;

    public static string AlreadyRankedUp(string client, int rank) =>
        $"{client} reached rank {rank} in an earlier run of this step: the rank-up was handed in, nothing more to deliver here.";
}

/// <summary>
/// How the wait for the hand-in ended. <see cref="WentIn"/>: the delivery is counted, the rank not (yet) changed; see
/// <see cref="PlayerRankUp.AfterStory"/>. <see cref="NotCounted"/>: XIV MCP pressed Hand Over, but the delivery was not counted.
/// </summary>
public enum HandIn { Wait, RankedUp, WentIn, WentInShort, NotCounted, TimedOut, TimedOutInConversation }

/// <summary>
/// The wait for the player's hand-in, one look per poll. A conversation counts as the player's only when it started after they were
/// asked (they were seen out of one first): the client's menu Satisfier left open, or any other one held from before, does not keep
/// the wait going, and recovery may close it. The player's own one is left alone (<see cref="PlayersConversation"/>).
/// <paramref name="handedOver"/>: XIV MCP pressed Hand Over itself, so the delivery has <see cref="PlayerRankUp.HandOverLimit"/> to be
/// counted instead of the player's time to hand it in.
/// </summary>
public sealed class HandInWait(DateTime asked, int deliveriesLeft, bool handedOver = false)
{
    private bool freeSinceAsked;
    private int wentInPolls;
    private DateTime? outSince;

    /// <summary>The player is in a conversation they started after the ask: nothing may touch it.</summary>
    public bool PlayersConversation { get; private set; }

    /// <param name="rankChanged">The client's rank is not the one it had when the delivery started.</param>
    /// <param name="deliveriesLeftNow">The client's deliveries left this week now.</param>
    /// <param name="handOverWindowOpen">The hand-over window is still open (after XIV MCP's Hand Over: the click did not land).</param>
    public HandIn Poll(DateTime now, bool inConversation, bool rankChanged, int deliveriesLeftNow, bool handOverWindowOpen = false)
    {
        if (!inConversation) freeSinceAsked = true;
        PlayersConversation = inConversation && freeSinceAsked;
        outSince = inConversation ? null : outSince ?? now;
        if (rankChanged) return HandIn.RankedUp;
        // The delivery is counted at Hand Over or partway into the client's story; the rank changes later, in the story (judged
        // then: PlayerRankUp.AfterStory). A second look makes sure the count holds.
        wentInPolls = deliveriesLeftNow < deliveriesLeft ? wentInPolls + 1 : 0;
        if (wentInPolls >= 2) return HandIn.WentIn;
        var waited = now - asked;
        if (handedOver)
        {
            // After XIV MCP's Hand Over a conversation without the hand-over window is the client's story: the game took the item, and
            // the story is the player's, with no time limit. The limits below are for the player's own hand-in.
            if ((inConversation && !handOverWindowOpen) || wentInPolls > 0) return HandIn.Wait;
            var stillFor = handOverWindowOpen ? waited : now - (outSince ?? now);
            return waited > PlayerRankUp.HandOverLimit && stillFor > PlayerRankUp.HandOverLimit ? HandIn.NotCounted : HandIn.Wait;
        }
        if (waited > PlayerRankUp.HardLimit) return PlayersConversation ? HandIn.TimedOutInConversation : HandIn.TimedOut;
        return waited > PlayerRankUp.Limit && !PlayersConversation ? HandIn.TimedOut : HandIn.Wait;
    }
}

public enum StoryEnd { Wait, Over, HeldWithoutWindow }

/// <summary>
/// The wait for the player to be out of the client's conversation after their hand-in, one look per poll: over after two looks in a
/// row out of it (a story can let go for a moment between two parts). It waits as long as the player is in the story; it is only stuck
/// when the game holds the character with no window or cutscene for <see cref="PlayerRankUp.HeldWithoutWindowLimit"/>, which the
/// player cannot end either. Also the wait for an allied society's story quest (<see cref="Quests.PlayerStory"/>).
/// </summary>
public sealed class StoryWait
{
    private int outPolls;
    private DateTime? heldSince;

    public StoryEnd Poll(DateTime now, bool inConversation, bool heldWithoutWindow)
    {
        if (!inConversation)
        {
            heldSince = null;
            return ++outPolls >= 2 ? StoryEnd.Over : StoryEnd.Wait;
        }
        outPolls = 0;
        heldSince = heldWithoutWindow ? heldSince ?? now : null;
        return heldSince is { } held && now - held > PlayerRankUp.HeldWithoutWindowLimit ? StoryEnd.HeldWithoutWindow : StoryEnd.Wait;
    }
}

/// <summary>
/// What a deliver_custom_delivery step with player_ranks_up remembers between its runs (a resume, a retry): the client's rank when
/// it first left a rank-up to the player. A run that finds the client past it knows the player ranked it up, and must not start on
/// the next rank's requests.
/// </summary>
public static class RankUpMemory
{
    public static JsonObject Remember(string client, int rank) => new() { ["client"] = client, ["rank"] = rank };

    public static bool Remembers(JsonObject? memory, string client) => memory?["client"]?.GetValue<string>() == client;

    public static bool RankedUpSince(JsonObject? memory, string client, int rankNow) =>
        Remembers(memory, client) && XivMcp.Mcp.JsonNumber.Int(memory!["rank"]) is { } rank && rankNow > rank;
}

/// <summary>
/// How one call of deliver_custom_delivery turns in. Without player_ranks_up, or when no delivery reaches the next rank, as always.
/// With it, <see cref="RankUpAt"/> is the delivery that ranks the client up, and the ones before it (<see cref="ToTurnIn"/>) go in.
/// </summary>
/// <param name="SkipSatisfier">Nothing goes in before the player's delivery and the character is already at the client: Satisfier stays out.</param>
public sealed record RankUpTurnIn(int? RankUpAt, int ToTurnIn, bool SkipSatisfier)
{
    /// <param name="planned">What the request still takes, within the scrip cap.</param>
    /// <param name="allowances">The week's deliveries left for all clients: a rank-up past them cannot be handed in this week.</param>
    /// <param name="usable">The request's items in the bags that Satisfier counts (from the collectability it counts from).</param>
    /// <param name="atClient">The client's delivery window or a hand-over window is open, or the character stands next to the client.</param>
    public static RankUpTurnIn Plan(bool playerRanksUp, int satisfaction, int needed, int perDelivery, int planned, int allowances,
                                    int usable, bool atClient)
    {
        var rankUpAt = playerRanksUp ? RankProgress.RankUpAt(satisfaction, needed, perDelivery, Math.Min(planned, allowances)) : null;
        var toTurnIn = rankUpAt is { } k ? k - 1 : planned;
        // Satisfier's first frame can turn in with the count it started with: when the delivery window is already open, it delivers
        // before XIV MCP lowers that count.
        var skip = rankUpAt == 1 && usable >= 1 && atClient;
        return new(rankUpAt, toTurnIn, skip);
    }

    public bool LeftToPlayer => RankUpAt is not null;

    /// <summary>
    /// Whether the turn-in is over before Satisfier is: the planned deliveries are in, or the client ranked up. With a rank-up left to
    /// the player Satisfier runs to its end instead: with its count lowered it closes the client's windows itself after the deliveries
    /// before the player's (or takes the character to the client when there are none).
    /// </summary>
    public bool Done(int delivered, bool rankedUp) => rankedUp || (!LeftToPlayer && delivered >= ToTurnIn);

    /// <summary>
    /// Whether turning in may count as stalled. Not while Satisfier only takes the character to the client for the player's delivery:
    /// it shows "Turning in" during the walk, which can take longer than the stall limit.
    /// </summary>
    public bool WatchStall => !(LeftToPlayer && ToTurnIn == 0);
}

/// <summary>
/// The steps do_custom_deliveries makes of its plan with player_ranks_up: after a rank-up the client has new requests, so the job
/// stops at the first run that ranks its client up and plans again there.
/// </summary>
public static class RankUpJob
{
    /// <summary>How many of the plan's runs get a delivery step, and whether a step that plans again follows them.</summary>
    public static (int Runs, bool PlanAgain) Cut(IReadOnlyList<int?> rankUps, bool playerRanksUp)
    {
        if (playerRanksUp)
            for (var i = 0; i < rankUps.Count; i++)
                if (rankUps[i] is not null) return (i + 1, true);
        return (rankUps.Count, false);
    }

    /// <summary>The arguments of the step that plans again: the player still hands in the rank-ups, for the same kind and clients.</summary>
    public static JsonObject PlanAgainArgs(string? kind, IReadOnlyCollection<string>? clients)
    {
        var args = new JsonObject { ["player_ranks_up"] = true };
        if (kind is not null) args["kind"] = kind;
        if (clients is { Count: > 0 }) args["clients"] = new JsonArray([.. clients.Select(n => (JsonNode?)n)]);
        return args;
    }

    /// <summary>What a delivery step's note adds when its run ranks the client up.</summary>
    public const string RankUpNote = ", the rank-up one by you";
}

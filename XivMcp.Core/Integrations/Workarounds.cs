using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Integrations;

/// <summary>
/// Something an integration does on behalf of the plugin it drives, where that plugin falls short (a step it hangs on, a prompt it
/// leaves open, a job it does not switch to): <paramref name="Does"/> says what XIV MCP does, <paramref name="Without"/> what the
/// plugin does on its own, one sentence each, for the player. <paramref name="CheckedAgainst"/> is the plugin version the gap was
/// last confirmed in: when the workaround stops firing or breaks, compare that version with the installed one. Update it whenever
/// the workaround is checked again or changed. Generated into the docs, so keep the format.
/// </summary>
public sealed record Workaround(string Id, string Does, string Without, string CheckedAgainst);

/// <summary>A workaround a run used, how often, and the plugin version it was checked against.</summary>
public sealed record WorkaroundUse(string Id, string Does, int Count, string CheckedAgainst);

/// <summary>What a job's result says about workarounds: the plugin, the version it ran with, and the workarounds used (maybe none).</summary>
public sealed record WorkaroundReport(string Plugin, string? Version, IReadOnlyList<WorkaroundUse> Used);

/// <summary>The workarounds one run of an integration's job used, and how often.</summary>
/// <param name="version">The plugin's installed version, for comparing with each workaround's CheckedAgainst.</param>
public sealed class WorkaroundLog(string pluginId, string? version)
{
    private readonly List<WorkaroundUse> used = [];

    /// <summary>Counts a workaround that just did its part. Any thread.</summary>
    public void Used(Workaround workaround)
    {
        lock (used)
        {
            var i = used.FindIndex(u => u.Id == workaround.Id);
            if (i < 0) used.Add(new WorkaroundUse(workaround.Id, workaround.Does, 1, workaround.CheckedAgainst));
            else used[i] = used[i] with { Count = used[i].Count + 1 };
        }
    }

    /// <summary>The plugin, its version and the workarounds used, in the order they were first used.</summary>
    public WorkaroundReport Report()
    {
        lock (used) return new(pluginId, version, used.ToList());
    }
}

/// <summary>What XIV MCP does where Questionable falls short while it does quests (do_quests and the jobs that run it).</summary>
public static class QuestionableWorkarounds
{
    // The manual meld steps of the class quests are WaitForManualProgress with no skip condition (e.g. QuestPaths, CRP
    // 142_The Lance's Lesson.json); XIV MCP reads the step with GetCurrentStepData and presses SkipStep, both on the IPC.
    public static readonly Workaround SkipMeldedStep = new("skip_melded_step",
        "Presses Questionable's Skip at a step that waits for you to meld materia on an item, when that item already has materia.",
        "Questionable waits at the step until you press Skip.",
        "16.0.0.8");

    // Do dailies does a society's open story quests before its dailies, the nearer giver's first (DailiesPlan.Choose orders them by
    // travel), also two that shut each other out for good (QuestLock both ways: the Qitari's Third Stela, A Famine for Fishmen or
    // A Feast for Fishmen). PreviewDailies lists both among its RankUps.
    public static readonly Workaround LeaveStoryChoice = new("leave_story_choice",
        "Before Do dailies runs a society whose open story quests include a choice between quests that shut each other out, such as the Qitari stelae, or as it turns to one during the run, takes you to each giver in turn until you take one, and has Questionable do that quest first.",
        "Do dailies takes the quest of whichever giver is nearer, a permanent story choice.",
        "16.0.0.8");

    // Questionable gives TextAdvance back as it stops (TextAdvanceIpc.OnUpdate: control only while running or not Manual), so the
    // player's own TextAdvance settings take over in the middle of a watched quest's scene when Questionable stops there (the player's
    // stop, a stop of its own). TextAdvance's StopRequests pause it.
    public static readonly Workaround HoldTextAdvance = new("hold_text_advance",
        "While you watch a quest's story and Questionable has stopped in the middle of a scene, pauses TextAdvance until you are out of it.",
        "Questionable gives TextAdvance back as it stops, and your own TextAdvance settings can skip the rest of the scene.",
        "16.0.0.8");

    public static IReadOnlyList<Workaround> All { get; } = [SkipMeldedStep, LeaveStoryChoice, HoldTextAdvance];
}

/// <summary>What XIV MCP does where Satisfier falls short in custom deliveries with player_ranks_up (deliver_custom_delivery and the jobs that run it).</summary>
public static class SatisfierWorkarounds
{
    // Satisfier turns in everything a request still takes in one go (AutoCommon.TurnIn, NPCInfo.RemainingTurnins), and its start IPC
    // (vsatisfy.Start) takes no count, so XIV MCP lowers the client's MaxDeliveries on Satisfier's NPCInfo through reflection while it
    // runs and puts it back after (SatisfierBridge.LimitTurnIns). A count on Satisfier's start IPC would make this one unnecessary.
    public static readonly Workaround StopBeforeRankUp = new("stop_before_rank_up",
        "When you watch a rank-up yourself, lowers Satisfier's count of the client's deliveries while it runs, so it turns in only the deliveries before the rank-up.",
        "Satisfier turns in every delivery the request still takes in one go, the one that ranks the client up too.",
        "0.0.0.51");

    // Satisfier presses on every Talk window it sees while it turns in (AutoCommon.TurnIn, TurnInState.Talk), the client's story
    // after a rank-up included, so XIV MCP hands in that delivery itself (RankUpHandIn).
    public static readonly Workaround HandInRankUp = new("hand_in_rank_up",
        "When you watch a rank-up yourself, hands in the delivery that ranks the client up without Satisfier, and clicks nothing after Hand Over.",
        "Satisfier clicks through every line of dialogue while it turns in, the start of the client's story too.",
        "0.0.0.51");

    public static IReadOnlyList<Workaround> All { get; } = [StopBeforeRankUp, HandInRankUp];
}

/// <summary>
/// What XIV MCP does where WahTools' IPC falls short (fish_until, stop_fishing). Its author holds new IPC back until Gather &amp; Chill
/// has scheduling of its own (2026-12-09), so XIV MCP reads what WahTools logs and saves, never writing either.
/// </summary>
public static class WahToolsWorkarounds
{
    // Feesh.Catch and CatchCollectable answer true or false only; FeeshIpc.ReportCall logs the reason ("[Feesh] WahTools.Feesh.Catch
    // refused: Turali Beaded Lizard: no attuned aetheryte in Yak T'el"). WahToolsBridge.Refusal reads the end of Dalamud's log.
    public static readonly Workaround RefusalFromLog = new("refusal_from_log",
        "When WahTools turns a catch down, reads its reason from the Dalamud log and gives it in the error.",
        "WahTools only answers yes or no; its reason is in its log.",
        "20.0.0.92");

    // IsBusy is any module's Busy; the voyages it booked are in Feesh.json's Schedule, and Feesh.Stop skips the one it is getting ready
    // for (StopEverything marks it started). stop_fishing on 2026-12-05 cancelled a booked 18:00 Ruby voyage this way, unnoticed.
    public static readonly Workaround BookingsFromSettings = new("bookings_from_settings",
        "Names the voyage booked in WahTools when WahTools is busy or stop_fishing stops it, from WahTools' saved settings.",
        "WahTools only says that it is busy, not with what.",
        "20.0.0.92");

    public static IReadOnlyList<Workaround> All { get; } = [RefusalFromLog, BookingsFromSettings];
}

/// <summary>
/// What XIV MCP's own tools do where MappingTheRealm, the travel plugin every trip goes through, falls short (navigate_to, buy_item,
/// turn_in_collectables, and for walk_after_bad_landing every tool that travels to an NPC or object and reports it). Asked on its
/// Discord: PathToNearestEnpc, then PlanRoute (2026-12-03); remove these when it answers them.
/// </summary>
public static class MappingTheRealmWorkarounds
{
    // MappingTheRealm routes to one NPC by id (PathToEnpc), but has no way to pick the nearest of several NPCs (PathToNearestEobj is for
    // event objects only; FindClosestDestination takes positions and measures from the player only). So ShopVisit.Rank orders the
    // vendors itself: those loaded nearby by distance, then FindClosestDestination over the positions the Level sheet gives
    // (TriadData.Locate), the rest last (many city vendors have no Level row), and ShoppingPlan.Visits buys from as few as possible.
    public static readonly Workaround NearestVendor = new("nearest_vendor",
        "Picks which of several vendors or appraisers to go to: the ones loaded nearby first, then the nearest of those the game data places, buying a list from as few as it can.",
        "MappingTheRealm goes to one NPC you name, but cannot pick the nearest of several.",
        "1.0.0.19");

    // PathToNearestEobj ranks by travel cost alone: from Rhalgr's Reach's gear exchange it teleported to the Gold Saucer's bell although
    // the town has one (2026-12-03), and with UseAetherytes off it rides across zone borders (78 s from The Fringes to Rhalgr's Reach).
    // It has no "this zone only" choice, so XIV MCP reads the zone's layout files (ZoneLayout) and turns teleports off only when the
    // zone has a bell.
    public static readonly Workaround BellInZone = new("bell_in_zone",
        "When the zone you are in has a summoning bell, goes to it without teleporting.",
        "MappingTheRealm picks the nearest bell by travel time alone, and may teleport to another town although your zone has a bell.",
        "1.0.0.23");

    // The same gap for the company chest (2026-12-07): the Grand Company headquarters and city chests serve every free company, and
    // PathToNearestEobj, the same search as for bells, would teleport to another city's although the zone has one. The search was
    // checked with bells in 1.0.0.23: with its new "Minimum teleport distance" at 200, E'bolaff (Rhalgr's Reach) still went to the
    // Gold Saucer's bell, since that setting only vetoes a route's first teleport inside the zone, after the pick.
    public static readonly Workaround ChestInZone = new("chest_in_zone",
        "When the zone you are in has a company chest, goes to it without teleporting.",
        "MappingTheRealm picks the nearest company chest by travel time alone, and may teleport to another city although your zone has one.",
        "1.0.0.23");

    // Flying to Tataroga in Mor Dhona (2026-12-08, from Ul'dah, twice), the route landed on the ledge about 4 yalms above him and failed
    // there: in range on the ground plane, out of it in height. Walking there from the aetheryte works. The landing spot is vnavmesh's
    // path (1.2.3.15), which MappingTheRealm follows (its author, 2026-12-08: a path through colliders is vnavmesh's to fix), so check
    // this again after a vnavmesh update as well. NavigationTools.RouteToReach does it, with GroundRetry deciding.
    public static readonly Workaround WalkAfterBadLanding = new("walk_after_bad_landing",
        "When a route stops out of reach right by the NPC or object, such as on a ledge above it, goes back to where you came into the zone and walks there without flying.",
        "MappingTheRealm can land you on a ledge above an NPC that has no way down, and the route fails there.",
        "1.0.0.23");

    public static IReadOnlyList<Workaround> All { get; } = [NearestVendor, BellInZone, ChestInZone, WalkAfterBadLanding];
}

/// <summary>What XIV MCP does where AutoDuty falls short when it levels a job (run_duty with leveling).</summary>
public static class AutoDutyWorkarounds
{
    // AutoDuty's leveling mode picks the dungeon and the party from the Trust levels it knows (LevelingHelper.SelectHighestLevelingRelevantDuty),
    // and after a reload it knows none: each member counts at their starting level, which gives Holminster Switch. It reads them when its
    // window's refresh button is pressed (MainTab, TrustHelper.GetLevels per expansion). XIV MCP calls TrustHelper.GetLevels through
    // reflection before it sets the mode.
    public static readonly Workaround LoadTrustLevels = new("load_trust_levels",
        "Before Trust leveling starts, has AutoDuty read the Trust members' levels from the Trust window, as its refresh button does.",
        "AutoDuty picks the dungeon and party from Trust levels it has not read yet, which gives the first dungeon on the list.",
        "0.0.0.399");

    public static IReadOnlyList<Workaround> All { get; } = [LoadTrustLevels];
}

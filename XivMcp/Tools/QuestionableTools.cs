using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Questing with Questionable (integration "Questionable"): a quest with the quests it needs first, the day's allied society
/// quests with the rank-up quests once the reputation bar is full, and the main scenario. XIV MCP works out what to do from the
/// game's Quest sheet, hands it to Questionable as its priority list (the player's own list is put back afterwards) and watches
/// until it is done. Stopping waits for a fight to end first. Questionable 16 and newer, only through its IPC: IsRunning,
/// GetCurrentQuestId, StartQuest, IsReadyToAcceptQuest, IsQuestLockedReason, HasQuestPath, Clear/Add/Import/ExportQuestPriority,
/// MarkAcceptOnly, SetStopAfterCurrentQuest, GetStopKind, GetStopReason, IsWaitingOnPlayer, GetCurrentStepData, SkipStep,
/// GetCurrentTask, GetRemainingTasks and Stop.
/// </summary>
internal static partial class QuestionableTools
{
    internal const string PluginId = QuestionableBridge.PluginId;

    /// <summary>The journal genre icon of main scenario quests.</summary>
    private const uint MainScenarioIcon = 61412;

    public static IEnumerable<McpTool> Create(Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "get_questing_status",
            Description = "What Questionable is doing: whether it runs, the task it is on and the ones queued after it, its current quest, its priority list, the next main scenario quest, " +
                          "the allied society (beast tribe) allowances left today, and the reputation with each allied society.",
            Handler = (_, _) => Game.RunLoggedIn<object?>(Status),
        };

        yield return new McpTool
        {
            Name = "find_quests",
            Description = "Finds quests by what the game data says of them, to hand to complete_quest: text in the name, the kind as the journal " +
                          "sorts them (main_scenario, chronicles, sidequests, allied_society, class_job, other), the expansion, the area or the " +
                          "giver's zone, the level, the character's state (not_complete, accepted, complete, or available: Questionable says it " +
                          "can be accepted now), what it unlocks (any; duty, action, emote, general_action, class_job, other; or text in the " +
                          "unlock's name, such as a duty's), what it rewards (gil, or text in an item's name), and whether Questionable has a " +
                          "path for it (has_path). Every filter given has to match. Each quest comes with its id, kind, expansion, level, " +
                          "area, giver, state, unlocks and rewards.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Text in the quest's name." },
                    "kind": { "type": "string", "description": "main_scenario, chronicles, sidequests, allied_society, class_job or other." },
                    "expansion": { "type": "string", "description": "Text in the expansion's name, such as Heavensward." },
                    "zone": { "type": "string", "description": "Text in the quest's area or the zone its giver stands in." },
                    "min_level": { "type": "integer", "minimum": 0, "maximum": 200 },
                    "max_level": { "type": "integer", "minimum": 0, "maximum": 200 },
                    "state": { "type": "string", "enum": ["not_complete", "accepted", "complete", "available"] },
                    "unlocks": { "type": "string", "description": "any, a kind of unlock (duty, action, emote, general_action, class_job, other), or text in what it unlocks." },
                    "reward": { "type": "string", "description": "gil, or text in a reward item's name." },
                    "has_path": { "type": "boolean", "description": "Only quests Questionable has a path for (true) or not (false)." },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Default 25." },
                    "offset": { "type": "integer", "minimum": 0, "description": "Skip this many matches (paging)." }
                  }
                }
                """,
            Handler = (args, _) => FindQuestsBy(args),
        };

        yield return new McpTool
        {
            Name = "complete_quest",
            Description = "Starts a background job that completes quests with Questionable: one, or a list in the player's order, each with " +
                          "the quests it needs first in front of it: XIV MCP works out the chains from the game data, leaves out what is " +
                          "complete, checks that Questionable has a path for each quest, and lets Questionable do them in order (accepting, " +
                          "walking, talking, fighting with its combat module); quests from one giver that are ready together are accepted in " +
                          "one visit. Returns the plan: the quests in order (watched or not, accepted or ready, the reason Questionable gives " +
                          "for one it cannot accept yet, quests it has no path for), the quests that share a giver, duties, level warnings. " +
                          "With dry_run only the plan. Stops when the quests are complete. Follow it with get_job; stop_questing or " +
                          "cancel_job stops it (after a fight). Questionable's own priority list is put back afterwards. When Questionable " +
                          "reaches a step it leaves to the player (a duty it cannot run, a quest battle, something by hand), the job fails and " +
                          "names the step; when the player stops Questionable, the job is paused; when Questionable stops on its own, the job " +
                          "fails with Questionable's reason. With 'watch', the story of the quests named or of those kinds is left to the " +
                          "player (see do_quests). find_quests finds quests by kind, zone, level, state or what they unlock.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "quests": { "type": "array", "items": { "type": "string" }, "description": "Quests by name or id (the Quest sheet row, or the quest number Questionable shows), in the order to do them." },
                    "quest": { "type": "string", "description": "One quest by name or id (instead of 'quests')." },
                    "watch": { "type": "array", "items": { "type": "string" }, "description": "Quests whose story the player watches: kinds (main_scenario, chronicles, sidequests, allied_society, class_job, other), all, or quests by name or id. Questionable still does them, but leaves their talk, cutscenes and dialogue choices to the player. Default: none." },
                    "dry_run": { "type": "boolean", "description": "Only show the plan (default false)." },
                    "timeout_minutes": { "type": "integer", "minimum": 5, "maximum": 1440, "description": "Give up after this long (default 240); time the player spends in a story they watch does not count." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = (args, _) => StartQuests(args, jobs(), client()),
        };

        yield return new McpTool
        {
            Name = "do_tribe_dailies",
            Description = "Starts a background job that does today's allied society (beast tribe) quests with Questionable's Do dailies, for " +
                          "one or several societies: the unlock, rank-up and story quests that are open first (a rank-up reached on the way " +
                          "too), then the day's dailies, each society's accepted in one visit and handed in together, the allowances spread " +
                          "over the societies in the order given. Returns Do dailies' own preview: the story quests, the dailies it would " +
                          "take, the ones it will not accept and why, and societies it leaves out. A society that offers a choice between " +
                          "story quests that shut each other out (such as the Qitari stelae) gets it from the player first. With " +
                          "dry_run only the preview. Follow the job with get_job; stop_questing or cancel_job stops it (after a fight), and " +
                          "when the player stops Questionable the job is paused; resume_job carries on. Its result adds up every run: the " +
                          "quests done, the ones left and why, and each society's reputation before and after. When the daily reset (15:00 " +
                          "UTC) comes during the job, the society quests already accepted are finished, no new ones are taken, and the job " +
                          "ends. Needs Questionable 16 or newer.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "tribes": { "type": "array", "items": { "type": "string" }, "description": "The allied societies, in the order their dailies get the allowances, such as [\"Pixies\", \"Dwarves\"] (see get_questing_status)." },
                    "tribe": { "type": "string", "description": "One allied society, such as Amalj'aa, Pelupelu or Yok Huy (instead of 'tribes')." },
                    "dry_run": { "type": "boolean", "description": "Only show what Do dailies would do now (default false)." },
                    "timeout_minutes": { "type": "integer", "minimum": 5, "maximum": 1440, "description": "Give up after this long (default 240)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = (args, _) => StartTribeDailies(args, jobs(), client()),
        };

        yield return new McpTool
        {
            Name = "do_quests",
            Description = "Does quests with Questionable until they are done: with 'quests' (or 'quest'), those quests in order, each with the quests it needs first; with " +
                          "'tribes' (or 'tribe'), the day's allied society quests with Questionable's Do dailies (see do_tribe_dailies). A quest counts as completed only when " +
                          "the game's quest state shows it turned in (out of the journal, completed) on two checks in a row. Looks again after each quest. Gives " +
                          "Questionable the quests as its priority list (its own list is put back afterwards), has it accept several quests that " +
                          "are ready at once before doing them, and stops it when done, after a fight; on the last quest it turns on Questionable's " +
                          "stop-after-this-quest, so Questionable stops as that quest is done instead of going on to a quest of its own. Pauses " +
                          "the job when the player stops Questionable. Fails when Questionable stops on its own (with its reason), waits for the " +
                          "player (a duty, a quest battle, a step by hand) or turns to another quest; when the character stands still for 2 " +
                          "minutes, the job's log says so and names Questionable's task. Where Questionable falls short (a step already done, a " +
                          "window left open) it steps in; the result's 'workarounds' names Questionable's version and the workarounds used. With " +
                          "'watch', Questionable runs on a watched quest with XIV MCP's own settings profile (written from the player's active " +
                          "one, removed after the job; the player's own settings and profiles are not changed), so its talk, cutscenes and dialogue " +
                          "choices are the player's; the time the player spends in such a story does not count towards the timeout. A choice " +
                          "between story quests that shut each other out is always the player's: XIV MCP takes them to each giver in turn. Needs " +
                          "Questionable 16 or newer. Meant as a job step; complete_quest and do_tribe_dailies start it.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "quests": { "type": "array", "items": { "type": "string" }, "description": "Quests by name or id, in order." },
                    "quest": { "type": "string", "description": "One quest's name or id." },
                    "tribes": { "type": "array", "items": { "type": "string" }, "description": "Allied societies by name or id, in order." },
                    "tribe": { "type": "string", "description": "One allied society's name or id." },
                    "watch": { "type": "array", "items": { "type": "string" }, "description": "Quests whose story the player watches: kinds (main_scenario, chronicles, sidequests, allied_society, class_job, other), all, or quests by name or id. Questionable still does them, but leaves their talk, cutscenes and dialogue choices to the player. Default: none." },
                    "timeout_minutes": { "type": "integer", "minimum": 5, "maximum": 1440, "description": "Give up after this long (default 240)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var questNames = QuestNames(args);
                var tribeNames = TribeNames(args);
                if (questNames.Count == 0 == (tribeNames.Count == 0)) throw new ToolException("Give either 'quests' or 'tribes'.");
                var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 240, 5, 1440));
                var watch = await Game.RunLoggedIn(() => { RequireLoaded(); return ParseWatch(args); }).ConfigureAwait(false);
                var workarounds = new WorkaroundLog(PluginId, await Game.Run(() => QuestionableBridge.Version).ConfigureAwait(false));
                var story = await Game.Run(() => StoryWatch.Begin(watch, workarounds)).ConfigureAwait(false);
                try
                {
                    if (questNames.Count > 0)
                    {
                        var targets = await Game.Run(() => questNames.Select(n => ResolveQuest(n).Target.Id).Distinct().ToList()).ConfigureAwait(false);
                        return await Run(() =>
                        {
                            var plan = QuestChain.Plan(targets, Find, Done, KnownToQuestionable);
                            Refuse(plan.Problems);
                            return plan.Quests;
                        }, timeout, workarounds, story, ct).ConfigureAwait(false);
                    }
                    var tribes = await Game.Run(() => tribeNames.Select(FindTribe).DistinctBy(t => t.Id).ToList()).ConfigureAwait(false);
                    return await RunDailies(tribes, timeout, workarounds, story, ct).ConfigureAwait(false);
                }
                finally
                {
                    if (story is not null) await story.EndAsync(ct).ConfigureAwait(false);
                }
            },
        };

        yield return new McpTool
        {
            Name = "start_main_scenario",
            Description = "Starts Questionable on the main scenario: it does the next main scenario quest and carries on with the ones after " +
                          "it (and the quests on its priority list first) until it is stopped with stop_questing, or until it cannot go on " +
                          "(a duty, a level it does not have). To stop at a certain main scenario quest, use complete_quest with that quest.",
            ReadOnly = false,
            Handler = async (_, ct) =>
            {
                var (running, next) = await Game.RunLoggedIn(() => { RequireLoaded(); return (IsRunning(), NextMainScenarioQuest()); }).ConfigureAwait(false);
                if (running) return "Questionable is already running. stop_questing stops it.";
                await HandOver(ct).ConfigureAwait(false);
                if (next is { } quest)
                {
                    var started = await Game.Run(() => QuestionableBridge.StartQuest(quest.QuestionableId)).ConfigureAwait(false);
                    if (!started) throw new ToolException($"Questionable has no path for the next main scenario quest, {quest.Name}.");
                    return new { started = true, quest = Describe(quest) };
                }
                // The game names no next quest (the main scenario is waiting on something): let Questionable look for itself.
                await Game.Run(() => { GameCommands.Execute("/qst start"); return true; }).ConfigureAwait(false);
                return new { started = true, quest = (object?)null, note = "The game names no next main scenario quest right now; Questionable was started and looks for one itself." };
            },
        };

        yield return new McpTool
        {
            Name = "stop_questing",
            Description = "Stops Questionable, but never mid-fight: it keeps fighting until the character is out of combat, then stops. A " +
                          "running complete_quest or do_tribe_dailies job is paused (resume_job carries on).",
            ReadOnly = false,
            Handler = async (_, ct) =>
            {
                var paused = new List<string>();
                foreach (var job in jobs().All().Where(j => j.State == JobManager.JobState.Running && j.Current?.Tool == "do_quests"))
                {
                    jobs().Pause(job.Id, "Paused by stop_questing; resume_job to carry on.");
                    paused.Add(job.Name);
                }
                var wasRunning = await Game.Run(() => Loaded && IsRunning()).ConfigureAwait(false);
                var fought = await StopAfterFight(ct).ConfigureAwait(false);
                if (!wasRunning && paused.Count == 0) return "Questionable is not running.";
                return new { stopped = true, afterFight = fought, pausedJobs = paused.Count > 0 ? paused : null };
            },
        };
    }

    // ------------------------------------------------------------------ Running

    private sealed record RunResult(bool done, List<string> completed, WorkaroundReport workarounds);

    private const string ToolName = "do_quests";

    /// <summary>Quests Questionable set aside at a duty AutoDuty won't run, seen at their Duty step before it moved on. Framework thread.</summary>
    private static readonly SetAsideWatch SetAside = new();

    /// <summary>
    /// Watches Questionable's steps for <see cref="SetAside"/> for as long as the plugin runs, whoever started Questionable, and forgets
    /// them when the character logs out: Questionable keeps its own list of set-aside quests that long, so a later run (a resumed job,
    /// a new list) still knows the quests it skips. Until disposed.
    /// </summary>
    public static IDisposable WatchSetAside()
    {
        var steps = QuestionableBridge.OnStepChanged((quest, sequence, _) =>
        {
            try { var step = QuestionableBridge.CurrentStep(); SetAside.Step(quest, sequence, step?.InteractionType, step?.Comment); }
            catch (Exception ex) { Svc.Log.Debug($"[MCP] Questionable's step: {ex.Message}"); }
        });
        void Forget(int type, int code) => SetAside.Clear();
        Svc.ClientState.Logout += Forget;
        return new Lifetime(() =>
        {
            steps.Dispose();
            Svc.ClientState.Logout -= Forget;
        });
    }

    private sealed class Lifetime(System.Action end) : IDisposable
    {
        private System.Action? end = end;

        public void Dispose()
        {
            end?.Invoke();
            end = null;
        }
    }

    /// <summary>
    /// Gives Questionable the planned quests and watches it, planning again whenever one of them is done, until nothing is left.
    /// Its priority list is put back and it is stopped (after a fight) at the end, however the run ends. Where Questionable falls
    /// short it steps in, and counts each <see cref="QuestionableWorkarounds"/> it used.
    /// </summary>
    /// <param name="isDone">When a planned quest counts as done; <see cref="Finished"/> unless given.</param>
    private static async Task<RunResult> Run(Func<IReadOnlyList<QuestInfo>> plan, TimeSpan timeout, WorkaroundLog workarounds, StoryWatch? story,
                                             CancellationToken ct, Func<QuestInfo, bool>? isDone = null)
    {
        isDone ??= Finished;
        var until = DateTime.UtcNow + timeout;
        var backup = await Game.Run(() => QuestionableBridge.ExportPriority()).ConfigureAwait(false);
        var completed = new List<string>();
        var stopArmed = false;
        // The quests the stop flag was set for, so each is logged once, also across rounds.
        var armedQuests = new HashSet<uint>();
        var look = new RunLook(workarounds);
        // Quests Questionable sets aside at a duty AutoDuty won't run, also in an earlier run of this session (see WatchSetAside).
        var setAside = SetAside;
        bool Aside(QuestInfo q, string? on) => IsAccepted(q) && setAside.IsSetAside(q.QuestionableId, Sequence(q), on);
        string AsideMessage(IEnumerable<QuestInfo> aside) =>
            SetAsideWatch.Message([.. aside.Select(q => (q.Name, SetAsideDuty(q) ?? setAside.Comment(q.QuestionableId)))]) +
            (completed.Count > 0 ? $" Completed before it stopped: {Join(completed)}." : "");
        // Why Questionable stopped or turned away, when the round's quests it has left are all set aside. Framework thread.
        string? OnlySetAsideLeft(IReadOnlyList<QuestInfo> batch, IReadOnlySet<uint> noPath, string? on)
        {
            var left = RoundEnd.Left(batch, isDone, noPath);
            return left.Count > 0 && left.All(q => Aside(q, on)) ? AsideMessage(left) : null;
        }
        try
        {
            while (true)
            {
                var quests = await Game.Run(plan).ConfigureAwait(false);
                if (quests.Count == 0) return new RunResult(true, completed, workarounds.Report());

                var (first, noPath, aside) = await Game.Run(() =>
                {
                    var noPath = Unsupported(quests).Select(q => q.Id).ToHashSet();
                    var on = QuestionableBridge.CurrentQuestId();
                    var aside = quests.Where(q => !noPath.Contains(q.Id) && Aside(q, on)).Select(q => q.Id).ToHashSet();
                    var next = quests.FirstOrDefault(q => !noPath.Contains(q.Id) && !aside.Contains(q.Id))
                               ?? throw new ToolException(aside.Count > 0 ? AsideMessage(quests.Where(q => aside.Contains(q.Id)))
                                                                         : $"Questionable has no path for {Join(quests.Select(q => q.Name))}.");
                    if (!IsAccepted(next) && !CanAccept(next))
                    {
                        var reason = QuestionableBridge.LockedReason(next.QuestionableId);
                        throw new ToolException($"{next.Name} cannot be accepted yet" + (reason.Length > 0 ? $" ({reason})." : ".") + LevelWarning([next]));
                    }
                    return (next, noPath, aside);
                }).ConfigureAwait(false);

                // The closing talk of a watched quest can still be open as it counts as done: the player finishes it first, as no time
                // limit counts.
                if (story is not null) until += await story.WaitOutAsync(ct).ConfigureAwait(false);
                await HandOver(ct).ConfigureAwait(false);
                // Questionable picks the job for each quest itself, so it gets every quest at once.
                var (batch, accepting) = await Game.Run(() =>
                {
                    var all = quests.Where(q => !noPath.Contains(q.Id) && !aside.Contains(q.Id)).ToList();
                    QuestionableBridge.ClearPriority();
                    foreach (var q in all) QuestionableBridge.AddPriority(q.QuestionableId);
                    // Several quests from one giver ready at once: Questionable accepts the ones flagged accept-only first, as its journal's
                    // "Accept all quests" does, instead of walking back for each. It does not do a quest while it is flagged, and it never
                    // clears the flag itself, so the group's last quest stays unflagged: Questionable goes on to it from there instead of
                    // turning to a quest of its own once the others are accepted. Then the round ends, and the next gives them back unflagged.
                    var group = QuestBatch.AcceptTogether(all, q => !IsAccepted(q) && CanAccept(q));
                    var together = group.Take(group.Count - 1).Where(q => QuestionableBridge.MarkAcceptOnly(q.QuestionableId)).ToList();
                    var start = together.FirstOrDefault() ?? first;
                    if (!IsRunning() && !QuestionableBridge.StartQuest(start.QuestionableId))
                        throw new ToolException($"Questionable did not start {start.Name}.");
                    return (all, together);
                }).ConfigureAwait(false);

                var ids = batch.Select(q => q.QuestionableId).ToHashSet();
                DateTime? elsewhereSince = null;
                look.NewRound();
                // A quest counts as done only when the game's quest state says so on two checks in a row.
                var turnedIn = new SteadyReading<uint?>(2);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow > until) throw new ToolException($"Not done after {timeout.TotalMinutes:0} minutes; stopped while on {first.Name}.");
                    await Task.Delay(LookEvery, ct).ConfigureAwait(false);
                    // Time the player spends in a story they watch is theirs: no time limit counts it.
                    if (story?.PlayerInStory == true) until += LookEvery;
                    // The round's last quest: Questionable stops by itself as it is done, before it picks a quest of its own. Set on
                    // every look while it runs, as any stop clears it.
                    var (s, finished, armedNow) = await Game.Run(() =>
                    {
                        var now = ReadLook();
                        return (now, batch.FirstOrDefault(isDone),
                                now.Running ? ArmStopAfterRound(batch, noPath, now.Current, q => isDone(q) || Aside(q, now.Current)) : null);
                    }).ConfigureAwait(false);
                    if (armedNow is { } armed)
                    {
                        stopArmed = true;
                        if (armedQuests.Add(armed.Id)) Svc.Log.Information($"[MCP] {armed.Name} is the last quest: Questionable stops once it is done.");
                    }
                    if (turnedIn.Confirm(finished?.Id) is not null && finished is { } done)
                    {
                        completed.Add(done.Name);
                        break;
                    }
                    // All accepted: plan again, so Questionable gets them back as plain priority quests to do in order.
                    if (accepting.Count > 0 && await Game.Run(() => accepting.All(IsAccepted)).ConfigureAwait(false))
                        break;
                    var on = (batch.FirstOrDefault(q => q.QuestionableId == s.Current) ?? first).Name;
                    switch (await look.Judge(s, on).ConfigureAwait(false))
                    {
                        case QuestionableStopAction.Pause:
                            throw PlayerStopped(on, ct);
                        case QuestionableStopAction.Fail:
                            throw new ToolException(await Game.Run(() => OnlySetAsideLeft(batch, noPath, null) ?? StoppedOnItsOwn(on, s.StopKind)).ConfigureAwait(false));
                    }
                    elsewhereSince = s.Current is { Length: > 0 } c && !ids.Contains(c) ? elsewhereSince ?? DateTime.UtcNow : null;
                    if (DateTime.UtcNow - elsewhereSince > TimeSpan.FromSeconds(30))
                        throw new ToolException(await Game.Run(() => OnlySetAsideLeft(batch, noPath, s.Current)).ConfigureAwait(false)
                                                ?? $"Questionable turned to another quest ({s.Current}) instead of {first.Name}, so it was stopped.");
                }
            }
        }
        finally
        {
            await StopAfterFight(CancellationToken.None).ConfigureAwait(false);
            await Game.Run(() =>
            {
                if (!Loaded) return true;
                // Questionable clears the flag when it stops; set while it was stopped, it would outlast the run.
                if (stopArmed) QuestionableBridge.StopAfterCurrentQuest(false);
                // Also clears the accept-only flags.
                QuestionableBridge.ClearPriority();
                if (QuestionablePriority.Decode(backup).Count > 0) QuestionableBridge.ImportPriority(backup);
                return true;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>How often a run looks at Questionable.</summary>
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

    /// <summary>How long the character may stand still, not busy, before the job's log says so, and a duty is taken as the player's.</summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(2);

    /// <summary>Busy in a way that is progress without moving: talking, fighting, a cutscene, a zone change, gathering, crafting.</summary>
    private static bool Busy()
    {
        var c = Svc.Condition;
        return c[ConditionFlag.InCombat] || c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.OccupiedInQuestEvent] || c[ConditionFlag.OccupiedInCutSceneEvent]
               || c[ConditionFlag.Occupied] || c[ConditionFlag.Occupied30] || c[ConditionFlag.Occupied33] || c[ConditionFlag.Occupied38] || c[ConditionFlag.Occupied39]
               || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78] || c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51]
               || c[ConditionFlag.Casting] || c[ConditionFlag.Gathering] || c[ConditionFlag.Crafting] || c[ConditionFlag.BoundByDuty];
    }

    /// <summary>
    /// Hands Questionable a character it can move, before every start. A window that holds the character (the retainer list
    /// AutoRetainer opens at a bell, a shop) is closed: Questionable waits while the character is occupied and closes no window it
    /// did not open, so it would wait for good. The game's idle camera (<see cref="IdleCamera"/>) is ended: started during it,
    /// Questionable stood still at its first mount-up ("Want to use mount") until a key press ended the camera, and the stall check
    /// counts the camera as busy, so nothing noticed. The game clears the camera's flag a frame later, hence the short wait.
    /// </summary>
    private static async Task HandOver(CancellationToken ct)
    {
        if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false)) await Recovery.Run(ct).ConfigureAwait(false);
        if (await Game.Run(IdleCamera.Leave).ConfigureAwait(false)) await Task.Delay(250, ct).ConfigureAwait(false);
    }

    /// <summary>Waits until the character is out of combat (Questionable keeps fighting), then stops Questionable. True if it waited for a fight.</summary>
    private static async Task<bool> StopAfterFight(CancellationToken ct)
    {
        var fought = false;
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(10);
        while (DateTime.UtcNow < until && await Game.Run(() => Svc.Condition[ConditionFlag.InCombat]).ConfigureAwait(false))
        {
            fought = true;
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        await Game.Run(() =>
        {
            if (!Loaded || !IsRunning()) return true;
            currentStory?.HoldBeforeStop();
            QuestionableBridge.Stop();
            return true;
        }).ConfigureAwait(false);
        return fought;
    }

    // ------------------------------------------------------------------ Planning (framework thread)

    /// <summary>
    /// Sets Questionable's "stop after the current quest" flag for the round's last quest (<see cref="RoundEnd.Arm"/>): the last of
    /// those not <paramref name="done"/> (finished, or set aside). The quest it is set for, or null. Framework thread.
    /// </summary>
    private static QuestInfo? ArmStopAfterRound(IReadOnlyList<QuestInfo> batch, IReadOnlySet<uint> noPath, string? current, Func<QuestInfo, bool> done)
    {
        var left = RoundEnd.Left(batch, done, noPath);
        if (!RoundEnd.Arm(left, current, left.Count == 1 && IsAccepted(left[0]))) return null;
        QuestionableBridge.StopAfterCurrentQuest(true);
        return left[0];
    }

    /// <summary>The step Questionable is on, or null without one. Framework thread.</summary>
    private static QuestionableBridge.StepData? CurrentStep() => QuestionableBridge.CurrentStep();

    /// <summary>The step Skip was last pressed at, per run of quests (pressed once per step), so a later run looks at its steps afresh.</summary>
    private sealed class StepSkips
    {
        public string? LastSkipped;
    }

    /// <summary>
    /// When Questionable waits at a manual "meld materia on X" step and an X in the bags, armoury or worn gear already carries
    /// materia, presses its Skip (SkipStep on its IPC) once. Returns what it did, or null. Framework thread.
    /// </summary>
    private static string? SkipDoneMeld(StepSkips skips)
    {
        if (CurrentStep() is not { } step || step.Key == skips.LastSkipped) return null;
        if (ManualStep.MeldItem(step.InteractionType, step.Comment) is not { } itemName || !HasMelded(itemName)) return null;
        if (!QuestionableBridge.SkipStep()) return null;
        skips.LastSkipped = step.Key;
        return $"Questionable waited for \"{step.Comment}\"; {itemName} already carries materia, so its step was skipped.";
    }

    /// <summary>What to tell the player when Questionable leaves its current step to them. Framework thread.</summary>
    private static string WaitsForYou(string quest)
    {
        var step = CurrentStep();
        var what = step?.InteractionType switch
        {
            "Duty" => "a duty it cannot run",
            "SinglePlayerDuty" => "a quest battle it cannot run",
            _ => "a step to do by hand",
        };
        return $"Questionable waits for you on {quest}: {what}" + (step?.Comment is { Length: > 0 } c ? $" (\"{c}\")." : ".") +
               " Do that step yourself (a duty also with AutoDuty), then start again.";
    }

    /// <summary>" Its task: X (next: …)." for a message, or "" when it runs none.</summary>
    private static string OnTask()
    {
        var task = QuestionableBridge.CurrentTask();
        var next = QuestionableBridge.RemainingTasks().FirstOrDefault();
        return task is { Length: > 0 } ? $" Its task: {task}" + (next is null ? "." : $" (next: {next}).")
             : next is null ? "" : $" It has no task running (next: {next}).";
    }

    /// <summary>Whether a piece of gear of that name (bags, armoury, worn) has materia melded. Framework thread.</summary>
    private static unsafe bool HasMelded(string itemName)
    {
        var im = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        var containers = new[]
        {
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.Inventory1, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.Inventory2,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.Inventory3, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.Inventory4,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.EquippedItems, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryMainHand,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryOffHand, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryHead,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryBody, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryHands,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryLegs, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryFeets,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryEar, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryNeck,
            FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryWrist, FFXIVClientStructs.FFXIV.Client.Game.InventoryType.ArmoryRings,
        };
        foreach (var type in containers)
        {
            var c = im->GetInventoryContainer(type);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || slot->Materia[0] == 0) continue;
                if (string.Equals(Items.Name(slot->ItemId), itemName, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    private static void Refuse(IReadOnlyList<string> problems)
    {
        if (problems.Count > 0) throw new ToolException(string.Join(" ", problems));
    }

    /// <summary>The planned quests Questionable has no path for.</summary>
    private static List<QuestInfo> Unsupported(IReadOnlyList<QuestInfo> quests) => quests.Where(q => !KnownToQuestionable(q.Id)).ToList();

    private static List<string>? Duties(IReadOnlyList<QuestInfo> quests)
    {
        var sheet = Svc.Data.GetExcelSheet<Quest>();
        var names = quests.SelectMany(q => sheet.GetRow(q.Id).InstanceContent.Where(i => i.RowId != 0).Select(i => DutyName(i.RowId)))
                          .OfType<string>().Distinct().ToList();
        return names.Count > 0 ? names : null;
    }

    /// <summary>
    /// The duty a set-aside quest waits on: the quest's duty column, else its script's INSTANCEDUNGEONn / INSTANCE_CONTENTn parameter
    /// (Unidentified Flying Object names Dun Scaith only there). Not for <see cref="Duties"/> in general: other script parameters name
    /// a dungeon the quest only unlocks. Game data only: any thread.
    /// </summary>
    private static string? SetAsideDuty(QuestInfo q) =>
        Duties([q])?.FirstOrDefault()
        ?? Svc.Data.GetExcelSheet<Quest>().GetRow(q.Id).QuestParams
              .Where(p => System.Text.RegularExpressions.Regex.IsMatch(p.ScriptInstruction.ExtractText(), @"^(INSTANCEDUNGEON|INSTANCE_CONTENT)\d+$"))
              .Select(p => DutyName(p.ScriptArg)).OfType<string>().FirstOrDefault();

    private static Dictionary<uint, string>? dutyNames;

    /// <summary>A duty's name by its InstanceContent row (its ContentFinderCondition's), or null. Game data only: any thread.</summary>
    private static string? DutyName(uint instanceContent)
    {
        dutyNames ??= Svc.Data.GetExcelSheet<ContentFinderCondition>().Where(c => c.ContentLinkType == 1 && c.Content.RowId != 0)
                         .GroupBy(c => c.Content.RowId).ToDictionary(g => g.Key, g => g.First().Name.ExtractText());
        return dutyNames.TryGetValue(instanceContent, out var name) && name.Length > 0 ? Game.Clean(name) ?? name : null;
    }

    private static string LevelWarning(IReadOnlyList<QuestInfo> quests)
    {
        var level = (int)(Svc.Objects.LocalPlayer?.Level ?? 0);
        var high = quests.FirstOrDefault(q => q.Level > level);
        return high is null ? "" : $" {high.Name} needs level {high.Level}; the current job is level {level}.";
    }

    // ------------------------------------------------------------------ Game data and state (framework thread)

    private static QuestInfo? Find(uint id) => Svc.Data.GetExcelSheet<Quest>().GetRowOrDefault(id) is { } q && q.RowId != 0 ? ToInfo(q) : null;

    private static QuestInfo ToInfo(Quest q) => new(q.RowId, Game.Clean(q.Name.ExtractText()) ?? $"Quest {q.RowId & 0xFFFF}")
    {
        Previous = q.PreviousQuest.Select(p => p.RowId).ToList(),
        PreviousJoin = (QuestJoin)q.PreviousQuestJoin,
        Locks = q.QuestLock.Select(p => p.RowId).ToList(),
        LockJoin = (QuestJoin)q.QuestLockJoin,
        Level = q.ClassJobLevel[0],
        MainScenario = q.JournalGenre.ValueNullable?.Icon == MainScenarioIcon,
        Society = (byte)q.BeastTribe.RowId,
        SocietyRank = (byte)q.BeastReputationRank.RowId,
        Repeatable = q.IsRepeatable,
        Kind = q.JournalGenre.ValueNullable?.JournalCategory.ValueNullable is { } category ? QuestKinds.OfSection(category.JournalSection.RowId) : null,
        Issuer = q.IssuerStart.RowId,
        IssuerLevel = q.IssuerLocation.RowId,
    };

    /// <summary>Quests by id (the sheet row, or the quest number) or name: exact names first, else names containing the text.</summary>
    private static List<QuestInfo> FindQuests(string query)
    {
        var sheet = Svc.Data.GetExcelSheet<Quest>();
        if (uint.TryParse(query.Trim(), out var id))
            return Find(id < 65536 ? id + 65536 : id) is { } byId ? [byId] : [];
        var named = sheet.Where(q => q.Name.ExtractText().Length > 0).Select(q => (Quest: q, Name: Game.Clean(q.Name.ExtractText()) ?? "")).ToList();
        var exact = named.Where(n => n.Name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return (exact.Count > 0 ? exact : named.Where(n => Game.Matches(n.Name, query.Trim())).Take(20).ToList()).Select(n => ToInfo(n.Quest)).ToList();
    }

    private sealed record Tribe(byte Id, string Name);

    private static Tribe FindTribe(string query)
    {
        var tribes = Svc.Data.GetExcelSheet<BeastTribe>().Where(t => t.RowId != 0)
                        .Select(t => new Tribe((byte)t.RowId, Game.TitleCase(t.Name.ExtractText()))).ToList();
        query = query.Trim();
        if (byte.TryParse(query, out var id) && tribes.FirstOrDefault(t => t.Id == id) is { } byId) return byId;
        // "Sylph" for "sylphs", "Moogle" for "moogles".
        return tribes.FirstOrDefault(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
               ?? tribes.FirstOrDefault(t => Game.Matches(t.Name, query) || Game.Matches(query, t.Name.TrimEnd('s')))
               ?? throw new ToolException($"No allied society named '{query}'. They are: {string.Join(", ", tribes.Select(t => t.Name))}.");
    }

    private static IEnumerable<QuestInfo> TribeQuests(byte tribe) =>
        Svc.Data.GetExcelSheet<Quest>().Where(q => q.BeastTribe.RowId == tribe && q.Name.ExtractText().Length > 0).Select(ToInfo);

    /// <summary>The first quest of an allied society: the one that unlocks it.</summary>
    private static QuestInfo? TribeUnlockQuest(byte tribe) =>
        TribeQuests(tribe).Where(q => !q.Repeatable && !IsComplete(q.Id)).OrderBy(q => q.SocietyRank).ThenBy(q => q.Id).FirstOrDefault();

    private sealed record Reputation(int Rank, string RankName, int Value, int Needed);

    private static unsafe Reputation TribeRank(byte tribe)
    {
        var ps = PlayerState.Instance();
        var rank = ps->GetBeastTribeRank(tribe);
        return new Reputation(rank, Svc.Data.GetExcelSheet<BeastReputationRank>().GetRowOrDefault(rank)?.Name.ExtractText() ?? "",
                              ps->GetBeastTribeCurrentReputation(tribe), ps->GetBeastTribeNeededReputation(tribe));
    }

    private static unsafe int Allowances() => (int)QuestManager.Instance()->GetBeastTribeAllowance();

    private static bool IsComplete(uint id) => QuestManager.IsQuestComplete((ushort)(id & 0xFFFF));

    private static unsafe bool IsAccepted(QuestInfo q) => QuestManager.Instance()->IsQuestAccepted((ushort)(q.Id & 0xFFFF));

    /// <summary>An accepted quest's sequence in the journal.</summary>
    private static byte Sequence(QuestInfo q) => QuestManager.GetQuestSequence((ushort)(q.Id & 0xFFFF));

    /// <summary>
    /// A quest a plan leaves out: <see cref="Finished"/>. The game's completed flag alone is not enough: a daily keeps it from the first
    /// time it was ever done, also while it is accepted again and half done.
    /// </summary>
    private static bool Done(uint id) => Find(id) is { } q ? Finished(q) : IsComplete(id);

    /// <summary>A planned quest that is done: turned in (out of the journal) and completed, or for a daily, completed today.</summary>
    private static unsafe bool Finished(QuestInfo q) =>
        QuestDone.Finished(q.Repeatable, IsComplete(q.Id), q.Repeatable && QuestManager.Instance()->IsDailyQuestCompleted((ushort)(q.Id & 0xFFFF)), IsAccepted(q));

    private static bool Ready(QuestInfo q) => QuestionableBridge.IsReadyToAccept(q.QuestionableId);

    /// <summary>
    /// Whether Questionable can accept a quest now: ready for the current job, or only above its level, as Questionable then switches
    /// to a job that has the level (Interact.cs, SwitchToAcceptJob). Its IsReadyToAcceptQuest judges by the current job alone.
    /// Framework thread.
    /// </summary>
    private static bool CanAccept(QuestInfo q) =>
        Ready(q) || q.Level > (Svc.Objects.LocalPlayer?.Level ?? 0) && !IsAccepted(q) && !IsComplete(q.Id) &&
        !QuestionableBridge.Locked(q.QuestionableId).Locked && !QuestionableBridge.IsUnobtainable(q.QuestionableId);

    /// <summary>Whether Questionable has a path for a quest.</summary>
    private static bool KnownToQuestionable(uint id) => QuestionableBridge.HasQuestPath((id & 0xFFFF).ToString());

    private static unsafe QuestInfo? NextMainScenarioQuest()
    {
        var tree = AgentScenarioTree.Instance();
        if (tree == null || tree->Data == null) return null;
        var id = tree->Data->MainScenarioQuestIds[0];
        return id == 0 ? null : Find(id + 65536u);
    }

    private static object Describe(QuestInfo q) => new
    {
        questId = q.Id,
        name = q.Name,
        level = q.Level,
        mainScenario = q.MainScenario ? true : (bool?)null,
        daily = q.Repeatable ? true : (bool?)null,
        rankUp = q.Society != 0 && !q.Repeatable ? true : (bool?)null,
    };

    private static object Status()
    {
        if (!Loaded) return new { loaded = false };
        RequireLoaded();
        var running = IsRunning();
        var current = QuestionableBridge.CurrentQuestId();
        var priority = QuestionablePriority.Decode(QuestionableBridge.ExportPriority());
        var tribes = Svc.Data.GetExcelSheet<BeastTribe>().Where(t => t.RowId != 0)
                        .Select(t => (Name: Game.TitleCase(t.Name.ExtractText()), Rep: TribeRank((byte)t.RowId)))
                        .Where(t => t.Rep.Rank > 0)
                        .Select(t => new { tribe = t.Name, rank = t.Rep.RankName, reputation = t.Rep.Value, needed = t.Rep.Needed })
                        .ToList();
        return new
        {
            loaded = true,
            running,
            tasks = new { current = QuestionableBridge.CurrentTask() is { Length: > 0 } task ? task : null, remaining = QuestionableBridge.RemainingTasks().Take(10) },
            lastStop = !running && QuestionableBridge.StopReason() is { Length: > 0 } reason ? new { kind = QuestionableBridge.StopKind(), reason } : null,
            currentQuest =current is { Length: > 0 } && ushort.TryParse(current, out var c) && Find(c + 65536u) is { } cq ? Describe(cq) : current,
            priorityList = priority.Select(p => ushort.TryParse(p, out var n) && Find(n + 65536u) is { } q ? q.Name : p).ToList(),
            nextMainScenarioQuest = NextMainScenarioQuest() is { } msq ? Describe(msq) : null,
            alliedSocietyAllowances = Allowances(),
            alliedSocieties = tribes,
        };
    }

    // ------------------------------------------------------------------ Questionable

    internal static bool Loaded => QuestionableBridge.Loaded;

    private static void RequireLoaded()
    {
        if (!Loaded) throw new ToolException("Questionable is not loaded.");
        if (QuestionableBridge.Version is var version && !QuestionableVersion.Supported(version))
            throw new ToolException($"XIV MCP needs Questionable {QuestionableVersion.Required} or newer; this is Questionable {version}.");
    }

    private static bool IsRunning() => QuestionableBridge.IsRunning();

    private static string Join(IEnumerable<string> names, string last = "and")
    {
        var list = names.ToList();
        return list.Count <= 1 ? string.Join("", list) : string.Join(", ", list.Take(list.Count - 1)) + $" {last} " + list[^1];
    }
}

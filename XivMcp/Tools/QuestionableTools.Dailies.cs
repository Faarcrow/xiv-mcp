using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Allied society quests with Questionable's Do dailies (StartDailies): it plans the day itself (unlock and rank-up quests first, a
/// society's dailies accepted in one visit, the allowances spread over the societies in the order given). XIV MCP starts it, watches
/// it as it watches quest rounds, adds up its results across the job's own restarts, and leaves story choices to the player first.
/// </summary>
internal static partial class QuestionableTools
{
    /// <summary>The allied societies a call names: 'tribes' (one or several, in order) and 'tribe' (one).</summary>
    private static List<string> TribeNames(ToolArgs args)
    {
        var names = args.StringList("tribes");
        if (args.String("tribe") is { Length: > 0 } one) names.Insert(0, one);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>do_tribe_dailies: the preview, and a job that runs Do dailies for the societies it can run unattended.</summary>
    private static async Task<object?> StartTribeDailies(ToolArgs args, JobManager jobs, string? client)
    {
        var names = TribeNames(args);
        if (names.Count == 0) throw new ToolException("Name the allied societies in 'tribes' (or one in 'tribe').");
        var (plan, watch) = await Game.RunLoggedIn(() =>
        {
            RequireLoaded();
            return (PlanDailies(names.Select(FindTribe).DistinctBy(t => t.Id).ToList()), ParseWatch(args));
        }).ConfigureAwait(false);
        if (args.Bool("dry_run", false)) return new { dryRun = true, plan = plan.View };
        if (plan.StopReason is { } stop && plan.NothingToDo)
            throw new ToolException($"Do dailies would stop before doing anything: \"{stop}\"");
        if (plan.NothingToDo)
            return new
            {
                done = true,
                message = plan.AllowancesLeft == 0 ? "No allied society allowances are left today, and no rank-up quest is open. They come back at the daily reset (15:00 UTC)."
                                                   : "Do dailies has nothing to do for these societies today.",
                plan = plan.View,
            };
        var launch = jobs.StartOrInsert("do_tribe_dailies", $"Allied society quests: {Join(plan.Run.Select(t => t.Name))}",
            [new JobManager.Step
            {
                Id = "quests", Tool = "do_quests",
                Args = new JsonObject
                {
                    ["tribes"] = new JsonArray([.. plan.Run.Select(t => (JsonNode)t.Id.ToString())]),
                    ["timeout_minutes"] = args.Int("timeout_minutes", 240, 5, 1440),
                    ["watch"] = watch.Any ? watch.ToJson() : null,
                },
                Note = $"Do dailies for {Join(plan.Run.Select(t => t.Name))}" + (plan.Choices.Count > 0 ? ", your story choice first" : ""),
            }], client);
        return new { started = launch.Started, added = launch.AddedText, plan = plan.View, next = launch.Next };
    }

    /// <summary>The societies Do dailies runs, the story choices the player makes first, and the preview as the result shows it.</summary>
    private sealed record DailiesRun(IReadOnlyList<Tribe> Run, IReadOnlyList<IReadOnlyList<QuestInfo>> Choices, object View, bool NothingToDo, int AllowancesLeft,
                                     string? StopReason);

    /// <summary>
    /// Asks Do dailies what it would do. Story quests among its first ones that shut each other out (<see cref="StoryChoice"/>) are
    /// the player's choice, made before Do dailies runs (<see cref="QuestionableWorkarounds.LeaveStoryChoice"/>). Framework thread.
    /// </summary>
    private static DailiesRun PlanDailies(IReadOnlyList<Tribe> tribes)
    {
        var preview = Preview(tribes);
        var choices = Choices(preview);
        var allowances = Allowances();
        object View() => new
        {
            societies = tribes.Select(t => TribeRank(t.Id) is var r ? new { tribe = t.Name, rank = r.RankName, reputation = r.Value, needed = r.Needed } : null).ToList(),
            allowancesLeft = allowances,
            firstTheseStoryQuests = Names(preview.RankUps),
            dailies = Names(preview.Planned),
            notAccepted = Reasons(preview.NotAccepted),
            acceptedButCannotFinish = Reasons(preview.Unfinished),
            leftOut = preview.Societies.Count > 0 ? preview.Societies.Select(p => new { tribe = TribeDisplayName(p.Key), why = p.Value }).ToList() : null,
            wouldStopBecause = preview.StopReason,
            yourChoiceFirst = choices.Count > 0
                ? choices.Select(c => new
                {
                    choice = c.Select(q => q.Name).ToList(),
                    how = "Taking one shuts the other out for good, so the choice is yours: XIV MCP takes you to each giver in turn until you take " +
                          "one, has Questionable do that quest, then runs Do dailies.",
                }).ToList()
                : null,
        };
        return new(tribes, choices, View(), preview.RankUps.Count == 0 && preview.Planned.Count == 0, allowances, preview.StopReason);
    }

    /// <summary>The story choices among Do dailies' first quests (<see cref="StoryChoice"/>). Framework thread.</summary>
    private static IReadOnlyList<IReadOnlyList<QuestInfo>> Choices(DailiesPreview preview) =>
        StoryChoice.Groups(preview.RankUps.Select(QuestByNumber).OfType<QuestInfo>());

    private static DailiesPreview Preview(IReadOnlyList<Tribe> tribes) =>
        DailiesPreview.Parse(QuestionableBridge.PreviewDailies(tribes.Select(t => t.Id)))
        ?? throw new ToolException("Questionable gave no preview of Do dailies. Is a character logged in?");

    /// <summary>
    /// do_quests with 'tribes': starts Do dailies and watches it until it finishes. Its result covers only its last start, so the
    /// results of the job's runs (a stop by the player pauses the job, and resuming starts Do dailies again) are added up in the job
    /// step's memory (<see cref="DailiesTally"/>), with each society's reputation from the first run. A story choice that opens during
    /// the run (a rank-up on the way makes one ready) is not left to Do dailies either: Questionable is stopped as it turns to one of
    /// its quests, before it travels or talks, and Do dailies starts again after the player has chosen. The run is for one game day:
    /// at the daily reset the quests already accepted are finished and no new ones taken (<c>FinishDay</c>).
    /// </summary>
    private static async Task<object> RunDailies(IReadOnlyList<Tribe> tribes, TimeSpan timeout, WorkaroundLog workarounds, StoryWatch? story,
                                                 CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        var memory = JobManager.Instance?.StepMemory(ToolName, lend: false);
        var tally = DailiesTally.FromJson(memory?["dailies"] as JsonObject);
        var before = memory?["reputation"] as JsonObject ?? await Game.Run(() => ReputationJson(tribes)).ConfigureAwait(false);
        // The game day the job is for ends at the next daily reset, kept across the job's own restarts (a retry or a resume after it).
        var dayEnds = memory?["dayEnds"] is JsonValue saved && saved.TryGetValue<string>(out var text)
                      && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : DailyReset.After(DateTime.UtcNow);
        void Save() => JobManager.Instance?.SetStepMemory(ToolName, new JsonObject
        {
            ["dailies"] = tally.ToJson(), ["reputation"] = before.DeepClone(), ["dayEnds"] = dayEnds.ToString("O", CultureInfo.InvariantCulture),
        });
        Save();
        var look = new RunLook(workarounds);
        var counted = true;
        // Set from Questionable's step changes (framework thread): the choice Do dailies turned to.
        IReadOnlyList<QuestInfo>? choiceAhead = null;
        var running = false;
        using var stepWatch = await Game.Run(() => QuestionableBridge.OnStepChanged((quest, _, _) =>
        {
            try
            {
                if (!running || choiceAhead is not null || !ushort.TryParse(quest, out var number) || QuestByNumber(number) is not { } q) return;
                var choice = StoryChoice.ChoiceOf(q, Find);
                if (choice.Count < 2 || choice.Any(c => IsAccepted(c) || IsComplete(c.Id))) return;
                choiceAhead = choice;
                Svc.Log.Information($"[MCP] Do dailies turned to {q.Name}, one of a story choice ({Join(choice.Select(c => c.Name), "or")}): stopping it.");
                Svc.Framework.RunOnTick(() => QuestionableBridge.Stop());
            }
            catch (Exception ex) { Svc.Log.Debug($"[MCP] Questionable's step: {ex.Message}"); }
        })).ConfigureAwait(false);

        async Task<DailiesOutcome?> Count()
        {
            counted = true;
            var outcome = await Game.Run(() => DailiesOutcome.Parse(QuestionableBridge.DailiesResult())).ConfigureAwait(false);
            if (outcome is not null) tally.Add(outcome);
            Save();
            return outcome;
        }

        // The daily reset came: Do dailies would start on the new day's allowances. Questionable is stopped (after a fight), the
        // societies' quests still in the journal are finished as a plain quest list, no new ones are taken, and the job ends.
        async Task<object> FinishDay()
        {
            running = false;
            await StopAfterFight(CancellationToken.None).ConfigureAwait(false);
            if (!counted) await Count().ConfigureAwait(false);
            var left = await Game.Run(() => AcceptedSocietyQuests(tribes)).ConfigureAwait(false);
            XivMcp.Jobs.CallStatus.Milestone("The daily reset (15:00 UTC) came: " +
                (left.Count > 0 ? $"finishing {Join(left.Select(q => q.Name))}, taking no new quests." : "no quest is left in the journal, so the job ends."));
            if (left.Count > 0)
            {
                Svc.Log.Information($"[MCP] Daily reset during Do dailies: finishing {Join(left.Select(q => q.Name))} without taking new quests.");
                // A daily handed in after the reset is not on the new day's list of completed dailies: out of the journal is done.
                await Run(() => left.Where(IsAccepted).ToList(), timeout, workarounds, story, ct, isDone: q => !IsAccepted(q)).ConfigureAwait(false);
                await Game.Run(() => { tally.MarkDone(left.Where(q => !IsAccepted(q)).Select(q => (ushort)(q.Id & 0xFFFF))); return true; }).ConfigureAwait(false);
                Save();
            }
            return await Game.Run(() => DailiesResult(tribes, tally, before, workarounds, dayTurned: true)).ConfigureAwait(false);
        }

        try
        {
            while (true)
            {
                if (DateTime.UtcNow >= dayEnds) return await FinishDay().ConfigureAwait(false);
                // A story choice is the player's, made first: Do dailies would take the nearer giver's. Questionable then does the quest
                // taken (its story watched as asked), so the other is shut out before Do dailies runs. No time limit counts the choice.
                var choosing = DateTime.UtcNow;
                var choices = await Game.Run(() =>
                {
                    var listed = Choices(Preview(tribes));
                    // The choice Do dailies turned to in the last round, also when its preview does not list both quests of it.
                    return choiceAhead is { } found && !found.Any(c => IsAccepted(c) || IsComplete(c.Id))
                           && !listed.Any(c => c.Select(q => q.Id).ToHashSet().SetEquals(found.Select(q => q.Id)))
                        ? [.. listed, found]
                        : listed;
                }).ConfigureAwait(false);
                foreach (var choice in choices)
                {
                    var taken = await OfferChoice(choice, workarounds, ct).ConfigureAwait(false);
                    await Run(() => Finished(taken) ? Array.Empty<QuestInfo>() : new[] { taken }, timeout, workarounds, story, ct).ConfigureAwait(false);
                }
                until += DateTime.UtcNow - choosing;

                if (story is not null) until += await story.WaitOutAsync(ct).ConfigureAwait(false);
                await HandOver(ct).ConfigureAwait(false);
                await Game.Run(() =>
                {
                    if (IsRunning()) throw new ToolException("Questionable is already running. stop_questing stops it.");
                    choiceAhead = null;
                    if (!QuestionableBridge.StartDailies(tribes.Select(t => t.Id)))
                        throw new ToolException("Questionable did not start Do dailies. Its chat says why (another run, or a society it does not know).");
                    running = true;
                    counted = false;
                    return true;
                }).ConfigureAwait(false);
                look.NewRound();
                System.Numerics.Vector3? lastPosition = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow > until) throw new ToolException($"Do dailies was not done after {timeout.TotalMinutes:0} minutes.{Summary(tally)}");
                    await Task.Delay(LookEvery, ct).ConfigureAwait(false);
                    if (story?.PlayerInStory == true) until += LookEvery;
                    var now = await Game.Run(ReadLook).ConfigureAwait(false);
                    if (DateTime.UtcNow >= dayEnds) return await FinishDay().ConfigureAwait(false);
                    // Stopped for a story choice: once it has stopped, its result counts, and the next start offers the choice.
                    if (await Game.Run(() => choiceAhead).ConfigureAwait(false) is not null)
                    {
                        if (now.Running) continue;
                        running = false;
                        await Count().ConfigureAwait(false);
                        break;
                    }
                    var on = await Game.Run(() => QuestName(now.Current) ?? "Do dailies").ConfigureAwait(false);
                    XivMcp.Jobs.CallStatus.Set(now.Current is null ? "Picking the next daily" : $"Daily: {on}",
                                               activity: story?.PlayerInStory == true ? XivMcp.Jobs.Activities.Talk : QuestActivity(now, lastPosition));
                    lastPosition = now.Position;
                    var verdict = await look.Judge(now, on).ConfigureAwait(false);
                    if (verdict == QuestionableStopAction.Wait) continue;
                    running = false;
                    if (await Count().ConfigureAwait(false) is { Finished: true })
                        return await Game.Run(() => DailiesResult(tribes, tally, before, workarounds)).ConfigureAwait(false);
                    if (verdict == QuestionableStopAction.Pause) throw PlayerStopped(on, ct);
                    throw new ToolException(await Game.Run(() => StoppedOnItsOwn(on, now.StopKind)).ConfigureAwait(false) + Summary(tally));
                }
            }
        }
        finally
        {
            running = false;
            await StopAfterFight(CancellationToken.None).ConfigureAwait(false);
            // Stopped by stop_questing, cancel_job or a timeout: Questionable's result for this run is there once it stopped.
            if (!counted) await Count().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The job's result once Do dailies finished (or the day did, <paramref name="dayTurned"/>): every run added up, and each society's
    /// reputation then and now.
    /// </summary>
    /// <remarks>
    /// Quests accepted and not finished fall short: they stay in the journal, holding allowances. Not accepted (a rank, a quest that
    /// isn't offered) and societies left out are only reported, as are quests a daily reset kept from being taken.
    /// </remarks>
    private static object? DailiesResult(IReadOnlyList<Tribe> tribes, DailiesTally tally, JsonObject before, WorkaroundLog workarounds,
                                         bool dayTurned = false) => ToolOutcome.Of(new
    {
        done = true,
        dailyReset = dayTurned
            ? "The daily reset (15:00 UTC) came during the job: the quests accepted before it were finished, and no new ones were taken. " +
              "Start again for the new day's quests."
            : null,
        completedDailies = Names(tally.Done.Where(id => !tally.RankUps.Contains(id))),
        completedStoryQuests = tally.RankUps.Count > 0 ? Names(tally.RankUps) : null,
        acceptedButUnfinished = tally.Unfinished.Count > 0 ? Reasons(tally.Unfinished) : null,
        notAccepted = tally.NotAccepted.Count > 0 ? Reasons(tally.NotAccepted) : null,
        leftOut = tally.Societies.Count > 0 ? tally.Societies.Select(p => new { tribe = TribeDisplayName(p.Key), why = p.Value }).ToList() : null,
        runs = tally.Runs > 1 ? tally.Runs : (int?)null,
        reputation = tribes.Select(t => TribeRank(t.Id) is var r ? new
        {
            tribe = t.Name,
            before = before[t.Id.ToString()]?.ToString(),
            now = $"{r.RankName} {r.Value}/{r.Needed}",
        } : null).ToList(),
        workarounds = workarounds.Report(),
    }, tally.Unfinished.Select(p => new LeftOut(QuestByNumber(p.Key)?.Name ?? $"quest {p.Key}", $"accepted, not finished: {p.Value}", LeftOutCodes.Failed)).ToList(),
    () => $"Not finished: {tally.Unfinished.Count} accepted quest(s) still in the journal.");

    private static string Summary(DailiesTally tally) =>
        tally.Runs == 0 ? "" : $" Done so far: {tally.Done.Count(id => !tally.RankUps.Contains(id))} dailies and {tally.RankUps.Count} story quests.";

    private static JsonObject ReputationJson(IEnumerable<Tribe> tribes)
    {
        var json = new JsonObject();
        foreach (var t in tribes)
        {
            var r = TribeRank(t.Id);
            json[t.Id.ToString()] = $"{r.RankName} {r.Value}/{r.Needed}";
        }
        return json;
    }

    /// <summary>The quests of these societies in the journal now, dailies and story quests alike. Framework thread.</summary>
    private static List<QuestInfo> AcceptedSocietyQuests(IReadOnlyList<Tribe> tribes)
    {
        var ids = tribes.Select(t => (uint)t.Id).ToHashSet();
        return [.. Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Quest>().Where(q => ids.Contains(q.BeastTribe.RowId)).Select(ToInfo).Where(IsAccepted)];
    }

    /// <summary>A quest by Questionable's number ("3916"), or null. Framework thread.</summary>
    private static QuestInfo? QuestByNumber(ushort number) => Find(number + 65536u);

    private static string? QuestName(string? questionableId) =>
        ushort.TryParse(questionableId, out var n) && n > 0 ? QuestByNumber(n)?.Name ?? $"quest {n}" : null;

    private static List<string> Names(IEnumerable<ushort> ids) => [.. ids.Select(id => QuestByNumber(id)?.Name ?? $"quest {id}")];

    // Built on the framework thread, not when the result is written out.
    private static List<object> Reasons(IReadOnlyDictionary<ushort, string> reasons) =>
        [.. reasons.Select(p => (object)new { quest = QuestByNumber(p.Key)?.Name ?? $"quest {p.Key}", why = p.Value })];

    /// <summary>A society as Questionable names it ("VanuVanu", "Amaljaa") in the game's spelling ("Vanu Vanu", "Amalj'aa").</summary>
    private static string TribeDisplayName(string name)
    {
        static string Bare(string s) => new([.. s.Where(char.IsLetter)]);
        return Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.BeastTribe>().Where(t => t.RowId != 0)
                  .Select(t => Game.TitleCase(t.Name.ExtractText()))
                  .FirstOrDefault(t => Bare(t).Equals(Bare(name), StringComparison.OrdinalIgnoreCase)) ?? name;
    }
}

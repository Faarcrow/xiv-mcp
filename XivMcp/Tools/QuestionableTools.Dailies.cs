using System;
using System.Collections.Generic;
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
/// it as it watches quest rounds, adds up its results across the job's own restarts, and leaves story choices to the player.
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
        var plan = await Game.RunLoggedIn(() =>
        {
            RequireLoaded();
            return PlanDailies(names.Select(FindTribe).DistinctBy(t => t.Id).ToList());
        }).ConfigureAwait(false);
        if (args.Bool("dry_run", false)) return new { dryRun = true, plan = plan.View };
        if (plan.StopReason is { } stop && plan.NothingToDo)
            throw new ToolException($"Do dailies would stop before doing anything: \"{stop}\"");
        if (plan.Run.Count == 0)
            throw new ToolException("None of these societies can be done now. " + string.Join(" ", plan.Held.Select(h => h.Why)));
        if (plan.NothingToDo)
            return new
            {
                done = true,
                message = plan.AllowancesLeft == 0 ? "No allied society allowances are left today, and no rank-up quest is open. They come back at the daily reset (15:00 UTC)."
                                                   : "Do dailies has nothing to do for these societies today.",
                plan = plan.View,
            };
        var job = jobs.Start($"Allied society quests: {Join(plan.Run.Select(t => t.Name))}",
            [new JobManager.Step
            {
                Id = "quests", Tool = "do_quests",
                Args = new JsonObject
                {
                    ["tribes"] = new JsonArray([.. plan.Run.Select(t => (JsonNode)t.Id.ToString())]),
                    ["timeout_minutes"] = args.Int("timeout_minutes", 240, 5, 1440),
                },
                Note = $"Do dailies for {Join(plan.Run.Select(t => t.Name))}",
            }], client);
        return new { started = JobManager.Describe(job), plan = plan.View };
    }

    /// <summary>A society left out of Do dailies, and why (a story choice that is the player's).</summary>
    private sealed record HeldTribe(Tribe Tribe, IReadOnlyList<QuestInfo> Choice, string Why);

    /// <summary>The societies Do dailies runs, the ones held back, and the preview as the result shows it.</summary>
    private sealed record DailiesRun(IReadOnlyList<Tribe> Run, IReadOnlyList<HeldTribe> Held, object View, bool NothingToDo, int AllowancesLeft,
                                     string? StopReason);

    /// <summary>
    /// Asks Do dailies what it would do. A society whose open story quests include a choice between quests that shut each other out
    /// (<see cref="StoryChoice"/>) is held back: Do dailies would take the nearer giver's, a permanent choice that is the player's
    /// (<see cref="QuestionableWorkarounds.LeaveStoryChoice"/>). Framework thread.
    /// </summary>
    private static DailiesRun PlanDailies(IReadOnlyList<Tribe> tribes)
    {
        var all = Preview(tribes);
        var held = new List<HeldTribe>();
        foreach (var group in StoryChoice.Groups(all.RankUps.Select(QuestByNumber).OfType<QuestInfo>()))
            if (tribes.FirstOrDefault(t => t.Id == group[0].Society) is { } tribe && held.All(h => h.Tribe.Id != tribe.Id))
                held.Add(new(tribe, group, $"The {tribe.Name} offer a choice between {Join(group.Select(q => q.Name), "or")}: taking one shuts the " +
                                           "other out for good, and Do dailies would take the nearer one. Do that quest yourself, then their dailies can run."));
        var run = tribes.Where(t => held.All(h => h.Tribe.Id != t.Id)).ToList();
        var preview = held.Count == 0 ? all : run.Count > 0 ? Preview(run) : null;
        var allowances = Allowances();
        object View() => new
        {
            societies = tribes.Select(t => TribeRank(t.Id) is var r ? new { tribe = t.Name, rank = r.RankName, reputation = r.Value, needed = r.Needed } : null).ToList(),
            allowancesLeft = allowances,
            firstTheseStoryQuests = preview is null ? null : Names(preview.RankUps),
            dailies = preview is null ? null : Names(preview.Planned),
            notAccepted = preview is null ? null : Reasons(preview.NotAccepted),
            acceptedButCannotFinish = preview is null ? null : Reasons(preview.Unfinished),
            leftOut = preview?.Societies.Count > 0 ? preview.Societies.Select(p => new { tribe = TribeDisplayName(p.Key), why = p.Value }).ToList() : null,
            wouldStopBecause = preview?.StopReason,
            heldForYou = held.Count > 0 ? held.Select(h => new { tribe = h.Tribe.Name, choice = h.Choice.Select(q => q.Name).ToList(), why = h.Why }).ToList() : null,
        };
        return new(run, held, View(), preview is null || preview.RankUps.Count == 0 && preview.Planned.Count == 0, allowances, preview?.StopReason);
    }

    private static DailiesPreview Preview(IReadOnlyList<Tribe> tribes) =>
        DailiesPreview.Parse(QuestionableBridge.PreviewDailies(tribes.Select(t => t.Id)))
        ?? throw new ToolException("Questionable gave no preview of Do dailies. Is a character logged in?");

    /// <summary>
    /// do_quests with 'tribes': starts Do dailies and watches it until it finishes. Its result covers only its last start, so the
    /// results of the job's runs (a stop by the player pauses the job, and resuming starts Do dailies again) are added up in the job
    /// step's memory (<see cref="DailiesTally"/>), with each society's reputation from the first run.
    /// </summary>
    private static async Task<object> RunDailies(IReadOnlyList<Tribe> tribes, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        var memory = JobManager.Instance?.StepMemory(ToolName, lend: false);
        var tally = DailiesTally.FromJson(memory?["dailies"] as JsonObject);
        var before = memory?["reputation"] as JsonObject ?? await Game.Run(() => ReputationJson(tribes)).ConfigureAwait(false);
        void Save() => JobManager.Instance?.SetStepMemory(ToolName, new JsonObject { ["dailies"] = tally.ToJson(), ["reputation"] = before.DeepClone() });
        Save();
        var workarounds = new WorkaroundLog(PluginId, await Game.Run(() => QuestionableBridge.Version).ConfigureAwait(false));
        var look = new RunLook(workarounds);
        var counted = false;

        async Task<DailiesOutcome?> Count()
        {
            counted = true;
            var outcome = await Game.Run(() => DailiesOutcome.Parse(QuestionableBridge.DailiesResult())).ConfigureAwait(false);
            if (outcome is not null) tally.Add(outcome);
            Save();
            return outcome;
        }

        if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false))
        {
            await Recovery.Run(ct).ConfigureAwait(false);
            workarounds.Used(QuestionableWorkarounds.CloseBlockingWindow);
        }
        await LeaveIdleCamera(ct).ConfigureAwait(false);
        await Game.Run(() =>
        {
            if (IsRunning()) throw new ToolException("Questionable is already running. stop_questing stops it.");
            if (!QuestionableBridge.StartDailies(tribes.Select(t => t.Id)))
                throw new ToolException("Questionable did not start Do dailies. Its chat says why (another run, or a society it does not know).");
            return true;
        }).ConfigureAwait(false);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > until) throw new ToolException($"Do dailies was not done after {timeout.TotalMinutes:0} minutes.{Summary(tally)}");
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                var now = await Game.Run(ReadLook).ConfigureAwait(false);
                var on = await Game.Run(() => QuestName(now.Current) ?? "Do dailies").ConfigureAwait(false);
                var verdict = await look.Judge(now, on).ConfigureAwait(false);
                if (verdict == QuestionableStopAction.Wait) continue;
                if (await Count().ConfigureAwait(false) is { Finished: true })
                    return await Game.Run(() => DailiesResult(tribes, tally, before, workarounds)).ConfigureAwait(false);
                if (verdict == QuestionableStopAction.Pause) throw PlayerStopped(on, ct);
                throw new ToolException(await Game.Run(() => StoppedOnItsOwn(on, now.StopKind)).ConfigureAwait(false) + Summary(tally));
            }
        }
        finally
        {
            await StopAfterFight(CancellationToken.None).ConfigureAwait(false);
            // Stopped by stop_questing, cancel_job or a timeout: Questionable's result for this run is there once it stopped.
            if (!counted) await Count().ConfigureAwait(false);
        }
    }

    /// <summary>The job's result once Do dailies finished: every run added up, and each society's reputation then and now.</summary>
    private static object DailiesResult(IReadOnlyList<Tribe> tribes, DailiesTally tally, JsonObject before, WorkaroundLog workarounds) => new
    {
        done = true,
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
    };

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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using XivMcp.Crafting;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Tools that run until their work is done — meant as background job steps (start_job), where they may take hours. Called directly
/// they work too, within the client's own time limit. Cancelling (pause_job / cancel_job) stops the underlying plugin cleanly.
/// </summary>
internal static class LongRunningTools
{
    private const uint MinerJob = 16, BotanistJob = 17; // ClassJob rows

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        void RequireEnabled()
        {
            if (!config.AllowCraftingGathering)
                throw new ToolException("Crafting and gathering are denied. The player can allow the 'Artisan' or 'Gather & Chill' module in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "gather_until",
            Description = "Gathers items as Miner or Botanist with Gather & Chill until the bags hold the wanted quantities.\n" +
                          "'items': [{ item, quantity }], quantity being how many to have in the bags. Gather & Chill travels to the nodes " +
                          "and gathers in a job of its own that leaves your saved gather list alone; 'job' limits it to Miner or Botanist " +
                          "routes. An item none of whose zones has an attuned aetheryte is left out (Gather & Chill teleports), the rest gathered, and " +
                          "the outcome is partial naming it. Fails when Gather & Chill has no route for an item, when its job ends short (with its reason), when the " +
                          "bags are full, when the character stands idle for 'stall_minutes' with no count changing (default 6; waiting " +
                          "for a timed node never counts), and at the timeout. Meant as a job step: it can run for hours. Requires " +
                          "Gather & Chill and its module in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": { "type": "object", "properties": { "item": { "type": "string" }, "quantity": { "type": "integer" } }, "required": ["item", "quantity"] } },
                    "job": { "type": "string", "enum": ["miner", "botanist"], "description": "Only gather with this job's routes." },
                    "stall_minutes": { "type": "integer", "minimum": 0, "maximum": 240, "description": "Fail when the character stands idle this long with no count changing (default 6; 0 turns the check off). Waiting for a timed node never counts." },
                    "session_minutes": { "type": "integer", "minimum": 1, "description": "Gather for at most this long, then stop without failing (done=false), e.g. before a break; a later gather_until step carries on." },
                    "timeout_minutes": { "type": "integer", "description": "Give up after this long (default 600)." }
                  },
                  "required": ["items"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 600, 1, 24 * 60));
                var stallWindow = TimeSpan.FromMinutes(args.Int("stall_minutes", (int)GatherStallWatch.DefaultWindow.TotalMinutes, 0, 240));
                TimeSpan? session = args.Node("session_minutes") is null ? null : TimeSpan.FromMinutes(args.Int("session_minutes", 60, 1, 24 * 60));
                uint? job = args.String("job")?.ToLowerInvariant() switch { "miner" => MinerJob, "botanist" => BotanistJob, null => null, var j => throw new ToolException($"Unknown job '{j}'.") };
                var items = args.Node("items") as JsonArray is { Count: > 0 } list ? list : throw new ToolException("Give 'items'.");
                await Task.Run(() => TimedOnlyItems.Value, ct).ConfigureAwait(false);
                // A job of an earlier step settles a few seconds after it was cancelled (travel, the node's window).
                for (var i = 0; i < 20 && await Game.Run(() => GatherChillBridge.Busy).ConfigureAwait(false); i++)
                    await Task.Delay(500, ct).ConfigureAwait(false);

                var (targets, need, leftOut) = await Game.RunLoggedIn(() =>
                {
                    GatherChillBridge.Require();
                    InventoryActionTools.EnsureNotBusy();
                    if (GatherChillBridge.Busy) throw new ToolException("Gather & Chill is gathering already. Stop it in its window first.");
                    var targets = new Dictionary<uint, int>();
                    foreach (var a in items.OfType<JsonObject>().Select(o => new ToolArgs(o)))
                        targets[Items.Resolve(a.String("item") ?? throw new ToolException("Each item needs 'item'.")).RowId] = a.Int("quantity", 1, 1, 99999);
                    var need = targets.Where(t => Items.CountInBags(t.Key) < t.Value).Select(t => (ItemId: t.Key, Amount: t.Value - Items.CountInBags(t.Key))).ToArray();
                    var noRoute = need.Where(n => !GatherChillBridge.CanGather(n.ItemId)).Select(n => Items.Name(n.ItemId)).ToList();
                    if (noRoute.Count > 0) throw new ToolException($"Gather & Chill has no route for {string.Join(", ", noRoute)}. Get those another way.");
                    // Gather & Chill teleports to the nodes: an item whose every zone has no attuned aetheryte is left out, so it doesn't
                    // keep trying (and the rest still gets gathered).
                    var leftOut = new Dictionary<uint, string>();
                    foreach (var (item, _) in need)
                        if (Reachability.GatheringZones(item) is { Count: > 0 } zones && zones.Select(Reachability.Why).ToList() is var why && why.All(w => w is not null))
                            leftOut[item] = string.Join("; ", why.Distinct());
                    if (leftOut.Count > 0 && leftOut.Count == need.Length)
                        throw new ToolException($"Gather & Chill can't get to {LeftOut(leftOut)}. Get those another way.");
                    foreach (var item in leftOut.Keys) targets.Remove(item);
                    return (targets, need.Where(n => !leftOut.ContainsKey(n.ItemId)).ToArray(), leftOut);
                }).ConfigureAwait(false);
                var started = DateTime.UtcNow;
                // Gathered what it could reach; the items out of reach are what it fell short on.
                var outOfReach = leftOut.Select(kv => new LeftOut(Items.Name(kv.Key), $"Gather & Chill can't get there: {kv.Value}", LeftOutCodes.OutOfReach)).ToList();
                object? Gathered(object data) => ToolOutcome.Of(data, outOfReach, () => $"Gathered what it could reach; not gathered: {ToolOutcome.List(outOfReach)}. Get those another way.");
                if (need.Length == 0)
                    return Gathered(new { done = true, gathered = Describe(targets, await Game.Run(() => Have(targets)).ConfigureAwait(false)), minutes = 0.0 });

                // A window that holds the character (the retainer list at a bell) keeps the gathering from starting.
                if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false)) await Recovery.Run(ct).ConfigureAwait(false);
                var gatherJob = await Game.Run(() =>
                {
                    var (result, id, message) = GatherChillBridge.StartList(need, job);
                    return result == GatherChillBridge.Start.Started ? id
                        : throw new ToolException($"Gather & Chill did not start gathering ({result}{(message.Length > 0 ? $": {message}" : "")}).");
                }).ConfigureAwait(false);
                var over = false;
                try
                {
                    string? lastProgress = null;
                    var stall = new GatherStallWatch(stallWindow, DateTime.UtcNow);
                    while (true)
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        var state = await Game.Run(() =>
                        {
                            var (jobState, _, _, message) = GatherChillBridge.Job(gatherJob);
                            var have = Have(targets);
                            // Gather & Chill's message does not change while it waits: standing still is waiting when only items of
                            // timed nodes are left.
                            var waiting = targets.Where(t => have[t.Key] < t.Value).All(t => TimedOnlyItems.Value.Contains(t.Key));
                            return (Have: have, Job: jobState, Message: message, Free: Items.FreeBagSlots(), Activity: GatherActivityNow(waiting),
                                    Moving: Svc.Condition[ConditionFlag.Mounted] || Svc.Condition[ConditionFlag.InFlight] || Navigation.Moving);
                        }).ConfigureAwait(false);
                        var missing = targets.Where(t => state.Have[t.Key] < t.Value).ToList();
                        // What it gathers now (the first item still missing), the items gathered of all wanted, and the session's end.
                        var next = missing.Count > 0 ? Items.Name(missing[0].Key) : null;
                        var (text, activity) = state.Activity.Waiting ? ($"Waiting for a timed node{(next is null ? "" : $" for {next}")}", XivMcp.Jobs.Activities.Wait)
                            : state.Moving ? ($"On the way to a node{(next is null ? "" : $" for {next}")}", XivMcp.Jobs.Activities.Ride)
                            : ($"Gathering {next ?? "the last items"}", XivMcp.Jobs.Activities.Gather);
                        XivMcp.Jobs.CallStatus.Set(text, targets.Sum(t => Math.Min(state.Have[t.Key], t.Value)), targets.Values.Sum(),
                                                   targets.Count == 1 ? null : "items", activity, session is { } ends ? started + ends : null);
                        var progress = string.Join(" · ", targets.Select(t => $"{Items.Name(t.Key)} {state.Have[t.Key]}/{t.Value}"));
                        if (progress != lastProgress) lastProgress = progress;
                        var minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1);
                        if (missing.Count == 0) return Gathered(new { done = true, gathered = Describe(targets, state.Have), minutes });
                        if (state.Job is GatherChillBridge.JobState.Succeeded or GatherChillBridge.JobState.Failed or GatherChillBridge.JobState.Cancelled
                            or GatherChillBridge.JobState.Unknown)
                        {
                            over = true;
                            throw new ToolException($"Gather & Chill's job ended ({state.Job}{(state.Message.Length > 0 ? $": {state.Message}" : "")}); still missing " +
                                                    $"{Missing(missing, state.Have)}.{LeftOutNote(leftOut)}");
                        }
                        if (state.Free == 0) throw new ToolException($"Bags are full; still missing {Missing(missing, state.Have)}.{LeftOutNote(leftOut)}");
                        // The session's time is up: what was asked (a job takes a break between sessions), not a shortfall.
                        if (session is { } s && DateTime.UtcNow - started > s)
                            return Gathered(new { done = false, session = "over", gathered = Describe(targets, state.Have), minutes,
                                                  leftOut = leftOut.Count > 0 ? LeftOut(leftOut) : null });
                        if (DateTime.UtcNow - started > timeout) throw new ToolException($"Timed out; still missing {Missing(missing, state.Have)}.{LeftOutNote(leftOut)}");
                        if (stall.Observe(DateTime.UtcNow, state.Have, state.Activity))
                        {
                            Svc.Log.Warning($"[MCP] gather_until: Gather & Chill idle for {stall.IdleFor(DateTime.UtcNow).TotalMinutes:0} min ({state.Message}); giving up.");
                            throw new ToolException(GatherStallWatch.Message(missing.Select(m => $"{m.Value - state.Have[m.Key]}x {Items.Name(m.Key)}"),
                                state.Message, stall.IdleFor(DateTime.UtcNow)) + LeftOutNote(leftOut));
                        }
                    }
                }
                finally
                {
                    if (!over)
                    {
                        await Game.Run(() => { GatherChillBridge.Cancel(gatherJob); return true; }).ConfigureAwait(false);
                        // Gather & Chill reports the job's end once travel and the node's window have settled.
                        for (var i = 0; i < 20 && await Game.Run(() => GatherChillBridge.Settling(gatherJob)).ConfigureAwait(false); i++)
                            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
                    }
                    // The goal can be reached in the middle of a node: leave it, or the next step (a craft) is refused.
                    try { await LeaveGatheringNode(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not leave the gathering node: {ex.Message}"); }
                }
            },
        };

        yield return new McpTool
        {
            Name = "run_crafting_list",
            Description = "Crafts an Artisan crafting list to the end and reports what was made per recipe; resumes where it stopped.\n" +
                          "'list': id or name (e.g. from prepare_craft_plan). First it checks the list against the bags: only the crafts " +
                          "they cover start (the list's own products counted); recipes left out (materials missing, no gear set for the " +
                          "job, a crafting log page not open, an equipment ingredient Artisan can't select) make the outcome partial, and " +
                          "nothing covered fails before anything is used. Items, crafts and HQ per recipe are counted as the products " +
                          "arrive. Fails when Artisan stops short of what was covered, saying why (what the bags lack, Artisan's words from " +
                          "chat), and when Artisan stays busy with no progress for 'stall_minutes' (default 5) or its Raphael solver works " +
                          "on one craft for 3 minutes: Artisan is stopped. When Artisan pauses its list by itself (the game refused its " +
                          "commands), the character is freed and the list resumed, twice at most. Cancelling stops Artisan. Meant as a job " +
                          "step: run again it continues instead of starting over, restoring the list's quantities afterwards. Requires " +
                          "Artisan and its module in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "list": { "type": "string", "description": "Artisan list id or name." },
                    "timeout_minutes": { "type": "integer", "description": "Stop Artisan and fail after this long (default 600)." },
                    "stall_minutes": { "type": "integer", "description": "Stop and fail when Artisan is busy but nothing is crafted (no bag count changes) for this long (default 5; 0 = never)." }
                  },
                  "required": ["list"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var listArg = args.String("list") ?? throw new ToolException("'list' is required.");
                var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 600, 1, 24 * 60));
                var stallAfter = TimeSpan.FromMinutes(args.Int("stall_minutes", 5, 0, 120));
                await ReadyToCraft(ct).ConfigureAwait(false);
                var (listId, listName, current, skipIfEnough, skipLiteral) = await Game.RunLoggedIn(() =>
                {
                    CraftGatherTools.RequireArtisan();
                    CraftGatherTools.EnsureArtisanIdle();
                    var lists = PluginTools.ReadPluginJson(CraftGatherTools.Artisan, null)["NewCraftingLists"] as JsonArray ?? [];
                    var list = CraftGatherTools.MatchList(lists, listArg) ?? throw new ToolException($"No Artisan list '{listArg}'.");
                    var counts = (list["Recipes"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(r => new RecipeCount(ItemSourceTools.UInt(r["ID"]), JsonNumber.Int(r["Quantity"]) ?? 0))
                        .Where(r => r.RecipeId != 0 && r.Crafts > 0).ToList();
                    if (Svc.PluginInterface.GetIpcSubscriber<bool>("Artisan.GetEnduranceStatus").InvokeFunc())
                        throw new ToolException("Artisan's Endurance mode is on; lists can't start while it is active.");
                    return (list["ID"]!.GetValue<int>(), list["Name"]?.ToString() ?? listArg, counts,
                            list["SkipIfEnough"]?.GetValue<bool>() == true, list["SkipLiteral"]?.GetValue<bool>() == true);
                }).ConfigureAwait(false);

                // Run again after a pause or failure (job resume / retry): Artisan would start the list from the top and craft
                // everything again, so the list is shrunk to what the earlier runs haven't made.
                const string tool = "run_crafting_list";
                var resume = CraftListResume.Plan(CraftListMemory.FromJson(JobManager.Instance?.StepMemory(tool)), listId, current);
                // Pre-flight: Artisan skips a recipe whose next craft it can't make and goes on, so a list started blind ends short after
                // using materials up. Only the crafts the bags cover now start (the list's own products counted); the rest is named.
                var remaining = resume.AllDone ? [] : CraftListResume.Remaining(resume.Original, resume.Done);
                // With the list's "skip items you already have enough of", Artisan crafts only until the bags hold enough: the coverage
                // counts the crafts it would really make.
                var coverage = await Game.RunLoggedIn(() => Coverage(remaining, skipIfEnough, skipLiteral)).ConfigureAwait(false);
                var gaps = coverage.Left.Select(g => new LeftOut($"{g.Crafts}x {g.Item}", Named(g.Why), g.Blocked ? LeftOutCodes.Refused : LeftOutCodes.Missing, g.Crafts)).ToList();
                if (!resume.AllDone && coverage.Covered.Count == 0 && gaps.Count > 0)
                    throw new ToolException($"Nothing on '{listName}' can be crafted now: {ToolOutcome.List(gaps)}.") { Cause = FailureCause.Missing, Details = new { left = gaps } };
                // Artisan runs exactly the crafts to make now. Written with "skip if enough" off: a shrunk list would otherwise want only
                // its new quantity, which the bags may already hold; the quantities and the setting come back afterwards.
                var toRun = resume.AllDone ? null : coverage.Covered.ToList();
                var written = current;
                string? resumeNote = null;
                if (toRun is { Count: > 0 } left && !left.SequenceEqual(current))
                {
                    await CraftGatherTools.WriteCraftingList(listId.ToString(), null, left.Select(r => (r.RecipeId, r.Crafts)).ToList(), append: false,
                                                             skipIfEnough: skipIfEnough ? false : null).ConfigureAwait(false);
                    await WaitForPlugin(CraftGatherTools.Artisan, ct).ConfigureAwait(false);
                    written = left;
                    resumeNote = resume.Shrink is null ? null : $"Continued an earlier run: the list was shrunk to the {remaining.Sum(r => r.Crafts)} craft(s) still missing.";
                }
                // Put back once, however the run ends (a retry matches the original list as well as the shrunk one).
                Task<string?>? restoring = null;
                Task<string?> Restore() => restoring ??= written.SequenceEqual(resume.Original) ? Task.FromResult<string?>(null)
                                                                                                : RestoreList(listId, resume.Original, skipIfEnough);
                // The crafts this run is to make, per recipe: what earlier runs made plus what the bags cover now.
                var expected = new Dictionary<uint, int>(resume.Done);
                foreach (var c in coverage.Covered) expected[c.RecipeId] = expected.GetValueOrDefault(c.RecipeId) + c.Crafts;

                var plan = await Game.RunLoggedIn(() =>
                {
                    CraftGatherTools.RequireArtisan();
                    var recipes = Svc.Data.GetExcelSheet<Recipe>();
                    var entries = new List<ListRecipe>();
                    var watched = new HashSet<uint>();
                    foreach (var r in resume.Original)
                    {
                        if (recipes.GetRowOrDefault(r.RecipeId) is not { } rec || rec.ItemResult.RowId == 0) continue;
                        entries.Add(new ListRecipe(rec.RowId, Items.Name(rec.ItemResult.RowId), rec.ItemResult.RowId, r.Crafts, Math.Max(1, (int)rec.AmountResult),
                                                   CraftPlanner.GearIngredientNames(rec)));
                        watched.Add(rec.ItemResult.RowId);
                        foreach (var (ing, _) in CraftPlanner.Ingredients(rec)) watched.Add(ing);
                    }
                    if (entries.Count == 0) throw new ToolException($"The Artisan list '{listName}' has no recipes.");
                    return (Id: listId, Name: listName, Entries: entries, Watched: watched.ToList(), Before: watched.ToDictionary(k => k, Items.CountInBags));
                }).ConfigureAwait(false);

                var started = DateTime.UtcNow;
                var progress = new CraftListProgress(plan.Entries, plan.Before, started, resume.Done);
                Dictionary<uint, int> Counts() => plan.Watched.ToDictionary(k => k, Items.CountInBags);
                var saved = progress.Done();
                void Remember(bool force = false)
                {
                    var done = progress.Done();
                    if (!force && done.SequenceEqual(saved)) return;
                    saved = done;
                    JobManager.Instance?.SetStepMemory(tool, new CraftListMemory(plan.Id, resume.Original, written, done).ToJson());
                }
                Remember(force: true);

                if (resume.AllDone || toRun is { Count: 0 })
                    return new { list = plan.Name, minutes = 0.0, crafted = Report(plan.Entries, progress), resumed = (string?)null,
                                 restored = await Restore().ConfigureAwait(false),
                                 note = (string?)(resume.AllDone ? "Every craft of this list was already made by an earlier run of this step."
                                                                 : "Nothing to craft: the bags hold enough of every item already (the list skips what you have enough of).") };

                try
                {
                    // Artisan skips a recipe it can't make and goes on with the next, saying why only in chat.
                    using var artisanSaid = new ArtisanChat();
                    var hqBefore = await Game.Run(() => plan.Entries.Select(e => e.ItemId).Distinct().ToDictionary(id => id, Items.CountHqInBags)).ConfigureAwait(false);
                    await Game.Run(() => { Svc.PluginInterface.GetIpcSubscriber<int, object>("Artisan.StartListById").InvokeAction(plan.Id); return true; }).ConfigureAwait(false);
                    await FollowArtisan(tool, plan.Name, progress, new CraftRunWatch(progress, started, stallAfter, timeout), Counts, () => Remember(), ct,
                                        artisanSaid).ConfigureAwait(false);
                    var hq = await Game.Run(() => hqBefore.ToDictionary(kv => kv.Key, kv => Math.Max(0, Items.CountHqInBags(kv.Key) - kv.Value))).ConfigureAwait(false);

                    // Everything this run was to make is made: done, or short of the crafts named before the start (left out).
                    var coveredMade = expected.All(kv => progress.CraftsDone(kv.Key) >= Math.Min(kv.Value, resume.Original.Where(r => r.RecipeId == kv.Key).Sum(r => r.Crafts)));
                    if (coveredMade)
                        return ToolOutcome.Of(new { list = plan.Name, minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1), crafted = Report(plan.Entries, progress, hq),
                                                    resumed = resumeNote, restored = await Restore().ConfigureAwait(false) },
                                              gaps, () => $"Crafted what the bags covered on '{plan.Name}'; not crafted: {ToolOutcome.List(gaps)}.");

                    if (!progress.MadeProgressThisRun && !progress.Finished)
                        throw new ToolException($"Artisan stopped without crafting anything from '{plan.Name}' (stopped at {progress.Current!.Item}: " +
                                                $"{await StopCause(progress.Current, artisanSaid).ConfigureAwait(false)})." +
                                                (GearIngredients.Note(progress.Current.GearIngredients) is { } manual ? " " + manual : ""));
                    // Stopping early is a failure: the steps after it (quests, turn-ins) would run short of the crafts still missing.
                    if (!progress.Finished)
                        throw new ToolException($"Artisan stopped early on '{plan.Name}', at {progress.Current!.Item}: not every craft was made " +
                                                $"({await StopCause(progress.Current, artisanSaid).ConfigureAwait(false)})." + progress.RunAgainNote());
                    return new { list = plan.Name, minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1), crafted = Report(plan.Entries, progress, hq),
                                 resumed = resumeNote, restored = await Restore().ConfigureAwait(false) };
                }
                finally { await Restore().ConfigureAwait(false); }
            },
        };
    }

    /// <summary>
    /// The pre-flight for a list's remaining crafts: per recipe what one craft takes and makes, and what blocks it whatever the bags
    /// hold (no gear set for its job, the crafting log page not open, an equipment ingredient Artisan can't select); then the crafts
    /// the bags cover, in list order. Framework thread.
    /// </summary>
    private static CoveragePlan Coverage(List<RecipeCount> remaining, bool skipIfEnough, bool skipLiteral)
    {
        var recipes = Svc.Data.GetExcelSheet<Recipe>();
        var jobs = Svc.Data.GetExcelSheet<ClassJob>();
        var currentJob = Svc.Objects.LocalPlayer?.ClassJob.RowId ?? 0;
        var entries = new List<CoverageEntry>();
        var watched = new HashSet<uint>();
        foreach (var r in remaining)
        {
            if (recipes.GetRowOrDefault(r.RecipeId) is not { } rec || rec.ItemResult.RowId == 0) continue;
            var job = jobs.GetRow(rec.CraftType.RowId + 8);
            var abbr = job.Abbreviation.ExtractText();
            var (opening, page) = RecipePages.Of(rec);
            var blocked = CraftLevel.Problem(abbr, Svc.PlayerState.GetClassJobLevel(job), rec.RecipeLevelTable.ValueNullable?.ClassJobLevel ?? 0, opening, page)
                          ?? (job.RowId != currentJob && !CraftPlanTools.HasGearset(job.RowId) ? $"no gear set for {abbr}: Artisan switches jobs by gear set" : null)
                          ?? (GearIngredients.Note(CraftPlanner.GearIngredientNames(rec)) is { } byHand ? byHand : null);
            var ingredients = CraftPlanner.Ingredients(rec).ToList();
            entries.Add(new CoverageEntry(rec.RowId, Items.Name(rec.ItemResult.RowId), rec.ItemResult.RowId, r.Crafts, Math.Max(1, (int)rec.AmountResult),
                                          ingredients, blocked));
            watched.Add(rec.ItemResult.RowId);
            foreach (var (item, _) in ingredients) watched.Add(item);
        }
        return CraftCoverage.Plan(entries, watched.ToDictionary(id => id, Items.CountInBags), skipIfEnough, skipLiteral);
    }

    /// <summary>A coverage gap's reason with its item named ("lacks 4 of item 5397" reads "lacks 4 White Ash Log"). Any thread.</summary>
    private static string Named(string why) =>
        System.Text.RegularExpressions.Regex.Replace(why, @"of item (\d+)", m => uint.TryParse(m.Groups[1].Value, out var id) ? Items.Name(id) : m.Value);

    /// <summary>
    /// Watches over Artisan while it crafts, from what it and the game say (<see cref="ArtisanChat"/>). When the game refuses its command
    /// the same way again and again (mounted, at the bell: Artisan retries for ever), the state broker gets the character on foot and free
    /// once, and the run fails with the game's words if that doesn't end it. When Artisan pauses its list by itself (too many errors in
    /// a row), the character is freed the same way and the list resumed, twice at most; a list the player paused is left paused.
    /// </summary>
    private sealed class ArtisanSupervisor(ArtisanChat said, CancellationToken ct)
    {
        private int pausesHandled;
        private int resumed;

        /// <summary>A craft landed: refusals before it are past.</summary>
        public void Landed()
        {
            lock (said.Refusals) said.Refusals.Progress();
        }

        /// <summary>True when it acted on a repeated refusal (the character was fixed); throws when the refusals go on after that.</summary>
        public async Task<bool> Refused(Func<Task> stop)
        {
            RefusalAction next;
            string? what;
            lock (said.Refusals) (next, what) = (said.Refusals.Next(), said.Refusals.Last);
            if (next == RefusalAction.None) return false;
            if (next == RefusalAction.Fail)
            {
                await stop().ConfigureAwait(false);
                throw new ToolException($"The game kept refusing Artisan's command: \"{what}\" ({RepeatedRefusal.Times} times in a row, also after getting the " +
                                        "character ready), so Artisan was stopped.") { Cause = FailureCause.GameRefused };
            }
            var ready = await Ready().ConfigureAwait(false);
            XivMcp.Jobs.CallStatus.Milestone($"The game refused Artisan's command {RepeatedRefusal.Times} times (\"{what}\"); " +
                                             (ready.Count > 0 ? string.Join(" ", ready) : "nothing found to change") + " Artisan goes on.");
            return true;
        }

        /// <summary>True when Artisan had paused its list by itself and it was resumed; throws on the third time.</summary>
        public async Task<bool> SelfPaused()
        {
            if (said.SelfPauses <= pausesHandled) return false;
            pausesHandled = said.SelfPauses;
            var why = said.GameSaid.LastOrDefault() ?? said.Lines.LastOrDefault() ?? "too many errors";
            if (++resumed > 2)
                throw new ToolException($"Artisan paused its list by itself a third time ({why}); it was left paused.") { Cause = FailureCause.GameRefused };
            var ready = await Ready().ConfigureAwait(false);
            await Game.Run(() => { Svc.PluginInterface.GetIpcSubscriber<bool, object>("Artisan.SetListPause").InvokeAction(false); return true; }).ConfigureAwait(false);
            XivMcp.Jobs.CallStatus.Milestone($"Artisan paused its list by itself ({why}); {(ready.Count > 0 ? string.Join(" ", ready) + " " : "")}resumed it.");
            return true;
        }

        private async Task<List<string>> Ready() =>
            CharacterState.Instance is { } broker ? await broker.Reach(XivMcp.Ui.CharacterNeed.OnFoot, null, ct).ConfigureAwait(false) : [];
    }

    /// <summary>Items gather_until leaves out, with why ("Bismuth Ore (no attuned aetheryte in Mare Lamentorum)").</summary>
    private static string LeftOut(Dictionary<uint, string> leftOut) =>
        string.Join(", ", leftOut.Select(kv => $"{Items.Name(kv.Key)} ({kv.Value})"));

    private static string LeftOutNote(Dictionary<uint, string> leftOut) =>
        leftOut.Count == 0 ? "" : $" Left out, as Gather & Chill can't get there: {LeftOut(leftOut)}.";

    /// <summary>
    /// Why Artisan stopped at a recipe (<see cref="CraftStopCause"/>): full bags, what the bags lack for its next craft, a recipe beyond
    /// the job's reach, and what Artisan said in chat.
    /// </summary>
    internal static Task<string> StopCause(ListRecipe at, ArtisanChat said) => Game.Run(() =>
    {
        var shortages = new List<Shortage>();
        string? level = null;
        if (Svc.Data.GetExcelSheet<Recipe>().GetRowOrDefault(at.RecipeId) is { } recipe)
        {
            foreach (var (item, amount) in CraftPlanner.Ingredients(recipe))
                if (Items.CountInBags(item) is var have && have < amount) shortages.Add(new Shortage(Items.Name(item), amount - have));
            var job = Svc.Data.GetExcelSheet<ClassJob>().GetRow(recipe.CraftType.RowId + 8);
            var (opening, page) = RecipePages.Of(recipe);
            level = CraftLevel.Problem(job.Abbreviation.ExtractText(), Svc.PlayerState.GetClassJobLevel(job), recipe.RecipeLevelTable.ValueNullable?.ClassJobLevel ?? 0,
                                       opening, page);
        }
        return CraftStopCause.Describe(Items.FreeBagSlots() == 0, shortages, level, said.Lines, said.GameSaid);
    });

    /// <summary>
    /// Gets the character away from a gathering node: the gathering plugin can stop while the node's window is still open, and
    /// the game then refuses crafting and most other commands ("Unable to execute command while gathering"). Waits for a running
    /// gathering action to finish, then closes the node window.
    /// </summary>
    internal static async Task LeaveGatheringNode(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && await Game.Run(() => Svc.Condition[ConditionFlag.ExecutingGatheringAction]).ConfigureAwait(false))
            await Task.Delay(250, ct).ConfigureAwait(false);
        if (await Game.Run(() => Svc.Condition[ConditionFlag.Gathering]).ConfigureAwait(false))
            await Recovery.Run(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What the character is doing for the stall check: gathering, fishing/spearfishing, mounted or flying, walking a path,
    /// teleporting or loading a zone counts as busy. Framework thread.
    /// </summary>
    private static GatherActivity GatherActivityNow(bool waiting)
    {
        var c = Svc.Condition;
        var busy = c[ConditionFlag.Gathering] || c[ConditionFlag.ExecutingGatheringAction] || c[ConditionFlag.Fishing]
                   || c[ConditionFlag.Mounted] || c[ConditionFlag.InFlight] || c[ConditionFlag.Diving] || c[ConditionFlag.Jumping]
                   || c[ConditionFlag.Casting] || c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51]
                   || c[ConditionFlag.OccupiedInCutSceneEvent] || Navigation.Moving;
        var pos = Svc.Objects.LocalPlayer?.Position ?? default;
        return new GatherActivity(busy, waiting, pos.X, pos.Y, pos.Z);
    }

    /// <summary>
    /// Items that only grow on timed nodes (unspoiled, legendary, ephemeral: the node's GatheringPointTransient has a pop time table or
    /// an ephemeral window). Off the framework thread is fine.
    /// </summary>
    private static readonly Lazy<HashSet<uint>> TimedOnlyItems = new(() =>
    {
        var transient = Svc.Data.GetExcelSheet<GatheringPointTransient>();
        // Per GatheringPointBase: whether a node of it is up at any time.
        var always = new Dictionary<uint, bool>();
        foreach (var point in Svc.Data.GetExcelSheet<GatheringPoint>())
        {
            if (point.TerritoryType.RowId == 0 || point.GatheringPointBase.RowId == 0) continue;
            var timed = transient.GetRowOrDefault(point.RowId) is { } t && (t.GatheringRarePopTimeTable.RowId != 0 || t.EphemeralStartTime != 65535);
            always[point.GatheringPointBase.RowId] = always.GetValueOrDefault(point.GatheringPointBase.RowId) || !timed;
        }
        var gatheringItems = Svc.Data.GetExcelSheet<GatheringItem>();
        var anyTime = new HashSet<uint>();
        var seen = new HashSet<uint>();
        foreach (var basePoint in Svc.Data.GetExcelSheet<GatheringPointBase>())
        {
            if (!always.TryGetValue(basePoint.RowId, out var up)) continue;
            foreach (var gi in basePoint.Item)
            {
                if (gi.RowId == 0 || gatheringItems.GetRowOrDefault(gi.RowId) is not { } row || row.Item.RowId == 0) continue;
                seen.Add(row.Item.RowId);
                if (up) anyTime.Add(row.Item.RowId);
            }
        }
        seen.ExceptWith(anyTime);
        return seen;
    });

    private static Dictionary<uint, int> Have(Dictionary<uint, int> targets) => targets.ToDictionary(t => t.Key, t => Items.CountInBags(t.Key));

    private static object Describe(Dictionary<uint, int> targets, Dictionary<uint, int> have) =>
        targets.Select(t => new { item = Items.Name(t.Key), target = t.Value, inBags = have[t.Key] }).ToList();

    private static string Missing(List<KeyValuePair<uint, int>> missing, Dictionary<uint, int> have) =>
        string.Join(", ", missing.Select(m => $"{m.Value - have[m.Key]}x {Items.Name(m.Key)}"));

    /// <param name="hq">High-quality items that came into the bags per item id (each item once, on its first entry).</param>
    private static object Report(List<ListRecipe> entries, CraftListProgress progress, IReadOnlyDictionary<uint, int>? hq = null) =>
        entries.Select((e, i) => Report(e, progress, hq is not null && entries.FindIndex(x => x.ItemId == e.ItemId) == i ? hq.GetValueOrDefault(e.ItemId) : null)).ToList();

    internal static object Report(ListRecipe e, CraftListProgress progress, int? hq = null) => new
    {
        item = e.Item, recipeId = e.RecipeId, crafts = e.Crafts, craftsDone = progress.CraftsDone(e.RecipeId),
        expected = e.Crafts * e.Yield, made = progress.ItemsMade(e.RecipeId), hq = hq > 0 ? hq : null,
    };

    /// <summary>
    /// Gets the character ready for Artisan. Crafting is refused while a gathering node is open (e.g. right after a gather_until
    /// step), so the node is left. Right after a fight (a farm_monster_drops step) the game refuses the job change Artisan needs
    /// ("unable to change classes or jobs at this time"), and Artisan then pauses its list for good, so this waits (up to 90 s) for
    /// the combat flag to clear.
    /// </summary>
    /// <param name="waitForFight">False for a direct call, which has to answer within the AI app's minute: during a fight it is
    /// refused instead, before anything is changed.</param>
    internal static async Task ReadyToCraft(CancellationToken ct, bool waitForFight = true)
    {
        if (!waitForFight && await Game.Run(() => Svc.Condition[ConditionFlag.InCombat]).ConfigureAwait(false))
            throw new ToolException("The character is in combat, and Artisan cannot change the job during a fight. Finish the fight first, then " +
                                    "try again (as a job step, it waits for the fight to end by itself).");
        await LeaveGatheringNode(ct).ConfigureAwait(false);
        for (var i = 0; i < 90 && await Game.Run(() => Svc.Condition[ConditionFlag.InCombat]).ConfigureAwait(false); i++)
            await Task.Delay(1000, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Follows Artisan while it crafts (a list, or craft_item's crafts of one item) until it is done, or until a direct call has to
    /// answer (<see cref="CraftRunCheck.Answer"/>: Artisan keeps crafting). Counts the bags every second, so a product made just
    /// before the next craft uses it up is still seen, and checks Artisan every 5 seconds and at a direct call's deadline. A
    /// retainer list that a retainer plugin opens meanwhile is closed. Once Artisan is done, it waits a moment for the crafting log
    /// to close (not cut short by a pause: the step is done by then). A stuck run, a hung solver, the time limit and
    /// <paramref name="ct"/> (a job paused or cancelled, the plugin unloaded) stop Artisan and let a craft in progress land; all but
    /// <paramref name="ct"/> then fail. An AI app that stops waiting for a direct call does not cancel it.
    /// </summary>
    /// <param name="list">The list's name, for the error messages; null when one item is crafted a number of times (craft_item).</param>
    /// <param name="remember">Saves the progress as the job step's memory; called after every count.</param>
    /// <param name="said">What Artisan and the game say during the run: repeated refusals and Artisan pausing itself are dealt with
    /// (<see cref="ArtisanSupervisor"/>).</param>
    internal static async Task<CraftRunCheck> FollowArtisan(string tool, string? list, CraftListProgress progress, CraftRunWatch watch,
                                                           Func<Dictionary<uint, int>> counts, System.Action remember, CancellationToken ct,
                                                           ArtisanChat? said = null)
    {
        var supervisor = said is null ? null : new ArtisanSupervisor(said, ct);
        async Task Stop()
        {
            await Game.Run(() => { CraftGatherTools.StopArtisan(); return true; }).ConfigureAwait(false);
            await Settle(progress, counts, remember).ConfigureAwait(false);
        }
        // What it crafts and how far it is ("Crafting Cordial (HQ) · 412 of 999 crafts"); while the solver works, that instead.
        var solvingNow = false;
        void Report()
        {
            var (item, done, total) = progress.Where();
            XivMcp.Jobs.CallStatus.Set(solvingNow ? $"Working out how to craft {item}" : $"Crafting {item}", done, total, "crafts",
                                       solvingNow ? XivMcp.Jobs.Activities.Think : XivMcp.Jobs.Activities.Craft);
        }
        Report();
        try
        {
            for (var tick = 1; ; tick++)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (progress.Observe(await Game.Run(counts).ConfigureAwait(false), DateTime.UtcNow)) supervisor?.Landed();
                remember();
                Report();
                if (supervisor is not null && await supervisor.Refused(Stop).ConfigureAwait(false))
                {
                    progress.Touch(DateTime.UtcNow);
                    continue;
                }
                if (tick % 5 != 0 && !watch.AnswerDue(DateTime.UtcNow)) continue;
                // A retainer plugin can open the retainer list right after a bell step; Artisan then waits forever.
                if (await Game.Run(() => Svc.Condition[ConditionFlag.OccupiedSummoningBell]).ConfigureAwait(false))
                {
                    var freed = await Recovery.Run(ct).ConfigureAwait(false);
                    if (freed.Actions.Count > 0) XivMcp.Jobs.CallStatus.Milestone($"recovery: {string.Join(" ", freed.Actions)}");
                    progress.Touch(DateTime.UtcNow);
                }
                var (running, paused, solving) = await Game.Run(() => (
                    CraftGatherTools.Ipc("Artisan.IsListRunning") == true || CraftGatherTools.Ipc("Artisan.IsBusy") == true,
                    CraftGatherTools.Ipc("Artisan.IsListPaused") == true,
                    RaphaelBusy())).ConfigureAwait(false);
                solvingNow = solving;
                if (paused && supervisor is not null && await supervisor.SelfPaused().ConfigureAwait(false))
                {
                    progress.Touch(DateTime.UtcNow);
                    continue;
                }
                var now = DateTime.UtcNow;
                switch (watch.Check(now, running, paused, solving))
                {
                    case CraftRunCheck.Wait:
                        continue;
                    case CraftRunCheck.Answer:
                        return CraftRunCheck.Answer;
                    case CraftRunCheck.Ended:
                        // Artisan closes the crafting log after its last craft (by default); until then the next step finds the character crafting.
                        var logClosedBy = watch.LogWaitEnds(now);
                        while (DateTime.UtcNow < logClosedBy && await Game.Run(() => Svc.Condition[ConditionFlag.Crafting]).ConfigureAwait(false))
                        {
                            await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
                            progress.Observe(await Game.Run(counts).ConfigureAwait(false), DateTime.UtcNow);
                        }
                        progress.Observe(await Game.Run(counts).ConfigureAwait(false), DateTime.UtcNow);
                        remember();
                        return CraftRunCheck.Ended;
                    case CraftRunCheck.SolverHung:
                        await Stop().ConfigureAwait(false);
                        throw new ToolException(progress.SolverHungMessage(list, CraftRunWatch.SolverLimit) + progress.RunAgainNote());
                    case CraftRunCheck.Stalled:
                        var idle = progress.Idle(now);
                        await Stop().ConfigureAwait(false);
                        throw new ToolException(progress.StallMessage(list, idle) + progress.RunAgainNote());
                    default:
                        await Stop().ConfigureAwait(false);
                        throw new ToolException("Timed out while Artisan was still crafting, so it was stopped." + progress.RunAgainNote());
                }
            }
        }
        catch (OperationCanceledException)
        {
            await Stop().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// After Artisan was stopped: a craft that was in progress may still deliver its product, sometimes well after the stop (its
    /// last actions still play out). Counting before it lands made the next run craft it a second time.
    /// </summary>
    private static async Task Settle(CraftListProgress progress, Func<Dictionary<uint, int>> counts, System.Action remember)
    {
        await Task.Delay(3000, CancellationToken.None).ConfigureAwait(false);
        for (var i = 0; i < 90 && await Game.Run(() => Svc.Condition[ConditionFlag.Crafting]).ConfigureAwait(false); i++)
        {
            await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
            progress.Observe(await Game.Run(counts).ConfigureAwait(false), DateTime.UtcNow);
        }
        await Task.Delay(1500, CancellationToken.None).ConfigureAwait(false);
        progress.Observe(await Game.Run(counts).ConfigureAwait(false), DateTime.UtcNow);
        remember();
    }

    /// <summary>Puts the list's original quantities back after a resumed run shrank it and everything is crafted.</summary>
    /// <param name="skipIfEnough">The list's own "skip items you already have enough of", put back too (a run turns it off).</param>
    private static async Task<string?> RestoreList(int listId, List<RecipeCount> original, bool skipIfEnough)
    {
        try
        {
            await CraftGatherTools.WriteCraftingList(listId.ToString(), null, original.Select(r => (r.RecipeId, r.Crafts)).ToList(), append: false, skipIfEnough: skipIfEnough).ConfigureAwait(false);
            return "The Artisan list has its original quantities again.";
        }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Could not restore Artisan list {listId}: {ex.Message}");
            return $"The Artisan list still holds only the crafts that were missing (restoring it failed: {ex.Message}).";
        }
    }

    /// <summary>Artisan's Raphael solver is building a solution (a craft waits for it). Framework thread.</summary>
    private static bool RaphaelBusy()
    {
        try { return ArtisanBridge.AnyInProgress(); }
        catch { return false; }
    }

    private static async Task WaitForPlugin(string name, CancellationToken ct)
    {
        for (var i = 0; i < 40 && !PluginCompat.IsLoaded(name); i++) await Task.Delay(250, ct).ConfigureAwait(false);
        await Task.Delay(1500, ct).ConfigureAwait(false);
    }
}

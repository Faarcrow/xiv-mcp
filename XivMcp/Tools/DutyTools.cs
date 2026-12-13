using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using XivMcp.Inventory;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Dungeons with AutoDuty: list the duties it can run, run one (or loop it until items / a currency reach a target) and stop it.
/// The tools only exist while AutoDuty is loaded. run_duty is meant as a background job step (start_job): a run takes ~20 minutes.
/// </summary>
internal static class DutyTools
{
    private static readonly string[] Modes = ["Support", "Trust", "Squadron", "Regular", "Trial", "Raid", "Variant"];

    public static IEnumerable<McpTool> Create(Configuration config, Func<JobManager> jobs, Func<string?> client)
    {
        void RequireEnabled()
        {
            if (!config.AllowGameNavigation)
                throw new ToolException("Running duties is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        static bool Available() => AutoDutyBridge.Loaded;

        yield return new McpTool
        {
            Name = "list_duties",
            Description = "Lists the dungeons and duties AutoDuty can run, with level, item level and modes.\n" +
                          "Only those it has a path for. Modes: Support, Trust, Squadron, Regular, ... Filter by name, mode or level. Only " +
                          "while AutoDuty is loaded.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Part of the duty name." },
                    "mode": { "type": "string", "enum": ["Support", "Trust", "Squadron", "Regular", "Trial", "Raid", "Variant"] },
                    "max_level": { "type": "integer", "description": "Only duties with at most this level requirement." },
                    "include_without_path": { "type": "boolean", "description": "Also list duties AutoDuty knows but has no path for (default false)." },
                    "limit": { "type": "integer", "description": "Max results (default 50)." }
                  }
                }
                """,
            Available = Available,
            Handler = async (args, _) =>
            {
                var query = args.String("query");
                var mode = args.String("mode");
                var maxLevel = args.Int("max_level", int.MaxValue, 1);
                var all = args.Bool("include_without_path", false);
                var limit = args.Int("limit", 50, 1, 500);
                var duties = await Game.Run(AutoDutyBridge.Duties).ConfigureAwait(false);
                var matching = duties
                    .Where(d => all || d.HasPath)
                    .Where(d => query is null || Game.Matches(d.Name, query))
                    .Where(d => mode is null || d.Modes.Contains(mode, StringComparer.OrdinalIgnoreCase))
                    .Where(d => d.Level <= maxLevel)
                    .ToList();
                return new
                {
                    total = matching.Count,
                    duties = matching.Take(limit).Select(d => new
                    {
                        name = d.Name, territoryType = d.TerritoryType, level = d.Level, itemLevel = d.ItemLevel, modes = d.Modes, hasPath = d.HasPath,
                    }).ToList(),
                };
            },
        };

        yield return new McpTool
        {
            Name = "get_duty_status",
            Description = "Shows what AutoDuty is doing: looping or stopped, its stage and action, the duty and the loop count.\n" +
                          "Only while AutoDuty is loaded.",
            Available = Available,
            Handler = async (_, _) =>
            {
                var s = await Game.Run(AutoDutyBridge.Status).ConfigureAwait(false);
                return new
                {
                    running = s.Looping || !s.Stopped,
                    looping = s.Looping,
                    stage = s.Stage,
                    action = string.IsNullOrEmpty(s.Action) ? null : s.Action,
                    duty = s.Duty,
                    loop = s.CurrentLoop,
                    loopTimes = s.LoopTimes,
                    inDuty = s.DutyTerritory is { } t && t == Svc.ClientState.TerritoryType,
                };
            },
        };

        yield return new McpTool
        {
            Name = "leave_duty",
            Description = "Leaves the duty or dungeon you are in, like the Duty Finder's Leave entry, never mid-fight.\n" +
                          "If a dungeon automation plugin runs it, it keeps fighting until you're out of combat, then is stopped and the duty " +
                          "left. Needs 'Game & navigation' in /xivmcp.",
            ReadOnly = false,
            Handler = async (_, ct) =>
            {
                RequireEnabled();
                if (!await Game.RunLoggedIn(DutyExit.InDuty).ConfigureAwait(false)) throw new ToolException("You are not in a duty.");
                if (AutoDutyBridge.Loaded && await Game.Run(AutoDutyBridge.Running).ConfigureAwait(false))
                {
                    if (!await StopSafely(true, TimeSpan.FromMinutes(10), ct, ownsOverrides: false).ConfigureAwait(false))
                        throw new ToolException("AutoDuty was stopped, but leaving the duty did not work.");
                }
                else await DutyExit.Leave(TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
                return "Left the duty.";
            },
        };

        yield return new McpTool
        {
            Name = "farm_duty_item",
            Description = "Farms a dungeon drop with AutoDuty until you have 'quantity' of the item, as a background job.\n" +
                          "Unless 'duty' is given, it finds the duties that drop it (FFXIV Teamcraft's data, online: needs 'Online lookups') " +
                          "and picks one AutoDuty has a path for, preferring one it can run with NPCs (Duty Support, Trust, Squadron), then the " +
                          "lowest level. The job's run_duty step uses a copy of the player's default AutoDuty profile whose stop condition is " +
                          "the item and quantity, and switches back after. Watch it with wait_for_job; as a job step it adds its steps after itself. Needs 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": "string", "description": "Item name or id." },
                    "quantity": { "type": "integer", "minimum": 1, "description": "How many to have (default 1)." },
                    "duty": { "type": "string", "description": "The duty to farm in (name or territory id); found automatically when left out." },
                    "mode": { "type": "string", "enum": ["Support", "Trust", "Squadron", "Regular", "Trial", "Raid", "Variant"], "description": "Duty mode (default: the chosen duty's best mode)." },
                    "gearset": { "type": "string", "description": "Switch to this gearset first (number, name or job), e.g. when on a crafter." },
                    "max_runs": { "type": "integer", "minimum": 1, "maximum": 999, "description": "Give up after this many runs (default 99)." }
                  },
                  "required": ["item"]
                }
                """,
            ReadOnly = false,
            Available = Available,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var query = args.String("item") ?? throw new ToolException("'item' is required.");
                var quantity = args.Int("quantity", 1, 1);
                var (itemId, name, have) = await Game.RunLoggedIn(() =>
                {
                    var item = Items.Resolve(query, ItemMatch.Exact);
                    return (item.RowId, item.Name.ExtractText(), Have(item.RowId));
                }).ConfigureAwait(false);
                if (have >= quantity) throw new ToolException($"You already have {have} {name}.");

                string duty;
                string? mode = args.String("mode");
                if (args.String("duty") is { } given) duty = given;
                else
                {
                    if (config.CorePolicy.ModeFor("online", Permissions.Access.Read) == Permissions.PolicyMode.Deny)
                        throw new ToolException("Finding where it drops reads FFXIV Teamcraft's data online: allow 'Online lookups' in /xivmcp, or give 'duty'.");
                    var found = await FindFarmDuty(itemId, ct).ConfigureAwait(false)
                                ?? throw new ToolException($"No duty AutoDuty can run drops {name} (see get_item_sources for other ways).");
                    duty = found.TerritoryType.ToString();
                    mode ??= found.Mode;
                }

                var until = new JsonArray(new JsonObject { ["item"] = itemId.ToString(), ["quantity"] = quantity });
                var stepArgs = new JsonObject { ["duty"] = duty, ["until"] = until, ["loops"] = args.Int("max_runs", 99, 1, 999) };
                if (mode is not null) stepArgs["mode"] = mode;
                if (args.String("gearset") is { } gearset) stepArgs["gearset"] = gearset;
                var dutyName = await Game.Run(() => ResolveDuty(AutoDutyBridge.Duties(), duty).Name).ConfigureAwait(false);
                var launch = jobs().StartOrInsert("farm_duty_item", $"Farm {name} in {dutyName}",
                    [new JobManager.Step { Id = "farm", Tool = "run_duty", Args = stepArgs, Note = $"Runs {dutyName} until you have {quantity} {name}" }], client());
                return new { started = launch.Started, added = launch.AddedText, item = name, have, quantity, duty = dutyName, mode, next = launch.Next };
            },
        };

        yield return new McpTool
        {
            Name = "stop_duty",
            Description = "Stops AutoDuty running a dungeon, never mid-fight: it keeps fighting until you are out of combat.\n" +
                          "It may leave you inside the duty. A running run_duty job step is stopped with pause_job or cancel_job instead. " +
                          "Only while AutoDuty is loaded.",
            ReadOnly = false,
            Available = Available,
            Handler = async (_, ct) =>
            {
                if (!await Game.Run(AutoDutyBridge.Running).ConfigureAwait(false)) return "AutoDuty is not running.";
                await StopSafely(false, TimeSpan.FromMinutes(10), ct, ownsOverrides: false).ConfigureAwait(false);
                return "AutoDuty stopped (after the fight, if one was going on).";
            },
        };

        yield return new McpTool
        {
            Name = "run_duty",
            Description = "Runs or loops a dungeon or duty with AutoDuty, a number of times, until you have the items you want, or to level a job.\n" +
                          "'loops' times, or with 'until' until the inventory holds the wanted items or currency (a dungeon drop, tomestones), " +
                          "at most 'loops' runs. 'until' entries: { item, quantity } = how many to have, { item, gain } = how many more than " +
                          "now. 'until_level' stops once the current job reaches that level. 'leveling' (instead of 'duty') turns on " +
                          "AutoDuty's leveling mode, which picks the dungeon for your level before each run: Support, or Trust_Group " +
                          "(levels the Trust members evenly) / Trust_Solo (keeps the highest level members); it is set back afterwards. " +
                          "AutoDuty runs and loops; its loop settings (count, mode, unsynced, stop conditions) are set for this run only, " +
                          "with its termination action set to do nothing: XIV MCP uses a copy of the player's default AutoDuty profile (the " +
                          "character's, else the global one) with these settings and switches back to the previous profile afterwards. " +
                          "Returns the runs done and the counts; fails (a job goes pending) if AutoDuty stops before the target or loop count. " +
                          "A run takes about 20 minutes, so it runs as a job step; pausing or cancelling the job stops AutoDuty after the " +
                          "fight and leaves the duty. Only while AutoDuty is loaded; requires 'AutoDuty' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "duty": { "type": "string", "description": "Duty name (or territory id), see list_duties. Not with 'leveling'." },
                    "mode": { "type": "string", "enum": ["Support", "Trust", "Squadron", "Regular", "Trial", "Raid", "Variant"], "description": "Duty mode (default: AutoDuty's current one if the duty supports it, else Support, Trust, Regular; with 'leveling' the leveling mode's)." },
                    "leveling": { "type": "string", "enum": ["Support", "Trust_Group", "Trust_Solo"], "description": "Let AutoDuty pick the dungeon for your level before each run, with Duty Support or Trust members. Use with 'until_level'." },
                    "until_level": { "type": "integer", "minimum": 2, "maximum": 100, "description": "Stop once the current job reaches this level." },
                    "loops": { "type": "integer", "description": "Runs to do; with 'until' or 'until_level' the maximum number of runs (default 1, or 99 with 'until' or 'until_level')." },
                    "until": { "type": "array", "items": { "type": "object", "properties": { "item": { "type": "string" }, "quantity": { "type": "integer" }, "gain": { "type": "integer" } }, "required": ["item"] } },
                    "until_all": { "type": "boolean", "description": "With several 'until' entries: stop when all are reached (default true) or as soon as one is." },
                    "unsynced": { "type": "boolean", "description": "Run unsynced (AutoDuty's setting is used if omitted)." },
                    "gearset": { "type": "string", "description": "Switch to this gearset first (number, name or job, see list_gearsets). Needed when you're on a crafter or gatherer." },
                    "timeout_minutes": { "type": "integer", "description": "Give up (and stop AutoDuty) after this long (default 45 per run, max 24 h)." }
                  }
                }
                """,
            ReadOnly = false,
            Available = Available,
            Handler = async (args, ct) =>
            {
                var levelingArg = args.String("leveling");
                var leveling = levelingArg is null ? null
                    : XivMcp.Duties.DutyLeveling.Find(levelingArg) ?? throw new ToolException($"Unknown leveling mode '{levelingArg}'; use Support, Trust_Group or Trust_Solo.");
                var dutyArg = args.String("duty");
                if (dutyArg is null && leveling is null) throw new ToolException("Give 'duty', or 'leveling' to let AutoDuty pick the dungeon for your level.");
                if (dutyArg is not null && leveling is not null) throw new ToolException("Give 'duty' or 'leveling', not both: in leveling mode AutoDuty picks the dungeon itself.");
                int? untilLevel = args.Node("until_level") is null ? null : args.Int("until_level", 100, 2, 100);
                var modeArg = args.String("mode");
                var untilAll = args.Bool("until_all", true);
                var until = Items.List(args.Node("until"), new(int.MaxValue, Quantity: null, Required: false, Name: "until"), ItemMatch.Exact);
                bool? unsynced = args.Node("unsynced") is null ? null : args.Bool("unsynced", false);
                var gearsetArg = args.String("gearset");

                // A duty needs a combat job: switch first, or refuse with the gearsets that would do.
                Gearsets.Set? switchedTo = null;
                if (gearsetArg is not null)
                {
                    await Game.RunLoggedIn(() =>
                    {
                        if (AutoDutyBridge.IsLooping() || !AutoDutyBridge.IsStopped())
                            throw new ToolException("AutoDuty is already running; stop it first (stop_duty) or wait for it.");
                        if (!Gearsets.Resolve(gearsetArg).CombatJob) throw new ToolException($"Gearset '{gearsetArg}' is not a combat job.");
                        return true;
                    }).ConfigureAwait(false);
                    switchedTo = await Gearsets.Switch(gearsetArg, ct).ConfigureAwait(false);
                }
                else
                    await Game.RunLoggedIn(() =>
                    {
                        if (Gearsets.IsCombatJob(Gearsets.CurrentJob())) return true;
                        var combat = Gearsets.All().Where(s => s.CombatJob).OrderByDescending(s => s.ItemLevel).Take(10).Select(s => $"{s.Number} {s.Name} ({s.Job}, i{s.ItemLevel})");
                        throw new ToolException($"You are on a crafter or gatherer; give 'gearset' to switch to a combat job first. Combat gearsets: {string.Join(", ", combat)}.");
                    }).ConfigureAwait(false);

                static AutoDutyBridge.Duty Duty(string query)
                {
                    var duty = ResolveDuty(AutoDutyBridge.Duties(), query);
                    return duty.HasPath ? duty : throw new ToolException($"AutoDuty has no path for {duty.Name}.");
                }

                // Resolve the duty, mode and the targets on the framework thread.
                var plan = await Game.RunLoggedIn(() =>
                {
                    AutoDutyBridge.Require();
                    if (AutoDutyBridge.IsLooping() || !AutoDutyBridge.IsStopped())
                        throw new ToolException("AutoDuty is already running; stop it first (stop_duty) or wait for it.");
                    AutoDutyBridge.Duty? duty = null;
                    string mode;
                    if (leveling is not null)
                    {
                        mode = leveling.DutyMode;
                        if (modeArg is not null && !modeArg.Equals(mode, StringComparison.OrdinalIgnoreCase))
                            throw new ToolException($"Leveling with {leveling.Name} runs in {mode} mode, not {modeArg}.");
                    }
                    else if (modeArg is not null)
                    {
                        duty = Duty(dutyArg!);
                        mode = Modes.First(m => m.Equals(modeArg, StringComparison.OrdinalIgnoreCase));
                        if (!duty.Modes.Contains(mode)) throw new ToolException($"{duty.Name} can't be run in {mode} mode; it supports: {string.Join(", ", duty.Modes)}.");
                    }
                    else
                    {
                        duty = Duty(dutyArg!);
                        var current = AutoDutyBridge.GetConfig("Meta.DutyModeEnum");
                        mode = new[] { current, "Support", "Trust", "Regular" }.FirstOrDefault(m => m is not null && duty.Modes.Contains(m))
                               ?? duty.Modes.FirstOrDefault() ?? throw new ToolException($"AutoDuty can't run {duty.Name} in any mode.");
                    }

                    var targets = new Dictionary<uint, int>();
                    var start = new Dictionary<uint, int>();
                    foreach (var e in until)
                    {
                        var item = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(e.ItemId);
                        var have = Have(item.RowId);
                        var want = e.Quantity ?? (e.Args.Node("gain") is not null ? have + e.Args.Int("gain", 1, 1)
                                 : throw new ToolException($"Give 'quantity' or 'gain' for {item.Name.ExtractText()}."));
                        if (Items.IsCurrency(item.RowId))
                        {
                            // The currency manager knows the caps of scrips and the like; for others (tomestones) the stack size is the cap.
                            var cap = Collectables.CurrencyRoom(item.RowId).Max is > 0 and var m ? m : Items.StackSize(item.RowId);
                            if (cap > 1 && want > cap) throw new ToolException($"{item.Name.ExtractText()} caps at {cap:N0}; a target of {want:N0} can't be reached.");
                        }
                        targets[item.RowId] = want;
                        start[item.RowId] = have;
                    }
                    return (Duty: duty, Mode: mode, Targets: targets, Start: start, Level: (int)Svc.PlayerState.Level);
                }).ConfigureAwait(false);

                var targets = plan.Targets;
                var hasTarget = targets.Count > 0 || untilLevel is not null;
                var loops = args.Int("loops", hasTarget ? 99 : 1, 1, 999);
                var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", Math.Min(24 * 60, 45 * loops), 1, 24 * 60));
                // Like AutoDuty's own stop check: the level, or the items, whichever is reached first.
                bool LevelMet(int level) => untilLevel is { } u && level >= u;
                bool ItemsMet(Dictionary<uint, int> have) =>
                    targets.Count > 0 && (untilAll ? targets.All(t => have[t.Key] >= t.Value) : targets.Any(t => have[t.Key] >= t.Value));
                bool Met(Dictionary<uint, int> have, int level) => ItemsMet(have) || LevelMet(level);
                Dictionary<uint, int> Counts() => targets.ToDictionary(t => t.Key, t => Have(t.Key));
                static int Level() => Svc.PlayerState.Level;

                if (LevelMet(plan.Level))
                    return new { done = true, runs = 0, note = $"The job is already level {plan.Level}.", level = plan.Level };
                if (targets.Count > 0 && await Game.Run(() => ItemsMet(Counts())).ConfigureAwait(false))
                    return new { done = true, runs = 0, note = "The targets are already reached.", items = Describe(targets, plan.Start, await Game.Run(Counts).ConfigureAwait(false)) };

                // A copy of the player's default AutoDuty profile with this run's settings and stop condition; switched back after.
                var farm = await Game.Run(() => AutoDutyBridge.UseFarmProfile(plan.Mode, unsynced, targets, untilAll, untilLevel)).ConfigureAwait(false);

                var workarounds = new WorkaroundLog(AutoDutyBridge.InternalName, await Game.Run(() => PluginCompat.Version(AutoDutyBridge.InternalName)).ConfigureAwait(false));
                int? levelingBefore = null;
                var duty = plan.Duty;
                var duties = new List<string>();
                var started = DateTime.UtcNow;
                var runsStarted = 0;
                var runsDone = 0;
                var stopReason = "";
                try
                {
                    if (leveling is not null)
                    {
                        levelingBefore = await Game.Run(AutoDutyBridge.LevelingMode).ConfigureAwait(false);
                        Task<AutoDutyBridge.Duty?> SetLeveling() => Game.Run(() =>
                        {
                            AutoDutyBridge.SetLevelingMode(leveling.Value);
                            var territory = AutoDutyBridge.LevelingMode() == leveling.Value ? AutoDutyBridge.Status().DutyTerritory : null;
                            return territory is { } t ? AutoDutyBridge.Duties().FirstOrDefault(d => d.TerritoryType == t) : null;
                        });
                        // AutoDuty picks the dungeon and the party from the Trust levels it knows, and after a reload it knows none (each member counts
                        // at their starting level, which gives Holminster Switch). It reads them only when its refresh button is pressed, so read them first.
                        if (leveling.Trust && await Game.Run(AutoDutyBridge.TrustLevelsPending).ConfigureAwait(false))
                        {
                            await ReadTrustLevels(ct).ConfigureAwait(false);
                            workarounds.Used(AutoDutyWorkarounds.LoadTrustLevels);
                        }
                        duty = await SetLeveling().ConfigureAwait(false);
                        if (duty is null) throw new ToolException(
                            $"AutoDuty found no dungeon to level in with {leveling.Name} (it needs one with a path for your level and item level" +
                            (leveling.Trust ? ", and Trust members of that level; if its window shows no Trust levels, press its refresh button" : "") + ").");
                    }
                    // AutoDuty's Run IPC sets its duty mode to Looping first, and that turns leveling off again: switch it back on once the run has started.
                    var levelingOn = await Game.Run(() =>
                    {
                        AutoDutyBridge.Run(duty!.TerritoryType, loops);
                        if (leveling is null) return true;
                        AutoDutyBridge.SetLevelingMode(leveling.Value);
                        return AutoDutyBridge.LevelingMode() == leveling.Value;
                    }).ConfigureAwait(false);
                    if (!levelingOn)
                    {
                        await StopAndLeaveAfterRun().ConfigureAwait(false);
                        throw new ToolException($"AutoDuty did not keep {leveling!.Name} leveling on after starting; it was stopped.");
                    }

                    var wasInDuty = false;
                    var seenRunning = false;
                    var stoppedPolls = 0;
                    DateTime? metOutsideSince = null;
                    while (true)
                    {
                        await Task.Delay(seenRunning ? 5000 : 2000, ct).ConfigureAwait(false);
                        var s = await Game.Run(() => (Looping: AutoDutyBridge.IsLooping(), Stopped: AutoDutyBridge.IsStopped(),
                                                      InDuty: InRunDuty(), Have: Counts(), Level: Level())).ConfigureAwait(false);
                        if (s.InDuty && !wasInDuty)
                        {
                            runsStarted++;
                            var name = await Game.Run(() => AutoDutyBridge.Status().Duty).ConfigureAwait(false);
                            if (name is not null && !duties.Contains(name)) duties.Add(name);
                        }
                        if (!s.InDuty && wasInDuty) runsDone++;
                        wasInDuty = s.InDuty;
                        // In the duty or between runs, with the items still wanted, else the runs done of those asked for.
                        var (count, total, unit) = targets.Count > 0
                            ? (targets.Sum(t => Math.Min(s.Have[t.Key], t.Value)), (int?)targets.Values.Sum(), targets.Count == 1 ? null : "items")
                            : loops > 1 ? (runsDone, loops, "runs") : (0, (int?)null, (string?)null);
                        XivMcp.Jobs.CallStatus.Set(s.InDuty ? $"In {plan.Duty.Name}" : runsStarted == 0 ? $"Going into {plan.Duty.Name}" : $"Between runs of {plan.Duty.Name}",
                                                   total is null ? null : count, total, unit, s.InDuty ? XivMcp.Jobs.Activities.Fight : XivMcp.Jobs.Activities.Wait);

                        var running = s.Looping || !s.Stopped;
                        if (running) { seenRunning = true; stoppedPolls = 0; }
                        else if (!seenRunning && DateTime.UtcNow - started > TimeSpan.FromSeconds(60))
                            throw new ToolException($"AutoDuty did not start {duty!.Name} (check its window / log for why).");
                        else if (seenRunning && ++stoppedPolls >= 3) break; // stopped for ~15 s: the loop is over

                        // AutoDuty checks the stop conditions after each run; should it miss one (e.g. a currency it doesn't count), stop it between runs.
                        if (Met(s.Have, s.Level) && !s.InDuty && running)
                        {
                            metOutsideSince ??= DateTime.UtcNow;
                            if (DateTime.UtcNow - metOutsideSince > TimeSpan.FromSeconds(45))
                            {
                                await Game.Run(() => { AutoDutyBridge.Stop(); return true; }).ConfigureAwait(false);
                                stopReason = "stopped by XIV MCP: target reached";
                            }
                        }
                        else metOutsideSince = null;

                        if (DateTime.UtcNow - started > timeout)
                        {
                            var left = await StopAndLeaveAfterRun().ConfigureAwait(false);
                            throw new ToolException($"Timed out after {timeout.TotalMinutes:N0} minutes ({runsDone} runs done); AutoDuty was stopped{(left ? " and the duty left" : "")}.");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled or paused: stop AutoDuty once out of combat and leave the duty, rather than leaving the player standing in it.
                    await StopAndLeaveAfterRun().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    await Game.Run(() =>
                    {
                        AutoDutyBridge.EndFarmProfile(farm);
                        if (levelingBefore is { } before) AutoDutyBridge.SetLevelingMode(before);
                        return true;
                    }).ConfigureAwait(false);
                }

                var (have, level, inDuty) = await Game.Run(() => (Counts(), Level(), InRunDuty())).ConfigureAwait(false);
                var minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1);
                var what = leveling is null ? duty!.Name : $"{leveling.Name} leveling";
                var levels = new { start = plan.Level, now = level };
                var report = leveling is null ? null : workarounds.Report();
                if (hasTarget)
                {
                    if (!Met(have, level))
                        throw new ToolException($"AutoDuty stopped after {runsDone} of at most {loops} runs of {what} before the target was reached (" +
                                                string.Join(", ", targets.Select(t => $"{Items.Name(t.Key)} {have[t.Key]:N0}/{t.Value:N0}")
                                                                 .Concat(untilLevel is { } u ? new[] { $"level {level}/{u}" } : [])) + ")" +
                                                (inDuty ? "; you are still inside the duty." : "."));
                    return new
                    {
                        done = true, duty = leveling is null ? duty!.Name : null, leveling = leveling?.Name, duties = leveling is null ? null : duties, mode = plan.Mode,
                        gearset = switchedTo?.Name, runs = runsDone, minutes, items = targets.Count > 0 ? Describe(targets, plan.Start, have) : null,
                        level = untilLevel is null ? null : levels, profile = farm.Source, note = stopReason == "" ? null : stopReason, workarounds = report,
                    };
                }
                if (runsDone < loops)
                    throw new ToolException($"AutoDuty stopped after {runsDone} of {loops} runs of {what}" + (inDuty ? "; you are still inside the duty." : "."));
                return new { done = true, duty = leveling is null ? duty!.Name : null, leveling = leveling?.Name, duties = leveling is null ? null : duties, mode = plan.Mode, gearset = switchedTo?.Name, runs = runsDone, minutes, workarounds = report };

                // Leveling changes the dungeon between runs, so any duty counts there.
                bool InRunDuty() => leveling is null ? Svc.ClientState.TerritoryType == duty!.TerritoryType : DutyExit.InDuty();
            },
        };
    }

    /// <summary>
    /// Stops AutoDuty without leaving the player defenceless: it keeps fighting until the player has been out of combat for a few
    /// seconds, and only then is stopped (and, with <paramref name="leave"/>, the duty left right away). If a fight starts again before
    /// the player is out (a patrol, an add), AutoDuty is resumed for that fight and stopping is tried again afterwards. If the player is
    /// still in combat at the timeout, AutoDuty is left running. Returns true if a duty was left.
    /// <paramref name="ownsOverrides"/>: false when no run_duty overrides are active, so the loop-count override this may push for a
    /// resume is popped here.
    /// </summary>
    private static async Task<bool> StopSafely(bool leave, TimeSpan timeout, CancellationToken ct, bool ownsOverrides)
    {
        var until = DateTime.UtcNow + timeout;
        DateTime? calmSince = null;
        var pushed = false;
        try
        {
            while (DateTime.UtcNow < until)
            {
                var s = await Game.Run(() => (Combat: Svc.Condition[ConditionFlag.InCombat], InDuty: DutyExit.InDuty(),
                                              Running: AutoDutyBridge.Loaded && AutoDutyBridge.Running())).ConfigureAwait(false);
                if (s.Combat)
                {
                    calmSince = null;
                    if (!s.Running && s.InDuty && AutoDutyBridge.Loaded)
                    {
                        // We stopped it and a fight started: let AutoDuty fight it (one loop, from where the path is).
                        await Game.Run(() =>
                        {
                            if (!pushed) { AutoDutyBridge.Override("Meta.AutoDutyModeEnum", "Looping"); AutoDutyBridge.Override("Meta.LoopTimes", "1"); pushed = true; }
                            AutoDutyBridge.Resume();
                            return true;
                        }).ConfigureAwait(false);
                        Svc.Log.Information("[MCP] Combat started after stopping AutoDuty; resumed it until the fight is over.");
                    }
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }
                if (!s.InDuty && !s.Running) return false;
                calmSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - calmSince < TimeSpan.FromSeconds(3))
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }
                // Out of combat for 3 s: stop in the same frame as the check.
                var stopped = await Game.Run(() =>
                {
                    if (Svc.Condition[ConditionFlag.InCombat]) return false;
                    if (AutoDutyBridge.Loaded && AutoDutyBridge.Running()) AutoDutyBridge.Stop();
                    return true;
                }).ConfigureAwait(false);
                if (!stopped) continue;
                if (!leave || !s.InDuty) return false;
                try { return await DutyExit.Leave(TimeSpan.FromSeconds(30), ct, abortOnCombat: true).ConfigureAwait(false); }
                catch (ToolException ex) { Svc.Log.Information($"[MCP] {ex.Message} Retrying after the fight."); calmSince = null; }
            }
            throw new ToolException("Still in combat at the time limit, so AutoDuty was left running (stopping it mid-fight could get you killed).");
        }
        finally
        {
            if (pushed && !ownsOverrides) await Game.Run(() => { AutoDutyBridge.PopOverrides(); return true; }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Has AutoDuty read the Trust members' levels, one expansion after the other, as its refresh button does: each read opens the
    /// Trust window and gives up by itself after 2.5 s. AutoDuty skips expansions whose dungeons the player has not cleared.
    /// </summary>
    private static async Task ReadTrustLevels(CancellationToken ct)
    {
        foreach (var territory in AutoDutyBridge.TrustLevelDuties)
        {
            await Game.Run(() => { AutoDutyBridge.ReadTrustLevels(territory); return true; }).ConfigureAwait(false);
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            do await Task.Delay(200, ct).ConfigureAwait(false);
            while (await Game.Run(AutoDutyBridge.ReadingTrustLevels).ConfigureAwait(false) && DateTime.UtcNow < until);
        }
    }

    /// <summary>run_duty's cancel / timeout path: stop safely and leave; never throws. True if a duty was left.</summary>
    private static async Task<bool> StopAndLeaveAfterRun()
    {
        try { return await StopSafely(true, TimeSpan.FromMinutes(60), CancellationToken.None, ownsOverrides: true).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Stopping AutoDuty / leaving the duty: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The duty to farm an item in: the duties FFXIV Teamcraft lists as dropping it (InstanceContent ids → ContentFinderCondition),
    /// matched to AutoDuty's duties, best by <see cref="XivMcp.Duties.DutyChoice"/>. Null if AutoDuty can run none (or isn't loaded).
    /// </summary>
    internal static async Task<(uint TerritoryType, string Name, string Mode)?> FindFarmDuty(uint itemId, CancellationToken ct)
    {
        if (!AutoDutyBridge.Loaded) return null;
        var sources = await Teamcraft.Sources(itemId, ct).ConfigureAwait(false);
        var instances = (sources ?? []).OfType<JsonObject>().Where(s => s["type"]?.GetValue<int>() == 6)
            .SelectMany(s => s["data"] as JsonArray ?? [])
            .Select(d => d is JsonValue v && v.TryGetValue<uint>(out var id) ? id : d?["id"]?.GetValue<uint>() ?? 0)
            .Where(id => id != 0).ToHashSet();
        if (instances.Count == 0) return null;
        return await Game.Run(() =>
        {
            var cfcs = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>()
                          .Where(c => c.ContentLinkType == 1 && instances.Contains(c.Content.RowId)).Select(c => c.RowId).ToHashSet();
            var options = AutoDutyBridge.Duties().Where(d => cfcs.Contains(d.ContentFinderCondition))
                                        .Select(d => new XivMcp.Duties.DutyOption(d.Name, d.TerritoryType, d.Level, d.HasPath, d.Modes)).ToList();
            return XivMcp.Duties.DutyChoice.Best(options) is { } best ? (best.Duty.TerritoryType, best.Duty.Name, best.Mode) : ((uint, string, string)?)null;
        }).ConfigureAwait(false);
    }

    private static AutoDutyBridge.Duty ResolveDuty(List<AutoDutyBridge.Duty> duties, string query)
    {
        if (uint.TryParse(query, out var id))
            return duties.FirstOrDefault(d => d.TerritoryType == id) ?? duties.FirstOrDefault(d => d.ContentFinderCondition == id)
                   ?? throw new ToolException($"AutoDuty doesn't know a duty with territory {id}.");
        // A duty by AutoDuty's name for it (English), its name in the client's language (as the game and get_item_sources show it), or its
        // English name with or without its "the"; a part of AutoDuty's or the client's name when only one duty has it.
        var client = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>();
        var english = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>(Dalamud.Game.ClientLanguage.English);
        static string Bare(string s) => s.Trim() is var t && t.StartsWith("the ", StringComparison.OrdinalIgnoreCase) ? t[4..] : t;
        string Shown(AutoDutyBridge.Duty d) => client.GetRowOrDefault(d.ContentFinderCondition)?.Name.ExtractText() ?? "";
        var q = query.Trim();
        var exact = duties.Where(d => d.Name.Equals(q, StringComparison.OrdinalIgnoreCase) || Shown(d).Equals(q, StringComparison.OrdinalIgnoreCase) ||
                                      english.GetRowOrDefault(d.ContentFinderCondition)?.Name.ExtractText() is { Length: > 0 } en &&
                                      Bare(en).Equals(Bare(q), StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact.OrderByDescending(d => d.HasPath).First();
        var partial = duties.Where(d => Game.Matches(d.Name, q) || Game.Matches(Shown(d), q)).ToList();
        return partial.Count switch
        {
            1 => partial[0],
            0 => throw new ToolException($"AutoDuty doesn't know a duty matching '{query}'. See list_duties."),
            _ => throw new ToolException($"'{query}' matches several duties: {string.Join(", ", partial.Take(8).Select(d => d.Name))}. Be more specific."),
        };
    }

    /// <summary>The count AutoDuty's stop check sees, or the currency manager's for currencies if that is higher. Framework thread.</summary>
    private static int Have(uint itemId)
    {
        var count = AutoDutyBridge.Count(itemId);
        if (Items.IsCurrency(itemId)) count = (int)Math.Max(count, Collectables.CurrencyRoom(itemId).Have);
        return count;
    }

    private static object Describe(Dictionary<uint, int> targets, Dictionary<uint, int> start, Dictionary<uint, int> have) =>
        targets.Select(t => new { item = Items.Name(t.Key), target = t.Value, have = have[t.Key], gained = have[t.Key] - start[t.Key] }).ToList();
}

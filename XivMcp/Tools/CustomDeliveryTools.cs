using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.CustomDeliveries;
using XivMcp.Integrations;
using XivMcp.Jobs;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Custom deliveries with Satisfier: this week's requests, delivering one client's request by crafting (Artisan), gathering
/// (Gather & Chill) or fishing (WahTools catches the fish first, as Satisfier only travels to the spot), and a job for the whole week.
/// </summary>
internal static class CustomDeliveryTools
{
    public static IEnumerable<McpTool> Create(Configuration config, Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "get_custom_deliveries",
            Description = "Shows this week's custom deliveries: deliveries left, and each client's rank, satisfaction and three requests.\n" +
                          "From Satisfier. The deliveries left this week are shared by all clients. Per client: unlocked or not, deliveries left, " +
                          "and the requests (craft, gather, fish) with the item, bonus, how many it still takes and how many you carry. " +
                          "'stillTakes' is the client's deliveries left this week, or fewer when it ranks up first; it is not the way to the next " +
                          "rank: below the top rank a client has 'satisfactionPerDelivery' (the same for all three requests, bonus or not) and " +
                          "'deliveriesToRankUp', which can be more than this week allows (a rank-up brings new requests). " +
                          "Per request also its 'level' (the recipe's for Satisfier's crafter, the lowest gathering point that has it, the fish's " +
                          "or its spot's), that 'job', its 'jobLevel', and 'levelOk': the job can make it (a crafter starts recipes up to 5 levels " +
                          "above its own, a gatherer finds points up to 4 above), or the bags already hold all the request still takes at the " +
                          "collectability Satisfier counts, whatever the scrip cap. Crafting and gathering with levelOk false are refused. The " +
                          "collectability reached depends on gear as much as level, so it is not judged. For fishing levelOk is null: levels are " +
                          "only shown, no margin is known. The level fields are null when Satisfier's settings can't be read (nothing is checked " +
                          "then). Also which kinds can be delivered: crafting needs Artisan, gathering Gather & Chill, fishing WahTools.",
            InputSchema = """{ "type": "object", "properties": {} }""",
            ReadOnly = true,
            Handler = async (_, ct) =>
            {
                var (clients, allowances, levels) = await ReadClients(ct).ConfigureAwait(false);
                return await Game.Run(() => Overview(clients, allowances, levels)).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "deliver_custom_delivery",
            Description = "Delivers one client's custom delivery request with Satisfier (craft, gather or fish) and waits until it is turned in.\n" +
                          "kind craft: buys the ingredient from the client's vendor, crafts with Artisan and turns in; gather: gathers with " +
                          "Gather & Chill and turns in; fish: turns in the fish you carry (it catches none). Without 'kind': the bonus request, " +
                          "else crafting, else gathering (Miner or Botanist); fishing only when the player asks for it. Delivers only as many as " +
                          "fit under the reward scrips' cap (fitUnderScripCap in get_custom_deliveries), and refuses when none fit. Satisfier " +
                          "crafts and gathers with the job its 'Job choice' setting picks, whatever the request's level: a crafting or gathering " +
                          "request that job can't make (levelOk false) is refused before anything is bought, and without 'kind' the next kind is " +
                          "chosen. With 'player_ranks_up' the delivery that ranks the client up is handed in without Satisfier and the tool waits " +
                          "until the player is out of the rank-up story. The result's 'workarounds' names Satisfier's version and where XIV MCP " +
                          "stepped in for it. Fewer delivered than asked (the scrip cap, a stop) makes the outcome partial; a rank-up ending it " +
                          "early does not. Requires 'Custom Deliveries' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "client": { "type": "string", "description": "The client's name (as get_custom_deliveries names them)." },
                    "kind": { "type": "string", "enum": ["craft", "gather", "fish"], "description": "Default: the bonus request, else craft, else gather. Use 'fish' only when the player asked for fishing." },
                    "player_ranks_up": { "type": "boolean", "description": "Leave the client's rank-up story to the player, so they can watch it (default false: Satisfier hands the delivery in and the story is clicked through). The deliveries before it go in as usual, with Satisfier. For the rank-up one the item is made and the character taken to the client, then XIV MCP hands it in itself the way a player does (talks to the client, picks the request, puts the item in, presses Hand Over) and clicks nothing after Hand Over: the tool waits until the player is out of the story. While the client's story plays, the delivery may be counted partway into it, and the tool waits. When the hand-over window is still open 10 seconds after Hand Over, or no story follows and the count does not go down within 10 seconds, the step fails saying why: retry it to hand it in again. Stopping or failing the step while the player is in the story, or in a conversation they started, leaves it alone too. When the delivery goes in without the client reaching the next rank (an item below the top collectability tier gives less satisfaction), the step ends saying so. When XIV MCP cannot get to Hand Over (a question from the game, a window that does not open), the player is told in game to hand it in and the tool waits for them; after 30 minutes without a hand-in it fails (in a conversation the player started after being asked, after 2 hours): when the player handed it in after all, skip the step; calling it again makes the item again if it is gone, has Satisfier take the character back to the client, then tries again. A run after the client ranked up (a resume or retry of the same job step) delivers nothing and ends. The story is waited out however long it lasts; when the game holds the character with no window left for a minute after the hand-in, it fails saying so: the delivery is done, skip the step. Changes nothing when no delivery of this week reaches the next rank." }
                  },
                  "required": ["client"]
                }
                """,
            ReadOnly = false,
            Handler = (args, ct) => Deliver(args.String("client") ?? throw new ToolException("'client' is required."), Kind(args),
                                            args.Bool("player_ranks_up", false), ct),
        };

        yield return new McpTool
        {
            Name = "do_custom_deliveries",
            Description = "Does this week's custom deliveries in a background job: plans every client's, then delivers them one by one.\n" +
                          "The plan stays within the weekly allowance: clients below their top rank first, clients whose 'The Customer Is Always " +
                          "Right' achievements are done last, then those with a bonus request, then those needing the most deliveries. Per client " +
                          "the bonus request first, then crafting as far as the scrip cap allows, gathering (Miner or Botanist) for the rest; " +
                          "never fishing unless asked for; only kinds a plugin can do; no crafting or gathering request the job Satisfier picks " +
                          "can't make ('leftOutForLevel' names those the plan would otherwise have delivered). Each delivery is a " +
                          "deliver_custom_delivery step. Fishing requests (kind 'fish' only) are caught first with WahTools (fish_until, at the " +
                          "top collectability tier). 'kind' applies to every client, 'clients' limits it. The plan shows per run its " +
                          "'rankUpDelivery', if one of its deliveries ranks the client up. With 'player_ranks_up' each rank-up story is left to " +
                          "the player (see deliver_custom_delivery): the deliveries stop at the first rank-up, followed by a do_custom_deliveries " +
                          "step that plans the rest again (the client has new requests then). As a job step it puts its steps into that job " +
                          "right after itself (the job's later steps stay) instead of starting another job. Watch it with " +
                          "wait_for_job. Requires 'Custom Deliveries' in /xivmcp; each step follows its own module.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "kind": { "type": "string", "enum": ["craft", "gather", "fish"], "description": "Deliver this kind for every client. Use 'fish' only when the player asked for fishing." },
                    "clients": { "type": "array", "items": { "type": "string" }, "description": "Only these clients." },
                    "player_ranks_up": { "type": "boolean", "description": "Leave each client's rank-up story to the player, to watch it (default false: Satisfier hands the delivery in and the story is clicked through). XIV MCP still hands in the delivery that ranks a client up, then clicks nothing in the story and waits until the player is out of it (if it cannot hand it in, it asks the player to: 30 minutes, then that step fails and the job waits for retry or skip), and plans again after it. While it waits, other tool calls that act in the game are refused, as during any job step." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var playerRanksUp = args.Bool("player_ranks_up", false);
                var only = args.Array("clients")?.Select(n => n?.ToString() ?? "").Where(n => n.Length > 0).ToList();
                var (clients, allowances, levels) = await ReadClients(ct).ConfigureAwait(false);
                var achievementLeft = new Dictionary<string, int?>();
                foreach (var c in clients.Where(c => c.Unlocked && c.DeliveriesLeft > 0))
                    achievementLeft[c.Name] = await AchievementProgress.DeliveriesLeft(c.Name, ct).ConfigureAwait(false);
                var npcs = await Game.Run(() => clients.Select(c => c.ForPlan(achievementLeft.GetValueOrDefault(c.Name), levels[c.Name])).ToList()).ConfigureAwait(false);
                var possible = Possible();
                var plan = DeliveryPlan.Choose(npcs, possible, allowances, Kind(args), only);
                // The requests the plan would have delivered if their job could make them, so the plan's choice is explained.
                var leftOut = DeliveryPlan.LeftOutForLevel(npcs, possible, allowances, Kind(args), only)
                    .Select(x => CannotMake(clients.First(c => c.Name == x.Npc.Name), x.Kind, levels[x.Npc.Name])).OfType<string>().ToList();
                if (plan.Count == 0)
                {
                    var why = allowances == 0 ? "No custom deliveries left this week."
                                              : string.Join(" ", ["Nothing to deliver: no unlocked client has a request a plugin can do.", .. leftOut]);
                    // Planning again after a rank-up: nothing left ends the deliveries, not the job.
                    if (playerRanksUp && JobManager.Instance?.InsertAfterCurrent("do_custom_deliveries", []) == true) return new { done = true, message = why };
                    throw new ToolException(why);
                }

                var rankUps = DeliveryPlan.RankUps(plan);
                // After a rank-up the client has new requests, and the plan from there on no longer holds: plan again then.
                var (runs, planAgain) = RankUpJob.Cut(rankUps, playerRanksUp);
                var steps = new List<JobManager.Step>();
                foreach (var (run, i) in plan.Take(runs).Select((r, i) => (r, i)))
                {
                    var c = clients.First(x => x.Name == run.Npc.Name);
                    if (run.Kind == DeliveryKind.Fish)
                    {
                        if (c.SpearFish) throw new ToolException($"{c.Name} wants a spearfished catch, which XIV MCP can't do yet. Leave out {c.Name}, or choose another kind.");
                        // The top tier gives the satisfaction a rank-up counts on; WahTools keeps lower catches as plain fish.
                        var top = await Game.Run(() => SatisfierBridge.TopCollectability(c.Items[2])).ConfigureAwait(false);
                        var have = await Game.Run(() => Items.CountInBags(c.Items[2], top)).ConfigureAwait(false);
                        if (have < run.Count) steps.Add(FeeshTools.CatchStep(c.Items[2], run.Count - have, top, 240, $"c{i}-"));
                    }
                    var deliver = new JobManager.Step
                    {
                        Id = $"d{i}", Tool = "deliver_custom_delivery",
                        Args = new JsonObject { ["client"] = c.Name, ["kind"] = run.Kind.ToString().ToLowerInvariant() },
                        Note = $"Deliver {run.Count} {Items.Name(c.Items[(int)run.Kind])} to {c.Name} ({run.Kind.ToString().ToLowerInvariant()})",
                    };
                    if (playerRanksUp) deliver.Args["player_ranks_up"] = true;
                    if (playerRanksUp && rankUps[i] is not null) deliver.Note += RankUpJob.RankUpNote;
                    steps.Add(deliver);
                }
                if (planAgain)
                    steps.Add(new()
                    {
                        Id = $"r{runs - 1}", Tool = "do_custom_deliveries", Args = RankUpJob.PlanAgainArgs(args.String("kind"), only),
                        Note = $"Plan the rest again after {plan[runs - 1].Npc.Name}'s rank-up",
                    });
                var planned = plan.Select((p, i) => new
                {
                    client = p.Npc.Name, kind = p.Kind.ToString().ToLowerInvariant(), count = p.Count, bonus = p.Npc.Bonus.Contains(p.Kind),
                    ranksUp = p.Npc.GainsRank, rankUpDelivery = rankUps[i], achievementDeliveriesLeft = p.Npc.AchievementLeft,
                });
                var plansAgain = planAgain ? $"The deliveries stop after {plan[runs - 1].Npc.Name}'s rank-up, and the rest is planned again then: the client has new requests." : null;
                var clientCount = plan.Select(p => p.Npc.Name).Distinct().Count();
                // A job that plans again changes its deliveries on the way: its name keeps no counts. As a job step (a rank-up's "plan the
                // rest again" step too) the steps go right after it in that job.
                var launch = jobs().StartOrInsert("do_custom_deliveries", playerRanksUp ? "Custom deliveries, rank-ups by you"
                                                     : $"Custom deliveries: {plan.Sum(p => p.Count)} for {clientCount} client{(clientCount == 1 ? "" : "s")}", steps, client());
                return new
                {
                    started = launch.Started,
                    added = launch.AddedText,
                    next = launch.Next,
                    allowancesLeft = allowances,
                    plan = planned,
                    plansAgain,
                    leftOutForLevel = leftOut.Count > 0 ? leftOut : null,
                };
            },
        };

        yield return new McpTool
        {
            Name = "stop_custom_delivery",
            Description = "Stops the custom delivery Satisfier is doing.\nRequires 'Custom Deliveries' in /xivmcp.",
            InputSchema = """{ "type": "object", "properties": {} }""",
            ReadOnly = false,
            Handler = (_, ct) => Game.Run(() =>
            {
                var was = SatisfierBridge.Running ? SatisfierBridge.Status : null;
                SatisfierBridge.Stop();
                return (object)new { stopped = was is not null, was };
            }),
        };
    }

    private static DeliveryKind? Kind(ToolArgs args) => args.String("kind")?.ToLowerInvariant() switch
    {
        null => null,
        "craft" => DeliveryKind.Craft,
        "gather" => DeliveryKind.Gather,
        "fish" => DeliveryKind.Fish,
        var k => throw new ToolException($"'kind' must be craft, gather or fish, not '{k}'."),
    };

    /// <summary>The kinds a plugin can do now: crafting with Artisan, gathering with Gather &amp; Chill, fishing with WahTools.</summary>
    private static HashSet<DeliveryKind> Possible()
    {
        var kinds = new HashSet<DeliveryKind>();
        if (PluginCompat.IsLoaded("Artisan")) kinds.Add(DeliveryKind.Craft);
        if (PluginCompat.IsLoaded(GatherChill)) kinds.Add(DeliveryKind.Gather);
        if (WahToolsBridge.Loaded) kinds.Add(DeliveryKind.Fish);
        return kinds;
    }

    private static readonly string[] KindNames = ["craft", "gather", "fish"];

    /// <summary>Gather &amp; Chill, which Satisfier gathers with.</summary>
    private const string GatherChill = "GatherChill";

    /// <summary>
    /// Satisfier's clients, the week's deliveries left, and per client its requests' levels against the jobs Satisfier would use:
    /// Satisfier's state and the job levels on the framework thread, the game data off it.
    /// </summary>
    private static async Task<(List<SatisfierBridge.Client> Clients, int Allowances, Dictionary<string, SatisfierBridge.RequestData> Levels)> ReadClients(
        CancellationToken ct, string? only = null)
    {
        await Task.Run(SatisfierBridge.PrepareJobRows, ct).ConfigureAwait(false);
        var (clients, allowances, pick) = await Game.Run(() =>
            (only is null ? SatisfierBridge.Clients() : [Find(only)], SatisfierBridge.Allowances(), SatisfierBridge.PickJobs())).ConfigureAwait(false);
        var levels = await Task.Run(() => SatisfierBridge.Requests(clients, pick), ct).ConfigureAwait(false);
        return (clients, allowances, levels);
    }

    /// <summary>Framework thread (reads the bags and currencies).</summary>
    private static object Overview(List<SatisfierBridge.Client> clients, int allowances, Dictionary<string, SatisfierBridge.RequestData> levels)
    {
        var possible = Possible();
        return new
        {
            deliveriesLeftThisWeek = allowances,
            automatic = KindNames.Where((_, i) => possible.Contains((DeliveryKind)i)),
            turnInAgent = SatisfierBridge.TurnInAgent(),
            clients = clients.Select(c =>
            {
                var request = levels[c.Name];
                // Every request of a rank adds the same satisfaction (game data); the smallest counts if that ever changes.
                var perDelivery = request.SatisfactionPerDelivery.Where(s => s > 0).DefaultIfEmpty(0).Min();
                return new
                {
                    client = c.Name,
                    unlocked = c.Unlocked,
                    rank = c.Rank,
                    satisfaction = c.SatisfactionMax > 0 ? $"{c.Satisfaction}/{c.SatisfactionMax}" : null,
                    satisfactionPerDelivery = c.Unlocked && c.SatisfactionMax > 0 && perDelivery > 0 ? perDelivery : (int?)null,
                    deliveriesToRankUp = c.Unlocked ? RankProgress.DeliveriesToRankUp(c.Satisfaction, c.SatisfactionMax, perDelivery) : null,
                    deliveriesLeft = c.DeliveriesLeft,
                    requests = c.Unlocked && c.Rank > 0
                        ? Enumerable.Range(0, 3).Select(i =>
                        {
                            var job = request.Jobs[i];
                            var usable = c.InBags(request, (DeliveryKind)i);
                            return new
                            {
                                kind = KindNames[i],
                                item = Items.Name(c.Items[i]),
                                bonus = c.Bonus[i],
                                stillTakes = c.Remaining[i],
                                inBags = Items.CountInBags(c.Items[i]),
                                // Deliveries past this would take a scrip over its cap (the game asks first; nothing answers).
                                fitUnderScripCap = ScripCap.DeliveriesThatFit(SatisfierBridge.Rewards(c, (DeliveryKind)i), c.Remaining[i]),
                                cappedBy = ScripCap.Limiting(SatisfierBridge.Rewards(c, (DeliveryKind)i), c.Remaining[i]) is { } cap
                                    ? $"{cap.Currency} {cap.Have:N0}/{cap.Max:N0}, up to {cap.PerDelivery} per delivery" : null,
                                level = job?.Level,
                                job = request.JobNames[i],
                                jobLevel = job?.JobLevel,
                                levelOk = job?.LevelOk(usable, c.Remaining[i]),
                                note = i == 2 && c.SpearFish ? "spearfishing" : null,
                            };
                        })
                        : null,
                };
            }),
        };
    }

    /// <summary>Why the job Satisfier would use cannot make a crafting or gathering request, or null when its level is not known.</summary>
    private static string? CannotMake(SatisfierBridge.Client c, DeliveryKind kind, SatisfierBridge.RequestData levels) =>
        levels.Jobs[(int)kind] is { } job && levels.JobNames[(int)kind] is { } name
            ? DeliveryLevelText.CannotMake(kind, Items.Name(c.Items[(int)kind]), c.Name, name, job)
            : null;

    /// <summary>The plugins that are missing for crafting or gathering, as sentences.</summary>
    private static IEnumerable<string> MissingPlugins()
    {
        if (!PluginCompat.IsLoaded("Artisan")) yield return "Crafting needs Artisan, which is not loaded.";
        if (!PluginCompat.IsLoaded(GatherChill)) yield return "Gathering needs Gather & Chill, which is not loaded.";
    }

    /// <summary>
    /// The client's cutscene after a turn-in (the week's last delivery, a rank-up) still holds the character when the deliveries are
    /// in, and dialogue follows it: wait the cutscene out (recovery doesn't interrupt one), then click through, so the character is
    /// free when the delivery returns.
    /// </summary>
    private static async Task<Recovery.Result> FinishConversation(CancellationToken ct)
    {
        var watch = new TurnInWatch(TimeSpan.FromSeconds(45));
        var actions = new List<string>();
        while (true)
        {
            // After a rank-up the client's cutscene ends in the rewards window, which waits for Accept while the game still counts
            // the character as watching the cutscene, so recovery alone would wait for it forever.
            if (await Game.Run(AcceptRankUp).ConfigureAwait(false))
            {
                actions.Add("Accepted the rank-up rewards.");
                watch.BlockedTooLong(false, DateTime.UtcNow);
                await Task.Delay(1500, ct).ConfigureAwait(false);
                continue;
            }
            var freed = await Recovery.Run(ct).ConfigureAwait(false);
            actions.AddRange(freed.Actions);
            // Dialogue clicked through in the client's cutscene is progress: only a cutscene that stands still for long gives up.
            if (freed.Actions.Count > 0) watch.BlockedTooLong(false, DateTime.UtcNow);
            if (!freed.Blocked || watch.BlockedTooLong(true, DateTime.UtcNow)) return freed with { Actions = actions };
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    private static async Task<object?> Deliver(string name, DeliveryKind? kind, bool playerRanksUp, CancellationToken ct)
    {
        var (found, allowances, levelsOf) = await ReadClients(ct, name).ConfigureAwait(false);
        var c = found[0];
        var levels = levelsOf[c.Name];
        // A run of this step after the player ranked the client up (a resume, a retry) must not start on the next rank's requests.
        // Only this step's own memory counts: a step added after a skipped one is meant for the next rank, and the skipped step's
        // memory would wrongly say the rank-up already happened.
        var memory = playerRanksUp ? JobManager.Instance?.StepMemory(DeliverTool, lend: false) : null;
        if (RankUpMemory.RankedUpSince(memory, c.Name, c.Rank))
            return new { client = c.Name, delivered = 0, rank = c.Rank, done = true, rankedUp = PlayerRankUp.AlreadyRankedUp(c.Name, c.Rank) };
        if (!c.Unlocked) throw new ToolException($"{c.Name} is not unlocked yet.");
        if (c.DeliveriesLeft == 0) throw new ToolException($"{c.Name} takes no more deliveries this week.");
        if (!await Game.Run(() => SatisfierBridge.HasIpc).ConfigureAwait(false))
            throw new ToolException("XIV MCP needs Satisfier 0.0.0.51 or newer, which starts deliveries for other plugins. Update Satisfier in /xlplugins.");
        var workarounds = new WorkaroundLog(SatisfierBridge.PluginId, await Game.Run(() => PluginCompat.Version(SatisfierBridge.PluginId)).ConfigureAwait(false));
        if (allowances == 0) throw new ToolException("No custom deliveries left this week.");
        var forPlan = await Game.Run(() => c.ForPlan(null, levels)).ConfigureAwait(false);
        if ((kind ?? DeliveryPlan.Choose([forPlan], Possible(), 99).FirstOrDefault()?.Kind) is not { } chosen)
        {
            var why = MissingPlugins().Concat(forPlan.Blocked?.Select(k => CannotMake(c, k, levels)).OfType<string>() ?? []).ToList();
            throw new ToolException($"None of {c.Name}'s requests can be delivered automatically now. " +
                                    (why.Count > 0 ? string.Join(" ", why) : "The scrips they pay may be at their cap: get_custom_deliveries shows fitUnderScripCap."));
        }
        switch (chosen)
        {
            case DeliveryKind.Craft when !PluginCompat.IsLoaded("Artisan"):
                throw new ToolException("Crafting deliveries need Artisan, which isn't loaded.");
            case DeliveryKind.Gather when !PluginCompat.IsLoaded(GatherChill):
                throw new ToolException("Gathering deliveries need Gather & Chill, which isn't loaded.");
            case DeliveryKind.Fish:
                var have = await Game.Run(() => Items.CountInBags(c.Items[2])).ConfigureAwait(false);
                if (have == 0)
                    throw new ToolException($"Catch {Items.Name(c.Items[2])} first (catch_fish), or let do_custom_deliveries catch and deliver them.");
                break;
        }

        var item = Items.Name(c.Items[(int)chosen]);
        var planned = c.Remaining[(int)chosen];
        var requested = planned;
        var statuses = new List<string>();

        // A turn-in that would take a scrip over its cap makes the game ask first, and nobody answers that question: deliver only
        // what fits, and say why.
        var rewards = await Game.Run(() => SatisfierBridge.Rewards(c, chosen)).ConfigureAwait(false);
        if (ScripCap.Limiting(rewards, planned) is { } cap)
        {
            var fits = ScripCap.DeliveriesThatFit(rewards, planned);
            var why = $"{cap.Currency} is at {cap.Have:N0}/{cap.Max:N0} and one delivery of {item} gives up to {cap.PerDelivery}";
            if (fits == 0)
                throw new ToolException($"Delivering {item} to {c.Name} would take {cap.Currency} over its cap: {why}. Spend some {cap.Currency} first.");
            statuses.Add($"Only {fits} of {planned} deliveries fit under the cap: {why}.");
            planned = fits;
        }
        var (usable, atClient) = await Game.Run(() => (c.InBags(levels, chosen), SatisfierBridge.AtClient(c))).ConfigureAwait(false);
        // With player_ranks_up the delivery that ranks the client up is handed in apart, its story left to the player; the ones before
        // it go in as usual.
        var plan = RankUpTurnIn.Plan(playerRanksUp, c.Satisfaction, c.SatisfactionMax, levels.SatisfactionPerDelivery[(int)chosen],
                                     planned, allowances, usable, atClient);
        var toTurnIn = plan.ToTurnIn;
        // Satisfier crafts and gathers with the job its settings pick, whatever the request's level, and makes all the request still
        // takes, whatever the scrip cap: refuse before it buys anything when that job cannot make them.
        if (levels.Jobs[(int)chosen] is { } job && levels.JobNames[(int)chosen] is { } jobName &&
            job.Refuses(SatisfierMakes.Items(chosen, c.Remaining[(int)chosen], usable)))
            throw new ToolException($"{DeliveryLevelText.CannotMake(chosen, item, c.Name, jobName, job)} Nothing was bought or made. Raise {jobName} " +
                                    $"to level {job.MinLevel}, choose another job in Satisfier's settings (Job choice), or deliver another kind.");
        if (plan.LeftToPlayer && !RankUpMemory.Remembers(memory, c.Name)) JobManager.Instance?.SetStepMemory(DeliverTool, RankUpMemory.Remember(c.Name, c.Rank));
        IDisposable? limit = null;
        var rankedUp = false;
        var lastLeft = c.DeliveriesLeft;
        var progressAt = DateTime.UtcNow;
        var turnIn = new TurnInWatch(TimeSpan.FromSeconds(45));
        DateTime? supplyOpenSince = null;
        DateTime? questionSince = null;
        var window = await Game.Run(SatisfierBridge.KeepWindowOpen).ConfigureAwait(false);
        // Satisfier turns in itself; YesAlready's own turn-in races it (see PluginCompat.PauseYesAlready).
        using var yesAlready = PluginCompat.PauseYesAlready("custom deliveries");
        bool Busy() => SatisfierBridge.Running;
        bool StopAll()
        {
            SatisfierBridge.Stop();
            return true;
        }
        try
        {
            if (plan.SkipSatisfier)
                statuses.Add($"You are at {c.Name} with {item} in your bags, and the rank-up delivery is the first: Satisfier is left out.");
            else
                await Game.Run(() =>
                {
                    if (!SatisfierBridge.Start(c, chosen))
                        throw new ToolException($"Satisfier did not start delivering {item} to {c.Name}: it may already be running (stop_custom_delivery stops it).");
                    // Satisfier turns in all a request still takes, the rank-up one too: it gets the client with only the deliveries
                    // before it left, so its turn-in ends there by itself, at the client, with every item made.
                    if (plan.LeftToPlayer) limit = SatisfierBridge.LimitTurnIns(c, toTurnIn, levels.SatisfactionPerDelivery);
                    return true;
                }).ConfigureAwait(false);
            if (limit is not null) workarounds.Used(SatisfierWorkarounds.StopBeforeRankUp);
            if (!plan.SkipSatisfier) await Task.Delay(1000, ct).ConfigureAwait(false);
            var deadline = DateTime.UtcNow.AddHours(2);
            while (!plan.SkipSatisfier && await Game.Run(Busy).ConfigureAwait(false))
            {
                if (DateTime.UtcNow > deadline) throw new ToolException($"The delivery is still running after two hours ({statuses.LastOrDefault()}).");
                // A rank-up shows its rewards in a window that waits for Accept; Satisfier doesn't press it. Left to the player, the
                // window is theirs.
                if (!plan.LeftToPlayer && await Game.Run(AcceptRankUp).ConfigureAwait(false)) statuses.Add("Accepted the rank-up rewards.");
                var status = await Game.Run(() => SatisfierBridge.Status).ConfigureAwait(false);
                if (status.Length > 0 && statuses.LastOrDefault() != status) statuses.Add(status);
                // Done once the planned deliveries are in. A rank-up brings new requests, which Satisfier would wait for in the
                // turn-in window without the items: stop it there too. With a rank-up left to the player Satisfier runs to its end,
                // closing the client's windows itself.
                var now = await Game.Run(() => Find(c.Name)).ConfigureAwait(false);
                if (now.DeliveriesLeft != lastLeft) { lastLeft = now.DeliveriesLeft; progressAt = DateTime.UtcNow; }
                // Satisfier's own line (what it does now), with the deliveries handed in of those planned.
                XivMcp.Jobs.CallStatus.Set(status.Length > 0 ? status : $"Delivering to {c.Name}", Math.Max(0, c.DeliveriesLeft - now.DeliveriesLeft),
                                           plan.ToTurnIn > 0 ? plan.ToTurnIn : null, "deliveries", XivMcp.Jobs.Activities.Deliver);
                // Checked before the conversation: the client's cutscene after the last turn-in still holds the character then.
                rankedUp = now.Rank != c.Rank;
                if (plan.Done(c.DeliveriesLeft - now.DeliveriesLeft, rankedUp))
                {
                    await Game.Run(StopAll).ConfigureAwait(false);
                    // A story left to the player is theirs, also when the rank-up came early: PlayerRanksUp waits it out.
                    if (plan.LeftToPlayer) break;
                    var freed = await FinishConversation(ct).ConfigureAwait(false);
                    if (freed.Actions.Count > 0) statuses.Add($"After the turn-in: {string.Join(" ", freed.Actions)}");
                    if (freed.Problem is { } problem) statuses.Add($"The character is still held after the turn-in: {problem}");
                    if (rankedUp) statuses.Add($"{c.Name} ranked up: new requests.");
                    break;
                }

                // The turn-in conversation can get in the way: a turn-in window left open makes the game count the player as busy;
                // one can also load hidden, or vanish while the game still holds the conversation. Get free unless Satisfier is turning
                // in ("Turning in"). When turning in stalls, it is stuck.
                var inConversation = await Game.Run(() =>
                    GameWindows.Ready("SatisfactionSupply") || GameWindows.Ready("SelectString") || Recovery.OrphanedEvent).ConfigureAwait(false);
                supplyOpenSince = inConversation ? supplyOpenSince ?? DateTime.UtcNow : null;
                var turningIn = TurnInWatch.SatisfierTurningIn(status);
                var asking = turningIn && await Game.Run(() => GameWindows.Ready("SelectYesno")).ConfigureAwait(false);
                questionSince = asking ? questionSince ?? DateTime.UtcNow : null;
                if (supplyOpenSince is { } openSince && !turningIn && DateTime.UtcNow - openSince > TimeSpan.FromSeconds(5))
                {
                    var freed = await Recovery.Run(ct).ConfigureAwait(false);
                    if (freed.Actions.Count > 0) statuses.Add($"The turn-in conversation was in the way: {string.Join(" ", freed.Actions)}");
                    // A cutscene (the client's, after a rank-up) ends on its own: wait it out, unless it lasts.
                    if (freed.Problem is { } problem && (!freed.Blocked || turnIn.BlockedTooLong(true, DateTime.UtcNow)))
                        throw new ToolException($"The turn-in conversation with {c.Name} is stuck: {problem}");
                    if (!freed.Blocked) turnIn.BlockedTooLong(false, DateTime.UtcNow);
                    supplyOpenSince = null;
                }
                else if (questionSince is { } asked && DateTime.UtcNow - asked > TimeSpan.FromSeconds(3))
                {
                    // Satisfier does not answer a question during the turn-in (the game asks e.g. before a turn-in
                    // that would overcap a currency): stop and say what it asked, rather than waiting for the stall.
                    await Game.Run(StopAll).ConfigureAwait(false);
                    var freed = await Recovery.Run(ct).ConfigureAwait(false);
                    statuses.Add($"The game asked a question during the turn-in, which nothing answers: stopped it. {string.Join(" ", freed.Actions)}".TrimEnd());
                    break;
                }
                else if (turnIn.Stalled(turningIn && plan.WatchStall, progressAt, DateTime.UtcNow))
                {
                    await Game.Run(StopAll).ConfigureAwait(false);
                    var freed = await Recovery.Run(ct).ConfigureAwait(false);
                    statuses.Add($"Turning in stalled for 45 seconds: stopped it. {string.Join(" ", freed.Actions)}".TrimEnd());
                    break;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            if (plan.LeftToPlayer)
            {
                // Satisfier is done: its count goes back, and its window closes so it does not cover the client's story.
                await Game.Run(() => { limit?.Dispose(); window.Dispose(); return true; }).ConfigureAwait(false);
                rankedUp = await PlayerRanksUp(c, levels, chosen, item, toTurnIn, statuses, workarounds, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await Game.Run(StopAll).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await Game.Run(() => { limit?.Dispose(); window.Dispose(); return true; }).ConfigureAwait(false);
        }

        // What went in: the client's deliveries left this week (Satisfier's per-request count starts over after a rank-up).
        var after = await Game.Run(() => Find(c.Name)).ConfigureAwait(false);
        var delivered = c.DeliveriesLeft - after.DeliveriesLeft;
        if (delivered <= 0)
            throw new ToolException($"Satisfier stopped without delivering {item} to {c.Name}. Its last step: {statuses.LastOrDefault() ?? "none"}. " +
                                    "Satisfier's window (/vsatisfy) and the Dalamud log say more.");
        // Short of what the request still takes: the scrip cap kept some back, or Satisfier stopped. A rank-up ends it early by design (new
        // requests come with it).
        var left = new List<LeftOut>();
        if (!rankedUp && delivered < requested)
        {
            var capped = requested - planned;
            if (capped > 0) left.Add(new LeftOut($"{item} for {c.Name}", "the scrip cap leaves no room for them", LeftOutCodes.PastCap, capped));
            if (planned - delivered > 0)
                left.Add(new LeftOut($"{item} for {c.Name}", $"Satisfier stopped: {statuses.LastOrDefault() ?? "no last step"}", LeftOutCodes.Failed, planned - delivered));
        }
        return ToolOutcome.Of(new
        {
            client = c.Name,
            kind = chosen.ToString().ToLowerInvariant(),
            item,
            delivered,
            requested,
            rank = after.Rank,
            rankedUp = rankedUp ? $"{c.Name} reached rank {after.Rank}: new requests. Plan the rest again (get_custom_deliveries, do_custom_deliveries)." : null,
            deliveriesLeft = after.DeliveriesLeft,
            deliveriesLeftThisWeek = await Game.Run(SatisfierBridge.Allowances).ConfigureAwait(false),
            steps = statuses,
            workarounds = workarounds.Report(),
        }, left, () => $"Delivered {delivered} of {requested} {item} to {c.Name}; not delivered: {ToolOutcome.List(left)}.");
    }

    private const string DeliverTool = "deliver_custom_delivery";

    /// <summary>
    /// The rank-up delivery, its story left to the player: once the deliveries before it are in and its item is in the bags, hands it in
    /// (<see cref="HandInRankUp"/>; if that fails, asks the player in game to) and waits until it is counted, then until the player is
    /// out of the client's story, and judges then whether the client ranked up. Never clicks or recovers anything in a conversation
    /// the player started meanwhile, also when the step is stopped or fails (<see cref="JobManager.PlayerInConversation"/>); see
    /// <see cref="HandInWait"/> and <see cref="StoryWait"/> for when it gives up. Returns true once the client ranked up.
    /// </summary>
    private static async Task<bool> PlayerRanksUp(SatisfierBridge.Client c, SatisfierBridge.RequestData levels, DeliveryKind kind, string item, int before,
                                                  List<string> statuses, WorkaroundLog workarounds, CancellationToken ct)
    {
        var (now, have) = await Game.Run(() => (Find(c.Name), c.InBags(levels, kind))).ConfigureAwait(false);
        var delivered = c.DeliveriesLeft - now.DeliveriesLeft;
        if (now.Rank == c.Rank && (delivered < before || have == 0))
            throw new ToolException($"Satisfier stopped before the rank-up delivery to {c.Name} was ready (" +
                                    (before > 0 ? $"{delivered} of the {before} before it are in, " : "") +
                                    $"{have} {item} in the bags). Its last step: {statuses.LastOrDefault() ?? "none"}.");
        var askedPlayer = now.Rank == c.Rank;
        var outcome = askedPlayer ? HandIn.Wait : HandIn.RankedUp;
        var handedIn = false;
        if (askedPlayer)
        {
            ct.ThrowIfCancellationRequested();
            XivMcp.Jobs.CallStatus.Set($"Handing in {item} to {c.Name}", activity: XivMcp.Jobs.Activities.Deliver);
            var problem = await HandInRankUp(c, kind, ct).ConfigureAwait(false);
            handedIn = problem is null;
            if (handedIn)
            {
                workarounds.Used(SatisfierWorkarounds.HandInRankUp);
                // From Hand Over on, the client's story is the player's, also when the step is stopped meanwhile.
                JobManager.Instance?.PlayerInConversation(DeliverTool, true);
                statuses.Add($"Handed in {item} to {c.Name} ({before} delivered before it); nothing after Hand Over is clicked.");
                XivMcp.Jobs.CallStatus.Milestone($"Handed in {item}: {c.Name}'s story is yours.");
                XivMcp.Jobs.CallStatus.Set($"Waiting for you to finish {c.Name}'s story", activity: XivMcp.Jobs.Activities.Wait);
            }
            else
            {
                PlayerGuide.Ask(PlayerRankUp.Ask(item, c.Name), $"Waiting for you to hand in {item} to {c.Name}");
                statuses.Add($"Could not hand in {item} ({problem}), so the rank-up delivery is left to you ({before} delivered before it): " +
                             $"asked you in game to hand it in.");
            }
            var wait = new HandInWait(DateTime.UtcNow, now.DeliveriesLeft, handedOver: handedIn);
            try
            {
                while (outcome == HandIn.Wait)
                {
                    var (client, inConversation, windowOpen) = await Game.Run(() => (Find(c.Name), InConversation(), GameWindows.Ready("Request"))).ConfigureAwait(false);
                    outcome = wait.Poll(DateTime.UtcNow, inConversation, client.Rank != c.Rank, client.DeliveriesLeft, handedIn && windowOpen);
                    // Only a conversation the player started is theirs: one held from before (a menu left open) recovery may close.
                    JobManager.Instance?.PlayerInConversation(DeliverTool, handedIn || wait.PlayersConversation || outcome is HandIn.RankedUp or HandIn.WentIn);
                    if (outcome == HandIn.NotCounted)
                    {
                        // With the hand-over window still open the click did not land and no story started: recovery may close the
                        // window. Without it no story is playing either (the wait goes on while one does).
                        if (windowOpen) JobManager.Instance?.PlayerInConversation(DeliverTool, false);
                        throw new ToolException(PlayerRankUp.NotCounted(item, c.Name, windowOpen));
                    }
                    if (outcome is HandIn.TimedOut or HandIn.TimedOutInConversation)
                    {
                        var stillHave = await Game.Run(() => c.InBags(levels, kind)).ConfigureAwait(false) > 0;
                        throw new ToolException(PlayerRankUp.TimedOut(item, c.Name, stillHave, outcome == HandIn.TimedOutInConversation));
                    }
                    if (outcome == HandIn.Wait) await Task.Delay(2000, ct).ConfigureAwait(false);
                }
            }
            finally { PlayerGuide.Done(); }
        }

        // The client's story goes on after the delivery: the next step must not find the player in it.
        JobManager.Instance?.PlayerInConversation(DeliverTool, true);
        var story = new StoryWait();
        while (true)
        {
            var (inConversation, heldWithoutWindow) = await Game.Run(() =>
                (InConversation(), Recovery.OrphanedEvent && !InCutscene() && !StoryWindows.Any(GameWindows.Ready))).ConfigureAwait(false);
            switch (story.Poll(DateTime.UtcNow, inConversation, heldWithoutWindow))
            {
                case StoryEnd.Over:
                    JobManager.Instance?.PlayerInConversation(DeliverTool, false);
                    var rank = (await Game.Run(() => Find(c.Name)).ConfigureAwait(false)).Rank;
                    outcome = PlayerRankUp.AfterStory(outcome, rank != c.Rank);
                    statuses.Add(outcome == HandIn.WentInShort ? PlayerRankUp.WentInShort(item, c.Name)
                                 : handedIn ? $"{c.Name} reached rank {rank}, and you are out of the story."
                                 : askedPlayer ? $"You handed in {item}: {c.Name} reached rank {rank}."
                                 : $"{c.Name} reached rank {rank}, and you are out of the story.");
                    return outcome == HandIn.RankedUp;
                case StoryEnd.HeldWithoutWindow:
                    throw new ToolException(PlayerRankUp.HeldWithoutWindow(c.Name));
            }
            await Task.Delay(2000, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Hands in the rank-up delivery for the player (<see cref="RankUpHandIn"/>), who then only watches the story. Null once Hand Over
    /// was pressed, else what kept it from getting there (the player is asked to hand it in instead).
    /// </summary>
    private static async Task<string?> HandInRankUp(SatisfierBridge.Client c, DeliveryKind kind, CancellationToken ct)
    {
        if (await Task.Run(() => RankUpHandIn.DeliveryEntry(c.Index), ct).ConfigureAwait(false) is not { } entry)
            return $"the game data has no delivery entry for {c.Name}'s menu";
        var handIn = new RankUpHandIn(c, (int)kind, c.Items[(int)kind], entry);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            switch (await Game.Run(handIn.Step).ConfigureAwait(false))
            {
                case RankUpHandIn.Next.HandedOver: return null;
                case RankUpHandIn.Next.Failed: return handIn.Problem;
                case RankUpHandIn.Next.FillSlot:
                    if (await RankUpHandIn.FillSlot(handIn.SlotToFill, ct).ConfigureAwait(false) is { } problem)
                        return $"the hand-over window {problem}";
                    continue;
            }
            // Each window is acted on as soon as it is ready; RankUpHandIn waits for the game's answer before acting on it again.
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return "it did not get to Hand Over within 30 seconds";
    }

    /// <summary>
    /// Windows a client's story can show that are not on recovery's list of conversation windows (it only sees them while focused): a
    /// quest the client offers, a quest it completes. While one is open the character is not held without a window.
    /// </summary>
    private static readonly string[] StoryWindows = ["JournalAccept", "JournalResult"];

    private static bool InCutscene() =>
        Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent] ||
        Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene] ||
        Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene78];

    /// <summary>The character is in a conversation, a cutscene or the rank-up rewards window. Framework thread.</summary>
    private static bool InConversation() => Recovery.Occupied || GameWindows.Ready("SatisfactionSupplyResult") || InCutscene();

    /// <summary>Presses Accept on the rank-up rewards window (SatisfactionSupplyResult) when it is open.</summary>
    private static unsafe bool AcceptRankUp()
    {
        if (!GameWindows.Ready("SatisfactionSupplyResult")) return false;
        var addon = (FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase*)GameWindows.Ptr("SatisfactionSupplyResult").Address;
        return VentureTools.Click(addon, addon->GetComponentButtonById(36));
    }

    private static SatisfierBridge.Client Find(string name)
    {
        var clients = SatisfierBridge.Clients();
        return clients.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
               ?? clients.FirstOrDefault(c => Game.Matches(c.Name, name))
               ?? throw new ToolException($"No custom delivery client named '{name}'. Clients: {string.Join(", ", clients.Select(c => c.Name))}.");
    }
}

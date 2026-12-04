using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Caching;
using XivMcp.Fashion;
using XivMcp.Gear;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The Fashion Report and what it needs: putting on gear, taking items out of the glamour dresser or armoire, this week's report
/// (fashionreportxiv.com), presenting to the Masked Rose, and one job that does all of it for a ready-made set.
/// </summary>
internal static partial class FashionTools
{
    private const string ReportUrl = "https://fashionreportxiv.com/api/report-state";
    private const uint MaskedRose = 1025176;

    /// <summary>"Passion for Fashion", the quest that unlocks the Fashion Report.</summary>
    private const uint UnlockQuest = 68617;

    /// <summary>The site's guide (theme, hints and sets), shared by the tools for a few minutes so calls one after another download it once.</summary>
    private static readonly TimedCache<string, WeeklyReport> Reports = new(TimeSpan.FromMinutes(5));
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The Gold Saucer VIP Card (item) and the bonus it grants (status).</summary>
    private const uint VipCardItem = 14947, VipCardStatus = 1079;

    /// <summary>The glamour dresser in inn rooms, and the armoire objects (from AutoRetainer's armoire code).</summary>
    private static readonly uint[] GlamourDressers = [2009439];
    private static readonly uint[] Armoires = [2001405, 2001406, 2001407, 2005630, 2007709];

    private static readonly InventoryType[] Carried =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck, InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
    ];

    public static IEnumerable<McpTool> Create(Configuration config, RetainerTracker retainers, GlamourTracker glamour, Func<JobManager> jobs, Func<string?> client)
    {
        yield return EditPlateTool(config, glamour);
        yield return RestoreOutfitTool();

        yield return new McpTool
        {
            Name = "equip_items",
            Description = "Puts on pieces of gear from the bags or the armoury chest, each into its slot (rings into a free ring slot; name a ring " +
                          "twice to wear it on both hands; 'left_ring' puts a ring on the left hand in particular), as if the player equipped them, one after another as the server confirms each. " +
                          "When several copies are carried, {\"item\": ..., \"look\": ...} picks one: \"none\" for a copy without a glamour, or the item whose look (glamour) it shows. Waits for a gear change still in progress (e.g. right after switch_gearset) to finish first and tries a piece the game drops up to 3 times; concurrent calls wait for each other. Checks that the current job and level can wear each one. Out of combat only. Requires 'Items & " +
                          "retainers' in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": {{EquipItemSchema("Item name or id, or {item, look} for a copy with that look.")}}, "description": "The gear to put on." },
                    "left_ring": {{EquipItemSchema("A ring to put on the left hand in particular, after 'items'.")}}
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var items = EquipRequests(args.Array("items"));
                var left = args.Node("left_ring") is { } l ? EquipRequestOf(l) : null;
                if (items.Count == 0 && left is null) throw new ToolException("Give 'items' or 'left_ring'.");
                return new { equipped = await EquipAll(items, ct, leftRing: left).ConfigureAwait(false) };
            },
        };

        yield return new McpTool
        {
            Name = "store_in_armoire",
            Description = "Puts items from the bags into the armoire, which keeps them without using bag or retainer space (only items the " +
                          "armoire accepts: quest and event gear, crafter and gatherer tools from class quests, ...). Needs the player in an inn room " +
                          "(navigate_to inn first): XIV MCP walks to the armoire, opens it and stores each item. Items it doesn't accept are reported " +
                          "and stay in the bags. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": { "type": ["string", "integer"] }, "minItems": 1, "description": "Item names or ids." }
                  },
                  "required": ["items"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var names = (args.Node("items")?.AsArray() ?? throw new ToolException("'items' is required.")).Select(n => n?.ToString() ?? "").ToList();
                return await ToArmoire(names, ct).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "retrieve_glamour_item",
            Description = "Takes an item out of the glamour dresser or the armoire into the bags. Needs the player in an inn room (navigate_to " +
                          "inn first): XIV MCP walks to the dresser or armoire, opens it and takes the item out. 'from' says where (default: the " +
                          "glamour dresser if the item is there, otherwise the armoire). Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": ["string", "integer"], "description": "Item name or id." },
                    "from": { "type": "string", "enum": ["dresser", "armoire"], "description": "Where it is stored." }
                  },
                  "required": ["item"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var item = await Game.Run(() => ResolveItem(args.Node("item")?.ToString() ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
                var from = args.String("from") ?? await Game.Run(() => InDresser(item.RowId) ? "dresser" : "armoire").ConfigureAwait(false);
                return from == "armoire" ? await FromArmoire(item, ct).ConfigureAwait(false) : await FromDresser(item, ct).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "get_fashion_report",
            Description = "This week's Fashion Report: the theme and the hint per slot from fashionreportxiv.com, and 'plan': the outfit " +
                          "complete_fashion_report would put together to reach 'target' points (80, the default: the full MGP; or 100, which " +
                          "also gives the Fashion Leader title once), from the items the site lists for each hint, the week's dyes and what " +
                          "the player has (worn, bags, armoury chest, retainers, armoire, and looks from the glamour dresser or armoire put on a " +
                          "spare piece with a glamour plate), with the " +
                          "expected score, where each piece comes from and about how much gil buying it all costs ('gil'). The outfit can be " +
                          "for any saved gear set, not only the one worn now: each gear set's pieces as they are now (with their glamours and " +
                          "dyes), its job and that job's level decide what else fits, and the cheapest outfit wins ('plan.gearset'; a tie stays " +
                          "on the current one). 'otherGearsets' are the next best, 'gearsetsLeftOut' the ones that could not be planned for and " +
                          "why; 'gearsets' limits the choice. Nothing is changed. " +
                          "'hasLeaderTitle' says whether the player has the title already (then 100 adds nothing over 80; null until the game " +
                          "has sent the titles). 'siteOutfit' is the site's own ready-made outfit for that score, for reference. 'week' is the " +
                          "site's week and 'currentWeek' the week it is now. From the Tuesday reset until the site posts the new week (some " +
                          "time after judging opens) the theme, hints and plan are left out, as they are an earlier week's. The site posts the " +
                          "hints first, then the dyes, then its outfits: the plan needs only the hints, and leaves dyes out until the site has " +
                          "found them (dyesKnown). Also when judging opens and closes (Friday 08:00 UTC to the Tuesday reset; both ahead before " +
                          "Friday), whether the player unlocked the Fashion Report, and the attempts left and high score once the Masked Rose " +
                          "was talked to this session. The site's guide is kept for 5 minutes ('fetchedAt'), shared with " +
                          "complete_fashion_report. complete_fashion_report does the rest. Goes online (Online lookups in /xivmcp).",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "target": { "type": "integer", "enum": [80, 100], "description": "The score to aim for: 80 (default, the full MGP) or 100 (also the Fashion Leader title)." },
                    "max_market_price": { "type": "integer", "minimum": 1, "description": "Most gil per piece on the market board (default 50000)." },
                    "gearsets": { "type": "array", "items": { "type": ["string", "integer"] }, "description": "Only these gear sets (numbers, names or jobs); default: every saved gear set, and the outfit worn now." }
                  }
                }
                """,
            Handler = async (args, ct) =>
            {
                var target = TargetArg(args);
                var (report, fetchedAt) = await FetchReport(ct).ConfigureAwait(false);
                var set = target == 100 ? report.Easy100 : report.Easy80;
                var status = ReportStatus.Of(report, set, DateTime.UtcNow);
                var unlocked = await Game.RunLoggedIn(Unlocked).ConfigureAwait(false);
                var state = await Game.Run(ReportState).ConfigureAwait(false);
                var hasTitle = await Game.RunLoggedIn(HasLeaderTitle).ConfigureAwait(false);
                var facts = new
                {
                    week = status.Week, currentWeek = status.CurrentWeek, hintsAreThisWeeks = status.HintsAreThisWeeks, target, hasLeaderTitle = hasTitle, fetchedAt,
                    judgingOpen = status.JudgingOpen, judgingOpensAt = status.JudgingOpensUtc, judgingClosesAt = status.JudgingClosesUtc,
                    unlocked, unlockQuest = unlocked ? null : await Game.Run(UnlockQuestText).ConfigureAwait(false),
                    attemptsLeft = state?.Remaining, highScore = state?.HighScore,
                };
                if (!status.HintsAreThisWeeks) return facts;
                // The plan complete_fashion_report would make: replacing a dye the player put on only when nothing else reaches the score.
                var maxMarketPrice = args.Int("max_market_price", 50_000, 1, int.MaxValue);
                var gathered = await Gather(report, set, retainers, glamour, maxMarketPrice, await GearsetsArg(args).ConfigureAwait(false), jobs().CanRun("switch_gearset"), jobs().CanRun("edit_glamour_plate"), ct).ConfigureAwait(false);
                var plans = await Solve(gathered, target, false).ConfigureAwait(false);
                if (!plans[0].Outfit.ReachesTarget) plans = await Solve(gathered, target, true).ConfigureAwait(false);
                var plan = plans[0];
                return new
                {
                    facts.week, facts.currentWeek, theme = report.Theme,
                    hints = report.Hints.Select(h => new { h.Slot, h.Hint }),
                    facts.hintsAreThisWeeks, facts.target, facts.hasLeaderTitle, facts.fetchedAt,
                    plan = plan.Describe(), note = TitleNote(target, hasTitle),
                    otherGearsets = plans.Count > 1 ? plans.Skip(1).Take(5).Select(p => p.Summary()) : null,
                    gearsetsLeftOut = gathered.LeftOut.Count > 0 ? gathered.LeftOut : null,
                    siteOutfit = new
                    {
                        isThisWeeks = status.SetIsThisWeeks, postedAt = status.SetPostedUtc,
                        pieces = status.SetIsThisWeeks ? set.Pieces.Select(p => new { slot = p.Slot, item = p.Item, dye = p.Dye }) : null,
                        otherDyes = status.SetIsThisWeeks ? set.OtherDyes.Select(d => new { slot = d.Slot, dye = d.Dye }) : null,
                    },
                    facts.judgingOpen, facts.judgingOpensAt, facts.judgingClosesAt, facts.unlocked, facts.unlockQuest,
                    facts.attemptsLeft, facts.highScore,
                    theorycraft = report.Theorycraft,
                };
            },
        };

        yield return new McpTool
        {
            Name = "present_fashion_report",
            Description = "Presents the player's outfit to the Masked Rose at the Gold Saucer for this week's Fashion Report (Friday to the Tuesday " +
                          "reset): puts on the given 'items' first (from the bags or armoury chest), goes to the Masked Rose, chooses to be " +
                          "judged and confirms, and returns the score. For an outfit of the player's choosing; complete_fashion_report puts together an outfit " +
                          "for 80 or 100 points and ends with this. Right before talking to her it uses a Gold Saucer VIP Card (more MGP) unless " +
                          "its bonus is already active, if the setting in /xivmcp says so (on by default) or 'use_vip_card' is true. " +
                          "Pieces complete_fashion_report bought for the report are thrown away after judging when cheap enough, if the setting says so and the player approves in game. The look counts as worn, including glamours and dyes. Each week has 4 " +
                          "attempts; the best one counts.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": {{EquipItemSchema("Item name or id, or {item, look} for a copy with that look, as equip_items.")}}, "description": "Gear to put on first." },
                    "left_ring": {{EquipItemSchema("A ring to put on the left hand in particular (a week's ring hint is for one hand). With it, rings in 'items' go on the right hand.")}},
                    "use_vip_card": { "type": "boolean", "description": "Use a Gold Saucer VIP Card right before presenting (default: the setting in /xivmcp, on unless turned off)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var vipCard = args.Node("use_vip_card") is { } v ? v.GetValue<bool>() : config.FashionReportVipCard;
                if (!FashionSchedule.IsJudgingOpen(DateTime.UtcNow)) throw new ToolException("The Masked Rose only judges from Friday 08:00 UTC until the weekly reset on Tuesday.");
                var steps = new List<string>();
                await EquipAll(EquipRequests(args.Array("items")), ct, item => steps.Add($"Put on {item}."), args.Node("left_ring") is { } l ? EquipRequestOf(l) : null)
                    .ConfigureAwait(false);
                // Only what complete_fashion_report bought for the report, never items a caller names.
                var discard = config.FashionReportDiscard ? BoughtForReport.Keys.ToList() : [];
                return await Present(steps, vipCard, discard, config.FashionReportDiscardMaxValue, config.AllowOnlineData, ct).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "complete_fashion_report",
            Description = "Does this week's Fashion Report, aiming for 'target' points: 80 (the default: the full MGP) or 100 (also the " +
                          "Fashion Leader title, given once: when the player has it, 100 adds nothing over 80). Plans " +
                          "the cheapest outfit that reaches it, for the outfit worn now or any saved gear set (see get_fashion_report's 'plan'; " +
                          "'gearsets' limits the choice): for each hint, any item fashionreportxiv.com " +
                          "lists for it, and the week's exact dyes, preferring what the player wears, then carries, then has with a retainer or " +
                          "in the armoire, then its look from the glamour dresser or armoire on a glamour plate (edit_glamour_plate), applied to a " +
                          "spare piece (no glamour, no dye, in no gear set) or one bought for it, or to the gear set's own piece only after the " +
                          "player approves in game, then a vendor, then the market board up to " +
                          "'max_market_price', then a dungeon with AutoDuty for the site's own pieces. Empty slots get a piece, since they " +
                          "score nothing. Pieces with no dye, or bought for the report, are dyed freely; a dye the player put on is only " +
                          "replaced after they approve in game. Then it starts one background job that gets the pieces, buys the dyes, dyes, " +
                          "puts the outfit on and presents it to the Masked Rose. For another gear set, the job changes to it first, plans " +
                          "again from what is then worn (going on to the next best gear set if that falls short, and asking again only if it " +
                          "then buys more than the player was told). The job ends with finally steps, which also run when it is cancelled: " +
                          "they change back to the gear set worn at the start and put back the outfit worn then (restore_outfit), moving the " +
                          "pieces worn for the report from the armoury chest to the bags. When the score cannot be reached it says how far the best " +
                          "outfit gets and starts nothing. The result's plan says about how much gil it spends ('gil'). When judging is closed (then the job only prepares the outfit) or the site's hints " +
                          "are not this week's yet, the player is asked in game once the job is planned, with the reasons, the planned outfit and what it " +
                          "buys (nothing is asked when there is nothing to do); if they decline, the error repeats what they were told. Until the site has found the week's dyes, the plan leaves them out. Follow it with get_job. Goes online for the site's guide and hint lists (Online lookups in /xivmcp; " +
                          "kept for 5 minutes, shared with get_fashion_report) and market prices; each step follows its own module.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "target": { "type": "integer", "enum": [80, 100], "description": "The score to aim for: 80 (default, the full MGP) or 100 (also the Fashion Leader title)." },
                    "max_market_price": { "type": "integer", "minimum": 1, "description": "Most gil per piece on the market board (default 50000)." },
                    "gearsets": { "type": "array", "items": { "type": ["string", "integer"] }, "description": "Only these gear sets (numbers, names or jobs); default: every saved gear set, and the outfit worn now." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (config.CorePolicy.ModeFor("online", Access.Read) == PolicyMode.Deny)
                    throw new ToolException("This reads the weekly report online: allow 'Online lookups' in /xivmcp → Modules.");
                var target = TargetArg(args);
                var maxMarketPrice = args.Int("max_market_price", 50_000, 1, int.MaxValue);
                var (report, _) = await FetchReport(ct).ConfigureAwait(false);
                var set = target == 100 ? report.Easy100 : report.Easy80;
                if (!await Game.RunLoggedIn(Unlocked).ConfigureAwait(false))
                    throw new ToolException($"The Fashion Report is not unlocked yet: complete {await Game.Run(UnlockQuestText).ConfigureAwait(false)}.");
                // As the step its own job added after changing gear sets (marked in the step's memory, which no caller can set), it plans
                // again from what is worn and adds the steps to the job. Any other call plans and starts a job, asking first when needed.
                var memory = args.InJob ? jobs().StepMemory("complete_fashion_report", lend: false) : null;
                var asStep = memory?["replan"] is not null;
                var backLabel = memory?["back"]?.GetValue<string>();
                // The gear set's pieces still move in a moment after its job changed.
                if (asStep) await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
                var gathered = await Gather(report, set, retainers, glamour, maxMarketPrice, await GearsetsArg(args).ConfigureAwait(false), jobs().CanRun("switch_gearset"), jobs().CanRun("edit_glamour_plate"), ct).ConfigureAwait(false);
                // Dyes the player put on are only replaced when nothing else reaches the score, and only once they approve; the outfit
                // they are then shown for starting is the one the job puts together. For another gear set, the job's own step asks once
                // the set is on, from what is worn then.
                var plan = (await Solve(gathered, target, false).ConfigureAwait(false))[0];
                var declined = false;
                if (!plan.Outfit.ReachesTarget && (await Solve(gathered, target, true).ConfigureAwait(false))[0] is { Outfit.ReachesTarget: true } replacing)
                {
                    if (!replacing.Wearer.Current || await ApproveDyeReplacements(replacing, args.Caller, ct).ConfigureAwait(false)) plan = replacing;
                    else declined = true;
                }
                var goesBack = backLabel is not null ? $"; the job goes on to change back to {backLabel}" : "";
                if (!plan.Outfit.ReachesTarget)
                {
                    var why = $"No outfit reaches {plan.Target} points with what you have and can buy " +
                              $"{(declined ? "once the dyes and looks you chose stay as they are (declined in game)" : "without replacing a dye or a look you chose")}: " +
                              $"the best gets {plan.Outfit.Score}.";
                    // As a step, the job goes on, so its finally steps still change back to what was worn at the start.
                    if (asStep) return new { reachesTarget = false, plan = plan.Describe(), message = $"{why} Nothing is presented{goesBack}." };
                    throw new ToolException($"{why} Plan: {System.Text.Json.JsonSerializer.Serialize(plan.Describe())}");
                }
                // The job changes back to the outfit worn at the start; a step leaves that to the job's finally steps, and the player
                // answered whether to start when the job began.
                var back = asStep || plan.Wearer.Current ? null : gathered.Now;
                var judging = FashionSchedule.IsJudgingOpen(DateTime.UtcNow);
                // The steps for the plan, also for another gear set, whose own step builds them again once the set is on: the question
                // says what they buy.
                var outfitSteps = Steps(plan, maxMarketPrice, judging, await Game.RunLoggedIn(() => DyesOwned(plan)).ConfigureAwait(false));
                int Bought(string tool) => outfitSteps.Where(s => s.Tool == tool).Sum(s => s.Args["quantity"]?.GetValue<int>() ?? 1);
                var (vendorBuys, marketBuys) = (Bought("buy_item"), Bought("buy_from_market_board"));
                var spend = FashionApproval.SpendLine(vendorBuys, marketBuys, maxMarketPrice);
                var agreed = memory?["agreed"] as JsonObject ?? new JsonObject { ["vendor"] = vendorBuys, ["market"] = marketBuys };
                List<JobManager.Step> steps;
                if (plan.Wearer.Current) steps = outfitSteps;
                else
                {
                    // The plan for another gear set is made from its pieces as they are; once it is on, the step plans again from what
                    // is worn. A step changing away from a gear set that fell short leaves it out from then on, so this ends.
                    var next = FashionPlanner.NextGearsets(gathered.Options.Select(o => (o.Wearer.Gearset, o.Wearer.Current)), asStep)
                        .Select(n => (JsonNode)n).ToArray();
                    var replan = new JsonObject { ["replan"] = true, ["agreed"] = agreed.DeepClone() };
                    if ((back is null ? backLabel : back.Gearset is null ? "what you wore" : $"your {back.Label}") is { } returnTo) replan["back"] = returnTo;
                    steps =
                    [
                        new JobManager.Step { Id = "s1", Tool = "switch_gearset", Args = new JsonObject { ["gearset"] = plan.Wearer.Gearset!.Value.ToString() }, Note = $"Changes to {plan.Wearer.Label}" },
                        new JobManager.Step
                        {
                            Id = "s2", Tool = "complete_fashion_report",
                            Args = new JsonObject { ["target"] = target, ["max_market_price"] = maxMarketPrice, ["gearsets"] = new JsonArray(next) },
                            Note = "Plans the outfit again from what is worn, and adds its steps",
                            Memory = replan,
                        },
                    ];
                }
                if (asStep)
                {
                    if (plan.Wearer.Current)
                    {
                        // The player agreed to what the plan for this gear set bought when the job started: asked again only if this buys more.
                        if (FashionApproval.BuysMore(vendorBuys, marketBuys, agreed["vendor"]?.GetValue<int>() ?? 0, agreed["market"]?.GetValue<int>() ?? 0))
                        {
                            try { await ApproveUnready(ReportStatus.Of(report, set, DateTime.UtcNow), plan.Lines(), spend, args.Caller, ct).ConfigureAwait(false); }
                            catch (ToolException ex) { return new { declined = true, plan = plan.Describe(), message = $"{ex.Message} Nothing is presented{goesBack}." }; }
                        }
                        MarkBought(plan);
                    }
                    if (steps.Count > 0) jobs().InsertAfterCurrent("complete_fashion_report", steps);
                    return new { plan = plan.Describe(), added = steps.Select(s => s.Note) };
                }
                if (steps.Count == 0) throw new ToolException("Nothing to do: judging is closed (Friday to the Tuesday reset) and you are wearing the outfit already.");
                // The job ends by putting back what the player wears now, also when it stops early: finally steps run when it is
                // cancelled too. The pieces worn for the report go into the bags rather than the armoury chest.
                var worn = jobs().CanRun("restore_outfit") ? await Game.RunLoggedIn(OutfitSnapshot).ConfigureAwait(false) : null;
                // Asked once the job is known, so the player sees what it buys; with nothing to do, nobody is asked.
                await ApproveUnready(ReportStatus.Of(report, set, DateTime.UtcNow), plan.Lines(back), spend, args.Caller, ct).ConfigureAwait(false);
                // For another gear set, its own step marks what it buys once it has planned again.
                if (plan.Wearer.Current) MarkBought(plan);
                if (back?.Gearset is { } original)
                    steps.Add(new JobManager.Step { Id = "back", Tool = "switch_gearset", Args = new JsonObject { ["gearset"] = original.ToString() }, Note = $"Changes back to {back.Label}", Finally = true });
                if (worn is not null)
                    steps.Add(new JobManager.Step
                    {
                        Id = "restore", Tool = "restore_outfit", Args = worn, Finally = true,
                        Note = "Puts back the outfit worn at the start, and the pieces worn for the report into the bags",
                    });
                var job = jobs().Start($"Fashion Report: {report.Theme}", steps, client());
                return new
                {
                    started = JobManager.Describe(job), week = report.Week, theme = report.Theme, target, plan = plan.Describe(),
                    note = string.Join(" ", new[]
                    {
                        judging ? null
                        : plan.Wearer.Current ? "Judging is closed until Friday 08:00 UTC: the job only prepares the outfit; present it then with present_fashion_report."
                        : $"Judging is closed until Friday 08:00 UTC: the job only prepares the outfit as your {plan.Wearer.Label}; once judging opens, " +
                          "complete_fashion_report plans again with what it got ready.",
                        TitleNote(target, await Game.RunLoggedIn(HasLeaderTitle).ConfigureAwait(false)),
                        worn is null
                            ? "The outfit you wear now is not put back afterwards, and the pieces worn for the report stay in the armoury chest: " +
                              "that needs 'Items & retainers' in /xivmcp."
                            : null,
                    }.OfType<string>()) is { Length: > 0 } n ? n : null,
                    poll = $"get_job id={job.Id}",
                };
            },
        };
    }

    // ---------------------------------------------------------------- planning

    /// <summary>A dye color (as guides name it, in English) and its dye items, in the order dye_item tries them.</summary>
    private static (uint Stain, List<uint> Items) DyeItemsOf(string dye)
    {
        var row = Svc.Data.GetExcelSheet<Stain>(Dalamud.Game.ClientLanguage.English).FirstOrDefault(s => s.Name.ExtractText().Equals(dye, StringComparison.OrdinalIgnoreCase));
        if (row.RowId == 0) throw new ToolException($"The dye color '{dye}' is not known to the game.");
        return (row.RowId, row.Item.Where(i => i.RowId != 0).Select(i => i.RowId).ToList());
    }

    private static Task<Fetched<WeeklyReport>> FetchReport(CancellationToken ct) => Reports.Get(ReportUrl, DownloadReport, ct);

    /// <summary>
    /// Downloads the site's guide. It has a timeout of its own rather than a caller's token: other calls may be waiting for the same download
    /// (see <see cref="Reports"/>).
    /// </summary>
    private static async Task<WeeklyReport> DownloadReport()
    {
        using var timeout = new CancellationTokenSource(ReportTimeout);
        try
        {
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, ReportUrl);
            using var response = await Teamcraft.Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return WeeklyReport.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new ToolException($"fashionreportxiv.com did not answer within {ReportTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ToolException)
        {
            throw new ToolException($"Could not read this week's report from fashionreportxiv.com: {ex.Message}");
        }
    }

    /// <summary>
    /// Asks the player in game before preparing a set that can't be presented as it is: judging is closed, or the set is an earlier
    /// week's. Nothing is asked when neither is true. Declining (or no answer) stops the call, and the error repeats what the player
    /// was told so the assistant knows why.
    /// </summary>
    private static async Task ApproveUnready(ReportStatus status, IReadOnlyList<string> outfit, string? spend, Permissions.Caller? caller, CancellationToken ct)
    {
        // The plan needs this week's hints, not the site's ready-made set.
        var reasons = FashionApproval.Reasons(status, outfit, setNeeded: false, spend);
        if (reasons.Count == 0) return;
        var request = new Consent.Request(FashionApproval.Title, reasons)
        {
            Deadline = DateTime.UtcNow + ConsentTimeout,
            Source = caller?.Name ?? "your AI assistant",
        };
        if (await Consent.Ask(request, ConsentTimeout, ct).ConfigureAwait(false) != ApprovalDecision.Denied) return;
        var told = $"The approval said: {string.Join(" ", reasons)}";
        throw new ToolException(DateTime.UtcNow >= request.Deadline
            ? $"No answer in game within {ConsentTimeout.TotalSeconds:0} s; nothing was done. Ask the player to watch for the XIV MCP approval window. {told}"
            : $"The player declined in game; nothing was done. {told}");
    }

    private static unsafe bool Unlocked() => QuestManager.IsQuestComplete(UnlockQuest);

    private static string UnlockQuestText() => $"{Excel.NameOf<Quest>(UnlockQuest) ?? "Passion for Fashion"}, from Lewena in the Gold Saucer";

    private static unsafe (int Remaining, int HighScore)? ReportState()
    {
        var m = FashionCheckManager.Instance();
        return m == null || !m->IsInfoRequested || m->Theme.WeeklyTheme == 0 ? null : (m->PlayerInfo.Remaining, m->PlayerInfo.HighScore);
    }

    // ---------------------------------------------------------------- items

    /// <summary>An item by id, or by name in the game's language (or English, as guides write them).</summary>
    private static Item ResolveItem(string query, bool english = false)
    {
        var q = query.Trim();
        if (uint.TryParse(q, out var id) && Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(id) is { } byId) return byId;
        foreach (var language in english ? [Dalamud.Game.ClientLanguage.English] : new Dalamud.Game.ClientLanguage?[] { null, Dalamud.Game.ClientLanguage.English })
        {
            var sheet = language is { } l ? Svc.Data.GetExcelSheet<Item>(l) : Svc.Data.GetExcelSheet<Item>();
            var row = sheet.FirstOrDefault(i => i.Name.ExtractText().Equals(q, StringComparison.OrdinalIgnoreCase));
            if (row.RowId != 0) return Svc.Data.GetExcelSheet<Item>().GetRow(row.RowId);
        }
        throw new ToolException($"There is no item called '{query}'.");
    }

    /// <summary>A carried copy of the item, the first that shows <paramref name="look"/> (any copy when null; see <see cref="EquipLook"/>).</summary>
    private static unsafe (InventoryType Container, int Slot)? Find(uint itemId, uint? look = null)
    {
        var im = InventoryManager.Instance();
        (InventoryType, int)? found = null;
        var rank = int.MaxValue;
        foreach (var type in Carried)
        {
            var container = im->GetInventoryContainer(type);
            if (container == null) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId != itemId || !EquipLook.Matches(slot->GlamourId, look)) continue;
                var r = EquipLook.Rank(look, slot->GetStain(0), slot->GetStain(1));
                if (r < rank) (found, rank) = ((type, i), r);
                if (rank == 0) return found;
            }
        }
        return found;
    }

    /// <summary>In the glamour dresser, from the game's item finder (kept per character, no need to open the dresser).</summary>
    private static unsafe bool InDresser(uint itemId)
    {
        var finder = ItemFinderModule.Instance();
        if (finder == null) return false;
        foreach (var stored in finder->GlamourDresserItemIds)
            if (stored != 0 && stored % 1_000_000 % 500_000 == itemId) return true;
        return false;
    }

    /// <summary>In the armoire: live once it was opened this session, otherwise from the item finder's unlock bits (by Cabinet row).</summary>
    private static unsafe bool InArmoire(uint itemId)
    {
        if (CabinetRow(itemId) is not { } row) return false;
        var ui = UIState.Instance();
        if (ui != null && ui->Cabinet.IsCabinetLoaded()) return ui->Cabinet.IsItemInCabinet(row);
        var finder = ItemFinderModule.Instance();
        if (finder == null) return false;
        var bits = finder->CabinetItemUnlockBits;
        return row / 32 < bits.Length && (bits[(int)(row / 32)] >> (int)(row % 32) & 1) != 0;
    }

    private static uint? CabinetRow(uint itemId) => CabinetRows.Value.TryGetValue(itemId, out var row) ? row : null;

    /// <summary>The armoire's row of each item it takes (the planner asks for many items, for every gear set).</summary>
    private static readonly Lazy<Dictionary<uint, uint>> CabinetRows = new(() =>
        Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Cabinet>().Where(c => c.RowId > 0 && c.Item.RowId != 0)
            .GroupBy(c => c.Item.RowId).ToDictionary(g => g.Key, g => g.First().RowId));

    private static readonly Lazy<HashSet<uint>> VendorItems = new(() =>
        Svc.Data.GetSubrowExcelSheet<GilShopItem>().SelectMany(r => r).Select(i => i.Item.RowId).Where(i => i != 0).ToHashSet());

    private static bool SoldByVendor(uint itemId) => VendorItems.Value.Contains(itemId);

    // ---------------------------------------------------------------- equipping

    /// <summary>
    /// An item to put on, and which copy (<see cref="EquipLook"/>; null look = any): "none" or the name or id of the look it shows.
    /// </summary>
    private sealed record EquipRequest(string Query, string? Look)
    {
        public override string ToString() => Look is null ? Query : $"{Query} (look: {Look})";
    }

    /// <summary>The schema of an item to put on: a name or id, or {item, look} (look "none" for a copy without a glamour).</summary>
    private static string EquipItemSchema(string description) =>
        $$"""
        { "type": ["string", "integer", "object"], "description": {{System.Text.Json.JsonSerializer.Serialize(description)}},
          "properties": { "item": { "type": ["string", "integer"] }, "look": { "type": ["string", "integer"], "description": "\"none\" for a copy without a glamour, or the item whose look the copy shows." } } }
        """;

    private static List<EquipRequest> EquipRequests(System.Text.Json.Nodes.JsonArray? items) => items?.Where(n => n is not null).Select(n => EquipRequestOf(n!)).ToList() ?? [];

    private static EquipRequest EquipRequestOf(System.Text.Json.Nodes.JsonNode node) => node is System.Text.Json.Nodes.JsonObject o
        ? new EquipRequest(o["item"]?.ToString() ?? throw new ToolException("An item to put on needs 'item'."), o["look"]?.ToString())
        : new EquipRequest(node.ToString(), null);

    /// <summary>The look a request asks for: null for any copy, <see cref="EquipLook.None"/>, or the look's item id. Framework thread.</summary>
    private static uint? LookOf(EquipRequest r) => r.Look switch
    {
        null => null,
        var l when l.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) => EquipLook.None,
        var l => ResolveItem(l).RowId,
    };

    /// <summary>
    /// Puts on an item; <paramref name="copies"/> is how many of it should be worn afterwards (2 for a ring named twice). Waits for
    /// the server to confirm the earlier inventory change first: a move sent while one is pending is dropped by the game.
    /// </summary>
    private static async Task<object> Equip(EquipRequest request, CancellationToken ct, int copies = 1, int? into = null, bool outfitHasLeftRing = false)
    {
        // Right after a job change the game drops gear moves (e.g. the first piece after switch_gearset): try again after a moment.
        // A refusal the game explains (a full armoury chest tab) is quoted.
        using var feedback = new GameCommands.Feedback();
        int? slot = null;
        for (var attempt = 1; ; attempt++)
        {
            if (!await InventoryActionTools.WaitForNoPendingOperation(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                throw new ToolException("The game is still busy with an earlier inventory change.");
            var (itemId, look, name, target, wanted, hand) = await Game.RunLoggedIn(() => PrepareEquip(request, copies, into, outfitHasLeftRing)).ConfigureAwait(false);
            if (target is null) return slot is null ? new { item = name, already = true } : (object)new { item = name, slot, attempts = attempt - 1 };
            slot = target;
            var worn = await WaitFor(() => hand is { } s ? WornIn(s, look) == itemId : WornCount(itemId, look) >= wanted, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            switch (EquipRetry.Next(attempt, worn))
            {
                case EquipStep.Done:
                    await InventoryActionTools.WaitForNoPendingOperation(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    return attempt == 1 ? new { item = name, slot = target } : (object)new { item = name, slot = target, attempts = attempt };
                case EquipStep.GiveUp:
                    throw new ToolException(EquipRetry.Refused(name, attempt, feedback.Messages));
            }
            Svc.Log.Information($"[MCP] equip: {name} was not put on (attempt {attempt}); trying again.");
            await Task.Delay(EquipRetry.Delay, ct).ConfigureAwait(false);
            await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Puts on several items, one after another, once a gear change still in progress (e.g. switch_gearset) has finished. One
    /// inventory action at a time: concurrent calls wait for each other.
    /// </summary>
    private static async Task<List<object>> EquipAll(IEnumerable<EquipRequest> items, CancellationToken ct, Action<string>? onEach = null, EquipRequest? leftRing = null)
    {
        await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
            var done = new List<object>();
            var asked = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                // Naming a ring twice puts on two copies, one per hand.
                var key = item.ToString().Trim();
                asked[key] = asked.GetValueOrDefault(key) + 1;
                done.Add(await Equip(item, ct, asked[key], outfitHasLeftRing: leftRing is not null).ConfigureAwait(false));
                onEach?.Invoke(item.ToString());
            }
            if (leftRing is not null)
            {
                done.Add(await Equip(leftRing, ct, into: GearSlots.RingLeft).ConfigureAwait(false));
                onEach?.Invoke(leftRing.ToString());
            }
            return done;
        }
        finally { InventoryActionTools.Gate.Release(); }
    }

    /// <summary>
    /// Checks the item and moves it into its slot; returns the slot (null if enough copies are worn already) and how many copies
    /// should be worn, and the hand a ring was put on in particular (see <see cref="GearSlots.Hand"/>). Framework thread.
    /// </summary>
    private static unsafe (uint ItemId, uint? Look, string Name, int? Slot, int Wanted, int? Hand) PrepareEquip(EquipRequest request, int copies, int? into = null, bool outfitHasLeftRing = false)
    {
        var item = ResolveItem(request.Query);
        var look = LookOf(request);
        var name = item.Name.ExtractText();
        var category = item.EquipSlotCategory.ValueNullable ?? throw new ToolException($"{name} is not gear.");
        var flags = new[] { category.MainHand, category.OffHand, category.Head, category.Body, category.Gloves, category.Waist, category.Legs,
                            category.Feet, category.Ears, category.Neck, category.Wrists, category.FingerL, category.FingerR, category.SoulCrystal };
        var wanted = Math.Clamp(copies, 1, GearSlots.CopiesWearable(flags));
        // A ring named twice goes on both hands; otherwise a ring of an outfit with a left-hand ring goes on the right hand.
        var hand = into ?? (outfitHasLeftRing && wanted == 1 && GearSlots.CopiesWearable(flags) == 2 ? GearSlots.RingRight : null);
        if (hand is { } forced ? WornIn(forced, look) == item.RowId : WornCount(item.RowId, look) >= wanted) return (item.RowId, look, name, null, wanted, hand);
        if (Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]) throw new ToolException("Can't change gear during combat.");
        var equipped = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        var slot = GearSlots.Target(flags, s => equipped->GetInventorySlot(s)->ItemId != 0, s => equipped->GetInventorySlot(s)->ItemId == item.RowId)
            ?? throw new ToolException($"{name} is not gear.");
        // A ring for one hand in particular (the Fashion Report judges each hand on its own).
        if (hand is not null)
        {
            try { slot = GearSlots.Hand(slot, hand, outfitHasLeftRing); }
            catch (ArgumentException) { throw new ToolException($"{name} is not a ring."); }
        }

        var player = Svc.Objects.LocalPlayer ?? throw new ToolException("Not logged in.");
        if (item.LevelEquip > player.Level) throw new ToolException($"{name} needs level {item.LevelEquip}; you are {player.Level}.");
        if (item.ClassJobCategory.ValueNullable is { } jobs && player.ClassJob.ValueNullable is { } job && JobCategories.Includes(jobs, job.RowId) is false)
            throw new ToolException($"{name} can't be worn as {job.Name.ExtractText()}: switch to a job that can (switch_gearset).");

        var from = Find(item.RowId, look) ?? throw new ToolException(look is null
            ? $"You do not carry {name} (bags or armoury chest)."
            : $"You do not carry a {name} {(look == EquipLook.None ? "without a glamour" : $"that looks like {Items.Name(look.Value)}")} (bags or armoury chest).");
        InventoryManager.Instance()->MoveItemSlot(from.Container, (ushort)from.Slot, InventoryType.EquippedItems, (ushort)slot, true);
        return (item.RowId, look, name, slot, wanted, hand);
    }

    /// <summary>The item worn in a slot, or 0 when it is not a copy showing <paramref name="look"/>.</summary>
    private static unsafe uint WornIn(int slot, uint? look = null) =>
        InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems)->GetInventorySlot(slot) is var s && EquipLook.Matches(s->GlamourId, look) ? s->ItemId : 0;

    private static unsafe int WornCount(uint itemId, uint? look = null)
    {
        var equipped = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        var count = 0;
        for (var i = 0; equipped != null && i < equipped->Size; i++)
            if (equipped->GetInventorySlot(i) is var s && s->ItemId == itemId && EquipLook.Matches(s->GlamourId, look)) count++;
        return count;
    }

    // ---------------------------------------------------------------- glamour dresser and armoire

    private static async Task<object> FromDresser(Item item, CancellationToken ct)
    {
        var name = item.Name.ExtractText();
        if (await Game.Run(() => Find(item.RowId) is not null).ConfigureAwait(false)) return new { item = name, already = "in your bags" };
        await OpenStorage("Glamour Dresser", GlamourDressers, "MiragePrismPrismBox", ct).ConfigureAwait(false);
        // Loaded once the dresser window has the player's items.
        if (!await WaitFor(() => { unsafe { return MirageManager.Instance()->PrismBoxLoaded; } }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
            throw new ToolException("The glamour dresser's items did not load.");
        var restored = await Game.Run(() =>
        {
            unsafe
            {
                var mirage = MirageManager.Instance();
                for (var i = 0; i < mirage->PrismBoxItemIds.Length; i++)
                    if (mirage->PrismBoxItemIds[i] is var stored && stored != 0 && stored % 1_000_000 % 500_000 == item.RowId)
                        return mirage->RestorePrismBoxItem((uint)i);
            }
            throw new ToolException($"{name} is not in the glamour dresser.");
        }).ConfigureAwait(false);
        if (!restored) throw new ToolException($"The game didn't take {name} out (the bags may be full, or you already carry a unique copy).");
        var arrived = await WaitFor(() => Find(item.RowId) is not null, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        await Game.Run(() => Close("MiragePrismPrismBox")).ConfigureAwait(false);
        if (!arrived) throw new ToolException($"{name} did not arrive in the bags.");
        return new { item = name, from = "glamour dresser" };
    }

    private static async Task<object> FromArmoire(Item item, CancellationToken ct)
    {
        var name = item.Name.ExtractText();
        if (await Game.Run(() => Find(item.RowId) is not null).ConfigureAwait(false)) return new { item = name, already = "in your bags" };
        var row = CabinetRow(item.RowId) ?? throw new ToolException($"{name} can't be stored in the armoire.");
        await OpenStorage("Armoire", Armoires, "Cabinet", ct).ConfigureAwait(false);
        if (!await WaitFor(() => { unsafe { return UIState.Instance()->Cabinet.IsCabinetLoaded(); } }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
            throw new ToolException("The armoire's items did not load.");
        var withdrawn = await Game.Run(() =>
        {
            unsafe
            {
                var cabinet = &UIState.Instance()->Cabinet;
                if (!cabinet->IsItemInCabinet(row)) throw new ToolException($"{name} is not in the armoire.");
                return cabinet->WithdrawCabinetItem(row);
            }
        }).ConfigureAwait(false);
        if (!withdrawn) throw new ToolException($"The game didn't take {name} out of the armoire (the bags may be full).");
        var arrived = await WaitFor(() => Find(item.RowId) is not null, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        await Game.Run(() => Close("Cabinet")).ConfigureAwait(false);
        if (!arrived) throw new ToolException($"{name} did not arrive in the bags.");
        return new { item = name, from = "armoire" };
    }

    private static async Task<object> ToArmoire(List<string> names, CancellationToken ct)
    {
        var stored = new List<string>();
        var skipped = new List<object>();
        var todo = new List<(string Name, uint ItemId, uint Row)>();
        foreach (var n in names)
        {
            var item = await Game.Run(() => ResolveItem(n)).ConfigureAwait(false);
            var name = item.Name.ExtractText();
            if (CabinetRow(item.RowId) is not { } row) { skipped.Add(new { item = name, reason = "the armoire doesn't take it" }); continue; }
            if (!await Game.Run(() => Find(item.RowId) is not null).ConfigureAwait(false)) { skipped.Add(new { item = name, reason = "not in the bags" }); continue; }
            todo.Add((name, item.RowId, row));
        }
        if (todo.Count == 0) return new { stored, skipped };

        await OpenStorage("Armoire", Armoires, "Cabinet", ct).ConfigureAwait(false);
        if (!await WaitFor(() => { unsafe { return UIState.Instance()->Cabinet.IsCabinetLoaded(); } }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
            throw new ToolException("The armoire's items did not load.");
        foreach (var (name, itemId, row) in todo)
        {
            ct.ThrowIfCancellationRequested();
            var already = await Game.Run(() => { unsafe { return UIState.Instance()->Cabinet.IsItemInCabinet(row); } }).ConfigureAwait(false);
            if (already) { skipped.Add(new { item = name, reason = "already in the armoire (one copy each)" }); continue; }
            var ok = await Game.Run(() => { unsafe { return UIState.Instance()->Cabinet.StoreCabinetItem(row); } }).ConfigureAwait(false);
            // Stored once it has left the bags.
            if (ok && await WaitFor(() => Find(itemId) is null, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false)) stored.Add(name);
            else skipped.Add(new { item = name, reason = "the game didn't store it" });
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        await Game.Run(() => Close("Cabinet")).ConfigureAwait(false);
        return new { stored, skipped };
    }

    /// <summary>Walks to the dresser or armoire in the inn room and opens it; a menu in between is answered with its first entry.</summary>
    private static async Task OpenStorage(string label, uint[] objectIds, string window, CancellationToken ct)
    {
        if (await Game.Run(() => RetainerUi.Ready(window)).ConfigureAwait(false)) return;
        var steps = new List<string>();
        if (await NavigationTools.WalkTo(label, o => objectIds.Contains(o.BaseId), steps, ct).ConfigureAwait(false) is null)
            throw new ToolException($"No {label.ToLowerInvariant()} nearby: go to your inn room first (navigate_to inn).");
        await Game.Run(() => Interact(o => objectIds.Contains(o.BaseId))).ConfigureAwait(false);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var (open, menu) = await Game.Run(() => (RetainerUi.Ready(window), RetainerUi.Ready("SelectString"))).ConfigureAwait(false);
            if (open) return;
            if (menu) await Game.Run(() => { RetainerUi.SelectMenuIndex(0); return true; }).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        throw new ToolException($"The {label.ToLowerInvariant()} did not open.");
    }

    // ---------------------------------------------------------------- presenting

/// <summary>
    /// The pieces complete_fashion_report planned to buy (from a vendor or the market board): the only items present_fashion_report may
    /// throw away afterwards. Kept by XIV MCP, so no caller can name other items.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, byte> BoughtForReport = new();

    private static async Task<object> Present(List<string> steps, bool vipCard, List<uint> discard, int maxValue, bool online, CancellationToken ct)
    {
        var state = await Game.Run(ReportState).ConfigureAwait(false);
        if (state is { Remaining: 0 }) throw new ToolException("No attempts left this week.");
        var rose = TriadData.Locate(MaskedRose, "Masked Rose") ?? throw new ToolException("The Masked Rose was not found in the game data.");
        await NavigationTools.GoToNpc(rose, steps, ct).ConfigureAwait(false);
        string? vip = null;
        if (vipCard) vip = await UseVipCard(ct).ConfigureAwait(false);
        await Game.Run(() => Interact(o => o.BaseId == MaskedRose)).ConfigureAwait(false);
        steps.Add("Talking to the Masked Rose.");

        // Talk → menu (entry 1: present yourself for judging) → confirmations → results (FashionCheck) → closing talk.
        var chose = false;
        var judged = false;
        var talked = false;
        var talkedAt = DateTime.UtcNow;
        var quietSince = DateTime.UtcNow;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var acted = await Game.Run(() =>
            {
                if (RetainerUi.Ready("FashionCheck"))
                {
                    if (!judged && !chose) return false; // the preview of "confirm this week's challenge"; not ours
                    judged = true;
                    Close("FashionCheck");
                    return true;
                }
                if (RetainerUi.Ready("SelectYesno")) { FireYes(); return true; }
                if (RetainerUi.Ready("SelectString"))
                {
                    var entries = Shopping.ShopUi.MenuEntries(out _);
                    RetainerUi.SelectMenuIndex(!chose ? 1 : Math.Max(0, (entries?.Count ?? 1) - 1)); // present, or leave afterwards
                    chose = true;
                    return true;
                }
                if (RetainerUi.Ready("Talk")) { RetainerUi.ClickTalk(); return true; }
                return false;
            }).ConfigureAwait(false);
            if (acted) { quietSince = DateTime.UtcNow; talked = true; }
            else if (!talked && DateTime.UtcNow - talkedAt > TimeSpan.FromSeconds(3))
            {
                // The game ignores talking during an animation (e.g. using the VIP card); try again.
                await Game.Run(() => Interact(o => o.BaseId == MaskedRose)).ConfigureAwait(false);
                talkedAt = DateTime.UtcNow;
            }
            // Her closing lines come a while after the results, so only stop once the event is over.
            else if (judged && DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(2) && !await Game.Run(InEvent).ConfigureAwait(false)) break;
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        if (!judged) throw new ToolException("The judging did not happen: the Masked Rose's dialogue went differently than expected.");
        var score = await Game.Run(() => { unsafe { var m = FashionCheckManager.Instance(); return m == null ? (int?)null : m->EquipEvaluations.Score; } }).ConfigureAwait(false);
        var after = await Game.Run(ReportState).ConfigureAwait(false);
        steps.Add("Judged.");
        List<object>? discarded = null;
        if (discard.Count > 0)
        {
            // Destroying items can't be undone: the player approves in game, seeing what goes.
            try
            {
                var names = await Game.Run(() => discard.Select(Items.Name).ToList()).ConfigureAwait(false);
                await Consent.Require($"Throw away {names.Count} piece{(names.Count == 1 ? "" : "s")} bought for the Fashion Report?",
                    [.. names, $"Only pieces worth up to {maxValue:N0} gil are thrown away; the others stay.", "This can't be undone."],
                    TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            }
            catch (ToolException ex)
            {
                return new { score, highScore = after?.HighScore, attemptsLeft = after?.Remaining, vipCard = vip, discarded = (object)$"Kept: {ex.Message}", steps };
            }
            await PutGearsetBackOn(steps, ct).ConfigureAwait(false);
            discarded = [];
            foreach (var id in discard)
            {
                discarded.Add(await DiscardBought(id, maxValue, online, steps, ct).ConfigureAwait(false));
                BoughtForReport.TryRemove(id, out _);
            }
        }
        return new { score, highScore = after?.HighScore, attemptsLeft = after?.Remaining, vipCard = vip, discarded, steps };
    }

    // ---------------------------------------------------------------- after presenting

    /// <summary>Puts the active gearset back on, so the pieces worn for the report come off.</summary>
    private static async Task PutGearsetBackOn(List<string> steps, CancellationToken ct)
    {
        var equipped = await Game.Run(() =>
        {
            unsafe
            {
                var module = RaptureGearsetModule.Instance();
                var index = module->CurrentGearsetIndex;
                if (index < 0 || !module->IsValidGearset(index)) return false;
                module->EquipGearset(index);
                return true;
            }
        }).ConfigureAwait(false);
        if (!equipped) { steps.Add("No gearset is active: the outfit stays on."); return; }
        steps.Add("Put the gearset back on.");
        await Task.Delay(1500, ct).ConfigureAwait(false);
    }

    private static readonly InventoryType[] DiscardFrom =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    /// <summary>
    /// Throws one bought piece away when it is worth at most <paramref name="maxValue"/> gil (vendor price, otherwise the lowest market
    /// listing on the home world). Never throws: a piece that stays is reported with the reason.
    /// </summary>
    private static async Task<object> DiscardBought(uint itemId, int maxValue, bool online, List<string> steps, CancellationToken ct)
    {
        var (name, vendor) = await Game.Run(() =>
            (Items.Name(itemId), SoldByVendor(itemId) ? (int?)(int)(Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.PriceMid ?? 0) : null)).ConfigureAwait(false);
        int? market = null;
        if (vendor is null && online)
        {
            try
            {
                var world = await Game.Run(() => Universalis.HomeScopes().World).ConfigureAwait(false);
                var data = await Universalis.Get([itemId], world, 1, 0, ct).ConfigureAwait(false);
                market = data.TryGetValue(itemId, out var m) && m.Listings.Count > 0 ? (int)Math.Min(int.MaxValue, m.Listings.Min(l => l.PricePerUnit)) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* unknown value: kept */ }
        }
        var value = vendor ?? market;
        if (!FashionCleanup.ShouldDiscard(vendor is not null ? ItemSource.Vendor : ItemSource.Market, vendor, market, maxValue))
            return new { item = name, kept = value is null ? "its value is unknown" : $"worth {value:N0} gil, more than {maxValue:N0}" };

        var found = await Game.Run(() =>
        {
            unsafe
            {
                var im = InventoryManager.Instance();
                var worn = im->GetInventoryContainer(InventoryType.EquippedItems);
                for (var i = 0; i < worn->Size; i++)
                    if (worn->GetInventorySlot(i)->ItemId == itemId) return "worn";
                foreach (var type in DiscardFrom)
                {
                    var container = im->GetInventoryContainer(type);
                    if (container == null) continue;
                    for (var i = 0; i < container->Size; i++)
                    {
                        var slot = container->GetInventorySlot(i);
                        if (slot->ItemId != itemId) continue;
                        var addon = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance()->GetAddonByName("Inventory");
                        FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext.Instance()->DiscardItem(slot, type, i, addon != null ? addon->Id : 0u);
                        return "asked";
                    }
                }
                return "missing";
            }
        }).ConfigureAwait(false);
        if (found == "worn") return new { item = name, kept = "still worn (no gearset to put back on)" };
        if (found == "missing") return new { item = name, kept = "not in the bags or armoury chest" };

        // The game asks "Discard ...?"; confirm, then check it is gone.
        var before = await Game.Run(() => Count(itemId)).ConfigureAwait(false);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            if (await Game.Run(() => RetainerUi.Ready("SelectYesno")).ConfigureAwait(false)) { await Game.Run(() => { FireYes(); return true; }).ConfigureAwait(false); break; }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        var gone = await WaitFor(() => Count(itemId) < before, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (!gone) return new { item = name, kept = "the game did not discard it" };
        steps.Add($"Discarded {name} (worth {value:N0} gil).");
        return new { item = name, discarded = true, value };
    }

    private static unsafe int Count(uint itemId)
    {
        var im = InventoryManager.Instance();
        return DiscardFrom.Sum(t => im->GetItemCountInContainer(itemId, t));
    }

    /// <summary>
    /// Uses a Gold Saucer VIP Card unless its bonus is already active; returns what happened (for the result). Never throws: a missing
    /// card only means no bonus.
    /// </summary>
    internal static async Task<string> UseVipCard(CancellationToken ct)
    {
        static bool Active() => Svc.Objects.LocalPlayer?.StatusList.Any(s => s.StatusId == VipCardStatus) == true;
        var have = await Game.Run(() => { unsafe { return Active() ? "already active" : InventoryManager.Instance()->GetInventoryItemCount(VipCardItem) == 0 ? "none in your bags" : null; } }).ConfigureAwait(false);
        if (have is not null) return have;
        // The card is only used while standing still ("Cannot execute at this time" right after a teleport and a walk): stop the walk,
        // get off the mount, wait until the player has stood on one spot for a second, then try until the game lets it be used.
        NavigationTools.StopAll();
        try { await NavigationTools.GetOffMount([], ct).ConfigureAwait(false); }
        catch (ToolException ex) { return $"not used: {ex.Message}"; }
        var still = new StandingStill(samples: 4);
        var stood = await WaitFor(() =>
        {
            var p = Svc.Objects.LocalPlayer?.Position;
            if (p is not { } at) return false;
            var busy = Svc.Condition[ConditionFlag.Mounted] || Svc.Condition[ConditionFlag.Casting] || Svc.Condition[ConditionFlag.Jumping]
                       || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] || Navigation.Moving;
            return still.Add(at.X, at.Y, at.Z, busy);
        }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!stood) return "not used: the character didn't stand still";
        uint status = 0;
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            // Like using it from a hotbar. Checked in game: this gives the buff, although UseAction returns false for it (the card has a
            // cast), so only the buff counts. AgentInventoryContext.UseItem without a bag slot did nothing.
            status = await Game.Run(() =>
            {
                unsafe
                {
                    var am = ActionManager.Instance();
                    var s = am->GetActionStatus(ActionType.Item, VipCardItem);
                    if (s == 0) am->UseAction(ActionType.Item, VipCardItem, 0xE0000000, 65535);
                    return s;
                }
            }).ConfigureAwait(false);
            if (status == 0 || DateTime.UtcNow > until) break;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        if (status != 0)
        {
            var why = await Game.Run(() => Svc.Data.GetExcelSheet<LogMessage>().GetRowOrDefault(status)?.Text.ExtractText()).ConfigureAwait(false);
            return $"not used: the game refused it ({(string.IsNullOrEmpty(why) ? $"action status {status}" : why)})";
        }
        var active = await WaitFor(() => Svc.Objects.LocalPlayer?.StatusList.Any(s => s.StatusId == VipCardStatus) == true, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return active ? "used" : "not used: its bonus did not show up";
    }

    // ---------------------------------------------------------------- helpers (framework thread)

    private static bool InEvent() =>
        Svc.Condition[ConditionFlag.OccupiedInEvent] || Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent];

    private static unsafe bool Interact(Func<IGameObject, bool> match)
    {
        var obj = Svc.Objects.Where(match).OrderBy(o => Game.DistanceToPlayer(o.Position) ?? float.MaxValue).FirstOrDefault()
                  ?? throw new ToolException("It is not nearby any more.");
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
        TargetSystem.Instance()->SetHardTarget(native, false, false, 0);
        TargetSystem.Instance()->InteractWithObject(native, InteractionTools.NoLineOfSightCheck);
        return true;
    }

    private static unsafe void FireYes()
    {
        var ptr = RetainerUi.Ptr("SelectYesno");
        if (!ptr.IsNull) RetainerUi.Fire((AtkUnitBase*)ptr.Address, true, 0);
    }

    private static unsafe bool Close(string window)
    {
        var ptr = RetainerUi.Ptr(window);
        if (!ptr.IsNull && ptr.IsVisible) RetainerUi.Fire((AtkUnitBase*)ptr.Address, true, -1);
        return true;
    }

    private static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Game.Run(condition).ConfigureAwait(false)) return true;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return false;
    }
}

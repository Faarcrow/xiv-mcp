using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Deliveries;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shopping;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Grand Company delivery, done by XIV MCP: it walks to the Personnel Officer, reads the Supply, Provisioning and Expert Delivery tabs,
/// asks the player in game to approve what it would hand in (<see cref="GrandCompanyDelivery.Plan"/>: missions whose item is in the
/// bags, then items in the bags that no gear set uses, under the seal cap; what would pass the cap only when the player says so), hands
/// each one in through the game's windows after checking they name that item, and reports what went. It never spends the seals: that
/// is buy_item's.
/// </summary>
internal static class GrandCompanyTools
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>The Personnel Officer of each Grand Company (PlayerState.GrandCompany: 1 Maelstrom, 2 Twin Adder, 3 Immortal Flames).</summary>
    private static readonly string[] Officers = ["", "Storm Personnel Officer", "Serpent Personnel Officer", "Flame Personnel Officer"];
    private static readonly uint[] OfficerIds = [0, 1002388, 1002394, 1002391];

    private const string ListWindow = "GrandCompanySupplyList", RewardWindow = "GrandCompanySupplyReward", RequestWindow = "Request";

    /// <summary>The officers' talk, whose line ..._A4_002 is "Undertake supply and provisioning missions.".</summary>
    private const string OfficerTalk = "custom/000/ComDefGrandCompanyOfficer_00073", MissionsLine = "_A4_002";

    /// <summary>The 'kinds' a delivery can be limited to, in the order they are read and handed in.</summary>
    private static readonly (string Name, GcTab Tab, string Shown)[] Kinds =
        [("supply", GcTab.Supply, "Supply"), ("provisioning", GcTab.Provisioning, "Provisioning"), ("expert", GcTab.Expert, "Expert Delivery")];

    // Beyond what the installed FFXIVClientStructs names (read 2026-12-05; its newer releases name the agent's fields): the agent's list
    // order at 0x70, and per entry the tab at 0x99 and "can't be handed in now" at 0x9E; the window's expert rows at 0x288, 0x98 a row, the item id at 0x84 (as AutoRetainer reads them); the
    // expert row count is the window's value 6. FFXIVClientStructs main's IsInArmoury (0x9D) is not that: it is set on armoury copies a
    // gear set uses, what "Hide Gear Set Items" hides (0 on a gear set copy in the bags; checked 2026-12-05 on all 206 entries); 0x9A
    // is 1 in the bags, 2 in the armoury. The entry's InventoryType says where the copy is.
    private const int AgentOrder = 0x70, EntryTab = 0x99, EntryNoTurnIn = 0x9E, WindowRows = 0x288, RowSize = 0x98, RowItem = 0x84;

    /// <summary>The window's values on a mission tab: the row count, then per row the amount asked from 385 and the item id from 425.</summary>
    private const int MissionRowCount = 8, MissionAmounts = 385, MissionItems = 425;

    /// <summary>The reward window's values: the item's name at 4, its seals at 9 (read 2026-12-05).</summary>
    private const int RewardName = 4, RewardSeals = 9;

    /// <summary>Questions a hand-in can raise (Addon rows): a high-quality item, the seals passing the cap.</summary>
    private const uint HighQualityQuestion = 102434, SealCapQuestion = 4605;

    /// <summary>
    /// Where the game keeps today's missions: UIState.GCSupply in FFXIVClientStructs (which names the struct but not its fields), whose
    /// first <see cref="GrandCompanyDelivery.MissionBlockSize"/> bytes are the 11 entries (<see cref="GrandCompanyDelivery.ReadMissions"/>).
    /// The officer's list and the Timers window both read them from there; they come from the server, which sends the new ones at the
    /// 20:00 UTC reset by itself (seen 2026-12-05 at 20:01: all 11 entries new and open, no window open).
    /// </summary>
    private const int MissionsInUiState = 0x10D28;

    /// <summary>The Timers window and its detail (one window with a page per row); the detail button sends (12, page), page 1 = the missions.</summary>
    private const string TimersWindow = "ContentsInfo", TimersDetail = "ContentsInfoDetail";
    private const int TimersShowDetail = 12, MissionsPage = 1;

    public static IEnumerable<McpTool> Create(Configuration config, Func<JobManager> jobs)
    {
        yield return new McpTool
        {
            Name = "deliver_to_grand_company",
            Description = "Hands in your Grand Company's supply and provisioning missions and spare gear for seals, asking you in game first.\n" +
                          "Travels to your Personnel Officer (a MappingTheRealm route: it may teleport, for gil) and reads the Supply, " +
                          "Provisioning and Expert Delivery tabs ('kinds' limits it to some). A mission goes when one stack in the bags holds " +
                          "the whole amount, without materia, not a collectable, of an item no gear set uses; Supply takes a high-quality copy " +
                          "first (double rewards). Expert delivery takes items from the bags only (never the armoury chest or anything a gear " +
                          "set uses) that the Grand Company takes now. Missions go before expert items under the seal cap; for what would pass the " +
                          "cap the same approval window asks the player: spend the seals past the cap on an item of the seal exchange first " +
                          "(it ranks those that sell fast on the home world and those the player keeps; bought with buy_item after the items " +
                          "that fit, then the rest is handed in), hand it in and lose them, or leave it out. Kept for every time, the answer " +
                          "isn't asked again (/xivmcp → Jobs lists it). Each item goes through the game's own windows, checked to name it; any question the game asks that " +
                          "the approval doesn't cover stops it. Reports what went with its seals and EXP, the seals before, spent and after, and what " +
                          "was left out and why; anything ready that wasn't handed in (past the cap, split across stacks, a stop) makes " +
                          "the outcome partial. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "kinds": { "type": "array", "items": { "type": "string", "enum": ["supply", "provisioning", "expert"] }, "description": "Only these tabs (default all three)." }
                  }
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                if (!config.AllowItemsRetainers)
                    throw new ToolException("Grand Company delivery is disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another Grand Company delivery is running.");
                try { return await Deliver(args, jobs, ct).ConfigureAwait(false); }
                finally { Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "get_grand_company_missions",
            Description = "Lists today's Grand Company supply and provisioning missions and which you can hand in from your bags now.\n" +
                          "Read-only, from anywhere. Per mission: the job and its level, the item and how many, the star, seals and EXP (doubled " +
                          "for a high-quality supply item), whether it was delivered today, and whether the bags hold a copy that can go (one " +
                          "stack with the whole amount, without materia, not a collectable, of an item no gear set uses) or why not. The seals: " +
                          "now, the cap, after the ready missions and after all of them NQ or HQ (not capped, so what would pass the cap shows), " +
                          "and the player's saved choice for seals past the cap (pastCapChoice, null: asked at the hand-in). Read from " +
                          "the game's memory (the game gets the new ones at the 20:00 UTC reset); when it holds none yet, or with 'refresh', it " +
                          "first has the game fetch them by opening the Timers window's mission detail for a moment (not in a duty). Expert " +
                          "delivery isn't included: only the Personnel Officer's list has it.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "refresh": { "type": "boolean", "description": "Have the game fetch the missions again first (default false)." }
                  }
                }
                """,
            ReadOnly = true,
            Handler = (args, ct) => Missions(args.Bool("refresh", false), ct),
        };
    }

    /// <summary>Today's missions with what the bags hold for them; the game fetches them first when it holds none yet, or when asked.</summary>
    private static async Task<object?> Missions(bool refresh, CancellationToken ct)
    {
        var (gc, held) = await Game.RunLoggedIn(() => (PlayerGrandCompany(), MemoryMissions().Count)).ConfigureAwait(false);
        if (gc is < 1 or > 3) throw new ToolException("The character isn't in a Grand Company.");
        var dayStart = GrandCompanyDelivery.MissionDayStart(DateTime.UtcNow);
        var note = refresh || held == 0 ? await FetchMissions(ct).ConfigureAwait(false) : null;
        return await Game.Run<object?>(() =>
        {
            var missions = MemoryMissions();
            if (missions.Count == 0) throw new ToolException(note ?? "The game holds no Grand Company missions yet; try again with 'refresh'.");
            var bags = BagStacks(missions.Select(m => m.ItemId).ToHashSet());
            var gearsets = Gearsets.ItemIds();
            var jobs = Svc.Data.GetExcelSheet<ClassJob>();
            var stacks = missions.Select(m => m.Open ? GrandCompanyDelivery.StackFor(m, bags, gearsets) : (null, "delivered today")).ToList();
            var projection = GrandCompanyDelivery.Project(missions.Select((m, i) => (m, stacks[i].Stack?.HighQuality)).Where(x => x.m.Open).ToList(), Seals(gc), MaxSeals(gc));
            return new
            {
                missions = missions.Select((m, i) =>
                {
                    var (stack, why) = stacks[i];
                    var level = jobs.GetRowOrDefault(m.JobId) is { } job ? Svc.PlayerState.GetClassJobLevel(job) : 0;
                    return new
                    {
                        tab = Kinds.First(k => k.Tab == m.Tab).Name,
                        job = Job(m.JobId),
                        jobLevel = level,
                        item = Items.Name(m.ItemId),
                        itemId = m.ItemId,
                        quantity = m.Quantity,
                        star = m.Star ? true : (bool?)null,
                        seals = m.Seals,
                        exp = m.Exp,
                        highQuality = m.Tab == GcTab.Supply ? new { seals = m.Seals * 2, exp = m.Exp * 2L } : null,
                        delivered = !m.Open,
                        ready = stack is not null,
                        stackHighQuality = stack?.HighQuality == true ? true : (bool?)null,
                        whyNot = stack is null ? (level == 0 && m.Open ? "the job isn't unlocked" : why) : null,
                    };
                }).ToList(),
                seals = new
                {
                    now = projection.Now,
                    max = projection.Max,
                    afterReady = projection.AfterReady,
                    afterAll = new { nq = projection.AfterAllNq, hq = projection.AfterAllHq },
                    pastCapChoice = Decisions.Get(SealOverflow.Key(SealOf(gc)))?.Shown,
                },
                resetsAt = dayStart.AddDays(1),
                note,
            };
        }).ConfigureAwait(false);
    }

    /// <summary>For get_timers: today's missions still open, and how many the game holds. Framework thread.</summary>
    internal static (int Open, int Total) MissionState()
    {
        var missions = MemoryMissions();
        return (missions.Count(m => m.Open), missions.Count);
    }

    /// <summary>Today's missions as the game holds them. Framework thread.</summary>
    private static unsafe List<Mission> MemoryMissions() =>
        GrandCompanyDelivery.ReadMissions(new ReadOnlySpan<byte>((byte*)UIState.Instance() + MissionsInUiState, GrandCompanyDelivery.MissionBlockSize));

    /// <summary>
    /// Has the game fetch today's missions: opens the Timers window's mission detail and closes again what it opened. Returns why it
    /// couldn't, or null.
    /// </summary>
    private static async Task<string?> FetchMissions(CancellationToken ct)
    {
        if (await Game.Run(() => Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95]).ConfigureAwait(false))
            return "In a duty the game doesn't fetch the missions (the Timers window says so).";
        var (timersOpen, detailOpen) = await Game.Run(() => (GameWindows.Ready(TimersWindow), GameWindows.Ready(TimersDetail))).ConfigureAwait(false);
        try
        {
            if (!timersOpen)
            {
                await Game.Run(() => { ShowTimers(true); return true; }).ConfigureAwait(false);
                if (!await GameWindows.WaitFor(() => GameWindows.Ready(TimersWindow), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                    return "The Timers window didn't open, so the missions weren't fetched.";
            }
            await Game.Run(ShowMissionsPage).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => GameWindows.Ready(TimersDetail), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                return "The Timers window's mission detail didn't open, so the missions weren't fetched.";
            await Task.Delay(1000, ct).ConfigureAwait(false); // the detail shows "Retrieving information..." while the game asks the server
            return null;
        }
        finally
        {
            await Game.Run(() => CloseTimers(timersOpen, detailOpen)).ConfigureAwait(false);
        }
    }

    private static unsafe bool ShowMissionsPage()
    {
        ShopUi.Fire(GameWindows.Addon(TimersWindow), true, TimersShowDetail, MissionsPage);
        return true;
    }

    /// <summary>Closes what <see cref="FetchMissions"/> opened. Framework thread.</summary>
    private static unsafe bool CloseTimers(bool timersWereOpen, bool detailWasOpen)
    {
        if (!detailWasOpen && GameWindows.Ready(TimersDetail)) GameWindows.Addon(TimersDetail)->Close(true);
        if (!timersWereOpen && GameWindows.Ready(TimersWindow)) ShowTimers(false);
        return true;
    }

    private static unsafe void ShowTimers(bool show)
    {
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsTimer);
        if (show) agent->Show(); else agent->Hide();
    }

    private static async Task<object?> Deliver(ToolArgs args, Func<JobManager> jobs, CancellationToken ct)
    {
        var kinds = KindsOf(args);
        var steps = new List<string>();
        var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
        var gc = await Game.RunLoggedIn(() =>
        {
            InventoryActionTools.EnsureNotBusy();
            return PlayerGrandCompany() is var g and >= 1 and <= 3 ? g : throw new ToolException("The character isn't in a Grand Company.");
        }).ConfigureAwait(false);
        var sealsBefore = await Game.Run(() => Seals(gc)).ConfigureAwait(false);
        await GoToOfficer(gc, steps, workarounds, ct).ConfigureAwait(false);

        var handed = new List<GcHandIn>();
        var left = new List<GcLeftOut>();
        var closedTabs = new List<string>();
        string? stopped, nextMissions;
        GcPlan plan;
        OverflowChoice? choice;
        try
        {
            (plan, nextMissions) = await ReadPlan(gc, kinds, left, closedTabs, steps, ct).ConfigureAwait(false);
            if (plan.Fits.Count == 0 && plan.PastCap.Count == 0)
                return await Result(gc, sealsBefore, handed, left, closedTabs, nextMissions, "Nothing to hand in.", null, steps, workarounds).ConfigureAwait(false);

            choice = await Approve(plan, gc, left, args, steps, ct).ConfigureAwait(false);
            var anyway = choice?.Way == OverflowWay.Lose;
            if (choice?.Way == OverflowWay.Leave)
                left.AddRange(PastCap(plan.PastCap, "the seals would pass the cap (you chose to leave it out): spend seals with buy_item, then deliver again"));
            stopped = await HandInAll(anyway ? [.. plan.Fits, .. plan.PastCap] : [.. plan.Fits], anyway, handed, left, steps, ct).ConfigureAwait(false);
        }
        finally
        {
            await CloseList(ct).ConfigureAwait(false);
        }

        // The player picked an item for the seals past the cap: bought now, then those items go, approved in the same window.
        SealSpend? spent = null;
        if (choice is { Way: OverflowWay.Buy } && plan.PastCap.Count > 0)
            (spent, stopped) = await AfterBuying(choice.ItemId, plan.PastCap, gc, kinds, args, jobs, handed, left, stopped, steps, workarounds, ct).ConfigureAwait(false);
        if (handed.Count == 0 && stopped is not null) throw new ToolException($"Nothing was handed in: {stopped}");
        return await Result(gc, sealsBefore, handed, left, closedTabs, nextMissions, stopped, spent, steps, workarounds).ConfigureAwait(false);
    }

    private static async Task GoToOfficer(byte gc, List<string> steps, Integrations.WorkaroundLog workarounds, CancellationToken ct)
    {
        if (await Game.Run(() => GameWindows.Ready(ListWindow) || Game.NearestTargetable(o => o.BaseId == OfficerIds[gc], 5) is not null).ConfigureAwait(false)) return;
        await Npcs.Warm().ConfigureAwait(false);
        var (territory, quests) = await Game.Run(() => ((uint)Svc.ClientState.TerritoryType, Npcs.Snapshot())).ConfigureAwait(false);
        var spot = await Task.Run(() => Npcs.FindNpc(Officers[gc], territory, quests: quests), ct).ConfigureAwait(false)
                   ?? throw new ToolException($"No place for the {Officers[gc]} in the game data.");
        await NavigationTools.GoToNpc(spot, steps, ct, workarounds: workarounds).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the list, reads the tabs asked for and plans the delivery. What the tabs don't list and what the plan leaves out go to
    /// <paramref name="left"/>, tabs not open to the character yet to <paramref name="closedTabs"/>. Also the text for when the next
    /// missions come.
    /// </summary>
    private static async Task<(GcPlan Plan, string? NextMissions)> ReadPlan(byte gc, HashSet<GcTab> kinds, List<GcLeftOut> left, List<string> closedTabs,
                                                                           List<string> steps, CancellationToken ct)
    {
        await OpenList(gc, steps, ct).ConfigureAwait(false);
        var missions = new List<Mission>();
        var expert = new List<ExpertEntry>();
        string? next = null;
        foreach (var kind in Kinds.Where(k => kinds.Contains(k.Tab)))
        {
            if (!await OpenTab(kind.Tab, steps, ct).ConfigureAwait(false)) { closedTabs.Add(kind.Shown); continue; }
            if (kind.Tab == GcTab.Expert) { expert = await ReadExpertSettled(ct).ConfigureAwait(false); continue; }
            var (listed, unlisted) = await ReadMissionsSettled(kind.Tab, ct).ConfigureAwait(false);
            missions.AddRange(listed);
            left.AddRange(unlisted);
            next ??= await Game.Run(NextMissionsText).ConfigureAwait(false);
        }
        if (closedTabs.Count == kinds.Count)
            throw new ToolException($"{string.Join(" and ", closedTabs)} isn't open to this character yet (it needs a higher Grand Company rank).");
        var ids = missions.Select(m => m.ItemId).ToHashSet();
        var plan = await Game.Run(() => GrandCompanyDelivery.Plan(missions, BagStacks(ids), expert, Gearsets.ItemIds(), Seals(gc), MaxSeals(gc))).ConfigureAwait(false);
        left.AddRange(plan.Left);
        return (plan, next);
    }

    /// <summary>Hands in the queue in order; from a failure on, the rest is left out. Why it stopped, or null.</summary>
    private static async Task<string?> HandInAll(List<GcHandIn> queue, bool anyway, List<GcHandIn> handed, List<GcLeftOut> left, List<string> steps, CancellationToken ct)
    {
        for (var i = 0; i < queue.Count; i++)
        {
            var h = queue[i];
            try
            {
                XivMcp.Jobs.CallStatus.Set($"Handing in {await Game.Run(() => Label(h)).ConfigureAwait(false)}", i, queue.Count,
                                           queue.Count > 1 ? "items" : null, XivMcp.Jobs.Activities.Deliver);
                await HandIn(h, anyway, steps, ct).ConfigureAwait(false);
                handed.Add(h);
                steps.Add($"Handed in {await Game.Run(() => Label(h)).ConfigureAwait(false)}.");
            }
            catch (ToolException e)
            {
                left.AddRange(queue.Skip(i).Select(x => new GcLeftOut(x.Tab, x.ItemId, x.Mission?.JobId ?? 0, "not handed in: the delivery stopped",
                                                                      x == h ? LeftOutCodes.Failed : LeftOutCodes.NotTried)));
                return e.Message;
            }
        }
        return null;
    }

    private static IEnumerable<GcLeftOut> PastCap(IEnumerable<GcHandIn> items, string why, string code = LeftOutCodes.PastCap) =>
        items.Select(h => new GcLeftOut(h.Tab, h.ItemId, h.Mission?.JobId ?? 0, why, code));

    /// <summary>What was bought with the seals past the cap, and the seals it took (measured).</summary>
    private sealed record SealSpend(string Item, int Quantity, long Seals);

    /// <summary>
    /// The player picked an item for the seals past the cap: buys as many as make room for them (<see cref="BuyWithSeals"/>), then hands
    /// in those items, found again on the list (<see cref="GrandCompanyDelivery.Again"/>); what still doesn't fit is left out. What was
    /// bought, and why the delivery stopped (or null).
    /// </summary>
    private static async Task<(SealSpend? Spent, string? Stopped)> AfterBuying(uint item, IReadOnlyList<GcHandIn> pastCap, byte gc, HashSet<GcTab> kinds, ToolArgs args,
        Func<JobManager> jobs, List<GcHandIn> handed, List<GcLeftOut> left, string? stopped, List<string> steps, Integrations.WorkaroundLog workarounds, CancellationToken ct)
    {
        var name = await Game.Run(() => Items.Name(item)).ConfigureAwait(false);
        if (stopped is not null)
        {
            left.AddRange(PastCap(pastCap, $"not handed in: the delivery stopped before buying {name} with the seals", LeftOutCodes.NotTried));
            return (null, stopped);
        }
        SealSpend spent;
        try { spent = await BuyWithSeals(item, name, pastCap.Sum(h => h.Seals), gc, args, jobs, steps, ct).ConfigureAwait(false); }
        catch (ToolException e)
        {
            left.AddRange(PastCap(pastCap, $"the seals would pass the cap, and buying {name} with them first failed: {e.Message.TrimEnd('.')}"));
            return (null, null);
        }
        try
        {
            await GoToOfficer(gc, steps, workarounds, ct).ConfigureAwait(false);
            try
            {
                var (plan, _) = await ReadPlan(gc, kinds, [], [], steps, ct).ConfigureAwait(false);
                var (fits, past, missing) = GrandCompanyDelivery.Again(pastCap, plan);
                left.AddRange(PastCap(past, "the seals would still pass the cap after buying"));
                left.AddRange(PastCap(missing, "not handed in: not on the list again after buying", LeftOutCodes.Failed));
                return (spent, await HandInAll(fits, false, handed, left, steps, ct).ConfigureAwait(false));
            }
            finally
            {
                await CloseList(ct).ConfigureAwait(false);
            }
        }
        catch (ToolException e)
        {
            left.AddRange(PastCap(pastCap, $"not handed in after buying: {e.Message.TrimEnd('.')}", LeftOutCodes.Failed));
            return (spent, e.Message);
        }
    }

    /// <summary>
    /// Buys the item with seals, as many as make room under the cap for <paramref name="pastCapSeals"/> more, through buy_item (its
    /// permission applies: Deny refuses) under a spending approval for exactly that, which the hand-in window gave: it answers buy_item's
    /// Ask. What it took, measured from the seals.
    /// </summary>
    private static async Task<SealSpend> BuyWithSeals(uint item, string name, long pastCapSeals, byte gc, ToolArgs args, Func<JobManager> jobs, List<string> steps,
                                                      CancellationToken ct)
    {
        var (price, now, max) = await Game.Run(() => (SealShop(gc).GetValueOrDefault(item), (long)Seals(gc), (long)MaxSeals(gc))).ConfigureAwait(false);
        if (price == 0) throw new ToolException("the seal exchange doesn't sell it at your rank");
        var count = SealOverflow.ToBuy(now + pastCapSeals - max, price);
        if (count == 0) return new SealSpend(name, 0, 0);
        var validFor = TimeSpan.FromHours(1);
        var approval = Approvals.Add($"Seals past the cap: {name}", SealOf(gc), count * price, [item], validFor, args.Caller?.ApprovalOwner ?? "assistant");
        Approvals.SetAnswer(approval.Id, Shops.ApprovalAnswer.Approved, validFor);
        steps.Add($"Buying {count} {name} with {count * price:N0} seals, so the items past the cap fit.");
        try
        {
            await jobs().CallInside("buy_item", new ToolArgs(new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["item"] = item.ToString(CultureInfo.InvariantCulture), ["quantity"] = count }),
                ["approval"] = approval.Id,
            }) { ApprovedIn = approval.Id }, args, ct).ConfigureAwait(false);
        }
        finally
        {
            Approvals.Revoke(approval.Id);
        }
        var took = now - await Game.Run(() => (long)Seals(gc)).ConfigureAwait(false);
        steps.Add($"Bought {took / price} {name} for {took:N0} seals.");
        return new SealSpend(name, (int)(took / price), took);
    }

    /// <summary>The company's seal item: Storm, Serpent or Flame Seal.</summary>
    private static uint SealOf(byte gc) => 19u + gc;

    /// <summary>What the seal exchange sells the character at their rank, with its price in seals. Framework thread.</summary>
    private static Dictionary<uint, long> SealShop(byte gc)
    {
        var rank = Svc.PlayerState.GetGrandCompanyRank(Svc.PlayerState.GrandCompany.Value);
        var categories = Svc.Data.GetExcelSheet<GCScripShopCategory>();
        var shop = new Dictionary<uint, long>();
        foreach (var rows in Svc.Data.GetSubrowExcelSheet<GCScripShopItem>())
        {
            if (categories.GetRowOrDefault(rows.RowId) is not { } category || category.GrandCompany.RowId != gc) continue;
            foreach (var row in rows)
                if (row.Item.RowId != 0 && row.CostGCSeals > 0 && row.RequiredGrandCompanyRank.RowId <= rank)
                    shop[row.Item.RowId] = Math.Min(shop.GetValueOrDefault(row.Item.RowId, long.MaxValue), row.CostGCSeals);
        }
        return shop;
    }

    /// <summary>
    /// The seal exchange's items offered for the seals past the cap (<see cref="SealOverflow.Options"/>), of those that fit in the bags:
    /// items that sell priced from the past week on the home world, items that don't when the player keeps some. Also the home world, and
    /// why no market data came (the options then hold only what can't be sold).
    /// </summary>
    private static async Task<(List<SealBuy> Options, string World, string? NoPrices)> OverflowOptions(byte gc, long pastCap, CancellationToken ct)
    {
        var (shop, world) = await Game.Run(() =>
        {
            var sheet = Svc.Data.GetExcelSheet<Item>();
            var free = Items.FreeBagSlots();
            var list = SealShop(gc)
                .Where(kv => Items.SlotsNeeded(kv.Key, SealOverflow.ToBuy(pastCap, kv.Value)) <= free)
                .Select(kv => sheet.GetRowOrDefault(kv.Key) is { } row
                    ? new SealBuy(kv.Key, kv.Value, !row.IsUntradable && row.ItemSearchCategory.RowId != 0, Items.CountReceived(kv.Key), row.StackSize > 1)
                    : null)
                .OfType<SealBuy>().ToList();
            return (list, Excel.Name(Svc.PlayerState.HomeWorld));
        }).ConfigureAwait(false);
        Dictionary<uint, (double AveragePrice, double SoldADay)> sales;
        string? noPrices = null;
        try { sales = await Universalis.WeekOfSales(shop.Where(s => s.Sellable).Select(s => s.ItemId).ToList(), world, ct).ConfigureAwait(false); }
        catch (ToolException e)
        {
            sales = [];
            noPrices = e.Message;
        }
        var priced = shop.Select(s => sales.TryGetValue(s.ItemId, out var w) ? s with { GilEach = w.AveragePrice, SoldADay = w.SoldADay } : s);
        return (SealOverflow.Options(priced, pastCap), world, noPrices);
    }

    private static HashSet<GcTab> KindsOf(ToolArgs args)
    {
        if (args.Array("kinds") is not { Count: > 0 } given) return Kinds.Select(k => k.Tab).ToHashSet();
        var tabs = new HashSet<GcTab>();
        foreach (var name in given.Select(n => n?.ToString().Trim().ToLowerInvariant()))
        {
            var at = Array.FindIndex(Kinds, k => k.Name == name);
            if (at < 0) throw new ToolException($"Unknown kind \"{name}\": use supply, provisioning or expert.");
            tabs.Add(Kinds[at].Tab);
        }
        return tabs;
    }

    /// <summary>
    /// Asks the player in game to approve the plan. Items past the seal cap are settled in the same window: by the player's saved choice
    /// (<see cref="Decisions"/>) when it can be followed now, else by a question (spend the seals past the cap on an item first, hand the
    /// items in and lose them, or leave them out) with "next time?". The choice, or null when nothing passes the cap.
    /// </summary>
    private static async Task<OverflowChoice?> Approve(GcPlan plan, byte gc, List<GcLeftOut> left, ToolArgs args, List<string> steps, CancellationToken ct)
    {
        var seal = SealOf(gc);
        var key = SealOverflow.Key(seal);
        var past = plan.SealsLost;
        OverflowChoice? saved = null;
        string? context = null;
        List<SealBuy> options = [];
        var world = "";
        if (plan.PastCap.Count > 0)
        {
            saved = OverflowChoice.Parse(Decisions.Get(key)?.Answer);
            if (saved is { Way: OverflowWay.Buy } usual)
            {
                var (why, name) = await Game.Run(() => (SealShop(gc).TryGetValue(usual.ItemId, out var price)
                    ? Items.SlotsNeeded(usual.ItemId, SealOverflow.ToBuy(past, price)) > Items.FreeBagSlots() ? "the bags have no room for them" : null
                    : "the seal exchange doesn't sell it at your rank", Items.Name(usual.ItemId))).ConfigureAwait(false);
                if (why is not null)
                {
                    context = $"You chose to spend the seals past the cap on {name} every time, but {why}: pick for this time.";
                    saved = null;
                }
            }
            if (saved is null)
            {
                XivMcp.Jobs.CallStatus.Set("Pricing the seal exchange's items", null, null, null, XivMcp.Jobs.Activities.Deliver);
                string? noPrices;
                (options, world, noPrices) = await OverflowOptions(gc, past, ct).ConfigureAwait(false);
                if (noPrices is not null) context = (context is null ? "" : context + " ") + $"Market prices couldn't be read ({noPrices.TrimEnd('.')}), so only items you keep are offered.";
            }
        }

        var (fits, pastTable, cant, now, max, overflowRows, savedText) = await Game.Run(() => (Table(plan.Fits, "To hand in"), Table(plan.PastCap, "Past the seal cap"), Cant(left), Seals(gc), MaxSeals(gc),
            OverflowRows(options, past), saved is null ? null : Describe(saved, past, gc))).ConfigureAwait(false);
        // The items past the cap last, right above the question about them.
        var sections = new List<PromptSection>();
        if (fits is not null) sections.Add(fits);
        if (cant is not null) sections.Add(cant);
        if (pastTable is not null) sections.Add(pastTable);
        var facts = new List<PromptFact> { new("Seals now", $"{PromptText.Number(now)} of {PromptText.Number(max)}"), new("Seals after", PromptText.Number(plan.SealsAfter)) };
        if (plan.PastCap.Count > 0) facts.Add(new("Past the cap", $"{PromptText.Number(past)} seals" + (savedText is null ? "" : $": {savedText} (your saved choice)")));
        var asking = plan.PastCap.Count > 0 && saved is null;
        var prompt = new ApprovalPrompt
        {
            Title = plan.Fits.Count > 0
                ? $"Hand in {plan.Fits.Count} item{(plan.Fits.Count == 1 ? "" : "s")} to the Grand Company?"
                : "Hand in items past the Grand Company seal cap?",
            Context = context,
            Facts = facts,
            Sections = sections,
            Choices = !asking ? [] :
            [
                new PromptChoice($"What about the {PromptText.Number(past)} seals past the cap?", overflowRows.Select(r => r.Option).ToList())
                {
                    Columns = [new("Use them for"), new("Seals", PromptAlign.Right), new($"Sells on {world}", PromptAlign.Right), new("Sold a day", PromptAlign.Right),
                               new("You have", PromptAlign.Right)],
                    Rows = overflowRows.Select(r => r.Cells).ToList(),
                },
                new PromptChoice("Next time?", ["Ask me again", "Do the same every time"]) { Default = 0 },
            ],
            IfApproved = saved is { Way: OverflowWay.Buy } || asking
                ? "Anything bought with seals is bought after the items that fit are handed in, then the items past the cap follow."
                : null,
            Source = args.Caller?.Name,
            Timeout = ConsentTimeout,
        };
        steps.Add("Waiting for approval in game.");
        var answer = (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow();
        if (plan.PastCap.Count == 0)
        {
            steps.Add("Approved in game.");
            return null;
        }
        var choice = saved ?? (answer.Picks[0] < options.Count ? new OverflowChoice(OverflowWay.Buy, options[answer.Picks[0]].ItemId)
                               : answer.Picks[0] == options.Count ? new OverflowChoice(OverflowWay.Lose) : new OverflowChoice(OverflowWay.Leave));
        var text = await Game.Run(() => Describe(choice, past, gc)).ConfigureAwait(false);
        var keep = asking && answer.Picks[1] == 1;
        if (keep) Decisions.Keep(key, choice.Saved, await Game.Run(() => $"{Items.Name(seal)}s past the cap: {Describe(choice, null, gc)}").ConfigureAwait(false));
        steps.Add($"Approved in game; the seals past the cap: {text}{(saved is not null ? " (your saved choice)" : keep ? " (kept for every time)" : "")}.");
        return choice;
    }

    /// <summary>The overflow question's options: an item each to buy, then lose the seals, then leave the items out. Framework thread.</summary>
    private static List<(string Option, IReadOnlyList<PromptCell> Cells)> OverflowRows(List<SealBuy> options, long past)
    {
        var rows = options.Select(o =>
        {
            var count = SealOverflow.ToBuy(past, o.Seals);
            var name = Items.Name(o.ItemId);
            return ($"Buy {count}x {name}", (IReadOnlyList<PromptCell>)
            [
                new PromptCell(name, o.ItemId, Count: count), PromptText.Number(count * o.Seals),
                o.Sellable ? PromptText.Gil((long)Math.Round(o.GilEach ?? 0)) : "can't be sold",
                o.Sellable ? PromptText.Number((long)Math.Round(o.SoldADay ?? 0)) : "", PromptText.Number(o.Held),
            ]);
        }).ToList();
        rows.Add(($"Hand them in, lose {past} seals", ["Nothing: hand the items in, lose them", PromptText.Number(past), "", "", ""]));
        rows.Add(("Leave them out", ["Nothing: leave those items out for now", "", "", "", ""]));
        return rows;
    }

    /// <summary>The choice in words; with <paramref name="past"/>, how many to buy. Framework thread.</summary>
    private static string Describe(OverflowChoice choice, long? past, byte gc) => choice.Way switch
    {
        OverflowWay.Buy when past is { } p && SealShop(gc).GetValueOrDefault(choice.ItemId) is > 0 and var price =>
            $"buy {SealOverflow.ToBuy(p, price)} {Items.Name(choice.ItemId)} with them first",
        OverflowWay.Buy => $"buy {Items.Name(choice.ItemId)} with them first",
        OverflowWay.Lose => "hand the items in anyway and lose them",
        _ => "leave those items out",
    };

    /// <summary>
    /// What can't be handed in, and why, for the approval window. Missions already delivered today are left out: there is nothing to
    /// decide about them (the result still lists them). Framework thread.
    /// </summary>
    private static PromptTable? Cant(List<GcLeftOut> left)
    {
        var shown = left.Where(l => l.Why != "already delivered today").ToList();
        if (shown.Count == 0) return null;
        var missions = shown.Any(l => l.JobId != 0);
        return new PromptTable(
            missions ? [new("Job"), new("Item"), new("Why")] : [new("Item"), new("Why")],
            shown.Select(l => (IReadOnlyList<PromptCell>)(missions ? [l.JobId == 0 ? "" : Job(l.JobId), new PromptCell(Items.Name(l.ItemId), l.ItemId), l.Why] : [new PromptCell(Items.Name(l.ItemId), l.ItemId), l.Why])).ToList(),
            "Can't be handed in");
    }

    /// <summary>A table of the approval window: job, item, EXP and seals per hand-in (job and EXP only with missions). Framework thread.</summary>
    private static PromptTable? Table(IReadOnlyList<GcHandIn> handIns, string heading)
    {
        if (handIns.Count == 0) return null;
        var missions = handIns.Any(h => h.Mission is not null);
        return new PromptTable(
            missions
                ? [new("Job"), new("Item"), new("EXP", PromptAlign.Right), new("Seals", PromptAlign.Right)]
                : [new("Item"), new("Seals", PromptAlign.Right)],
            handIns.Select(h =>
            {
                var item = new PromptCell(Items.Name(h.ItemId) + (h.Mission is not null && h.HighQuality ? " (HQ)" : "") + (h.Mission is { Star: true } ? " (starred)" : ""),
                                          h.ItemId, h.HighQuality, h.Mission is null ? null : h.Quantity);
                return (IReadOnlyList<PromptCell>)(missions
                    ? [h.Mission is { } m ? Job(m.JobId) : "", item, h.Mission is null ? "" : PromptText.Number(h.Exp), PromptText.Number(h.Seals)]
                    : [item, PromptText.Number(h.Seals)]);
            }).ToList(),
            heading);
    }

    /// <summary>The item, with the amount and quality for a mission. Framework thread.</summary>
    private static string Label(GcHandIn h) =>
        h.Mission is null ? Items.Name(h.ItemId) : $"{h.Quantity}x {Items.Name(h.ItemId)}{(h.HighQuality ? " (HQ)" : "")}";

    private static string Job(uint jobId) => Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(jobId)?.Abbreviation.ExtractText() is { Length: > 0 } abbr ? abbr : $"job {jobId}";

    private static Task<object?> Result(byte gc, uint sealsBefore, List<GcHandIn> handed, List<GcLeftOut> left, List<string> closedTabs, string? nextMissions,
                                        string? note, SealSpend? spent, List<string> steps, Integrations.WorkaroundLog workarounds) =>
        Game.Run<object?>(() => ToolOutcome.Of(new
        {
            handedIn = handed.Select(h => new
            {
                tab = Kinds.First(k => k.Tab == h.Tab).Name,
                job = h.Mission is { } m ? Job(m.JobId) : null,
                item = Items.Name(h.ItemId),
                quantity = h.Quantity,
                hq = h.HighQuality ? true : (bool?)null,
                seals = h.Seals,
                exp = h.Exp > 0 ? h.Exp : (long?)null,
            }).ToList(),
            seals = new { before = sealsBefore, spent = spent is { Quantity: > 0 } s ? new { on = $"{s.Quantity}x {s.Item}", seals = s.Seals } : null, after = Seals(gc), max = MaxSeals(gc) },
            leftOut = left.GroupBy(l => l.Why).Select(g => new
            {
                why = g.Key,
                count = g.Count(),
                items = g.Select(l => l.JobId > 0 ? $"{Job(l.JobId)}: {Items.Name(l.ItemId)}" : Items.Name(l.ItemId)).Distinct().Take(10).ToList(),
            }).ToList(),
            notOpenYet = closedTabs.Count > 0 ? closedTabs : null,
            nextMissions,
            note,
            steps,
            workarounds = MappingTheRealmBridge.Used(workarounds),
        },
        // Fell short on what was ready to hand in; what isn't ready (none in the bags, delivered today) is only reported.
        left.Where(l => l.Short is not null)
            .Select(l => new LeftOut(l.JobId > 0 ? $"{Job(l.JobId)}: {Items.Name(l.ItemId)}" : Items.Name(l.ItemId), l.Why, l.Short!)).ToList(),
        () => $"Handed in {handed.Count}; not handed in: {ToolOutcome.List(left.Where(l => l.Short is not null).Select(l => new LeftOut(Items.Name(l.ItemId), l.Why, l.Short!)).ToList())}."));

    /// <summary>Talks to the Personnel Officer and picks the missions line (by its key, in any client language).</summary>
    private static async Task OpenList(byte gc, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => GameWindows.Ready(ListWindow)).ConfigureAwait(false)) return;
        var line = await Game.Run(() => Excel.DialogueLine(OfficerTalk, MissionsLine)).ConfigureAwait(false)
                   ?? throw new ToolException("The Personnel Officer's missions line was not found in the game data.");
        await Game.RunLoggedIn(() =>
        {
            var o = Game.NearestTargetable(o => o.BaseId == OfficerIds[gc]) ?? throw new ToolException($"The {Officers[gc]} is not nearby.");
            InteractionTools.Interact(o.Address);
            return true;
        }).ConfigureAwait(false);
        steps.Add($"Talking to the {Officers[gc]}.");
        var picked = false;
        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline;)
        {
            await Task.Delay(300, ct).ConfigureAwait(false);
            var state = await Game.Run(() =>
            {
                if (GameWindows.Ready(ListWindow)) return "open";
                if (RetainerUi.Ready("Talk")) { RetainerUi.ClickTalk(); return null; }
                if (picked || ShopUi.MenuEntries(out var menu) is not { } entries) return null;
                var i = entries.FindIndex(e => e.Equals(line.Trim(), StringComparison.OrdinalIgnoreCase));
                if (i < 0) { ShopUi.LeaveMenu(menu, entries); return "menu:" + string.Join(" | ", entries); }
                ShopUi.FireMenu(menu, i);
                return "picked";
            }).ConfigureAwait(false);
            if (state == "open") break;
            if (state?.StartsWith("menu:") == true) throw new ToolException($"The {Officers[gc]}'s menu has no \"{line}\" entry: {state[5..]}.");
            if (state == "picked") picked = true;
        }
        if (!await Game.Run(() => GameWindows.Ready(ListWindow)).ConfigureAwait(false)) throw new ToolException("The Grand Company mission list didn't open.");
        steps.Add("Mission list open.");
    }

    /// <summary>Shows a tab of the list; false when it isn't open to the character (Expert Delivery needs a higher rank).</summary>
    private static async Task<bool> OpenTab(GcTab tab, List<string> steps, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            var shown = await Game.Run(() => ShowTab(tab)).ConfigureAwait(false);
            if (shown is null) return false;
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (shown != true) continue;
            steps.Add($"{Kinds.First(k => k.Tab == tab).Shown}.");
            return true;
        }
        throw new ToolException($"The {Kinds.First(k => k.Tab == tab).Shown} tab didn't open.");
    }

    /// <summary>True once the tab shows, false after clicking it, null when its button is off. Framework thread.</summary>
    private static unsafe bool? ShowTab(GcTab tab)
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        if (list == null || !list->AtkUnitBase.IsVisible) throw new ToolException("The mission list closed.");
        var agent = Agent();
        if (list->SelectedTab == (int)tab && agent != null && agent->SelectedTab == (short)tab) return true;
        var button = (AtkComponentButton*)(tab switch
        {
            GcTab.Supply => list->SupplyRadioButton,
            GcTab.Provisioning => list->ProvisioningRadioButton,
            _ => list->ExpertDeliveryRadioButton,
        });
        if (button == null || !button->IsEnabled) return null;
        VentureTools.Click(&list->AtkUnitBase, button);
        return false;
    }

    /// <summary>Whether the list shows the tab. Framework thread.</summary>
    private static unsafe bool TabShown(GcTab tab)
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        var agent = Agent();
        return list != null && list->AtkUnitBase.IsVisible && list->SelectedTab == (int)tab && agent != null && agent->SelectedTab == (short)tab;
    }

    private static unsafe AgentGrandCompanySupply* Agent() =>
        (AgentGrandCompanySupply*)AgentModule.Instance()->GetAgentByInternalId(AgentId.GrandCompanySupply);

    /// <summary>The window's text for when the next missions come. Framework thread.</summary>
    private static unsafe string? NextMissionsText()
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        var node = list == null ? null : list->NextMissionAllowanceTextNode;
        return node == null ? null : Dalamud.Game.Text.SeStringHandling.SeString.Parse(node->NodeText).TextValue.Trim() is { Length: > 0 } text ? text : null;
    }

    // ------------------------------------------------------------------ Missions

    /// <summary>
    /// A mission tab's missions, once they read the same twice in a row: those its rows list, and the tab's other missions left out
    /// (the job isn't unlocked, or the mission was delivered today).
    /// </summary>
    private static async Task<(List<Mission> Listed, List<GcLeftOut> Unlisted)> ReadMissionsSettled(GcTab tab, CancellationToken ct)
    {
        List<Mission>? last = null;
        string? problem = null;
        for (var i = 0; i < 10; i++)
        {
            var (listed, why) = await Game.Run(() => ReadMissions(tab)).ConfigureAwait(false);
            if (listed is not null && last is not null && listed.SequenceEqual(last))
                return (listed, await Game.Run(() => Unlisted(tab, listed)).ConfigureAwait(false));
            (last, problem) = (listed, why);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        throw new ToolException(problem ?? $"The {Kinds.First(k => k.Tab == tab).Shown} list couldn't be read.");
    }

    /// <summary>The missions a mission tab's rows show (<see cref="GrandCompanyDelivery.Listed"/>), or why not. Framework thread.</summary>
    private static unsafe (List<Mission>? Listed, string? Why) ReadMissions(GcTab tab)
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        var agent = Agent();
        if (list == null || !list->AtkUnitBase.IsVisible || agent == null) return (null, "The mission list closed.");
        if (list->SelectedTab != (int)tab || agent->SelectedTab != (short)tab) return (null, $"The {Kinds.First(k => k.Tab == tab).Shown} tab isn't shown.");
        var rows = MissionRows(list);
        var listed = GrandCompanyDelivery.Listed(MemoryMissions().Where(m => m.Tab == tab && m.Open).ToList(), rows);
        return listed is not null ? (listed, null)
            : (null, $"The {Kinds.First(k => k.Tab == tab).Shown} list doesn't read as XIV MCP expects ({rows.Count} rows), so nothing was handed in.");
    }

    /// <summary>The tab's missions its rows don't list, with why. Framework thread.</summary>
    private static List<GcLeftOut> Unlisted(GcTab tab, List<Mission> listed)
    {
        var jobs = Svc.Data.GetExcelSheet<ClassJob>();
        return MemoryMissions().Where(m => m.Tab == tab && !listed.Contains(m))
            .Select(m =>
            {
                if (!m.Open) return new GcLeftOut(tab, m.ItemId, m.JobId, "already delivered today");
                if (jobs.GetRowOrDefault(m.JobId) is not { } job || Svc.PlayerState.GetClassJobLevel(job) <= 0)
                    return new GcLeftOut(tab, m.ItemId, m.JobId, "the job isn't unlocked");
                // Open, and the bags hold it: ready, and the officer didn't take it.
                return new GcLeftOut(tab, m.ItemId, m.JobId, "not listed by the officer",
                                     Items.CountInBags(m.ItemId) >= m.Quantity ? LeftOutCodes.Failed : null);
            })
            .ToList();
    }

    /// <summary>A mission tab's rows: the item and amount each asks for. Framework thread.</summary>
    private static unsafe List<(uint ItemId, int Quantity)> MissionRows(AddonGrandCompanySupplyList* list)
    {
        var rows = new List<(uint, int)>();
        var count = (int)ShopUi.Value(&list->AtkUnitBase, MissionRowCount);
        for (var i = 0; i < count && i < 11; i++) rows.Add((ShopUi.Value(&list->AtkUnitBase, MissionItems + i), (int)ShopUi.Value(&list->AtkUnitBase, MissionAmounts + i)));
        return rows;
    }

    /// <summary>The stacks of these items in the four bags. Framework thread.</summary>
    private static unsafe List<BagStack> BagStacks(IReadOnlySet<uint> itemIds)
    {
        var stacks = new List<BagStack>();
        if (itemIds.Count == 0) return stacks;
        var inventory = InventoryManager.Instance();
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded) throw new ToolException("The bags aren't loaded yet; try again in a moment.");
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->Quantity <= 0 || !itemIds.Contains(slot->ItemId)) continue;
                var melded = false;
                for (var m = 0; m < slot->Materia.Length; m++) melded |= slot->Materia[m] != 0;
                stacks.Add(new BagStack(slot->ItemId, (uint)type, i, (int)slot->Quantity, slot->IsHighQuality(), melded, slot->IsCollectable()));
            }
        }
        return stacks;
    }

    // ------------------------------------------------------------------ Expert delivery

    /// <summary>The rows the window shows, once they read the same twice in a row (the list fills in after the tab opens).</summary>
    private static async Task<List<ExpertEntry>> ReadExpertSettled(CancellationToken ct)
    {
        List<ExpertEntry>? last = null;
        string? problem = null;
        for (var i = 0; i < 10; i++)
        {
            var (rows, why) = await Game.Run(ReadExpert).ConfigureAwait(false);
            if (rows is not null && last is not null && rows.SequenceEqual(last)) return rows;
            (last, problem) = (rows, why);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        return last ?? throw new ToolException(problem ?? "The Expert Delivery list couldn't be read.");
    }

    /// <summary>
    /// The rows the window shows (<see cref="ExpertDelivery.Shown"/>), from the agent's entries in the window's order checked against the
    /// window's own rows; or why not. Framework thread.
    /// </summary>
    private static unsafe (List<ExpertEntry>? Rows, string? Why) ReadExpert()
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        var agent = Agent();
        if (list == null || !list->AtkUnitBase.IsVisible || agent == null) return (null, "The mission list closed.");
        if (list->SelectedTab != (int)GcTab.Expert || agent->SelectedTab != (short)GcTab.Expert) return (null, "The Expert Delivery tab isn't shown.");
        var order = *(int**)((byte*)agent + AgentOrder);
        var ordered = new List<ExpertEntry>();
        for (var i = 0; i < agent->NumItems && order != null; i++)
        {
            var at = order[i];
            if (at < 0 || at >= agent->NumItems) continue;
            var item = &agent->ItemArray[at];
            var raw = (byte*)item;
            if (raw[EntryTab] != (byte)GcTab.Expert) continue;
            ordered.Add(new ExpertEntry(item->ItemId, (uint)item->Inventory, item->Slot, raw[EntryNoTurnIn] == 0, (uint)Math.Max(0, item->SealReward)));
        }
        var count = (int)ShopUi.Value(&list->AtkUnitBase, 6);
        var rows = *(byte**)((byte*)list + WindowRows);
        var ids = new List<uint>();
        for (var i = 0; i < count && rows != null; i++) ids.Add(*(uint*)(rows + i * RowSize + RowItem));
        var shown = ExpertDelivery.Shown(ordered, ids, list->SelectedFilter, Gearsets.ItemIds());
        return shown is not null ? (shown, null)
            : (null, $"The Expert Delivery list doesn't read as XIV MCP expects ({ids.Count} rows, filter {list->SelectedFilter}), so nothing was handed in.");
    }

    // ------------------------------------------------------------------ Handing in

    /// <summary>Where a hand-in is: the item request window checked and filled, Hand Over pressed, Deliver pressed.</summary>
    private sealed class HandInState
    {
        public bool Checked, Filled, HandedOver, Pressed;
        public int QuantityBefore;
    }

    private enum Next { Wait, Fill, Done }

    /// <summary>
    /// Hands in one item: shows its tab, picks its row, for a mission fills the game's item request window with the planned stack and
    /// presses Hand Over, checks the reward window names the item, presses Deliver, answers the game's questions, and waits until the
    /// copy has left its bag slot. <paramref name="anyway"/>: the player chose to hand in what passes the seal cap.
    /// </summary>
    private static async Task HandIn(GcHandIn h, bool anyway, List<string> steps, CancellationToken ct)
    {
        var name = await Game.Run(() => Items.Name(h.ItemId)).ConfigureAwait(false);
        if (!await Game.Run(() => TabShown(h.Tab)).ConfigureAwait(false)) await OpenTab(h.Tab, steps, ct).ConfigureAwait(false);
        var row = -1;
        for (var i = 0; i < 10 && row < 0; i++)
        {
            row = await Game.Run(() => RowOf(h)).ConfigureAwait(false);
            if (row < 0) await Task.Delay(300, ct).ConfigureAwait(false);
        }
        if (row < 0) throw new ToolException($"{name} is no longer in the {Kinds.First(k => k.Tab == h.Tab).Shown} list.");
        var state = new HandInState { QuantityBefore = await Game.Run(() => QuantityAt(h)).ConfigureAwait(false) };
        await Game.Run(() => { FireRow(row); return true; }).ConfigureAwait(false);

        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline;)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var next = await Game.Run(() => Step(h, name, anyway, state)).ConfigureAwait(false);
            if (next == Next.Done) { await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false); return; }
            if (next != Next.Fill) continue;
            var copy = (Container: (InventoryType)h.Container, h.Slot);
            if (await RankUpHandIn.FillSlot(0, ct, copies => copies.ToList().FindIndex(c => c.Container == copy.Container && c.Slot == copy.Slot)).ConfigureAwait(false) is { } problem)
            {
                await Game.Run(PurchaseDialogs.CancelRequest).ConfigureAwait(false);
                throw new ToolException($"{name} was not handed in: the item request window {problem}.");
            }
            state.Filled = true;
        }
        throw new ToolException(state.Pressed ? $"{name} was not taken after Deliver."
            : h.Mission is not null && !state.Checked ? $"The item request window for {name} didn't open."
            : $"The reward window for {name} didn't open.");
    }

    /// <summary>The row of the shown tab that holds the hand-in, or -1. Framework thread.</summary>
    private static unsafe int RowOf(GcHandIn h)
    {
        if (h.Expert is { } e) return ReadExpert().Rows is { } shown ? ExpertDelivery.RowOf(shown, e) : -1;
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        if (list == null || !list->AtkUnitBase.IsVisible || list->SelectedTab != (int)h.Tab) return -1;
        return GrandCompanyDelivery.RowOf(MissionRows(list), h.Mission!);
    }

    /// <summary>How many the hand-in's bag slot holds of its item and quality, 0 when it holds something else. Framework thread.</summary>
    private static unsafe int QuantityAt(GcHandIn h)
    {
        var container = InventoryManager.Instance()->GetInventoryContainer((InventoryType)h.Container);
        var slot = container == null ? null : container->GetInventorySlot(h.Slot);
        return slot == null || slot->ItemId != h.ItemId || (h.Mission is not null && slot->IsHighQuality() != h.HighQuality) ? 0 : (int)slot->Quantity;
    }

    /// <summary>
    /// One look at the hand-in: answers a question; checks the reward window names the item with at least its listed seals (for a
    /// mission, only after Hand Over: the stack is XIV MCP's pick) and presses Deliver once; checks the item request window asks for the
    /// mission's item and amount (Fill: the caller fills it) and presses Hand Over; Done once the copies have left their slot and the
    /// reward window is gone. Framework thread.
    /// </summary>
    private static unsafe Next Step(GcHandIn h, string name, bool anyway, HandInState state)
    {
        AnswerQuestion(h, name, anyway);
        if (!state.Pressed && GameWindows.Ready(RewardWindow))
        {
            var reward = (AddonGrandCompanySupplyReward*)GameWindows.Addon(RewardWindow);
            var shownName = ShopUi.Text(&reward->AtkUnitBase, RewardName) ?? "";
            var seals = ShopUi.Value(&reward->AtkUnitBase, RewardSeals);
            var listed = h.Mission?.Seals ?? h.Seals;
            Svc.Log.Information($"[MCP] Grand Company reward window: {shownName}, {seals} seals (listed {listed}, planned {h.Seals}).");
            if ((h.Mission is not null && !state.HandedOver) || !shownName.Contains(name, StringComparison.OrdinalIgnoreCase) || seals < listed)
            {
                VentureTools.Click(&reward->AtkUnitBase, reward->CancelButton);
                throw new ToolException(h.Mission is not null && !state.HandedOver
                    ? $"The reward window for {name} opened before XIV MCP handed over its stack, so it was cancelled."
                    : $"The reward window shows {shownName} for {seals:N0} seals, not {name} for {listed:N0} or more, so it was cancelled.");
            }
            if (reward->DeliverButton != null && reward->DeliverButton->IsEnabled && VentureTools.Click(&reward->AtkUnitBase, reward->DeliverButton)) state.Pressed = true;
        }
        else if (h.Mission is { } m && !state.HandedOver && GameWindows.Ready(RequestWindow))
        {
            var request = (AddonRequest*)GameWindows.Addon(RequestWindow);
            var trade = AgentNpcTrade.Instance();
            if (request == null || trade == null || !trade->IsAgentActive()) return Next.Wait;
            if (!state.Checked)
            {
                ref var asked = ref UIState.Instance()->NpcTrade.Requests;
                var want = asked.Count == 1 ? asked.Items[0] : default;
                if (asked.Count != 1 || want.ItemId % 500_000 != m.ItemId || Math.Max(1, (int)want.RequiredQuantity) != m.Quantity || want.WantCollectible)
                {
                    PurchaseDialogs.CancelRequest();
                    throw new ToolException($"The item request window doesn't ask for {m.Quantity}x {name}, so it was cancelled.");
                }
                state.Checked = true;
            }
            if (!state.Filled) return Next.Fill;
            if (request->HandOverButton != null && request->HandOverButton->IsEnabled &&
                VentureTools.Click(&request->AtkUnitBase, request->HandOverButton)) state.HandedOver = true;
            return Next.Wait;
        }
        var left = QuantityAt(h);
        var gone = h.Mission is null ? left == 0 : left <= state.QuantityBefore - h.Quantity;
        return state.Pressed && gone && !GameWindows.Ready(RewardWindow) ? Next.Done : Next.Wait;
    }

    /// <summary>Picks a row of the shown tab, as AutoRetainer does for Expert Delivery: (1, row).</summary>
    private static unsafe void FireRow(int row)
    {
        var list = GameWindows.Addon(ListWindow);
        if (list == null || !list->IsVisible) throw new ToolException("The mission list closed.");
        var atk = stackalloc AtkValue[3];
        atk[0] = default; atk[0].Type = AtkValueType.Int; atk[0].Int = 1;
        atk[1] = default; atk[1].Type = AtkValueType.Int; atk[1].Int = row;
        atk[2] = default;
        list->FireCallback(3, atk, true);
    }

    /// <summary>
    /// Yes to the high-quality question for a high-quality copy the player approved (any expert item, which the list shows as it is), and
    /// to the seal cap warning when the player chose to hand in what passes the cap; No to anything else, which stops the delivery.
    /// </summary>
    private static void AnswerQuestion(GcHandIn h, string name, bool anyway)
    {
        if (!RetainerUi.Ready("SelectYesno") || GameWindows.YesNoPrompt() is not { } prompt) return;
        var highQuality = PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(HighQualityQuestion));
        var sealCap = PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(SealCapQuestion));
        if ((highQuality && (h.Mission is null || h.HighQuality)) || (sealCap && anyway))
        {
            GameWindows.AnswerYesNo(true);
            return;
        }
        GameWindows.AnswerYesNo(false);
        var why = sealCap ? "the seals would pass the cap" : $"the game asked \"{prompt.ReplaceLineEndings(" ")}\"";
        throw new ToolException($"{name} was not handed in: {why}, so the delivery stopped.");
    }

    /// <summary>Closes the reward and item request windows and the list, then leaves the officer's menu (it comes back a moment after the list closes).</summary>
    private static async Task CloseList(CancellationToken ct)
    {
        await Game.Run(() => CancelReward() | PurchaseDialogs.CancelRequest()).ConfigureAwait(false);
        await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
        await Game.Run(CloseListWindow).ConfigureAwait(false);
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            if (await Game.Run(() =>
                {
                    if (ShopUi.MenuEntries(out var menu) is { } entries && menu != 0) { ShopUi.LeaveMenu(menu, entries); return true; }
                    return false;
                }).ConfigureAwait(false)) return;
        }
    }

    private static unsafe bool CancelReward()
    {
        var reward = (AddonGrandCompanySupplyReward*)GameWindows.Addon(RewardWindow);
        return GameWindows.Ready(RewardWindow) && reward != null && reward->CancelButton != null && VentureTools.Click(&reward->AtkUnitBase, reward->CancelButton);
    }

    private static unsafe bool CloseListWindow()
    {
        if (!GameWindows.Ready(ListWindow)) return false;
        ShopUi.Fire(GameWindows.Addon(ListWindow), true, -1);
        return true;
    }

    private static unsafe byte PlayerGrandCompany() => PlayerState.Instance()->GrandCompany;
    private static unsafe uint Seals(byte gc) => InventoryManager.Instance()->GetCompanySeals(gc);
    private static unsafe uint MaxSeals(byte gc) => InventoryManager.Instance()->GetMaxCompanySeals(gc);
}

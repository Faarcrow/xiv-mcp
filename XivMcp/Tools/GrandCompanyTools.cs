using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Deliveries;
using XivMcp.Mcp;
using XivMcp.Shopping;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Grand Company expert delivery, done by XIV MCP: it walks to the Personnel Officer, opens the Expert Delivery list, asks the player
/// in game to approve what it would hand in (<see cref="ExpertDelivery.Plan"/>: items in the bags that no gear set uses, under the
/// seal cap), hands each one in through the game's reward window after checking it names that item, and reports what went. It never
/// spends the seals: that is buy_item's.
/// </summary>
internal static class GrandCompanyTools
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>The Personnel Officer of each Grand Company (PlayerState.GrandCompany: 1 Maelstrom, 2 Twin Adder, 3 Immortal Flames).</summary>
    private static readonly string[] Officers = ["", "Storm Personnel Officer", "Serpent Personnel Officer", "Flame Personnel Officer"];
    private static readonly uint[] OfficerIds = [0, 1002388, 1002394, 1002391];

    private const string ListWindow = "GrandCompanySupplyList", RewardWindow = "GrandCompanySupplyReward";

    /// <summary>The officers' talk, whose line ..._A4_002 is "Undertake supply and provisioning missions.".</summary>
    private const string OfficerTalk = "custom/000/ComDefGrandCompanyOfficer_00073", MissionsLine = "_A4_002";

    private const int ExpertTab = 2;

    // Beyond what the installed FFXIVClientStructs names (read 2026-12-05; its newer releases name the agent's fields): the agent's list
    // order at 0x70, and per entry the tab at 0x99 and "can't be handed in now" at 0x9E; the window's rows at 0x288, 0x98 a row, the
    // item id at 0x84 (as AutoRetainer reads them); the row count is the window's value 6. FFXIVClientStructs main's IsInArmoury (0x9D)
    // is not that: it is set on armoury copies a gear set uses, what "Hide Gear Set Items" hides (0 on a gear set copy in the bags;
    // checked 2026-12-05 on all 206 entries); 0x9A is 1 in the bags, 2 in the armoury. The entry's InventoryType says where the copy is.
    private const int AgentOrder = 0x70, EntryTab = 0x99, EntryNoTurnIn = 0x9E, WindowRows = 0x288, RowSize = 0x98, RowItem = 0x84;

    /// <summary>The reward window's values: the item's name at 4, its seals at 9 (read 2026-12-05).</summary>
    private const int RewardName = 4, RewardSeals = 9;

    /// <summary>Questions a hand-in can raise (Addon rows): a high-quality item (Yes: the player approved the list), the seals passing the cap (No).</summary>
    private const uint HighQualityQuestion = 102434, SealCapQuestion = 4605;

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "deliver_to_grand_company",
            Description = "Hands in gear from your bags at your Grand Company for seals (expert delivery), asking you in game first.\n" +
                          "Travels to your Personnel Officer (a MappingTheRealm route: it may teleport, for gil), opens Expert Delivery and " +
                          "lists what it would hand in: items in the bags only (never the armoury chest or anything a gear set uses) that the " +
                          "Grand Company takes now, no more than fits under the seal cap. The player approves that list in game; each item " +
                          "goes through the game's reward window, checked to name it. High-quality items go as approved; any other question " +
                          "the game asks stops it. Reports the items handed in, the seals before and after, and what was left out and why. " +
                          "It doesn't spend seals: buy_item does (Ventures included). Requires 'Items & retainers' in /xivmcp.",
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                if (!config.AllowItemsRetainers)
                    throw new ToolException("Grand Company delivery is disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another Grand Company delivery is running.");
                try { return await Deliver(args, ct).ConfigureAwait(false); }
                finally { Gate.Release(); }
            },
        };
    }

    private static async Task<object?> Deliver(ToolArgs args, CancellationToken ct)
    {
        var steps = new List<string>();
        var gc = await Game.RunLoggedIn(() =>
        {
            InventoryActionTools.EnsureNotBusy();
            return PlayerGrandCompany() is var g and >= 1 and <= 3 ? g : throw new ToolException("The character isn't in a Grand Company.");
        }).ConfigureAwait(false);
        var sealsBefore = await Game.Run(() => Seals(gc)).ConfigureAwait(false);

        if (!await Game.Run(() => GameWindows.Ready(ListWindow) || Svc.Objects.Any(o => o.BaseId == OfficerIds[gc] && o.IsTargetable && Game.DistanceToPlayer(o.Position) < 5)).ConfigureAwait(false))
        {
            var territory = await Game.Run(() => (uint)Svc.ClientState.TerritoryType).ConfigureAwait(false);
            var spot = await Task.Run(() => TriadData.FindNpc(Officers[gc], territory), ct).ConfigureAwait(false)
                       ?? throw new ToolException($"No place for the {Officers[gc]} in the game data.");
            await NavigationTools.GoToNpc(spot, steps, ct).ConfigureAwait(false);
        }

        var handed = new List<ExpertEntry>();
        List<LeftOut> left;
        string? stopped = null;
        try
        {
            await OpenList(gc, steps, ct).ConfigureAwait(false);
            var shown = await ReadListSettled(ct).ConfigureAwait(false);
            List<ExpertEntry> handIn;
            (handIn, left) = await Game.Run(() => ExpertDelivery.Plan(shown, Gearsets.ItemIds(), Seals(gc), MaxSeals(gc))).ConfigureAwait(false);
            if (handIn.Count == 0)
                return await Result(gc, sealsBefore, handed, left, "Nothing to hand in.", steps).ConfigureAwait(false);

            var (names, now, max) = await Game.Run(() => (handIn.Select(e => Items.Name(e.ItemId)).ToList(), Seals(gc), MaxSeals(gc))).ConfigureAwait(false);
            var details = handIn.Select((e, i) => $"{names[i]}: {e.Seals:N0} seals").Take(15).ToList();
            if (handIn.Count > 15) details.Add($"and {handIn.Count - 15} more");
            details.Add($"Seals: {now:N0} now, {now + handIn.Sum(e => (long)e.Seals):N0} after, of {max:N0}.");
            details.AddRange(left.GroupBy(l => l.Why).Select(g => $"Left out ({g.Count()}): {g.Key}."));
            steps.Add("Waiting for approval in game.");
            await Consent.Require($"Hand in {handIn.Count} item{(handIn.Count == 1 ? "" : "s")} to the Grand Company?", details, ConsentTimeout, ct, args.Caller?.Name).ConfigureAwait(false);
            steps.Add("Approved in game.");

            foreach (var entry in handIn)
            {
                try
                {
                    await HandIn(entry, ct).ConfigureAwait(false);
                    handed.Add(entry);
                    steps.Add($"Handed in {await Game.Run(() => Items.Name(entry.ItemId)).ConfigureAwait(false)}.");
                }
                catch (ToolException e)
                {
                    stopped = e.Message;
                    left.AddRange(handIn.Skip(handed.Count).Select(x => new LeftOut(x, "not handed in: the delivery stopped")));
                    break;
                }
            }
        }
        finally
        {
            await CloseList(ct).ConfigureAwait(false);
        }
        if (handed.Count == 0 && stopped is not null) throw new ToolException($"Nothing was handed in: {stopped}");
        return await Result(gc, sealsBefore, handed, left, stopped, steps).ConfigureAwait(false);
    }

    private static Task<object?> Result(byte gc, uint sealsBefore, List<ExpertEntry> handed, List<LeftOut> left, string? note, List<string> steps) =>
        Game.Run<object?>(() => new
        {
            handedIn = handed.Select(e => new { item = Items.Name(e.ItemId), seals = e.Seals }).ToList(),
            seals = new { before = sealsBefore, after = Seals(gc), max = MaxSeals(gc) },
            leftOut = left.GroupBy(l => l.Why).Select(g => new { why = g.Key, count = g.Count(), items = g.Select(l => Items.Name(l.Entry.ItemId)).Distinct().Take(10).ToList() }).ToList(),
            note,
            steps,
        });

    /// <summary>Talks to the Personnel Officer, picks the missions line (by its key, in any client language), then the Expert Delivery tab.</summary>
    private static async Task OpenList(byte gc, List<string> steps, CancellationToken ct)
    {
        if (!await Game.Run(() => GameWindows.Ready(ListWindow)).ConfigureAwait(false))
        {
            var line = await Game.Run(() => Excel.DialogueLine(OfficerTalk, MissionsLine)).ConfigureAwait(false)
                       ?? throw new ToolException("The Personnel Officer's missions line was not found in the game data.");
            await Game.RunLoggedIn(() =>
            {
                var o = Svc.Objects.Where(o => o.BaseId == OfficerIds[gc] && o.IsTargetable).OrderBy(o => Game.DistanceToPlayer(o.Position)).FirstOrDefault()
                        ?? throw new ToolException($"The {Officers[gc]} is not nearby.");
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

        for (var i = 0; i < 10; i++)
        {
            var shown = await Game.Run(ShowExpertTab).ConfigureAwait(false);
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (!shown) continue;
            steps.Add("Expert Delivery.");
            return;
        }
        throw new ToolException("The Expert Delivery tab didn't open.");
    }

    /// <summary>True once the Expert Delivery tab shows; otherwise clicks it. Framework thread.</summary>
    private static unsafe bool ShowExpertTab()
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        if (list == null || !list->AtkUnitBase.IsVisible) throw new ToolException("The mission list closed.");
        var agent = Agent();
        if (list->SelectedTab == ExpertTab && agent != null && agent->SelectedTab == ExpertTab) return true;
        var button = (AtkComponentButton*)list->ExpertDeliveryRadioButton;
        if (button == null || !button->IsEnabled) throw new ToolException("Expert Delivery isn't open to this character yet (it needs a higher Grand Company rank).");
        VentureTools.Click(&list->AtkUnitBase, button);
        return false;
    }

    private static unsafe AgentGrandCompanySupply* Agent() =>
        (AgentGrandCompanySupply*)AgentModule.Instance()->GetAgentByInternalId(AgentId.GrandCompanySupply);

    /// <summary>The rows the window shows, once they read the same twice in a row (the list fills in after the tab opens).</summary>
    private static async Task<List<ExpertEntry>> ReadListSettled(CancellationToken ct)
    {
        List<ExpertEntry>? last = null;
        string? problem = null;
        for (var i = 0; i < 10; i++)
        {
            var (rows, why) = await Game.Run(ReadList).ConfigureAwait(false);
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
    private static unsafe (List<ExpertEntry>? Rows, string? Why) ReadList()
    {
        var list = (AddonGrandCompanySupplyList*)GameWindows.Addon(ListWindow);
        var agent = Agent();
        if (list == null || !list->AtkUnitBase.IsVisible || agent == null) return (null, "The mission list closed.");
        var order = *(int**)((byte*)agent + AgentOrder);
        var ordered = new List<ExpertEntry>();
        for (var i = 0; i < agent->NumItems && order != null; i++)
        {
            var at = order[i];
            if (at < 0 || at >= agent->NumItems) continue;
            var item = &agent->ItemArray[at];
            var raw = (byte*)item;
            if (raw[EntryTab] != ExpertTab) continue;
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

    /// <summary>
    /// Hands in one copy: picks its row, checks the reward window names the item and its seals, presses Deliver, answers the game's
    /// questions, and waits until the copy has left its bag slot.
    /// </summary>
    private static async Task HandIn(ExpertEntry entry, CancellationToken ct)
    {
        var name = await Game.Run(() => Items.Name(entry.ItemId)).ConfigureAwait(false);
        var row = -1;
        for (var i = 0; i < 10 && row < 0; i++)
        {
            row = await Game.Run(() => ReadList().Rows is { } shown ? ExpertDelivery.RowOf(shown, entry) : -1).ConfigureAwait(false);
            if (row < 0) await Task.Delay(300, ct).ConfigureAwait(false);
        }
        if (row < 0) throw new ToolException($"{name} is no longer in the Expert Delivery list.");
        await Game.Run(() => { FireRow(row); return true; }).ConfigureAwait(false);

        var pressed = false;
        for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline;)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var was = pressed;
            var (nowPressed, gone) = await Game.Run(() => Step(entry, name, was)).ConfigureAwait(false);
            pressed = nowPressed;
            if (gone) { await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false); return; }
        }
        throw new ToolException(pressed ? $"{name} was not taken after Deliver." : $"The reward window for {name} didn't open.");
    }

    /// <summary>
    /// One look at the hand-in: answers a question, checks the reward window names the item and its seals and presses Deliver once,
    /// and says whether the copy has left its slot since. Framework thread.
    /// </summary>
    private static unsafe (bool Pressed, bool Gone) Step(ExpertEntry entry, string name, bool pressed)
    {
        AnswerQuestion(name);
        if (!pressed && GameWindows.Ready(RewardWindow))
        {
            var reward = (AddonGrandCompanySupplyReward*)GameWindows.Addon(RewardWindow);
            var shownName = ShopUi.Text(&reward->AtkUnitBase, RewardName) ?? "";
            var seals = ShopUi.Value(&reward->AtkUnitBase, RewardSeals);
            if (!shownName.Contains(name, StringComparison.OrdinalIgnoreCase) || seals != entry.Seals)
            {
                VentureTools.Click(&reward->AtkUnitBase, reward->CancelButton);
                throw new ToolException($"The reward window shows {shownName} for {seals:N0} seals, not {name} for {entry.Seals:N0}, so it was cancelled.");
            }
            if (reward->DeliverButton != null && reward->DeliverButton->IsEnabled && VentureTools.Click(&reward->AtkUnitBase, reward->DeliverButton)) pressed = true;
        }
        var container = InventoryManager.Instance()->GetInventoryContainer((InventoryType)entry.Container);
        var slot = container == null ? null : container->GetInventorySlot(entry.Slot);
        return (pressed, pressed && (slot == null || slot->ItemId != entry.ItemId));
    }

    /// <summary>Picks a row of the Expert Delivery list, as AutoRetainer does: (1, row).</summary>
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

    /// <summary>Yes to the high-quality question (the player approved the list); No to anything else, which stops the delivery.</summary>
    private static void AnswerQuestion(string name)
    {
        if (!RetainerUi.Ready("SelectYesno") || GameWindows.YesNoPrompt() is not { } prompt) return;
        if (PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(HighQualityQuestion)))
        {
            GameWindows.AnswerYesNo(true);
            return;
        }
        GameWindows.AnswerYesNo(false);
        var why = PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(SealCapQuestion)) ? "the seals would pass the cap" : $"the game asked \"{prompt.ReplaceLineEndings(" ")}\"";
        throw new ToolException($"{name} was not handed in: {why}, so the delivery stopped.");
    }

    /// <summary>Closes the reward window and the list, then leaves the officer's menu (it comes back a moment after the list closes).</summary>
    private static async Task CloseList(CancellationToken ct)
    {
        await Game.Run(CancelReward).ConfigureAwait(false);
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

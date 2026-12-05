using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.CustomDeliveries;
using XivMcp.Tools;

namespace XivMcp.Util;

/// <summary>
/// The rank-up hand-in in the game (<see cref="HandOverPlanner"/> decides): reads one look at the windows and carries out the planner's
/// step. Satisfier is not used for it because it clicks through every line of dialogue while it turns in. Meant to be called a few
/// times a second; framework thread.
/// </summary>
internal sealed class RankUpHandIn(SatisfierBridge.Client client, int slot, uint itemId, string deliveryEntry)
{
    public enum Next { Wait, HandedOver, Failed, FillSlot }

    private readonly HandOverPlanner planner = new(client.Name, deliveryEntry);

    /// <summary>Why the hand-in failed (<see cref="Next.Failed"/>), for the player who is asked to do it instead.</summary>
    public string? Problem { get; private set; }

    /// <summary>The slot to fill (<see cref="Next.FillSlot"/>): the caller awaits <see cref="FillSlot"/> for it.</summary>
    public int SlotToFill { get; private set; }

    public unsafe Next Step()
    {
        var step = planner.Next(Look(), DateTime.UtcNow);
        switch (step.Action)
        {
            case HandOverAction.PressHandOver:
                var request = (AddonRequest*)Svc.GameGui.GetAddonByName<AtkUnitBase>("Request", 1);
                return request != null && VentureTools.Click(&request->AtkUnitBase, request->HandOverButton) ? Next.HandedOver : Next.Wait;
            case HandOverAction.FillRequest:
                SlotToFill = step.Index;
                return Next.FillSlot;
            case HandOverAction.AdvanceTalk:
                RetainerUi.ClickTalk();
                return Next.Wait;
            case HandOverAction.PickRequest:
                Deliver(AgentSatisfactionSupply.Instance(), slot);
                return Next.Wait;
            case HandOverAction.PickMenuEntry:
                RetainerUi.SelectMenuIndex(step.Index);
                return Next.Wait;
            case HandOverAction.TalkToClient:
                if (Client() is { } npc) InteractionTools.Interact(npc.Address);
                return Next.Wait;
            case HandOverAction.Failed:
                return Fail(step.Problem!);
            default:
                return Next.Wait;
        }
    }

    private unsafe HandOverLook Look()
    {
        var trade = AgentNpcTrade.Instance();
        var tradeOpen = trade != null && trade->IsAgentActive();
        var request = tradeOpen ? (AddonRequest*)Svc.GameGui.GetAddonByName<AtkUnitBase>("Request", 1) : null;
        var requestReady = request != null && request->AtkUnitBase.IsVisible && request->AtkUnitBase.IsReady;
        var handOver = requestReady && request->HandOverButton != null && request->HandOverButton->IsEnabled;
        var supply = AgentSatisfactionSupply.Instance();
        var supplyOpen = supply != null && supply->IsAgentActive() && supply->NpcInfo.Id == client.Index + 1;
        var supplyWindow = supplyOpen ? RaptureAtkUnitManager.Instance()->GetAddonById((ushort)supply->AddonId) : null;
        var me = Svc.Objects.LocalPlayer;
        var npc = Client();
        return new HandOverLook(
            Question: RetainerUi.Ready("SelectYesno"),
            TradeOpen: tradeOpen,
            RequestWindowReady: requestReady,
            HandOverEnabled: handOver,
            ChoosingItem: tradeOpen && (trade->SelectedTurnInSlot >= 0 || RetainerUi.Ready("ContextIconMenu")),
            RequestIndex: tradeOpen ? RequestIndex() : -1,
            Talk: RetainerUi.Ready("Talk"),
            SupplyOpen: supplyOpen,
            SupplyWindowReady: supplyWindow != null && supplyWindow->IsVisible && supplyWindow->IsReady,
            Menu: RetainerUi.MenuEntries(),
            Occupied: Svc.Condition[ConditionFlag.OccupiedInEvent] || Svc.Condition[ConditionFlag.OccupiedInQuestEvent] ||
                      Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Svc.Condition[ConditionFlag.Occupied],
            ClientDistance: npc is not null && me is not null ? System.Numerics.Vector3.Distance(npc.Position, me.Position) : null);
    }

    private Dalamud.Game.ClientState.Objects.Types.IGameObject? Client()
    {
        var me = Svc.Objects.LocalPlayer;
        return Svc.Objects
            .Where(o => o.ObjectKind == ObjectKind.EventNpc && o.IsTargetable && o.Name.TextValue.Equals(client.Name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(o => me is null ? 0 : System.Numerics.Vector3.Distance(o.Position, me.Position))
            .FirstOrDefault();
    }

    private Next Fail(string problem)
    {
        Problem = problem;
        return Next.Failed;
    }

    private unsafe int RequestIndex()
    {
        ref var requests = ref UIState.Instance()->NpcTrade.Requests;
        for (var i = 0; i < requests.Count; i++)
            if (requests.Items[i].ItemId == itemId) return i;
        return -1;
    }

    /// <summary>
    /// How long a picked slot may wait for its list of copies. A player without the item never gets here (<see cref="Missing"/> says so at
    /// once), so this only ends a wait the game never answers. Measured 2026-12-03: 6 fills (prisms at the Itinerant Moogle, a ring
    /// from the armoury chest at E'bolaff) all had the list in the same frame; one earlier fill (old code) saw it a frame or more late.
    /// So 3x the slowest, with a 0.5 s floor.
    /// </summary>
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(0.5);

    /// <summary>A copy the item request window offers for a slot: where it sits, the item, HQ, how many and its collectability.</summary>
    public readonly record struct OfferedCopy(InventoryType Container, int Slot, uint ItemId, bool HighQuality, int Quantity, int Collectability);

    /// <summary>
    /// Fills a slot of the item request window as clicking the slot and then the item does: picks the slot, then, the frame its list of
    /// copies is there, the copy <paramref name="choose"/> picks (its index, or -1 for none of them), by default the one with the
    /// highest collectability (<see cref="HandOverPlanner.BestOption"/>). The list can come frames after the slot is picked (the first
    /// prism exchange at the Itinerant Moogle, 2026-12-03). Used by custom deliveries, by buy_item for exchanges paid with items and by
    /// Grand Company missions. Returns why it couldn't, or null once the copy is in.
    /// </summary>
    public static async Task<string?> FillSlot(int index, CancellationToken ct, Func<IReadOnlyList<OfferedCopy>, int>? choose = null)
    {
        if (await Game.Run(() => Missing(index)).ConfigureAwait(false) is { } missing)
        {
            Svc.Log.Information($"[MCP] Item request: slot {index + 1} {missing}; not waiting for its list.");
            return missing;
        }
        var started = DateTime.UtcNow;
        var frames = 0;
        var (from, refused) = await Game.Run(() => SelectAndPick(index, choose)).ConfigureAwait(false);
        while (from is null && !refused && DateTime.UtcNow - started < ListLimit)
        {
            frames++;
            (from, refused) = await Svc.Framework.RunOnTick(() => TryPick(index, choose), delayTicks: 1, cancellationToken: ct).ConfigureAwait(false);
        }
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        if (refused)
        {
            Svc.Log.Warning($"[MCP] Item request: slot {index + 1} offered no copy that may go.");
            return "offered none of the copies that may go";
        }
        if (from is { } container)
        {
            Svc.Log.Information($"[MCP] Item request: slot {index + 1}'s list of copies came after {frames} frame(s), {ms:F0} ms; picked the copy in {container}.");
            return null;
        }
        Svc.Log.Warning($"[MCP] Item request: slot {index + 1} offered no copy within {ms:F0} ms ({frames} frames); giving up.");
        return $"offered no copy of the item within {ms / 1000:F1} s";
    }

    /// <summary>
    /// What the window asks for in the slot when the player doesn't hold enough of it (bags and armoury chest; HQ or a minimum
    /// collectability as asked), as "asks for 1 X, you have 0"; null when they do, or the window has no such slot.
    /// </summary>
    private static unsafe string? Missing(int index)
    {
        var ui = UIState.Instance();
        if (ui == null || index >= ui->NpcTrade.Requests.Count) return null;
        var want = ui->NpcTrade.Requests.Items[index];
        var id = want.ItemId % 500_000; // HQ and collectable copies carry an offset
        var need = Math.Max(1, want.RequiredQuantity);
        long held = want.MinCollectibility > 0 || want.WantCollectible ? Items.CountInBags(id, want.MinCollectibility)
                  : want.WantHQ ? InventoryManager.Instance()->GetInventoryItemCount(id, true, checkEquipped: false)
                  : Items.CountReceived(id);
        if (held >= need) return null;
        var kind = want.WantHQ ? "HQ " : "";
        var rating = want.MinCollectibility > 0 ? $" (collectability {want.MinCollectibility}+)" : "";
        return $"asks for {need} {kind}{Items.Name(id)}{rating}, you have {held}";
    }

    private static unsafe (InventoryType? From, bool Refused) SelectAndPick(int index, Func<IReadOnlyList<OfferedCopy>, int>? choose)
    {
        var trade = AgentNpcTrade.Instance();
        if (trade == null) return (null, false);
        if (trade->SelectedTurnInSlot != index)
        {
            var result = new AtkValue();
            var values = stackalloc AtkValue[4];
            values[0].SetInt(2);
            values[1].SetInt(index);
            values[2].SetInt(0);
            values[3].SetInt(0);
            trade->ReceiveEvent(&result, values, 4, 0);
        }
        return PickItem(trade, index, choose);
    }

    private static unsafe (InventoryType? From, bool Refused) TryPick(int index, Func<IReadOnlyList<OfferedCopy>, int>? choose) =>
        AgentNpcTrade.Instance() is var trade && trade != null ? PickItem(trade, index, choose) : (null, false);

    /// <summary>
    /// Of the copies the game offers for the selected slot, picks the one <paramref name="choose"/> picks (by default the highest
    /// collectability) and returns where it was. Null while the slot is not selected or its list of copies is not there yet; Refused
    /// when <paramref name="choose"/> picks none.
    /// </summary>
    private static unsafe (InventoryType? From, bool Refused) PickItem(AgentNpcTrade* trade, int index, Func<IReadOnlyList<OfferedCopy>, int>? choose)
    {
        if (trade->SelectedTurnInSlot != index || trade->SelectedTurnInSlotItemOptions <= 0) return (null, false);
        var result = new AtkValue();
        var values = stackalloc AtkValue[4];
        values[2].SetInt(0);
        values[3].SetInt(0);
        var copies = new List<OfferedCopy>();
        for (var i = 0; i < trade->SelectedTurnInSlotItemOptions && i < trade->SelectedTurnInSlotItemOptionValues.Length; i++)
            copies.Add(trade->SelectedTurnInSlotItemOptionValues[i].Value is var item && item != null
                ? new OfferedCopy(item->Container, item->Slot, item->ItemId, item->IsHighQuality(), item->Quantity, item->SpiritbondOrCollectability)
                : default);
        var best = choose is null ? Math.Max(0, HandOverPlanner.BestOption(copies.Select(c => c.Collectability).ToList())) : choose(copies);
        if (best < 0 || best >= copies.Count) return (null, true);
        // Where the copy is, read before the pick: the pick can clear the list of copies.
        var from = trade->SelectedTurnInSlotItemOptionValues[best].Value is var picked && picked != null ? picked->Container : InventoryType.Invalid;
        values[0].SetInt(0);
        values[1].SetInt(best);
        trade->ReceiveEvent(&result, values, 4, 1);
        return (from, false);
    }

    /// <summary>Picks a request in the client's delivery window (0 crafting, 1 gathering, 2 fishing), as clicking it does.</summary>
    private static unsafe void Deliver(AgentSatisfactionSupply* supply, int slot)
    {
        var result = new AtkValue();
        var values = stackalloc AtkValue[2];
        values[0].SetInt(1);
        values[1].SetInt(slot);
        supply->ReceiveEvent(&result, values, 2, 0);
    }

    /// <summary>
    /// The client's menu entry that opens its delivery window, in the client's language: the "TOPMENU_000_001" line of its own dialogue
    /// sheet ("Make a delivery ( remaining)."), which every client has. Null when the game data has none. Off the framework thread is fine.
    /// </summary>
    public static string? DeliveryEntry(int clientIndex)
    {
        if (Svc.Data.GetExcelSheet<SatisfactionNpc>().GetRowOrDefault((uint)clientIndex + 1) is not { } npc) return null;
        if (Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(npc.Npc.RowId) is not { } enpc) return null;
        var talks = Svc.Data.GetExcelSheet<CustomTalk>();
        foreach (var data in enpc.ENpcData)
        {
            if (data.RowId >> 16 != CustomTalkHandler || talks.GetRowOrDefault(data.RowId) is not { } talk) continue;
            var sheet = Svc.Data.GetExcelSheet<QuestDialogueText>(name: $"custom/{(data.RowId & 0xFFFF) / 100:D3}/{talk.Name.ExtractText()}");
            if (sheet is null) continue;
            foreach (var row in sheet)
                if (row.Key.ExtractText().EndsWith("_TOPMENU_000_001", StringComparison.Ordinal) && row.Value.ExtractText() is { Length: > 0 } line)
                    return HandOverPlanner.EntryText(line);
        }
        return null;
    }

    /// <summary>EventHandlerType of a CustomTalk row: the high 16 bits of its id.</summary>
    private const uint CustomTalkHandler = 0xB;
}

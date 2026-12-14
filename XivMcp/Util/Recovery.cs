using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// Gets the character out of a conversation, menu or turn-in window an automation left behind, or out of an event that still holds
/// the player after its window vanished (the game then refuses every interaction). Decisions come from <see cref="RecoveryPlanner"/>;
/// this reads the game and carries them out. Used by recover_game_state and after every job step that fails or is stopped.
/// </summary>
internal static class Recovery
{
    /// <summary>What recovery did. <paramref name="Blocked"/>: it stopped for something it doesn't interrupt (a cutscene, a fight, a zone change), which passes.</summary>
    public sealed record Result(bool Recovered, List<string> Actions, string? Problem, bool Blocked = false);

    /// <summary>Windows of conversations, menus, turn-ins and shops, innermost first.</summary>
    private static readonly string[] EventWindows =
    [
        "Talk", "SelectYesno", "InputNumeric", "Request", "SatisfactionSupplyResult", "SatisfactionSupply", "Bank",
        "ShopExchangeCurrency", "ShopExchangeItem", "Shop", "InclusionShop", "GrandCompanySupplyList", "CollectablesShop",
        "SelectString", "SelectIconString", "RetainerList", "SystemMenu",
        // A gathering node left open (a collectable gathering that stalled holds the character until its window is closed).
        "GatheringMasterpiece", "Gathering",
    ];

    private static readonly ConditionFlag[] OccupiedFlags =
    [
        ConditionFlag.OccupiedInEvent, ConditionFlag.OccupiedInQuestEvent, ConditionFlag.Occupied, ConditionFlag.Occupied30,
        ConditionFlag.Occupied33, ConditionFlag.Occupied38, ConditionFlag.Occupied39, ConditionFlag.OccupiedSummoningBell,
        ConditionFlag.Gathering,
    ];

    private static readonly (ConditionFlag Flag, string What)[] Blockers =
    [
        (ConditionFlag.InCombat, "in combat"),
        (ConditionFlag.BetweenAreas, "loading a zone"), (ConditionFlag.BetweenAreas51, "loading a zone"),
        (ConditionFlag.WatchingCutscene, RecoveryPlanner.Cutscene), (ConditionFlag.WatchingCutscene78, RecoveryPlanner.Cutscene),
        (ConditionFlag.OccupiedInCutSceneEvent, RecoveryPlanner.Cutscene),
        (ConditionFlag.ExecutingCraftingAction, "crafting"), (ConditionFlag.ExecutingGatheringAction, "gathering"),
        (ConditionFlag.Casting, "casting"),
    ];

    /// <summary>Whether the game holds the character in a conversation, menu or shop right now. Framework thread.</summary>
    public static bool Occupied => OccupiedFlags.Any(f => Svc.Condition[f]);

    /// <summary>The condition flag that holds the character, for reports ("OccupiedInEvent"); null when none does. Framework thread.</summary>
    public static string? HeldBy => OccupiedFlags.Where(f => Svc.Condition[f]).Select(f => f.ToString()).FirstOrDefault();

    /// <summary>The game holds the character in a conversation, but no window of it is left (shown or hidden). Framework thread.</summary>
    public static bool OrphanedEvent => Occupied && !Windows().Any(RecoveryPlanner.IsClosable);

    /// <summary>
    /// Runs recovery until the character is free, recovery is blocked (combat, a cutscene, loading), or it gives up. Never throws for
    /// the game's state; the result says what was done and what is left. A merchant's shop whose buyback holds what XIV MCP sold is
    /// only closed after the player approved it in game (see <see cref="Buyback.ConfirmShopClose"/>); <paramref name="caller"/> (null:
    /// the caller of the tool call running now) is who asks. Declined, recovery stops and leaves the shop open.
    /// </summary>
    public static async Task<Result> Run(CancellationToken ct, TimeSpan? timeout = null, Permissions.Caller? caller = null)
    {
        using var freeing = XivMcp.Jobs.CallStatus.Push("Closing the windows that hold your character", XivMcp.Jobs.Activities.Work);
        var actions = new List<string>();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        var escapes = 0;
        string? lastWindow = null;
        var tries = 0;
        var shopConfirmed = false;
        DateTime? orphanSince = null;
        if (await Game.Run(IdleCamera.Leave).ConfigureAwait(false))
        {
            actions.Add("Ended the idle camera.");
            // The game drops the idle camera's WatchingCutscene a frame later.
            await GameWindows.WaitFor(() => !Svc.Condition[ConditionFlag.WatchingCutscene], TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        // At a summoning bell (retainer tools leave a retainer open): left as they would, asking first when a retainer still holds
        // what it sold. Anything the navigator can't handle is left to the general recovery below.
        if (await Game.Run(() => RetainerUi.AtBellAtAll && !GameWindows.Ready("FreeCompanyChest")).ConfigureAwait(false)) // the chest is recovery's own
        {
            try
            {
                if (await RetainerUi.GoTo(Ui.RetainerTarget.Away, null, caller, ct).ConfigureAwait(false)) actions.Add("Left the summoning bell.");
            }
            catch (Mcp.ToolException e) when (RetainerUi.DismissalDeclined(e)) { return new Result(false, actions, e.Message); }
            catch (Mcp.ToolException) { }
            // The navigator's time is not recovery's: the general recovery below gets its full time.
            deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (occupied, windows, blocker, heldBy) = await Game.Run(Read).ConfigureAwait(false);
            var top = windows.FirstOrDefault(RecoveryPlanner.IsClosable);
            var triesOnTop = top is not null && top == lastWindow ? tries : 0;
            // Held with no window: some holds pass a moment after a window closes; Escape then would open the system menu.
            var now = DateTime.UtcNow;
            orphanSince = occupied && top is null ? orphanSince ?? now : null;
            var settled = orphanSince is not { } since || now - since >= RecoveryPlanner.Settle;
            var action = RecoveryPlanner.Next(new RecoverySnapshot(occupied, windows, blocker, escapes, triesOnTop, heldBy, settled));
            switch (action.Step)
            {
                case RecoveryStep.Done:
                    return new Result(true, actions, null);
                case RecoveryStep.Wait:
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    continue;
                case RecoveryStep.Blocked:
                    return new Result(false, actions, action.Reason, Blocked: true);
                case RecoveryStep.GiveUp:
                    return new Result(false, actions, action.Reason);
            }
            // Leaving a menu, closing a window or pressing Escape while the shop is shown can end the shop and its buyback.
            if (!shopConfirmed && windows.Contains("Shop") && action.Step is not (RecoveryStep.AdvanceTalk or RecoveryStep.AnswerNo))
            {
                try { await Buyback.ConfirmShopClose(caller, ct).ConfigureAwait(false); }
                catch (Mcp.ToolException e) when (Buyback.Declined(e)) { return new Result(false, actions, e.Message); }
                shopConfirmed = true;
                deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20)); // the question may have taken a while
            }
            if (DateTime.UtcNow > deadline)
                return new Result(false, actions, $"Still not free after {(timeout ?? TimeSpan.FromSeconds(20)).TotalSeconds:0} seconds (last: {actions.LastOrDefault() ?? "nothing done"}).");

            actions.Add(await Game.Run(() => Act(action)).ConfigureAwait(false));
            if (action.Step == RecoveryStep.PressEscape)
            {
                escapes++;
                await PressEscape(ct).ConfigureAwait(false);
            }
            if (action.Window is not null && action.Window == lastWindow) tries++;
            else { lastWindow = action.Window; tries = 1; }
            await Task.Delay(800, ct).ConfigureAwait(false);
        }
    }

    private static (bool Occupied, List<string> Windows, string? Blocker, string? HeldBy) Read() =>
        (Occupied, Windows(), Blockers.FirstOrDefault(b => Svc.Condition[b.Flag]).What, HeldBy);

    /// <summary>
    /// The shown windows that take input: the ones the game has focused (innermost first), then shown event windows. Hidden windows
    /// are never acted on: the game keeps used windows loaded and hidden (Talk, SelectString, ...), and acting on a hidden custom
    /// delivery window crashed the game (ffxiv_dx11.exe+5EF177, twice). A conversation held without a shown window gets Escape.
    /// </summary>
    private static unsafe List<string> Windows()
    {
        var names = new List<string>();
        var manager = AtkStage.Instance()->RaptureAtkUnitManager;
        if (manager != null)
        {
            ref var focused = ref manager->AtkUnitManager.FocusedUnitsList;
            for (var i = focused.Count - 1; i >= 0; i--)
            {
                var addon = focused.Entries[i].Value;
                if (addon != null && addon->IsVisible && addon->NameString is { Length: > 0 } name && !names.Contains(name)) names.Add(name);
            }
        }
        foreach (var name in EventWindows)
            if (!names.Contains(name) && GameWindows.Ready(name)) names.Add(name);
        return names;
    }

    /// <summary>Carries out one decision (Escape is pressed by the caller, off the framework thread). Framework thread.</summary>
    private static unsafe string Act(RecoveryAction action)
    {
        var addon = action.Window is { } w ? (AtkUnitBase*)GameWindows.Ptr(w).Address : null;
        switch (action.Step)
        {
            case RecoveryStep.AdvanceTalk:
                RetainerUi.ClickTalk();
                return "Clicked through the dialogue.";
            case RecoveryStep.AnswerNo when addon != null:
                // The question says what was waiting (e.g. that a turn-in would go over a currency's cap): keep it for the report.
                var question = GameWindows.AllTexts(addon).OrderByDescending(t => t.Length).FirstOrDefault();
                GameWindows.Fire(addon, true, 1);
                return question is null ? "Answered No." : $"Answered No to \"{question.ReplaceLineEndings(" ")}\".";
            case RecoveryStep.LeaveMenu or RecoveryStep.CloseWindow when addon != null:
                var hidden = !addon->IsVisible;
                if (Containers.RetainerInventoryWindows.Contains(action.Window)) RetainerUi.CloseInventory();
                else addon->Close(true);
                return action.Step == RecoveryStep.LeaveMenu ? $"Left the menu ({action.Window})." : $"Closed {action.Window}{(hidden ? " (it was loaded but hidden)" : "")}.";
            case RecoveryStep.PressEscape:
                // Escape clears the target before it closes anything: clear it first, so the press goes to the conversation.
                TargetSystem.Instance()->Target = null;
                return action.Window is null ? $"Pressed Escape: the game still {action.Reason ?? "held the character with no window"}." : $"Pressed Escape: {action.Window} didn't close.";
            default:
                return $"{action.Window} was already gone.";
        }
    }

    // ------------------------------------------------------------------ Escape, as a key press to the game window

    private const uint WmKeyDown = 0x0100, WmKeyUp = 0x0101;
    private const nint VkEscape = 0x1B;

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    private static async Task PressEscape(CancellationToken ct)
    {
        var window = await Game.Run(GameWindow).ConfigureAwait(false);
        if (window == 0) return;
        PostMessage(window, WmKeyDown, VkEscape, 0x00010001);
        await Task.Delay(60, ct).ConfigureAwait(false);
        PostMessage(window, WmKeyUp, VkEscape, unchecked((nint)0xC0010001));
    }

    private static unsafe nint GameWindow()
    {
        var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        return framework != null && framework->GameWindow != null && framework->GameWindow->WindowHandle != 0
            ? framework->GameWindow->WindowHandle
            : Process.GetCurrentProcess().MainWindowHandle;
    }
}

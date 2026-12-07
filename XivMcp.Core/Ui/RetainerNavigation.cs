using System;

namespace XivMcp.Ui;

/// <summary>Where a retainer tool needs the summoning bell's windows to be.</summary>
public enum RetainerPlace
{
    /// <summary>Not at the bell: no retainer and no retainer list.</summary>
    Away,

    /// <summary>The retainer list, no retainer called.</summary>
    List,

    /// <summary>A retainer's menu ("Entrust or withdraw items", "Sell items...", ventures, gil, history).</summary>
    Menu,

    /// <summary>A retainer's inventory ("Entrust or withdraw items"), loaded.</summary>
    Inventory,

    /// <summary>A retainer's market list, opened by one of the two "Sell items..." entries.</summary>
    SellList,
}

/// <summary>Which "Sell items..." entry opened a retainer's market list: the player's inventory beside it, or the retainer's.</summary>
public enum SellListKind
{
    Bags,
    Retainer,
}

/// <summary>A place to reach; <see cref="Retainer"/> names the retainer for Menu, Inventory and SellList.</summary>
public sealed record RetainerTarget(RetainerPlace Place, string? Retainer = null, SellListKind Kind = SellListKind.Bags)
{
    public static RetainerTarget Away { get; } = new(RetainerPlace.Away);
    public static RetainerTarget List { get; } = new(RetainerPlace.List);
    public static RetainerTarget Menu(string retainer) => new(RetainerPlace.Menu, retainer);
    public static RetainerTarget Inventory(string retainer) => new(RetainerPlace.Inventory, retainer);
    public static RetainerTarget SellList(string retainer, SellListKind kind) => new(RetainerPlace.SellList, retainer, kind);

    public bool NeedsRetainer => Place is RetainerPlace.Menu or RetainerPlace.Inventory or RetainerPlace.SellList;
}

/// <summary>What the bell's windows show right now.</summary>
public sealed record RetainerScreen
{
    /// <summary>
    /// The game's state Dalamud names ConditionFlag.OccupiedSummoningBell. Seen in game 2026-12-07 at a summoning bell and at the
    /// company chest; not at an armoire, orchestrion, message book, aetherial wheel stand, voyage control panel or market board
    /// (those set the event states). The windows (<see cref="ChestShown"/>, the list, a retainer) tell which of the two.
    /// </summary>
    public bool AtBell { get; init; }

    /// <summary>The company chest's window is open (it sets <see cref="AtBell"/> too).</summary>
    public bool ChestShown { get; init; }

    /// <summary>A summoning bell stands within reach (read only while the chest is open: closing it is only worth it then).</summary>
    public bool BellInReach { get; init; }

    /// <summary>The world the character is visiting (World Visit), null on the home world <see cref="HomeWorld"/>.</summary>
    public string? VisitingWorld { get; init; }

    public string? HomeWorld { get; init; }

    /// <summary>How long <see cref="AtBell"/> has shown no window at all (no list, retainer, dialogue or chest).</summary>
    public TimeSpan BareFor { get; init; }

    /// <summary>The retainer list is shown and its retainers are known.</summary>
    public bool ListOpen { get; init; }

    /// <summary>A dialogue box. Only one at the bell (a retainer's greeting or goodbye) is the navigator's: see <see cref="BellTalk"/>.</summary>
    public bool TalkShown { get; init; }

    /// <summary>A dialogue box at the bell: anywhere else it belongs to someone else (a story NPC) and is never clicked through.</summary>
    public bool BellTalk => TalkShown && (AtBell || Active is not null);

    /// <summary>A retainer's menu (SelectString).</summary>
    public bool MenuShown { get; init; }

    /// <summary>The retainer being talked to; null at the list or away from the bell.</summary>
    public string? Active { get; init; }

    public bool InventoryShown { get; init; }

    /// <summary>The retainer's pages arrived from the server.</summary>
    public bool InventoryLoaded { get; init; }

    public bool SellListShown { get; init; }

    /// <summary>Which entry opened the market list shown (told by the inventory window beside it); null when no list is shown.</summary>
    public SellListKind? SellList { get; init; }

    /// <summary>A window in front of the retainer's menu or market list (a price being set, the price comparison, the sale history, ...).</summary>
    public string? Covering { get; init; }

    /// <summary>A yes/no question (quitting a retainer that still holds items it sold asks one).</summary>
    public bool YesNoShown { get; init; }

    /// <summary>Since the last action taken.</summary>
    public TimeSpan SinceAction { get; init; } = TimeSpan.MaxValue;

    /// <summary>Since a retainer was last picked from the list.</summary>
    public TimeSpan SincePick { get; init; } = TimeSpan.MaxValue;
}

public enum RetainerAction
{
    /// <summary>The target is reached.</summary>
    Done,

    Wait,

    /// <summary>Use the summoning bell within reach and wait for the retainer list.</summary>
    UseBell,

    /// <summary>Pick the target retainer in the list.</summary>
    PickRetainer,

    /// <summary>Advance the dialogue box like a click.</summary>
    AdvanceTalk,

    /// <summary>"Entrust or withdraw items" in the menu.</summary>
    OpenInventory,

    /// <summary>One of the "Sell items..." entries (see <see cref="RetainerStep.Kind"/>).</summary>
    OpenSellList,

    /// <summary>Close <see cref="RetainerStep.Window"/>.</summary>
    CloseWindow,

    CloseInventory,
    CloseSellList,

    /// <summary>"Quit" in the retainer's menu (dismisses the retainer).</summary>
    Quit,

    /// <summary>Close the retainer list (leaves the bell).</summary>
    CloseList,

    /// <summary>A yes/no question is shown: answer it if it is the expected one, else stop.</summary>
    AnswerYesNo,

    /// <summary>Close the company chest (a summoning bell is within reach).</summary>
    CloseChest,

    /// <summary>The target can't be reached from here: give up with <see cref="RetainerStep.Reason"/>, touching nothing.</summary>
    Stop,
}

public sealed record RetainerStep(RetainerAction Action, string? Window = null, SellListKind? Kind = null, string? Reason = null);

/// <summary>
/// Getting the summoning bell's windows to a place from wherever they are: the bell used when the list isn't open, windows in front
/// of the retainer's menu closed, another retainer dismissed, the greeting advanced. One step per call; the caller acts, waits a
/// moment and asks again, until Done (or its own deadline).
/// </summary>
public static class RetainerNavigation
{
    /// <summary>Time between two actions, at a player's pace.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(800);

    /// <summary>How long the list may stay up after a retainer was picked before picking it again.</summary>
    public static readonly TimeSpan PickAgainAfter = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long the game may say "at a bell" with no window before giving up: between a retainer's goodbye and the list, or the bell's
    /// list on its way, it is a moment.
    /// </summary>
    public static readonly TimeSpan NoWindowWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a market list just opened may wait for the inventory window the game opens beside it, which tells which list it is,
    /// before it counts as the wrong one.
    /// </summary>
    public static readonly TimeSpan SideWindowWait = TimeSpan.FromSeconds(2);

    public static RetainerStep Next(RetainerScreen s, RetainerTarget target)
    {
        if (target.NeedsRetainer && string.IsNullOrEmpty(target.Retainer)) throw new ArgumentException("This place needs a retainer.", nameof(target));
        if (Reached(s, target)) return new(RetainerAction.Done);
        // On another world the bell only answers "This feature is only available to characters on their Home World." in the chat.
        if (target.Place != RetainerPlace.Away && s.VisitingWorld is { } visiting) return new(RetainerAction.Stop, Reason: AwayFromHome(visiting, s.HomeWorld));
        if (s.SinceAction < Pace) return new(RetainerAction.Wait);
        // The chest and the bell can't be used at once. Closing the chest loses nothing, but is only worth it when a bell is there.
        if (s.ChestShown)
            return s.BellInReach ? new(RetainerAction.CloseChest)
                : new(RetainerAction.Stop, Reason: "The company chest is open and no summoning bell is within reach: the chest was left open. " +
                                                   "Close it and go to a bell (navigate_to summoning_bell) first.");
        if (s.YesNoShown) return new(RetainerAction.AnswerYesNo);
        if (s.Covering is { } window) return new(RetainerAction.CloseWindow, window);

        var mine = s.Active is not null && target.NeedsRetainer && s.Active.Equals(target.Retainer, StringComparison.OrdinalIgnoreCase);
        if (s.Active is not null && !mine) return BackOut(s);
        if (s.Active is null)
        {
            if (s.BellTalk) return new(RetainerAction.AdvanceTalk);
            if (s.ListOpen)
                return target.Place switch
                {
                    RetainerPlace.Away => new(RetainerAction.CloseList),
                    _ => s.SincePick >= PickAgainAfter ? new(RetainerAction.PickRetainer) : new(RetainerAction.Wait),
                };
            // "At a bell" with no window: the list or the chest on its way, or the bell session ending (after a disconnect it stayed so).
            // Leaving then gives up too, so recovery can press Escape.
            if (s.AtBell)
            {
                if (target.Place == RetainerPlace.Away)
                    return s.BareFor < NoWindowWait ? new(RetainerAction.Wait)
                        : new(RetainerAction.Stop, Reason: $"The game still has the character at the summoning bell, with no window open, after {NoWindowWait.TotalSeconds:0} seconds.");
                return s.BareFor < NoWindowWait ? new(RetainerAction.Wait)
                    : new(RetainerAction.Stop, Reason: "The game has the character at a summoning bell, but no bell window has shown for " +
                                                       $"{NoWindowWait.TotalSeconds:0} seconds. Close what is open in game (or use the bell again), then retry.");
            }
            return new(RetainerAction.UseBell);
        }

        if (s.BellTalk) return new(RetainerAction.AdvanceTalk);
        return target.Place switch
        {
            RetainerPlace.Menu => s.SellListShown ? new(RetainerAction.CloseSellList)
                                : s.InventoryShown ? new(RetainerAction.CloseInventory)
                                : new(RetainerAction.Wait),
            RetainerPlace.Inventory => s.SellListShown ? new(RetainerAction.CloseSellList)
                                     : s.InventoryShown ? new(RetainerAction.Wait)
                                     : s.MenuShown ? new(RetainerAction.OpenInventory)
                                     : new(RetainerAction.Wait),
            _ => s.SellListShown ? s.SinceAction < SideWindowWait ? new(RetainerAction.Wait) : new(RetainerAction.CloseSellList)
               : s.InventoryShown ? new(RetainerAction.CloseInventory)
               : s.MenuShown ? new(RetainerAction.OpenSellList, Kind: target.Kind)
               : new(RetainerAction.Wait),
        };
    }

    /// <summary>Why a summoning bell can't be used while visiting another world (seen in game 2026-12-07).</summary>
    public static string AwayFromHome(string visiting, string? home) =>
        $"Summoning bells only work on your home world{(home is null ? "" : $" ({home})")}, and you are visiting {visiting}. " +
        "Go home first (visit_world), then use the bell.";

    /// <summary>Whether the screen is at the target, nothing in front of it.</summary>
    public static bool Reached(RetainerScreen s, RetainerTarget target)
    {
        if (target.Place == RetainerPlace.Away && s.ChestShown && !s.ListOpen && s.Active is null) return true;
        if (s.YesNoShown || s.Covering is not null || s.BellTalk) return false;
        switch (target.Place)
        {
            case RetainerPlace.Away:
                // The company chest is not the bell: XIV MCP didn't open it, so leaving the bell leaves it alone.
                return (!s.AtBell || s.ChestShown) && !s.ListOpen && s.Active is null;
            case RetainerPlace.List:
                return s.ListOpen && s.Active is null;
        }
        if (s.Active is null || !s.Active.Equals(target.Retainer, StringComparison.OrdinalIgnoreCase)) return false;
        return target.Place switch
        {
            RetainerPlace.Menu => s.MenuShown && !s.InventoryShown && !s.SellListShown,
            RetainerPlace.Inventory => s.InventoryShown && s.InventoryLoaded && !s.SellListShown,
            _ => s.SellListShown && s.SellList == target.Kind,
        };
    }

    /// <summary>One step away from the retainer being talked to, toward the list.</summary>
    private static RetainerStep BackOut(RetainerScreen s) =>
        s.BellTalk ? new(RetainerAction.AdvanceTalk)
        : s.SellListShown ? new(RetainerAction.CloseSellList)
        : s.InventoryShown ? new(RetainerAction.CloseInventory)
        : s.MenuShown ? new(RetainerAction.Quit)
        : new(RetainerAction.Wait);
}

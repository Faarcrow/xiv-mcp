using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// Drives the summoning bell windows (retainer list → greeting → menu → inventory, and back), the same way
/// AutoRetainer does: AtkUnitBase callbacks for the list and menu, a synthetic click to advance the greeting, the retainer agent to
/// close her inventory and to sell items, and the InventoryManager calls behind "Entrust to Retainer" and "Retrieve from Retainer".
/// </summary>
internal static class RetainerUi
{
    private const uint AddonEntrustOrWithdraw = 2378; // "Entrust or withdraw items."
    private const uint AddonQuit = 2383;              // "Quit."
    private const uint AddonItemBuyback = 2397;       // "Item buyback.": shown while the retainer holds items it sold for you

    public static bool RetainerListOpen => GameWindows.Ready("RetainerList");

    /// <summary>The game has the retainer data (names, order) that the retainer list shows. Framework thread.</summary>
    public static unsafe bool RetainerDataReady => RetainerManager.Instance() is var rm && rm != null && rm->IsReady;

    /// <summary>The retainer list is shown and its retainers are known. Framework thread.</summary>
    public static bool RetainerListReady() => RetainerListOpen && RetainerDataReady;

    public static bool InventoryOpen => Array.Exists(Containers.RetainerInventoryWindows, GameWindows.Ready);

    public static bool InventoryOpenFor(string retainer) => InventoryOpen && ActiveRetainerName == retainer;

    /// <summary>
    /// The retainer currently being talked to (by the player or an automation plugin), or null. The game keeps reporting the last
    /// selected retainer as "active" even back at the retainer list, so this counts only while the character is at the bell, the list
    /// is not shown, and that retainer stands there, whichever of her windows is open (menu, gil, ventures, market list, gear), as
    /// AutoRetainer tells the retainer called. Retainer names are unique on a home world (Square Enix's world transfer FAQ renames a
    /// transferred retainer whose name is taken) and bells only work there, so a retainer with that name is the player's.
    /// </summary>
    public static unsafe string? ActiveRetainerName
    {
        get
        {
            if (!AtBell || RetainerListOpen) return null;
            var rm = RetainerManager.Instance();
            var r = rm == null ? null : rm->GetActiveRetainer();
            if (r == null) return null;
            var name = r->NameString;
            foreach (var o in Svc.Objects)
                if (o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Retainer && o.Name.TextValue == name) return name;
            return null;
        }
    }

    public static unsafe bool RetainerInventoryLoaded
    {
        get
        {
            var c = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerPage1);
            return c != null && c->IsLoaded;
        }
    }

    private const uint AddonSellFromBags = 2380;      // "Sell items in your inventory on the market."
    private const uint AddonSellFromRetainer = 2381;  // "Sell items in your retainer's inventory on the market."

    /// <summary>
    /// Windows that sit in front of a retainer's menu or market list, the innermost first: a price being set, the price comparison,
    /// the sale history, the gil window, a venture's windows (the venture search too, which AutoRetainer closes before quitting), an
    /// item's context menu.
    /// </summary>
    private static readonly string[] CoveringWindows =
        ["ContextMenu", "ItemSearchResult", "ItemHistory", "RetainerSell", "RetainerHistory", "Bank", "RetainerTaskResult", "RetainerTaskAsk", "RetainerTaskSupply",
         "RetainerTaskList"];

    /// <summary>
    /// When (UTC ticks) <see cref="GoTo"/> last left the bell's windows open (the list or a retainer); 0 once it went away from the bell
    /// or the player left it. A job closes what its own steps left open (see <see cref="LeftOpenStamp"/>).
    /// </summary>
    private static long leftOpenTicks;

    /// <summary>
    /// Which walk last left the bell open (UTC ticks), 0 when none did or the bell was left since. Unchanged while nothing else
    /// walks there, so whoever recorded it can tell the bell is still as they left it.
    /// </summary>
    public static long LeftOpenStamp => Interlocked.Read(ref leftOpenTicks);

    /// <summary>The player left the bell (seen by <see cref="PluginCompat"/>): what XIV MCP left open there is gone.</summary>
    public static void ForgetLeftOpen() => Interlocked.Exchange(ref leftOpenTicks, 0);

    /// <summary>The player is at a summoning bell: its list, a retainer, or the game's "at the bell" state. Framework thread.</summary>
    public static bool AtBellAtAll => AtBell || RetainerListOpen || ActiveRetainerName is not null;

    /// <summary>The retainer being talked to, for tool results ('retainerOpen'): retainer tools leave it open for the next one.</summary>
    public static Task<string?> OpenRetainer() => Svc.Framework.RunOnFrameworkThread(() => ActiveRetainerName);

    /// <summary>The retainer the player or assistant names (see <see cref="Pick"/>), as the game spells it. Framework thread.</summary>
    internal static string ResolveName(string name) => ResolveSortedIndex(name).Name;

    /// <summary>
    /// The retainer named, among <paramref name="retainers"/>: the exact name, else the one whose name holds it; none or several is
    /// refused, naming them.
    /// </summary>
    internal static T Pick<T>(IReadOnlyCollection<T> retainers, string name, Func<T, string> nameOf)
    {
        try { return NameMatch.Single(retainers, name, nameOf); }
        catch (ArgumentException e)
        {
            throw new ToolException(retainers.Any(r => nameOf(r).Contains(name.Trim(), StringComparison.OrdinalIgnoreCase))
                ? e.Message : $"No retainer named '{name.Trim()}'; yours are {string.Join(", ", retainers.Select(nameOf))}.");
        }
    }

    /// <summary>
    /// Makes sure the player is at a summoning bell: the retainer list or a retainer is open, else the bell within reach is used.
    /// Whatever retainer is open stays open.
    /// </summary>
    public static async Task EnsureBell(PluginCompat compat, Permissions.Caller? caller, CancellationToken ct)
    {
        await Svc.Framework.RunOnFrameworkThread(() => { compat.AcquireBell(); return true; }).ConfigureAwait(false);
        if (await Svc.Framework.RunOnFrameworkThread(() => RetainerListReady() || ActiveRetainerName is not null).ConfigureAwait(false)) return;
        // No bell within reach: go to the nearest one when the player lets XIV MCP move the character, else say so.
        if (CharacterState.Instance is { } broker) await broker.Reach(XivMcp.Ui.CharacterNeed.AtBell, caller, ct).ConfigureAwait(false);
        await GoTo(RetainerTarget.List, compat, caller, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the bell's windows to <paramref name="target"/> from wherever they are (see <see cref="RetainerNavigation"/>): uses the
    /// summoning bell within reach when the list isn't open, closes windows in front of the retainer's menu, dismisses another
    /// retainer, advances the greeting. A retainer that sold items to a vendor for you can buy them back only until it is dismissed,
    /// and the game asks before dismissing it: the player is asked in game first when they are worth more than the limit in /xivmcp
    /// or their value is unknown (see <see cref="Buyback"/>); if they decline, the retainer stays open and this throws.
    /// <paramref name="caller"/> (null: the assistant) is who the player is told asks, and whose answers for the session count.
    /// Returns whether it had anything to do (false: the windows were there already).
    /// </summary>
    public static async Task<bool> GoTo(RetainerTarget target, PluginCompat? compat, Permissions.Caller? caller, CancellationToken ct)
    {
        using var going = XivMcp.Jobs.CallStatus.Push(target switch
        {
            { Place: XivMcp.Ui.RetainerPlace.Away } => "Leaving the summoning bell",
            { Retainer: { } retainer } => $"Calling {retainer}",
            _ => "Opening the retainer list",
        }, XivMcp.Jobs.Activities.Talk);
        // Only calling a retainer holds AutoRetainer back here; leaving or going back to the list needs no hold (and must work while
        // AutoRetainer runs), and using the bell holds it in UseBell.
        if (target.NeedsRetainer)
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                (compat ?? throw new ToolException("No plugin compatibility helper to hold the bell.")).AcquireBell();
                return true;
            }).ConfigureAwait(false);
        // The exact name, once the retainer data is known (away from the bell it arrives with the list).
        var resolved = !target.NeedsRetainer;
        var walk = new Walk();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (screen, step) = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (!resolved && RetainerDataReady)
                {
                    target = target with { Retainer = ResolveName(target.Retainer!) };
                    resolved = true;
                }
                var s = Read(walk);
                return (s, resolved ? RetainerNavigation.Next(s, target) : NextBeforeNames(s));
            }).ConfigureAwait(false);
            if (step.Action == RetainerAction.Done)
            {
                Interlocked.Exchange(ref leftOpenTicks, target.Place == RetainerPlace.Away ? 0 : DateTime.UtcNow.Ticks);
                return walk.LastAction != DateTime.MinValue;
            }
            if (DateTime.UtcNow > deadline)
                throw new ToolException($"Timed out getting to {Describe(target)} at the summoning bell (open: {await Svc.Framework.RunOnFrameworkThread(OpenWindows).ConfigureAwait(false)}). " +
                                        "The windows may need the player's attention.");
            if (walk.Picked is { } picked && screen.Active is { } active && !active.Equals(picked, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"Retainer {active} opened instead of {picked}; stopped.");

            switch (step.Action)
            {
                case RetainerAction.Wait:
                    break;
                case RetainerAction.Stop:
                    throw new ToolException(step.Reason ?? $"Can't get to {Describe(target)} from here.");
                case RetainerAction.CloseChest:
                    // Twice at most, as with the bell: a chest that keeps opening again is left to the player.
                    if (++walk.ChestCloses > 2) throw new ToolException("The company chest keeps opening again; stopped.");
                    await CloseChest(ct).ConfigureAwait(false);
                    walk.Acted();
                    deadline = DateTime.UtcNow.AddSeconds(30);
                    continue;
                case RetainerAction.UseBell:
                    // Twice at most: a list that keeps closing (the player, another plugin) is not reopened forever.
                    if (++walk.BellUses > 2) throw new ToolException("The retainer list keeps closing after the summoning bell opened it; stopped.");
                    await UseBell(compat!, ct).ConfigureAwait(false);
                    walk.Acted();
                    deadline = DateTime.UtcNow.AddSeconds(30);
                    continue;
                case RetainerAction.Quit:
                    if (!walk.DiscardBuyback && await Svc.Framework.RunOnFrameworkThread(() => HasMenuEntry(AddonItemBuyback)).ConfigureAwait(false))
                    {
                        await ApproveDismissal(screen.Active ?? "The retainer", caller, ct).ConfigureAwait(false);
                        walk.DiscardBuyback = true;
                        walk.QuitWithBuyback = true;
                        deadline = DateTime.UtcNow.AddSeconds(30);
                        continue; // the question may have taken minutes: look again before quitting
                    }
                    await Svc.Framework.RunOnFrameworkThread(() =>
                    {
                        if (!SelectMenuEntry(AddonQuit)) throw new ToolException("Could not find \"Quit\" in the retainer menu.");
                        return true;
                    }).ConfigureAwait(false);
                    walk.Acted();
                    break;
                default:
                    await Svc.Framework.RunOnFrameworkThread(() => Act(step, target, walk)).ConfigureAwait(false);
                    walk.Acted();
                    break;
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the company chest (the navigator asks only with a bell within reach): the game has the character "at a bell" there
    /// too, and the bell can't be used while the chest is. FCCH, if it is moving items, is waited for first. Closing it loses nothing.
    /// </summary>
    private static async Task CloseChest(CancellationToken ct)
    {
        await PluginCompat.WaitForFcch(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            unsafe { if (GameWindows.Addon("FreeCompanyChest") is var chest && chest != null) chest->Close(true); }
            return true;
        }).ConfigureAwait(false);
        if (!await GameWindows.WaitFor(() => !GameWindows.Ready("FreeCompanyChest") && !AtBell, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The company chest did not close; close it in game, then use the summoning bell.");
    }

    /// <summary>
    /// Dismisses the retainer being talked to, back to the retainer list (the bell stays open). Does nothing without one: the game's
    /// "at the bell" state alone may be the company chest, which this leaves alone.
    /// </summary>
    public static async Task Close(PluginCompat compat, Permissions.Caller? caller, CancellationToken ct)
    {
        if (await Svc.Framework.RunOnFrameworkThread(() => ActiveRetainerName is not null).ConfigureAwait(false))
            await GoTo(RetainerTarget.List, compat, caller, ct).ConfigureAwait(false);
    }

    private static string Describe(RetainerTarget t) => t.Place switch
    {
        RetainerPlace.Away => "away from the bell",
        RetainerPlace.List => "the retainer list",
        RetainerPlace.Menu => $"{t.Retainer}'s menu",
        RetainerPlace.Inventory => $"{t.Retainer}'s inventory",
        _ => $"{t.Retainer}'s market list",
    };

    /// <summary>Until the retainer data is known (no list yet): get to the list first.</summary>
    private static RetainerStep NextBeforeNames(RetainerScreen s)
    {
        var step = RetainerNavigation.Next(s, RetainerTarget.List);
        return step.Action == RetainerAction.Done ? new RetainerStep(RetainerAction.Wait) : step;
    }

    /// <summary>What one walk to a place remembers between steps.</summary>
    private sealed class Walk
    {
        public DateTime LastAction = DateTime.MinValue;
        public DateTime LastPick = DateTime.MinValue;
        /// <summary>The retainer picked from the list, until it answers.</summary>
        public string? Picked;
        public bool DiscardBuyback;
        public bool QuitWithBuyback;
        public int BellUses;
        public int ChestCloses;
        /// <summary>Since when the game has said "at a bell" with no window (none: MinValue).</summary>
        public DateTime BareSince = DateTime.MinValue;
        public void Acted() => LastAction = DateTime.UtcNow;
    }

    /// <summary>The bell's windows now. Framework thread.</summary>
    private static RetainerScreen Read(Walk walk)
    {
        var active = ActiveRetainerName;
        var atBell = AtBell;
        var sellList = GameWindows.Ready("RetainerSellList");
        var retainerInventory = InventoryOpen;
        var chest = GameWindows.Ready("FreeCompanyChest");
        // Windows in front of the chest are the chest's.
        var nearRetainer = !chest && (atBell || active is not null);
        var listOpen = RetainerListReady();
        var talk = GameWindows.Ready("Talk");
        var now = DateTime.UtcNow;
        if (walk.Picked is not null && active is not null && active.Equals(walk.Picked, StringComparison.OrdinalIgnoreCase)) walk.Picked = null;
        var bare = atBell && !chest && !listOpen && !talk && active is null;
        if (!bare) walk.BareSince = DateTime.MinValue;
        else if (walk.BareSince == DateTime.MinValue) walk.BareSince = now;
        return new RetainerScreen
        {
            AtBell = atBell,
            ChestShown = chest,
            BellInReach = chest && BellWithinReach(),
            BareFor = bare ? now - walk.BareSince : TimeSpan.Zero,
            VisitingWorld = Visiting(),
            HomeWorld = Excel.Name(Svc.PlayerState.HomeWorld),
            ListOpen = listOpen,
            TalkShown = talk,
            MenuShown = GameWindows.Ready("SelectString"),
            Active = active,
            InventoryShown = retainerInventory,
            InventoryLoaded = RetainerInventoryLoaded,
            SellListShown = sellList,
            // The game opens her inventory beside the list for "Sell items in your retainer's inventory", and yours for the other
            // entry (seen in game 2026-12-07), so the window beside it tells which entry opened the list.
            SellList = sellList ? retainerInventory ? SellListKind.Retainer : SellListKind.Bags : null,
            Covering = nearRetainer ? Array.Find(CoveringWindows, GameWindows.Ready) : null,
            YesNoShown = nearRetainer && GameWindows.Ready("SelectYesno"),
            SinceAction = walk.LastAction == DateTime.MinValue ? TimeSpan.MaxValue : now - walk.LastAction,
            SincePick = walk.LastPick == DateTime.MinValue ? TimeSpan.MaxValue : now - walk.LastPick,
        };
    }

    /// <summary>The world the character visits, or null on its home world (or when not known). Framework thread.</summary>
    internal static string? Visiting()
    {
        var ps = Svc.PlayerState;
        if (!ps.IsLoaded || ps.CurrentWorld.RowId == 0 || ps.CurrentWorld.RowId == ps.HomeWorld.RowId) return null;
        return Excel.Name(ps.CurrentWorld) ?? $"world {ps.CurrentWorld.RowId}";
    }

    /// <summary>The nearest summoning bell is close enough to use (as <see cref="UseBell"/> requires). Framework thread.</summary>
    internal static bool BellWithinReach() =>
        Svc.Objects.LocalPlayer is { } self && Game.NearestTargetable(Tools.InteractionTools.IsSummoningBell) is { } bell &&
        System.Numerics.Vector3.Distance(bell.Position, self.Position) < BellReach(bell);

    /// <summary>
    /// How near the game lets the player use this bell (AutoRetainer's numbers): a house's bell 6.5 yalms, an inn's 4.75, a town's 4.6.
    /// From farther the game ignores the bell (seen in game 2026-12-14: 7 yalms away, at the market board beside it, the list never
    /// opened). Framework thread.
    /// </summary>
    private static float BellReach(Dalamud.Game.ClientState.Objects.Types.IGameObject bell) =>
        bell.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.HousingEventObject ? 6.5f
        : Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.TerritoryIntendedUse.RowId
          == XivMcp.Maps.PlayerGuidance.InnUse ? 4.75f
        : 4.6f;

    /// <summary>One step of <see cref="GoTo"/>. Framework thread.</summary>
    private static unsafe bool Act(RetainerStep step, RetainerTarget target, Walk walk)
    {
        switch (step.Action)
        {
            case RetainerAction.PickRetainer:
                var (index, name) = ResolveSortedIndex(target.Retainer!);
                GameWindows.Fire(GameWindows.Addon("RetainerList"), true, 2, (uint)index, null, null);
                walk.Picked = name;
                walk.LastPick = DateTime.UtcNow;
                break;
            case RetainerAction.AdvanceTalk:
                ClickTalk();
                break;
            case RetainerAction.OpenInventory:
                if (!SelectMenuEntry(AddonEntrustOrWithdraw)) throw new ToolException("Could not find \"Entrust or withdraw items\" in the retainer menu.");
                break;
            case RetainerAction.OpenSellList:
                var kind = step.Kind ?? SellListKind.Bags;
                if (!SelectMenuEntry(kind == SellListKind.Bags ? AddonSellFromBags : AddonSellFromRetainer))
                    throw new ToolException($"The retainer menu has no \"{Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(kind == SellListKind.Bags ? AddonSellFromBags : AddonSellFromRetainer).Text.ExtractText()}\" entry.");
                break;
            case RetainerAction.CloseWindow:
                if (GameWindows.Addon(step.Window!) is var w && w != null) w->Close(true);
                break;
            case RetainerAction.CloseInventory:
                CloseInventory();
                break;
            case RetainerAction.CloseSellList:
                if (GameWindows.Addon("RetainerSellList") is var list && list != null) list->Close(true);
                break;
            case RetainerAction.CloseList:
                FireCloseList();
                break;
            case RetainerAction.AnswerYesNo:
                var prompt = GameWindows.YesNoPrompt() ?? "";
                // Only the question quitting a retainer with buyback asks is answered; any other is the player's.
                if (!(walk.QuitWithBuyback && QuitWithBuybackPrompts.Any(p => Ui.PromptTemplate.Matches(prompt, [p]))))
                    throw new ToolException($"A question is open at the summoning bell: \"{prompt}\". It was left for the player to answer.");
                GameWindows.Fire(GameWindows.Addon("SelectYesno"), true, 0);
                break;
        }
        return true;
    }

    /// <summary>
    /// Closes the retainer's inventory as its close button does: through the game's retainer agent, which closes the player's inventory
    /// opened beside it too (AutoRetainer closes it the same way). Closing the retainer's window alone leaves the player's open, and its
    /// close button then does nothing until the inventory key closes it (seen in game 2026-12-14). Framework thread.
    /// </summary>
    public static unsafe void CloseInventory()
    {
        var agent = AgentRetainer.Instance();
        if (agent != null && agent->IsAgentActive()) agent->Hide();
    }

    /// <summary>
    /// Has the retainer called sell a stack to a vendor, as her item context menu's "Have Retainer Sell Items" does: the retainer
    /// agent's handler that the menu entry calls, told the entry by number (5), so no menu text is read (AutoRetainer sells the same
    /// way). The game asks what it asks after the menu entry (whether to sell something untradable). Needs her inventory open.
    /// Framework thread.
    /// </summary>
    public static unsafe void HaveRetainerSell(InventoryType container, int slot)
    {
        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive() || !InventoryOpen) throw new ToolException("The retainer's inventory is not open.");
        agent->HandleCallback((uint)slot, container, 0, 5);
    }

    /// <summary>
    /// Entrusts <paramref name="quantity"/> from a slot of the player's to the retainer called, or retrieves them from hers into the
    /// player's inventory, as "Entrust to Retainer" / "Retrieve from Retainer" do: the game picks where they go (onto a stack of the
    /// same item first). These are the InventoryManager calls those menu entries, the crystal quantity window and the market list's
    /// "Return Items" all end in (read in the client 2026.11.25; ClientStructs names them after the market list). The menu entry
    /// throws their answer away; this returns it. Needs her inventory open. Framework thread.
    /// </summary>
    public static unsafe RetainerMove Move(InventoryType container, int slot, int quantity, bool entrust)
    {
        if (!InventoryOpen) throw new ToolException("The retainer's inventory is not open.");
        var im = InventoryManager.Instance();
        return (RetainerMove)(entrust ? im->MoveFromRetainerMarketToRetainerInventory(container, (ushort)slot, (uint)quantity)
                                      : im->MoveFromRetainerMarketToPlayerInventory(container, (ushort)slot, (uint)quantity));
    }

    /// <summary>Why <see cref="Move"/> was refused, for a result.</summary>
    public static string Why(RetainerMove result) => result switch
    {
        RetainerMove.NoItem => "the slot is empty",
        RetainerMove.NotAllowedNow => "the game doesn't allow item actions right now",
        RetainerMove.NoRoom => "there is no room for it",
        RetainerMove.UniqueThere => "it is unique and one is there already",
        _ => $"the game refused it (code {(int)result})",
    };

    /// <summary>Uses the summoning bell within reach and waits for the retainer list (advancing the dialogues some bells show first).</summary>
    private static async Task UseBell(PluginCompat compat, CancellationToken ct)
    {
        var bell = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            compat.AcquireBell();
            return InteractWithNearestBell();
        }).ConfigureAwait(false);
        var (open, said) = await WaitForList(() =>
        {
            compat.AcquireBell();
            Tools.InteractionTools.Interact(bell);
            return true;
        }, ct).ConfigureAwait(false);
        if (!open)
            throw new ToolException("The summoning bell did not open the retainer list" +
                                    (said.Count > 0 ? $"; the bell said: \"{string.Join(" / ", said)}\"" : "") +
                                    ". Stand within ~3 yalms of the bell and try again.");
    }

    /// <summary>Targets and uses the nearest summoning bell within reach; returns its address. Framework thread.</summary>
    private static nint InteractWithNearestBell()
    {
        var self = Svc.Objects.LocalPlayer ?? throw new ToolException("No character is logged in.");
        var bell = Game.NearestTargetable(Tools.InteractionTools.IsSummoningBell)
                   ?? throw new ToolException("The retainer list is not open and no summoning bell is nearby: navigate_to summoning_bell first.");
        var distance = System.Numerics.Vector3.Distance(bell.Position, self.Position);
        if (distance >= BellReach(bell))
            throw new ToolException($"The retainer list is not open and the nearest summoning bell is {distance:0.#} yalms away: walk within ~3 yalms (navigate_to summoning_bell).");
        Tools.InteractionTools.Interact(bell.Address);
        return bell.Address;
    }

    /// <summary>
    /// Asked only when what XIV MCP sold through this retainer is worth more than the player's limit, or its value is unknown (also
    /// when the player sold things themselves, which XIV MCP knows nothing about). A limit of 0 never asks. Throws when declined.
    /// </summary>
    private static async Task ApproveDismissal(string retainer, Permissions.Caller? caller, CancellationToken ct)
    {
        var check = Buyback.CheckRetainer(retainer);
        if (!check.Ask) return;
        Permissions.ApprovalPrompt Prompt(bool offerSession) => new()
        {
            Title = $"Dismiss {retainer} and lose the buyback?",
            // Without XIV MCP's sales (or with its record lost to a reload) the game's "Item buyback" holds items XIV MCP knows nothing about.
            Context = check.Sales.Count > 0 ? BuybackRule.Summary(check.Sales, $"through {retainer}")
                                            : "XIV MCP doesn't know what its \"Item buyback\" holds: check it in the retainer's menu.",
            Irreversible = true,
            Risk = Permissions.RiskLevel.High,
            OfferSession = offerSession,
            Source = caller?.Name,
            Timeout = BuybackConsentTimeout,
        };
        // Kept (and audited) as close_retainer's question, whichever tool dismisses the retainer.
        if (!await Consent.AskDuringCall("close_retainer", ["dismiss_with_buyback"], caller, Prompt, ct).ConfigureAwait(false))
        {
            var declined = new ToolException($"{retainer} still holds items it sold for you, which can be bought back (\"Item buyback\" in its menu) " +
                                             "only until it is dismissed, and the player did not approve dismissing it in game. The retainer stays open.");
            declined.Data[DismissalDeclinedKey] = true;
            throw declined;
        }
    }

    private static readonly TimeSpan BuybackConsentTimeout = TimeSpan.FromMinutes(2);

    private const string DismissalDeclinedKey = "XivMcp.RetainerUi.DismissalDeclined";

    /// <summary>
    /// Whether <paramref name="e"/> is <see cref="GoTo"/> giving up because the player declined dismissing a retainer that can still
    /// buy back what it sold: trying again would only ask the same question again.
    /// </summary>
    public static bool DismissalDeclined(Exception e) => e.Data.Contains(DismissalDeclinedKey);

    /// <summary>
    /// "Your retainer will be unable to process item buyback requests once recalled. Are you sure you wish to proceed?", from the
    /// retainer's dialogue sheets (ASK_RETURN_WITH_BUYBACK; the bell's copy reads the same).
    /// </summary>
    private static IEnumerable<string> QuitWithBuybackPrompts =>
        new[] { ("custom/000/CmnDefRetainerCall_00010", 215u), ("custom/005/CmnDefRetainerBell_00544", 52u) }
            .Select(r => Svc.Data.GetExcelSheet<Tools.QuestDialogueText>(name: r.Item1)?.GetRowOrDefault(r.Item2)?.Value.ExtractText())
            .OfType<string>().Where(t => t.Length > 0);

    /// <summary>The bell's windows that are open, for error messages. Framework thread.</summary>
    private static string OpenWindows()
    {
        var names = new[] { "RetainerList", "Talk", "SelectString", "SelectYesno", "RetainerSellList" }.Concat(Containers.RetainerInventoryWindows).Concat(CoveringWindows)
            .Where(GameWindows.Ready).ToList();
        return names.Count == 0 ? "none" : string.Join(", ", names);
    }

    /// <summary>
    /// Waits for the retainer list after a summoning bell was used, advancing the dialogue boxes some bells show first (see
    /// <see cref="Ui.BellOpening"/>). <paramref name="interactAgain"/> uses the bell once more (framework thread) when it didn't
    /// answer at all; null when the caller already retried. Returns whether the list opened, and what the dialogues said.
    /// </summary>
    public static async Task<(bool Open, List<string> Said)> WaitForList(Func<bool>? interactAgain, CancellationToken ct)
    {
        var said = new List<string>();
        var start = DateTime.UtcNow;
        var lastInteract = start;
        var lastAction = DateTime.MinValue;
        var interactions = interactAgain is null ? 2 : 1;
        var reacted = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (list, talk, atBell) = await Svc.Framework.RunOnFrameworkThread(() => (RetainerListReady(), GameWindows.Ready("Talk"), AtBell)).ConfigureAwait(false);
            reacted |= talk || atBell;
            var now = DateTime.UtcNow;
            switch (Ui.BellOpening.Next(new Ui.BellState(list, talk, reacted, now - start, now - lastInteract, now - lastAction, interactions)))
            {
                case Ui.BellStep.Done: return (true, said);
                case Ui.BellStep.GiveUp: return (false, said);
                case Ui.BellStep.AdvanceTalk:
                    await Svc.Framework.RunOnFrameworkThread(() =>
                    {
                        if (TalkText() is { } text && (said.Count == 0 || said[^1] != text)) said.Add(text);
                        ClickTalk();
                    }).ConfigureAwait(false);
                    lastAction = now;
                    break;
                case Ui.BellStep.InteractAgain:
                    await Svc.Framework.RunOnFrameworkThread(interactAgain!).ConfigureAwait(false);
                    interactions++;
                    lastInteract = now;
                    break;
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The text of the dialogue box that is shown, or null. Framework thread.</summary>
    private static unsafe string? TalkText() =>
        GameWindows.Ready("Talk") ? GameWindows.AllTexts(GameWindows.Addon("Talk")).OrderByDescending(t => t.Length).FirstOrDefault() : null;

    /// <summary>The game's "occupied at the summoning bell" state (also set at the company chest).</summary>
    public static bool AtBell => Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell];

    private static unsafe void FireCloseList() => GameWindows.Fire(GameWindows.Addon("RetainerList"), false, -1);

    /// <summary>A retainer the player or assistant names (see <see cref="Pick"/>) and its place in the retainer list (the player's display order).</summary>
    private static unsafe (int Index, string Name) ResolveSortedIndex(string name)
    {
        var rm = RetainerManager.Instance();
        if (rm == null || !rm->IsReady) throw new ToolException("Retainer data is not loaded. Open the retainer list at a summoning bell.");
        var all = new List<(int Index, string Name)>();
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId != 0) all.Add(((int)i, r->NameString));
        }
        return Pick(all, name, r => r.Name);
    }

    internal static unsafe bool SelectMenuEntry(uint addonTextRow)
    {
        // The game text contains a placeholder ("Entrust or withdraw items. (Slots filled: )"); compare only the part before it.
        var full = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(addonTextRow).Text.ExtractText();
        var wanted = (full.IndexOf('(') is > 0 and var cut ? full[..cut] : full).Trim();
        var menu = (AddonSelectString*)GameWindows.Addon("SelectString");
        if (menu == null) return false;
        var popup = &menu->PopupMenu.PopupMenu;
        for (var i = 0; i < popup->EntryCount; i++)
        {
            var text = MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue.Trim();
            if (text.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) || wanted.StartsWith(text, StringComparison.OrdinalIgnoreCase) && text.Length > 3)
            {
                GameWindows.Fire((AtkUnitBase*)menu, true, i);
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the open SelectString menu has an entry with this text sheet row's text (icons and placeholders aside).</summary>
    private static bool HasMenuEntry(uint addonTextRow)
    {
        var full = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(addonTextRow).Text.ExtractText();
        var wanted = (full.IndexOf('(') is > 0 and var cut ? full[..cut] : full).Trim();
        return MenuEntries()?.Any(e => e.Contains(wanted, StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>Entries of the currently open SelectString menu, or null if none is open.</summary>
    public static unsafe List<string>? MenuEntries()
    {
        if (!GameWindows.Ready("SelectString")) return null;
        var menu = (AddonSelectString*)GameWindows.Addon("SelectString");
        var popup = &menu->PopupMenu.PopupMenu;
        var list = new List<string>();
        for (var i = 0; i < popup->EntryCount; i++)
            list.Add(MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue.Trim());
        return list;
    }

    /// <summary>Selects an entry of the open SelectString menu by index.</summary>
    public static unsafe void SelectMenuIndex(int index)
    {
        var entries = MenuEntries() ?? throw new ToolException("No menu is open.");
        if (index < 0 || index >= entries.Count) throw new ToolException($"The menu has entries 0-{entries.Count - 1}.");
        GameWindows.Fire(GameWindows.Addon("SelectString"), true, index);
    }

    /// <summary>Advances a "Talk" dialogue box like a click does.</summary>
    public static unsafe void ClickTalk()
    {
        var talk = GameWindows.Addon("Talk");
        if (talk == null) return;
        var evt = new AtkEvent
        {
            Listener = (AtkEventListener*)talk,
            Target = &AtkStage.Instance()->AtkEventTarget,
        };
        evt.State.StateFlags = (AtkEventStateFlags)132;
        var data = new AtkEventData();
        var listener = (AtkEventListener*)talk;
        listener->ReceiveEvent((AtkEventType)3, 0, &evt, &data);
        listener->ReceiveEvent((AtkEventType)9, 0, &evt, &data);
        listener->ReceiveEvent((AtkEventType)4, 0, &evt, &data);
    }
}

/// <summary>
/// What the game's entrust and retrieve calls answer (<see cref="RetainerUi.Move"/>), read in the client 2026.11.25: 0 once the request
/// went to the server, else why not. No room and unique also print the game's own message in the chat.
/// </summary>
internal enum RetainerMove
{
    Sent = 0,
    NoItem = 4,
    /// <summary>Conditions.HasPermission(136) said no: the character's current state doesn't allow item actions.</summary>
    NotAllowedNow = 0xA,
    NoRoom = 0x19,
    UniqueThere = 0x1C,
}

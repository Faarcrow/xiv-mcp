using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Memory;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// Logging into a character through the game's own lobby, without other plugins: log out (if needed), at the title screen open the
/// data center selection, answer the service account choice (accounts with several), pick the data center and world, find the
/// character in the lobby list by content id and confirm, but only after the game's prompt names that character. After a lost
/// connection it logs the same character back in the shorter way the player would: OK, Start, the character. The game closes itself when
/// a login starts without a connection, so nothing is pressed at the title screen before the login server answers.
/// The window callbacks are the ones the lobby uses for mouse clicks (the same values login plugins use).
/// </summary>
internal static class LobbyLogin
{
    public sealed record Target(string Name, ulong ContentId, uint LobbyWorldId, string LobbyWorld, uint DataCenterId, int? ServiceAccount);

    /// <summary>The service account picked during the last login (so captured lists can be tagged with it).</summary>
    public static int? LastServiceAccount { get; private set; }

    private const uint LogoutCommand = 23;

    /// <summary>One login: the lobby's part (<see cref="LoginProgress"/>, asking <paramref name="server"/>) and the logout before it.</summary>
    private sealed class Attempt(LoginProgress lobby, LoginServer server, bool backIn, bool mustLeave)
    {
        public readonly LoginProgress Lobby = lobby;
        public readonly LoginServer Server = server;
        public readonly LoginArrival Arrival = new();

        /// <summary>Logging the character a lost connection threw out back in: nobody is logged out for it.</summary>
        public readonly bool BackIn = backIn;

        /// <summary>Log out first, even if the target is in game.</summary>
        public bool MustLeave = mustLeave;
        public bool LoggingOut;
    }

    /// <summary>When XIV MCP last opened the lobby from the title screen, for a login that goes on where an earlier one stopped.</summary>
    private static DateTime openedAt = DateTime.MinValue;

    /// <summary>
    /// Logs into the target. With relog=true it logs out first even if the target is already in game (to show the lobby list). With
    /// backIn=true the target is the character a lost connection threw out: nobody is logged out, and the time in the login queue doesn't
    /// count toward the timeout.
    /// </summary>
    public static async Task<string> Run(Target target, TimeSpan timeout, Action<string> step, CancellationToken ct, bool relog = false, bool backIn = false)
    {
        // Its logout is XIV MCP's own: no job pauses for it.
        using var deliberate = ConnectionWatch.Deliberately();
        var server = new LoginServer();
        var lobby = await Game.Run(() => new LoginProgress(backIn, ConnectionWatch.LostNow, ours: openedAt > (ConnectionWatch.Last?.At ?? DateTime.MinValue),
                                                           server.AnswersFor)).ConfigureAwait(false);
        var attempt = new Attempt(lobby, server, backIn, relog);
        var looked = DateTime.UtcNow;
        var deadline = looked + timeout;
        var lastAction = DateTime.MinValue;
        string? lastStep = null;
        void Step(string s) { if (s != lastStep) { step(s); lastStep = s; } }

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(250, ct).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            if (backIn && lobby.Confirmed) deadline += now - looked;
            looked = now;
            var throttled = now - lastAction < TimeSpan.FromMilliseconds(1200);
            var result = await Game.Run(() => Tick(target, throttled, attempt)).ConfigureAwait(false);
            switch (result.Kind)
            {
                case TickKind.Done: return result.Text!;
                case TickKind.Acted: lastAction = DateTime.UtcNow; step(result.Text!); lastStep = result.Text; break;
                case TickKind.Waiting: if (result.Text is not null) Step(result.Text); break;
            }
        }
        throw new ToolException($"{target.Name} is not in game after the timeout. Last step: {lastStep ?? "none"}. Check the game window.");
    }

    /// <summary>When the logout prompt was last confirmed, and how long its countdown (outside a sanctuary) may take before confirming again.</summary>
    private static DateTime logoutConfirmedAt = DateTime.MinValue;
    private static readonly TimeSpan LogoutCountdown = TimeSpan.FromSeconds(30);

    /// <summary>Asks the login server the game used last, or else the first one it knows. Framework thread.</summary>
    private static unsafe void Ask(LoginServer server, DateTime now)
    {
        var network = Framework.Instance()->NetworkModuleProxy->NetworkModule;
        var (host, port) = (network->ActiveLobbyHost.ToString(), (int)network->ActiveLobbyPort);
        for (var i = 0; host.Length == 0 && i < network->LobbyHosts.Length; i++)
            (host, port) = (network->LobbyHosts[i].ToString(), (int)network->LobbyPorts[i]);
        server.Ask(host, port, now);
    }

    /// <summary>A lobby window that is shown and takes clicks, or null.</summary>
    private static unsafe AtkUnitBase* Shown(string name) => GameWindows.Ready(name) ? GameWindows.Addon(name) : null;

    /// <summary>The title screen's menu takes clicks: it has faded in and nothing is connecting.</summary>
    private static unsafe bool TakesClicks(AtkUnitBase* title)
    {
        var menu = title->GetNodeById(3);
        return menu != null && menu->Color.A == 0xFF && GameWindows.Addon("TitleConnect") == null;
    }

    /// <summary>Clicks the first visible button of a window (the lobby's error box has only OK).</summary>
    private static unsafe bool PressFirstButton(AtkUnitBase* addon)
    {
        var uld = &addon->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000 || !node->IsVisible()) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button) continue;
            if (Tools.VentureTools.Click(addon, (AtkComponentButton*)component)) return true;
        }
        return false;
    }

    private static string DataCenterName(uint id) =>
        Svc.Data.GetExcelSheet<WorldDCGroupType>().GetRowOrDefault(id)?.Name.ExtractText() is { Length: > 0 } name ? name : $"data center {id}";

    private enum TickKind { Waiting, Acted, Done }

    private readonly record struct TickResult(TickKind Kind, string? Text)
    {
        public static TickResult Wait(string? why = null) => new(TickKind.Waiting, why);
        public static TickResult Did(string what) => new(TickKind.Acted, what);
    }

    private static unsafe TickResult Tick(Target target, bool throttled, Attempt attempt)
    {
        var now = DateTime.UtcNow;
        var lobby = attempt.Lobby;
        if (!lobby.Confirmed) Ask(attempt.Server, now);

        // In game?
        if (Svc.ClientState.IsLoggedIn && Svc.Objects.LocalPlayer is { } player)
        {
            var me = Svc.PlayerState.ContentId;
            var isTarget = me == target.ContentId || (target.ContentId == 0 && player.Name.TextValue.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
            if (!attempt.LoggingOut && !attempt.MustLeave)
                switch (attempt.Arrival.Judge(isTarget ? 1UL : 0UL, 1UL, lobby.Confirmed, now))
                {
                    case LoginArrivalVerdict.Arrived: return new TickResult(TickKind.Done, player.Name.TextValue);
                    case LoginArrivalVerdict.Wait: return TickResult.Wait($"In game as {player.Name.TextValue}; waiting for the game to show {target.Name}…");
                    case LoginArrivalVerdict.LogOut when attempt.BackIn:
                        throw new ToolException($"{player.Name.TextValue} is in game now, not {target.Name}, and is not logged out for this; switch_character changes characters.");
                }
            var logoutPrompt = attempt.LoggingOut ? YesNo() : null;
            if (logoutPrompt != null)
            {
                if (throttled) return TickResult.Wait();
                // Outside a sanctuary the prompt stays open and counts down 20 seconds after OK; confirming again restarts the count.
                if (now - logoutConfirmedAt < LogoutCountdown) return TickResult.Wait("Logging out (20 seconds outside a sanctuary)…");
                // A click, not a callback: outside a sanctuary the callback leaves the prompt open without starting the countdown.
                if (!ClickYes(logoutPrompt)) return TickResult.Wait("Waiting for the logout prompt's OK button…");
                logoutConfirmedAt = now;
                return TickResult.Did("Confirmed logging out.");
            }
            if (attempt.LoggingOut) return TickResult.Wait("Logging out…");
            if (Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas]) return TickResult.Wait();
            attempt.LoggingOut = true;
            Framework.Instance()->GetUIModule()->ExecuteMainCommand(LogoutCommand);
            return TickResult.Did($"Logging out of {player.Name.TextValue}.");
        }
        // Logged out (again, after a login that brought the wrong character): the login starts over from the title screen.
        if (attempt.LoggingOut)
        {
            lobby.StartOver();
            attempt.Arrival.Reset();
        }
        attempt.LoggingOut = false;
        attempt.MustLeave = false;

        var error = Shown("Dialogue"); // lobby errors (server busy, maintenance, ...) and the lost connection
        var question = YesNo();
        var map = GameWindows.Addon("TitleDCWorldMap");
        var choosing = map != null && map->IsVisible;
        var accounts = ServiceAccountMenu();
        var lists = GameWindows.Visible("_CharaSelectListMenu") || GameWindows.Visible("_CharaSelectWorldServer");
        var title = lists ? null : Shown("_TitleMenu");
        // Left alone, the title screen goes on to the opening movie.
        if (title != null) AgentLobby.Instance()->IdleTime = 0;
        var errorText = error == null ? null : ErrorText(error);

        var move = lobby.Next(new LobbyView(errorText, question != null, lists, choosing || accounts is not null, title != null, title != null && TakesClicks(title)), now);
        if (!lobby.Ours) openedAt = DateTime.MinValue;
        if (move.Turn == LobbyTurn.Stop) throw new ToolException(move.Text!);
        if (move.Turn == LobbyTurn.Wait || throttled) return TickResult.Wait(move.Text);
        switch (move.Turn)
        {
            case LobbyTurn.PressOk:
                if (!PressFirstButton(error)) return TickResult.Wait("Waiting for the error's OK button…");
                lobby.PressedOk();
                return TickResult.Did($"Pressed OK on \"{errorText}\"; logging in again.");

            case LobbyTurn.Answer:
            {
                var asked = YesNoText(question);
                if (!asked.Contains(target.Name, StringComparison.OrdinalIgnoreCase))
                    throw new ToolException($"The game asks \"{asked}\", which is not about {target.Name}; not answering it.");
                GameWindows.Fire(question, false, 0);
                lobby.Answered(now);
                return TickResult.Did($"Logging in as {target.Name}.");
            }

            case LobbyTurn.Pick:
                return Pick(target, lobby, now);

            case LobbyTurn.Choose when choosing:
                GameWindows.Fire(map, false, 17, (int)target.DataCenterId);
                lobby.ChoseDataCenter(now);
                map->Close(true);
                return TickResult.Did($"Selected data center {DataCenterName(target.DataCenterId)}.");

            case LobbyTurn.Choose:
                return ChooseAccount(target, accounts!.Value);

            case LobbyTurn.Start:
                if (!Tools.VentureTools.Click(title, title->GetComponentButtonById(4))) return TickResult.Wait("Waiting for the title screen's Start…");
                lobby.PressedStart(now);
                openedAt = now;
                return TickResult.Did("Title screen: pressed Start.");

            case LobbyTurn.OpenMap:
                // This also asks for the service account first, if there are several.
                GameWindows.Fire(title, false, 5);
                lobby.OpenedMap(now);
                openedAt = now;
                return TickResult.Did("Title screen: opening the data center selection.");

            default:
                return TickResult.Wait();
        }
    }

    private static unsafe string ErrorText(AtkUnitBase* dialogue)
    {
        var parts = new List<string>();
        for (var i = 0; i < dialogue->UldManager.NodeListCount; i++)
        {
            var n = dialogue->UldManager.NodeList[i];
            if (n != null && n->Type == NodeType.Text && ((AtkTextNode*)n)->NodeText.ToString().Trim() is { Length: > 0 } t) parts.Add(t);
        }
        return string.Join(" ", parts);
    }

    private static TickResult ChooseAccount(Target target, Menu menu)
    {
        var choice = target.ServiceAccount ?? (menu.Entries == 1 ? 0 : -1);
        if (choice < 0)
            throw new ToolException($"This account has {menu.Entries} service accounts and XIV MCP doesn't know which one {target.Name} is on yet; " +
                                    "switch_character takes the service_account (1 = first).");
        if (choice >= menu.Entries) throw new ToolException($"There is no service account {choice + 1} (there are {menu.Entries}).");
        RetainerUi.SelectMenuIndex(choice);
        LastServiceAccount = choice;
        return TickResult.Did($"Selected service account {choice + 1}.");
    }

    /// <summary>Picks the character in the list, or first the world it is on; at another data center's list it goes back to the title screen.</summary>
    private static unsafe TickResult Pick(Target target, LoginProgress lobby, DateTime now)
    {
        var list = GameWindows.Addon("_CharaSelectListMenu");
        var worlds = GameWindows.Addon("_CharaSelectWorldServer");
        var hasWorldList = worlds != null && worlds->IsVisible;
        // With a world list the character list shows one world; without it, every character of the data center.
        var (world, index, visiting, dataCenters) = Find(target, perWorld: hasWorldList);

        if (hasWorldList && lobby.World == 0)
        {
            var name = Svc.Data.GetExcelSheet<World>().GetRowOrDefault(world)?.Name.ExtractText() ?? target.LobbyWorld;
            var slot = WorldSlot(name);
            if (slot is null) return TickResult.Wait("Waiting for the world list…");
            if (slot < 0)
                return LobbyList.Judge(false, target.DataCenterId, dataCenters) == LobbyListVerdict.OtherDataCenter ? LeaveList(target, lobby, now)
                    : throw new ToolException($"{name} is not in the world list: this account has no character there (on this service account).");
            GameWindows.Fire(worlds, false, 24, 0, slot.Value);
            lobby.PickedWorld(world);
            return TickResult.Did($"Selected {name}.");
        }
        if (list == null || !list->IsVisible) return TickResult.Wait();
        if (hasWorldList && index >= 0 && world != lobby.World)
        {
            // The list came in after the world was picked, and has the character on another one.
            lobby.PickedWorld(0);
            return TickResult.Wait();
        }

        switch (LobbyList.Judge(index >= 0, target.DataCenterId, dataCenters, visiting && !lobby.Returned))
        {
            case LobbyListVerdict.Loading:
                return TickResult.Wait("Waiting for the character list…");
            case LobbyListVerdict.OtherDataCenter:
                return LeaveList(target, lobby, now);
            case LobbyListVerdict.Missing:
                throw new ToolException($"{target.Name} is not in this account's character list on {target.LobbyWorld} " +
                                        (target.ServiceAccount is { } sa ? $"(service account {sa + 1})." : "."));
        }
        // Select once; only retry if no confirmation appeared for a while.
        if (lobby.JustPicked(now)) return TickResult.Wait();
        GameWindows.Fire(list, false, 29, 0, index);
        lobby.PickedCharacter(now);
        return TickResult.Did($"Selected {target.Name}.");
    }

    /// <summary>The lobby opened at another data center's list: back to the title screen, whose data center selection picks the right one.</summary>
    private static unsafe TickResult LeaveList(Target target, LoginProgress lobby, DateTime now)
    {
        if (lobby.Returned) throw new ToolException($"The lobby still shows another data center's characters; {target.Name} is on {DataCenterName(target.DataCenterId)}.");
        var back = Shown("_CharaSelectReturn");
        if (back == null) return TickResult.Wait();
        GameWindows.Fire(back, false, 0);
        lobby.ReturnedToTitle(now);
        return TickResult.Did($"The lobby shows another data center; returning to the title screen to choose {DataCenterName(target.DataCenterId)}.");
    }

    /// <summary>
    /// The world the target is listed on, its position in the list shown there (-1 if it isn't in it), whether it is listed as visiting
    /// another data center, and the data centers of the listed characters' current worlds (empty while the list loads). A character seen
    /// before is told by its id and is on the world the lobby says: what XIV MCP remembers can be from before a world visit. Another is
    /// looked for by name on the world it was asked for.
    /// </summary>
    private static unsafe (uint World, int Index, bool Visiting, List<uint> DataCenters) Find(Target target, bool perWorld)
    {
        var worlds = Svc.Data.GetExcelSheet<World>();
        var listed = new List<(ulong Id, string Name, uint World, byte Index, bool Visiting)>();
        foreach (var ptr in AgentLobby.Instance()->LobbyData.CharaSelectEntries)
            if (ptr.Value != null && ptr.Value->ContentId != 0)
                listed.Add((ptr.Value->ContentId, ptr.Value->NameString, ptr.Value->CurrentWorldId, ptr.Value->Index,
                            ptr.Value->LoginFlags.HasFlag(CharaSelectCharacterEntryLoginFlags.DCTraveling)));
        var world = target.ContentId != 0 && listed.FirstOrDefault(e => e.Id == target.ContentId) is { Id: not 0 } mine ? mine.World : target.LobbyWorldId;
        var shown = listed.Where(e => !perWorld || e.World == world).OrderBy(e => e.Index).ToList();
        var index = shown.FindIndex(e => (target.ContentId != 0 && e.Id == target.ContentId) || e.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
        return (world, index, index >= 0 && shown[index].Visiting, listed.Select(e => worlds.GetRowOrDefault(e.World) is { } w ? Worlds.DataCenterId(w) : 0).ToList());
    }

    /// <summary>Position of a world in the lobby's world list (string array 1): null while it loads, -1 if missing.</summary>
    private static unsafe int? WorldSlot(string world)
    {
        var strings = Framework.Instance()->UIModule->GetRaptureAtkModule()->AtkModule.AtkArrayDataHolder.StringArrays[1];
        if (strings == null) return null;
        var any = false;
        for (var i = 0; i < 16; i++)
        {
            var p = strings->StringArray[i];
            if (p.Value == null) continue;
            var s = MemoryHelper.ReadStringNullTerminated((nint)p.Value).Trim();
            if (s.Length == 0) continue;
            any = true;
            if (s.Equals(world, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return any ? -1 : null;
    }

    private readonly record struct Menu(int Entries);

    /// <summary>The "Select a service account." menu (recognised by its prompt, Lobby sheet row 11), or null.</summary>
    private static unsafe Menu? ServiceAccountMenu()
    {
        var menu = (AddonSelectString*)GameWindows.Addon("SelectString");
        if (menu == null || !GameWindows.Ready("SelectString") || menu->AtkUnitBase.UldManager.NodeListCount < 4) return null;
        var node = menu->AtkUnitBase.UldManager.NodeList[3];
        if (node == null || node->Type != NodeType.Text) return null;
        var prompt = Dalamud.Game.Text.SeStringHandling.SeString.Parse(((AtkTextNode*)node)->NodeText).TextValue.Trim();
        var expected = Svc.Data.GetExcelSheet<Lobby>().GetRowOrDefault(11)?.Text.ExtractText().Trim();
        return expected is not null && prompt == expected ? new Menu(menu->PopupMenu.PopupMenu.EntryCount) : null;
    }

    private static unsafe AtkUnitBase* YesNo()
    {
        var a = GameWindows.Addon("SelectYesno");
        return a != null && a->IsVisible && a->IsReady ? a : null;
    }

    /// <summary>Clicks a SelectYesno's Yes/OK button the way the mouse does (through the button's own click event).</summary>
    private static unsafe bool ClickYes(AtkUnitBase* addon)
    {
        var button = ((AddonSelectYesno*)addon)->YesButton;
        if (button == null || !button->IsEnabled || button->AtkComponentBase.OwnerNode == null) return false;
        var evt = button->AtkComponentBase.OwnerNode->AtkResNode.AtkEventManager.Event;
        if (evt == null) return false;
        var data = stackalloc AtkEventData[1];
        data[0] = default;
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, data);
        return true;
    }

    private static unsafe string YesNoText(AtkUnitBase* addon)
    {
        var yesno = (AddonSelectYesno*)addon;
        return yesno->PromptText == null ? "" : Dalamud.Game.Text.SeStringHandling.SeString.Parse(yesno->PromptText->NodeText).TextValue;
    }
}

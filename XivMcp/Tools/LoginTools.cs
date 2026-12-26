using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Logging into other characters of the account — on any world and data center, with several service accounts — through the game's
/// own lobby (built in, no other plugin needed), and visiting other worlds (with Lifestream, or by asking the player and waiting).
/// </summary>
internal static class LoginTools
{
    public const string Lifestream = "Lifestream";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static IEnumerable<McpTool> Create(Configuration config, CharacterRoster roster, Func<JobManager> jobs, Func<string?> client)
    {
        void RequireEnabled()
        {
            if (!config.AllowGameNavigation)
                throw new ToolException("Logging in is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "list_characters",
            Description = "Lists the characters (alts) XIV MCP has seen: name, home and current world, data center, service account.\n" +
                          "From the lobby's character list and the character in game, and whether each is on the account in use now. A data " +
                          "center's list is learned when first shown (switch_character or refresh_character_list show it).",
            Handler = (_, _) => Game.Run<object?>(() =>
            {
                var current = Svc.ClientState.IsLoggedIn ? Svc.PlayerState.ContentId : 0;
                var account = roster.CurrentAccount;
                return new
                {
                    loggedIn = current == 0 ? null : new { name = Svc.Objects.LocalPlayer?.Name.TextValue, world = Excel.Name(Svc.PlayerState.CurrentWorld) },
                    characters = roster.All().Select(c => new
                    {
                        name = c.Name,
                        homeWorld = c.HomeWorld,
                        currentWorld = c.CurrentWorld,
                        visiting = c.HomeWorldId != c.CurrentWorldId ? true : (bool?)null,
                        dataCenter = c.DataCenter,
                        serviceAccount = c.ServiceAccount >= 0 ? c.ServiceAccount + 1 : (int?)null,
                        account = c.AccountKey is null || account is null ? "unknown" : c.AccountKey == account ? "this account" : "other account",
                        loggedIn = c.ContentId == current ? true : (bool?)null,
                        seen = c.SeenUtc,
                    }).ToList(),
                };
            }),
        };

        yield return new McpTool
        {
            Name = "switch_character",
            Description = "Logs out and into another character (alt) of the account, on any world, data center or service account.\n" +
                          "Waits until it is in game. It goes through the game's own lobby (title screen, service account, data center, world, " +
                          "character) and only confirms when the game's prompt names the right character. Characters XIV MCP hasn't seen in a " +
                          "character list yet need their home 'world' (and 'service_account' if there are several). Refused in duties, combat, " +
                          "and while crafting, gathering or multi-character retainer automation runs. Requires 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Character name (from list_characters)." },
                    "world": { "type": "string", "description": "Home world — to tell same-named characters apart, or for a character not seen yet." },
                    "service_account": { "type": "integer", "description": "Service account (1 = first) for a character not seen yet, if the account has several." },
                    "timeout_seconds": { "type": "integer", "description": "How long to wait for the character to be in game (default 300; login queues can take longer)." }
                  },
                  "required": ["name"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var name = args.String("name") ?? throw new ToolException("'name' is required.");
                var serviceAccount = args.Node("service_account") is null ? (int?)null : args.Int("service_account", 1, 1, 9) - 1;
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A character switch is already running.");
                var steps = new List<string>();
                try
                {
                    var target = await Game.Run(() => Resolve(name, args.String("world"), serviceAccount, roster)).ConfigureAwait(false);
                    if (target is null) return new { loggedIn = name, note = "Already logged in on this character." };
                    await Game.Run(() => { EnsureSafeToLogOut(); return true; }).ConfigureAwait(false);
                    var who = await LobbyLogin.Run(target, TimeSpan.FromSeconds(args.Int("timeout_seconds", 300, 60, 1800)),
                                                   s => { steps.Add(s); XivMcp.Jobs.CallStatus.Set(s.TrimEnd('.'), activity: XivMcp.Jobs.Activities.Teleport); }, ct).ConfigureAwait(false);
                    // In game is not yet in the world: the zone still loads, and the next tool would find the character between areas.
                    await NavigationTools.WaitUntilSettled(ct).ConfigureAwait(false);
                    steps.Add("In the world.");
                    return new { loggedIn = who, world = await Game.Run(() => Excel.Name(Svc.PlayerState.CurrentWorld)).ConfigureAwait(false), steps };
                }
                catch (ToolException ex)
                {
                    throw new ToolException($"{ex.Message} Steps: {(steps.Count == 0 ? "none" : string.Join(" → ", steps))}");
                }
                finally
                {
                    Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "log_back_in",
            Description = "Logs the character back in after the connection to the game server was lost (error 90002).\n" +
                          "It takes the character that was in game; no name needed. It presses nothing until the login server has answered for " +
                          "30 seconds (the game closes itself when a login starts without a connection), then goes through the title screen and " +
                          "confirms only when the game's prompt names that character. A refused login is tried again after 1, 2, 5, then every 10 " +
                          "minutes, a login queue is waited out (3 hours at most), and a login the player began is left to them. Jobs the lost connection paused go " +
                          "on by themselves afterwards. Refused when the player logged out themselves (switch_character logs in by name) or " +
                          "AutoRetainer's multi mode is on; it never logs anybody out. Starts a job. Watch it with wait_for_job. Requires " +
                          "'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "timeout_minutes": { "type": "integer", "minimum": 1, "maximum": 720, "description": "How long to keep trying (default 30); time in the login queue doesn't count." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var minutes = args.Int("timeout_minutes", 30, 1, 720);
                var (target, inGame) = await Game.Run(() => LostCharacter(roster)).ConfigureAwait(false);
                if (target is null) return new { loggedIn = inGame, note = "Already in game." };
                if (!args.InJob)
                {
                    var job = jobs().LogBackIn(target.Name, new JsonObject { ["timeout_minutes"] = minutes }, client());
                    return new { started = JobManager.Describe(job), next = $"wait_for_job id={job.Id}" };
                }

                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A character switch or world travel is already running.");
                var steps = new List<string>();
                try
                {
                    var who = await LobbyLogin.Run(target, TimeSpan.FromMinutes(minutes),
                                                   s => { steps.Add(s); XivMcp.Jobs.CallStatus.Set(s.TrimEnd('.', '…'), activity: XivMcp.Jobs.Activities.Teleport); }, ct,
                                                   backIn: true).ConfigureAwait(false);
                    await NavigationTools.WaitUntilSettled(ct).ConfigureAwait(false);
                    return new { loggedIn = who, world = await Game.Run(() => Excel.Name(Svc.PlayerState.CurrentWorld)).ConfigureAwait(false), steps };
                }
                catch (ToolException ex)
                {
                    throw new ToolException($"{ex.Message} Steps: {(steps.Count == 0 ? "none" : string.Join(" → ", steps.TakeLast(12)))}");
                }
                finally
                {
                    Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "refresh_character_list",
            Description = "Logs out and straight back in to read the account's character list for this data center.\n" +
                          "XIV MCP learns every character there and its service account. Same safety checks as switch_character. Requires " +
                          "'Game & navigation' in /xivmcp.",
            ReadOnly = false,
            Handler = async (_, ct) =>
            {
                RequireEnabled();
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A character switch is already running.");
                var steps = new List<string>();
                try
                {
                    var target = await Game.RunLoggedIn(() =>
                    {
                        EnsureSafeToLogOut();
                        var me = Svc.PlayerState.ContentId;
                        var known = roster.All().FirstOrDefault(c => c.ContentId == me);
                        var world = Svc.PlayerState.CurrentWorld.Value;
                        return new LobbyLogin.Target(Svc.Objects.LocalPlayer!.Name.TextValue, me, world.RowId, world.Name.ExtractText(), XivMcp.Util.Worlds.DataCenterId(world),
                                                     known is { ServiceAccount: >= 0 } k ? k.ServiceAccount : null);
                    }).ConfigureAwait(false);
                    var who = await LobbyLogin.Run(target, TimeSpan.FromMinutes(5), s => { steps.Add(s); XivMcp.Jobs.CallStatus.Set(s.TrimEnd('.'), activity: XivMcp.Jobs.Activities.Teleport); }, ct,
                                                   relog: true).ConfigureAwait(false);
                    await NavigationTools.WaitUntilSettled(ct).ConfigureAwait(false); // also gives the roster time to record the list
                    var account = roster.CurrentAccount;
                    return new
                    {
                        loggedIn = who,
                        charactersOnThisAccount = roster.All().Where(c => c.AccountKey == account)
                            .Select(c => new { name = c.Name, homeWorld = c.HomeWorld, currentWorld = c.CurrentWorld, dataCenter = c.DataCenter,
                                               serviceAccount = c.ServiceAccount >= 0 ? c.ServiceAccount + 1 : (int?)null }).ToList(),
                        steps,
                    };
                }
                catch (ToolException ex)
                {
                    throw new ToolException($"{ex.Message} Steps: {(steps.Count == 0 ? "none" : string.Join(" → ", steps))}");
                }
                finally
                {
                    Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "visit_world",
            Description = "Travels the character to another world (World Visit or Data Center Travel) and waits until it has arrived.\n" +
                          "World Visit reaches every world of the region (its other data centers too, since patch 7.58), Data Center Travel " +
                          "another region. MappingTheRealm travels within the region, Lifestream to another region; without the plugin for the " +
                          "trip XIV MCP asks the player to travel and waits for them, so tell the player. Requires 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "world": { "type": "string", "description": "Destination world name; your home world returns you home." },
                    "timeout_seconds": { "type": "integer", "description": "How long to wait (default 600; data center travel can queue)." }
                  },
                  "required": ["world"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var worldName = args.String("world") ?? throw new ToolException("'world' is required.");
                var arrival = await TravelToWorld(worldName, TimeSpan.FromSeconds(args.Int("timeout_seconds", 600, 30, 1800)), ct).ConfigureAwait(false);
                return arrival.TravelledBy == "player"
                    ? new { arrived = arrival.World, dataCenter = arrival.DataCenter, travelledBy = arrival.TravelledBy }
                    : (object)new { arrived = arrival.World, dataCenter = arrival.DataCenter, travelledBy = arrival.TravelledBy, attempts = arrival.Attempts };
            },
        };
    }

    /// <summary>Where a world visit ended: the world, its data center, who travelled ("plugin" or "player") and how often the plugin was asked.</summary>
    internal sealed record WorldArrival(string World, string DataCenter, string TravelledBy, int Attempts);

    /// <summary>
    /// Takes the current character to a world and waits until it is there: a world of the region by World Visit with MappingTheRealm,
    /// another region's by Data Center Travel with Lifestream (asked again when it gives up without travelling); without the plugin
    /// for the trip, the player is asked. Throws when already there, when it isn't safe to leave, or when the world isn't reached in
    /// time. Shares the gate with character switches.
    /// </summary>
    internal static async Task<WorldArrival> TravelToWorld(string worldName, TimeSpan timeout, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A character switch or world travel is already running.");
        // Data center travel logs out and in again: XIV MCP's own, no job pauses for it.
        using var deliberate = ConnectionWatch.Deliberately();
        var by = WorldTravel.Player;
        try
        {
            var target = await Game.RunLoggedIn(() =>
            {
                var world = PublicWorld(worldName);
                if (Svc.PlayerState.CurrentWorld.RowId == world.RowId) throw new ToolException($"Already on {world.Name.ExtractText()}.");
                EnsureSafeToLogOut();
                var current = Svc.Data.GetExcelSheet<World>().GetRowOrDefault(Svc.PlayerState.CurrentWorld.RowId);
                var sameRegion = current is { } cr && XivMcp.Util.Worlds.RegionId(cr) == XivMcp.Util.Worlds.RegionId(world);
                by = sameRegion ? MappingTheRealmBridge.Available ? WorldTravel.MappingTheRealm : WorldTravel.Player
                    : PluginCompat.IsLoaded(Lifestream) ? WorldTravel.Lifestream : WorldTravel.Player;
                if (by == WorldTravel.Lifestream) Svc.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(world.Name.ExtractText());
                return (world.RowId, Name: world.Name.ExtractText(), Dc: XivMcp.Util.Worlds.DataCenterName(world),
                        SameDc: current is { } cw && XivMcp.Util.Worlds.DataCenterId(cw) == XivMcp.Util.Worlds.DataCenterId(world), SameRegion: sameRegion);
            }).ConfigureAwait(false);
            if (by == WorldTravel.Player)
                XivMcp.Util.PlayerGuide.Ask(XivMcp.Maps.PlayerGuidance.VisitWorld(target.Name, target.Dc, target.SameDc, target.SameRegion),
                                            $"Waiting for you to visit {target.Name}");
            using var visiting = by == WorldTravel.Player ? null : XivMcp.Jobs.CallStatus.Push($"Travelling to {target.Name}", XivMcp.Jobs.Activities.Teleport);

            if (by == WorldTravel.MappingTheRealm)
            {
                // No route starts with a shop or menu open.
                if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false)) await Recovery.Run(ct).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(timeout);
                try { await MappingTheRealmBridge.VisitWorld(target.RowId, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new ToolException(deadline.IsCancellationRequested
                        ? $"Not on {target.Name} after the timeout; the game may still be completing the World Visit."
                        : $"The World Visit to {target.Name} was stopped.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ToolException)
                {
                    // It leaves the aetheryte's menu open (a world closed to visitors), which holds the character.
                    if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false)) await Recovery.Run(ct).ConfigureAwait(false);
                    throw new ToolException($"MappingTheRealm could not visit {target.Name}: {MappingTheRealmBridge.Reason(ex)}");
                }
                if (!await GameWindows.WaitFor(() => Svc.ClientState.IsLoggedIn && Svc.Objects.LocalPlayer is not null && Svc.PlayerState.CurrentWorld.RowId == target.RowId &&
                                                      !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51],
                                               TimeSpan.FromSeconds(30), ct).ConfigureAwait(false))
                    throw new ToolException($"MappingTheRealm finished, but the character is not on {target.Name}.");
                return new WorldArrival(target.Name, target.Dc, "plugin", 1);
            }

            var deadlineAt = DateTime.UtcNow + timeout;
            var sentAt = DateTime.UtcNow;
            var attempts = 1;
            while (DateTime.UtcNow < deadlineAt)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                var state = await Game.Run(() => new XivMcp.Maps.WorldVisitState(
                    Svc.ClientState.IsLoggedIn && Svc.Objects.LocalPlayer is not null,
                    Svc.PlayerState.CurrentWorld.RowId == target.RowId,
                    LifestreamBusy(),
                    Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51],
                    DateTime.UtcNow - sentAt, attempts)).ConfigureAwait(false);
                if (by == WorldTravel.Player)
                {
                    if (state.LoggedIn && state.OnTarget) return new WorldArrival(target.Name, target.Dc, "player", 0);
                    continue;
                }
                switch (XivMcp.Maps.WorldVisit.Next(state))
                {
                    case XivMcp.Maps.WorldVisitAction.Arrived:
                        return new WorldArrival(target.Name, target.Dc, "plugin", attempts);
                    case XivMcp.Maps.WorldVisitAction.GiveUp:
                        throw new ToolException($"The travel plugin stopped {attempts} times without reaching {target.Name}.");
                    case XivMcp.Maps.WorldVisitAction.Retry:
                        // It gave up without travelling (e.g. with the aetheryte's menu left open): free the character and send it again.
                        await Recovery.Run(ct).ConfigureAwait(false);
                        await Game.Run(() => { Svc.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(target.Name); return true; }).ConfigureAwait(false);
                        sentAt = DateTime.UtcNow;
                        attempts++;
                        break;
                }
            }
            throw new ToolException(by == WorldTravel.Lifestream
                ? $"Not on {target.Name} after the timeout; the travel plugin may still be travelling or queued."
                : $"Not on {target.Name} after the timeout. Ask the player whether they are still travelling, then try again.");
        }
        finally
        {
            if (by == WorldTravel.Player) XivMcp.Util.PlayerGuide.Done();
            Gate.Release();
        }
    }

    /// <summary>Who takes the character to another world.</summary>
    private enum WorldTravel { Player, MappingTheRealm, Lifestream }

    // ------------------------------------------------------------------ planning

    /// <summary>The login target for a character, or null if it is the one in game. Framework thread.</summary>
    private static LobbyLogin.Target? Resolve(string name, string? world, int? serviceAccount, CharacterRoster roster)
    {
        var known = roster.All().Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (world is not null)
            known = known.Where(c => c.HomeWorld.Equals(world, StringComparison.OrdinalIgnoreCase) || c.CurrentWorld.Equals(world, StringComparison.OrdinalIgnoreCase)).ToList();
        if (known.Count > 1) throw new ToolException($"'{name}' exists on several worlds ({string.Join(", ", known.Select(k => k.HomeWorld))}); give 'world'.");

        var current = Svc.ClientState.IsLoggedIn ? Svc.PlayerState.ContentId : 0;
        var account = roster.CurrentAccount;
        if (known.FirstOrDefault() is { } c)
        {
            if (c.ContentId == current) return null;
            // Only characters of the account in use can be reached from the lobby; another account needs the launcher.
            if (account is not null && c.AccountKey is not null && c.AccountKey != account)
                throw new ToolException($"{c.Name} ({c.HomeWorld}) was seen on a different account than the one in use; switching accounts needs " +
                                        "logging out to the launcher and signing in with that account.");
            var w = Svc.Data.GetExcelSheet<World>().GetRow(c.CurrentWorldId);
            return new LobbyLogin.Target(c.Name, c.ContentId, w.RowId, w.Name.ExtractText(), XivMcp.Util.Worlds.DataCenterId(w),
                                         serviceAccount ?? (c.ServiceAccount >= 0 ? c.ServiceAccount : null));
        }

        // Not seen yet: it is looked up in the lobby list of its home world (fails cleanly if it isn't on this account).
        if (world is null)
            throw new ToolException($"XIV MCP hasn't seen '{name}' in a character list yet; give its home 'world' " +
                                    "(and 'service_account' if your account has several).");
        var home = PublicWorld(world);
        return new LobbyLogin.Target(name, 0, home.RowId, home.Name.ExtractText(), XivMcp.Util.Worlds.DataCenterId(home), serviceAccount);
    }

    /// <summary>
    /// The character a lost connection threw out, to log back in; or, with somebody in game, no target and their name. Throws when there is
    /// nobody to bring back. Framework thread.
    /// </summary>
    private static (LobbyLogin.Target? Target, string? InGame) LostCharacter(CharacterRoster roster)
    {
        if (Svc.ClientState.IsLoggedIn) return (null, Svc.Objects.LocalPlayer?.Name.TextValue ?? Svc.PlayerState.CharacterName);
        if (ConnectionWatch.Last is not { ContentId: not 0 } lost)
            throw new ToolException("XIV MCP doesn't know who was in game: it was loaded after the connection was lost. switch_character logs into a " +
                                    "character by name (list_characters has them).");
        if (!XivMcp.Jobs.ConnectionLoss.Lost(lost.Code))
            throw new ToolException($"The connection wasn't lost: {lost.Character ?? "the character"} was logged out on purpose. Ask the player before logging " +
                                    "in again; switch_character does it.");
        if (PluginCompat.Ipc<bool>("AutoRetainer.GetMultiModeEnabled") == true)
            throw new ToolException("AutoRetainer multi mode is on and logs in by itself.");
        var known = roster.All().FirstOrDefault(c => c.ContentId == lost.ContentId);
        var name = lost.Character ?? known?.Name ?? throw new ToolException("XIV MCP doesn't know the name of the character that was in game; switch_character logs in by name.");
        var world = Svc.Data.GetExcelSheet<World>().GetRow(lost.World != 0 ? lost.World : known?.CurrentWorldId ?? 0);
        return (new LobbyLogin.Target(name, lost.ContentId, world.RowId, world.Name.ExtractText(), XivMcp.Util.Worlds.DataCenterId(world),
                                      known is { ServiceAccount: >= 0 } k ? k.ServiceAccount : null), null);
    }

    private static World PublicWorld(string name)
    {
        var world = Svc.Data.GetExcelSheet<World>().FirstOrDefault(w => w.IsPublic && w.Name.ExtractText().Equals(name, StringComparison.OrdinalIgnoreCase));
        return world.RowId != 0 ? world : throw new ToolException($"'{name}' is not a public world.");
    }

    private static void EnsureSafeToLogOut()
    {
        if (!Svc.ClientState.IsLoggedIn) return;
        if (Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95])
            throw new ToolException("Can't log out while in a duty.");
        if (Svc.Condition[ConditionFlag.InCombat]) throw new ToolException("Can't log out in combat.");
        if (Svc.Condition[ConditionFlag.Crafting] || Svc.Condition[ConditionFlag.Gathering]) throw new ToolException("Can't log out while crafting or gathering.");
        if (PluginCompat.Ipc<bool>("AutoRetainer.GetMultiModeEnabled") == true)
            throw new ToolException("AutoRetainer multi mode is enabled and switches characters itself; disable it first.");
        if (GatherChillBridge.Busy) throw new ToolException("Gather & Chill is gathering; stop it first.");
        if (PluginCompat.IsLoaded("Artisan") && (PluginCompat.Ipc<bool>("Artisan.IsBusy") == true || PluginCompat.Ipc<bool>("Artisan.IsListRunning") == true))
            throw new ToolException("Artisan is crafting; stop it first.");
        InventoryActionTools.EnsureNotBusy();
    }

    private static bool LifestreamBusy()
    {
        try { return PluginCompat.IsLoaded(Lifestream) && Svc.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc(); }
        catch { return false; }
    }
}

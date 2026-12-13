using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.OceanFishing;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Ocean fishing: the voyage schedule (the game's IKDRouteTable), boarding at Dryskthota in Limsa Lominsa, the state of a voyage, and
/// a job that has WahTools fish voyages until a target (WahTools takes the boat, fishes each stop and leaves; XIV MCP counts).
/// </summary>
internal static class OceanFishingTools
{
    private const uint Dryskthota = 1005421;
    private const uint UnlockQuest = 69379, RubyQuest = 68089;
    private const uint BoatUse = 46; // TerritoryIntendedUse of the boats
    private const string EntranceSheet = "custom/006/CtsIkdEntrance_00663";

    /// <summary>Dryskthota's "Register to board." (its line keys stay put across patches; row numbers may not).</summary>
    private const string RegisterLine = "_Q1_000_000";

    public static IEnumerable<McpTool> Create(Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "get_ocean_fishing_schedule",
            Description = "Shows the next ocean fishing voyages from Limsa Lominsa: boarding times, routes and each stop's time of day.\n" +
                          "Boarding opens every even UTC hour for 15 minutes; it says whether it is open now. Routes: Indigo, and Ruby once " +
                          "unlocked, each with three stops.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "count": { "type": "integer", "minimum": 1, "maximum": 24, "description": "How many voyages (default 4)." },
                    "route": { "type": "string", "enum": ["indigo", "ruby", "both"], "description": "Which route (default: both once the Ruby route is unlocked)." }
                  }
                }
                """,
            ReadOnly = true,
            Handler = (args, ct) => Game.Run(() => Schedule(args.Int("count", 4, 1, 24), args.String("route"))),
        };

        yield return new McpTool
        {
            Name = "get_ocean_fishing_status",
            Description = "Shows the ocean fishing voyage you're on: route, stop, time left, spectral current, missions, fish and points.\n" +
                          "The stop (1-3) with its time of day and seconds left, mission progress, the fish caught with their points, and the " +
                          "results once the voyage is over. Not on a boat: whether boarding is open and when the next voyage leaves.",
            InputSchema = """{ "type": "object", "properties": {} }""",
            ReadOnly = true,
            Handler = (_, ct) => Game.Run(Status),
        };

        yield return new McpTool
        {
            Name = "board_ocean_fishing",
            Description = "Boards the ocean fishing boat boarding now at Limsa Lominsa's ferry docks; the fishing is left to the player.\n" +
                          "Boarding opens every even UTC hour for 15 minutes. It travels to Dryskthota, registers, picks the route (Ruby only " +
                          "once unlocked), confirms and accepts the duty, and returns once on the boat. Needs ocean fishing unlocked. " +
                          "Requires 'Fishing and hunting' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "route": { "type": "string", "enum": ["indigo", "ruby"], "description": "Which route (default indigo)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var steps = new List<string>();
                var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
                await Board(Route(args), steps, ct, workarounds).ConfigureAwait(false);
                return new { boarded = true, steps, workarounds = MappingTheRealmBridge.Used(workarounds) };
            },
        };

        const string TargetProperties = """
                    "voyages": { "type": "integer", "minimum": 1, "maximum": 50, "description": "Stop after this many voyages." },
                    "points": { "type": "integer", "minimum": 1, "description": "Stop once the voyages scored this many points in total." },
                    "fish": { "type": "string", "description": "Stop once this fish (name or item id) was caught 'fish_count' times." },
                    "fish_count": { "type": "integer", "minimum": 1, "maximum": 99, "description": "Default 1." },
                    "max_voyages": { "type": "integer", "minimum": 1, "maximum": 50, "description": "Stop after this many voyages at the latest (for a fish or points target)." },
                    "route": { "type": "string", "enum": ["indigo", "ruby"], "description": "Which route (default indigo)." }
            """;

        yield return new McpTool
        {
            Name = "go_ocean_fishing",
            Description = "Goes ocean fishing in a background job: WahTools fishes voyages until a number of voyages, points or a fish.\n" +
                          "Without a target, one voyage; 'max_voyages' caps a fish or points target. WahTools switches to Fisher, restocks " +
                          "ocean baits, waits for each boarding window (every 2 hours), boards, fishes every stop and leaves the boat; XIV " +
                          "MCP counts the voyages, points and fish. Watch it with wait_for_job; as a job step it adds its steps after itself. Requires 'Fishing and hunting' in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    {{TargetProperties}}
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var voyageArgs = new JsonObject();
                foreach (var key in new[] { "voyages", "points", "fish", "fish_count", "max_voyages", "route" })
                    if (args.Node(key) is { } v) voyageArgs[key] = v.DeepClone();
                var target = Target(args);
                var launch = jobs().StartOrInsert("go_ocean_fishing", $"Ocean fishing: {Describe(target)}",
                    [new() { Id = "voyages", Tool = "fish_ocean_voyages", Args = voyageArgs, Note = $"WahTools fishes ocean voyages until {Describe(target)}" }], client());
                return new { started = launch.Started, added = launch.AddedText, next = await Game.Run(() => NextVoyage()).ConfigureAwait(false) };
            },
        };

        yield return new McpTool
        {
            Name = "fish_ocean_voyages",
            Description = "Has WahTools fish ocean voyages one after another until a target, as go_ocean_fishing's job step.\n" +
                          "It can take many hours: WahTools waits for each boarding window, boards, fishes and leaves the boat; XIV MCP " +
                          "records each voyage's points and fish and has WahTools stop once the target is reached; stopping at " +
                          "'max_voyages' before it makes the outcome partial. Requires 'Fishing and hunting' in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    {{TargetProperties}}
                  }
                }
                """,
            ReadOnly = false,
            Handler = (args, ct) => Voyages(args, ct),
        };
    }

    // ---------------------------------------------------------------- schedule and routes

    private sealed record Stop(uint SpotId, string Place, OceanTime Time);

    private static (string Name, List<Stop> Stops) RouteInfo(uint routeId)
    {
        var route = Svc.Data.GetExcelSheet<IKDRoute>().GetRow(routeId);
        var stops = new List<Stop>();
        for (var i = 0; i < route.Spot.Count; i++)
        {
            var spot = route.Spot[i];
            if (spot.RowId == 0) continue;
            var time = i < route.Time.Count ? (OceanTime)route.Time[i].RowId : OceanTime.Unknown;
            stops.Add(new Stop(spot.RowId, spot.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Spot {spot.RowId}", time));
        }
        return (route.Name.ExtractText(), stops);
    }

    /// <summary>The IKDRoute rows of a route table row: the Indigo route and the Ruby route.</summary>
    private static (uint Indigo, uint Ruby) Routes(int row)
    {
        var r = Svc.Data.GetExcelSheet<IKDRouteTable>().GetRow((uint)row);
        return (r.Route.RowId, Convert.ToUInt32(r.Unknown0));
    }

    private static int TableSize => Svc.Data.GetExcelSheet<IKDRouteTable>().Count;

    private static unsafe bool RubyUnlocked => QuestManager.IsQuestComplete(RubyQuest);

    private static object Schedule(int count, string? which)
    {
        var ruby = RubyUnlocked;
        which ??= ruby ? "both" : "indigo";
        var now = DateTimeOffset.UtcNow;
        return new
        {
            boardingOpen = OceanSchedule.BoardingOpen(now),
            rubyUnlocked = ruby,
            voyages = OceanSchedule.Upcoming(now, count, TableSize).Select(v =>
            {
                var (indigo, rubyRoute) = Routes(v.Row);
                return new
                {
                    boarding = v.Boarding.ToString("u"),
                    local = Locale.ResultText.Time(v.Boarding),
                    inMinutes = v.Open ? 0 : (int)Math.Ceiling((v.Boarding - now).TotalMinutes),
                    open = v.Open,
                    indigo = which is "indigo" or "both" ? DescribeRoute(indigo) : null,
                    ruby = which is "ruby" or "both" ? DescribeRoute(rubyRoute) : null,
                };
            }),
        };
    }

    private static object? DescribeRoute(uint routeId)
    {
        if (routeId == 0) return null;
        var (name, stops) = RouteInfo(routeId);
        return new { route = name, stops = stops.Select(s => new { place = s.Place, time = s.Time.ToString() }) };
    }

    private static object NextVoyage()
    {
        var next = OceanSchedule.Upcoming(DateTimeOffset.UtcNow, 1, TableSize)[0];
        var (indigo, _) = Routes(next.Row);
        return new { boarding = next.Boarding.ToString("u"), open = next.Open, route = RouteInfo(indigo).Name };
    }

    // ---------------------------------------------------------------- voyage state

    private static unsafe InstanceContentOceanFishing* Voyage()
    {
        var ef = EventFramework.Instance();
        return ef == null ? null : ef->GetInstanceContentOceanFishing();
    }

    private static bool OnBoat =>
        Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.TerritoryIntendedUse.RowId == BoatUse;

    private static unsafe object Status()
    {
        var oc = Voyage();
        if (oc == null || !OnBoat)
            return new { onVoyage = false, boardingOpen = OceanSchedule.BoardingOpen(DateTimeOffset.UtcNow), next = NextVoyage() };
        var (name, stops) = RouteInfo(oc->CurrentRoute);
        var zone = (int)oc->CurrentZone;
        var stop = zone < stops.Count ? stops[zone] : null;
        var caught = Caught(oc);
        var missions = new List<object>();
        var sheet = Svc.Data.GetExcelSheet<IKDPlayerMissionCondition>();
        foreach (var (type, progress) in new[] { (oc->Mission1Type, oc->Mission1Progress), (oc->Mission2Type, oc->Mission2Progress), (oc->Mission3Type, oc->Mission3Progress) })
        {
            if (type == 0) continue;
            var row = sheet.GetRowOrDefault(type);
            missions.Add(new { mission = row?.Unknown0.ExtractText(), progress, of = row?.Unknown1 });
        }
        var finished = oc->Status == InstanceContentOceanFishing.OceanFishingStatus.Finished;
        return new
        {
            onVoyage = true,
            route = name,
            status = oc->Status.ToString(),
            stop = zone + 1,
            place = stop?.Place,
            time = stop?.Time.ToString(),
            secondsLeft = SecondsLeft(oc),
            spectralCurrent = oc->SpectralCurrentActive,
            missions,
            caught = caught.Select(c => new { fish = Items.Name(c.Key), count = c.Value.Count, points = c.Value.Points }),
            points = caught.Values.Sum(c => c.Points),
            result = finished ? new { totalPoints = oc->IndividualResult.TotalPoints } : null,
        };
    }

    private static unsafe int? SecondsLeft(InstanceContentOceanFishing* oc)
    {
        var left = oc->InstanceContentDirector.ContentDirector.ContentTimeLeft - oc->TimeOffset;
        return left > 0 ? (int)left : null;
    }

    private static unsafe Dictionary<uint, (int Count, int Points)> Caught(InstanceContentOceanFishing* oc)
    {
        var caught = new Dictionary<uint, (int Count, int Points)>();
        foreach (var f in oc->FishData)
        {
            if (f.ItemId == 0 || f.NqAmount + f.HqAmount == 0) continue; // the route's fish list holds every fish, caught or not
            caught.TryGetValue(f.ItemId, out var had);
            caught[f.ItemId] = (had.Count + f.NqAmount + f.HqAmount, had.Points + (int)f.TotalPoints);
        }
        return caught;
    }

    // ---------------------------------------------------------------- boarding

    private static bool Route(ToolArgs args) => args.String("route") is { } r && r.Equals("ruby", StringComparison.OrdinalIgnoreCase);

    private static async Task Board(bool ruby, List<string> steps, CancellationToken ct, Integrations.WorkaroundLog? workarounds = null)
    {
        if (await Game.Run(() => OnBoat).ConfigureAwait(false)) { steps.Add("Already on the boat."); return; }
        var check = await Game.RunLoggedIn(() =>
        {
            unsafe
            {
                if (!QuestManager.IsQuestComplete(UnlockQuest)) return "Ocean fishing is not unlocked yet (the quest \"Fishing for Friendship\"?).";
                if (ruby && !RubyUnlocked) return "The Ruby route is not unlocked yet.";
            }
            return null;
        }).ConfigureAwait(false);
        if (check is not null) throw new ToolException(check);
        if (!OceanSchedule.BoardingOpen(DateTimeOffset.UtcNow))
        {
            var next = OceanSchedule.Upcoming(DateTimeOffset.UtcNow, 1, await Game.Run(() => TableSize).ConfigureAwait(false))[0];
            throw new ToolException($"Boarding is closed. It opens at {Locale.ResultText.Time(next.Boarding)} (in {(int)Math.Ceiling((next.Boarding - DateTimeOffset.UtcNow).TotalMinutes)} minutes).");
        }

        var npc = await Game.Run(() => Npcs.Locate(Dryskthota, "Dryskthota")).ConfigureAwait(false)
                  ?? throw new ToolException("Dryskthota was not found in the game data.");
        await NavigationTools.GoToNpc(npc, steps, ct, workarounds: workarounds).ConfigureAwait(false);

        var (boardText, routeNames) = await Game.Run(() =>
        {
            var (indigo, rubyRoute) = Routes(OceanSchedule.Row(DateTimeOffset.UtcNow, TableSize));
            return (Excel.DialogueLine(EntranceSheet, RegisterLine)?.Trim(), (Indigo: RouteInfo(indigo).Name, Ruby: rubyRoute == 0 ? "" : RouteInfo(rubyRoute).Name));
        }).ConfigureAwait(false);

        await Game.Run(() => { Interact(Dryskthota); return true; }).ConfigureAwait(false);
        steps.Add("Talking to Dryskthota.");
        var registered = false;
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(400, ct).ConfigureAwait(false);
            var done = await Game.Run(() =>
            {
                if (OnBoat || Svc.Condition[ConditionFlag.BoundByDuty]) return "aboard";
                if (RetainerUi.Ready("ContentsFinderConfirm")) { FireIn("ContentsFinderConfirm", 8); return "accepted"; }
                if (RetainerUi.Ready("SelectYesno")) { FireIn("SelectYesno", 0); return "embark"; }
                if (RetainerUi.Ready("SelectString") && RetainerUi.MenuEntries() is { } entries)
                {
                    if (!registered)
                    {
                        // "Register to board." in the game's language, from Dryskthota's own talk lines.
                        var i = boardText is null ? -1 : entries.FindIndex(e => e.Contains(boardText, StringComparison.OrdinalIgnoreCase));
                        if (i < 0) throw new ToolException($"Dryskthota's menu has no entry to board{(boardText is null ? " (its text is not in the game data)" : $" (\"{boardText}\")")}. Entries: {string.Join(" | ", entries)}.");
                        RetainerUi.SelectMenuIndex(i);
                        registered = true;
                        return "menu:" + entries[i];
                    }
                    // The route choice (Ruby route unlocked): pick the route by its name, else by its place in the list.
                    var name = ruby ? routeNames.Ruby : routeNames.Indigo;
                    var pick = name.Length > 0 ? entries.FindIndex(e => e.Contains(name, StringComparison.OrdinalIgnoreCase)) : -1;
                    if (pick < 0) pick = ruby ? Math.Min(1, entries.Count - 1) : 0;
                    RetainerUi.SelectMenuIndex(pick);
                    return "route:" + entries[pick];
                }
                if (RetainerUi.Ready("Talk")) { RetainerUi.ClickTalk(); return "talk"; }
                return null;
            }).ConfigureAwait(false);
            if (done is null or "talk") continue;
            if (done == "aboard") break;
            steps.Add(done switch
            {
                "accepted" => "Accepted the duty.",
                "embark" => "Confirmed boarding.",
                _ when done.StartsWith("menu:") => $"Menu: {done[5..]}.",
                _ => $"Route: {done[6..]}.",
            });
        }
        if (!await WaitFor(() => OnBoat, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false))
            throw new ToolException("Did not get onto the boat. The duty may not have popped, or boarding closed.");
        steps.Add("On the boat.");
    }

    private static unsafe void Interact(uint baseId)
    {
        var obj = Game.NearestTargetable(o => o.BaseId == baseId) ?? throw new ToolException("Dryskthota is not nearby.");
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
        TargetSystem.Instance()->SetHardTarget(native, false, false, 0);
        TargetSystem.Instance()->InteractWithObject(native, InteractionTools.NoLineOfSightCheck);
    }

    private static unsafe void FireIn(string window, int value)
    {
        var ptr = RetainerUi.Ptr(window);
        if (!ptr.IsNull) RetainerUi.Fire((AtkUnitBase*)ptr.Address, true, value);
    }

    // ---------------------------------------------------------------- voyages until a target, by WahTools

    private static OceanTarget Target(ToolArgs args)
    {
        uint? fish = null;
        if (args.String("fish") is { } f) fish = uint.TryParse(f, out var id) ? id : null;
        return new OceanTarget(
            args.Node("voyages") is null ? null : args.Int("voyages", 1, 1, 50),
            args.Node("points") is null ? null : args.Int("points", 1, 1, int.MaxValue),
            fish, args.Int("fish_count", 1, 1, 99),
            args.Node("max_voyages") is null ? null : args.Int("max_voyages", 1, 1, 50));
    }

    private static string Describe(OceanTarget t)
    {
        var parts = new List<string>();
        if (t.Voyages is { } v) parts.Add($"{v} voyage{(v == 1 ? "" : "s")}");
        if (t.Points is { } p) parts.Add($"{p:N0} points");
        if (t.Fish is { } f) parts.Add($"{t.FishCount} {Items.Name(f)}");
        if (t.MaxVoyages is { } m) parts.Add($"at most {m} voyages");
        return parts.Count == 0 ? "one voyage" : string.Join(" or ", parts);
    }

    private static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await Game.Run(condition).ConfigureAwait(false)) return true;
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>How long WahTools may be idle off the boat before the voyages count as stopped.</summary>
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(2);

    private static async Task<object> Voyages(ToolArgs args, CancellationToken ct)
    {
        var ruby = Route(args);
        // A fish given by name: resolve it to an item id once.
        if (args.String("fish") is { } fishArg && !uint.TryParse(fishArg, out _))
            args.Raw["fish"] = (await Game.Run(() => Items.Resolve(fishArg, ItemMatch.Exact)).ConfigureAwait(false)).RowId.ToString();
        var target = Target(args);
        var one = target.Reached(new OceanProgress(1, 0, new Dictionary<uint, int>())) && target.Voyages is null or 1;
        await Game.RunLoggedIn(() =>
        {
            WahToolsBridge.Require();
            unsafe
            {
                if (!QuestManager.IsQuestComplete(UnlockQuest)) throw new ToolException("Ocean fishing is not unlocked yet (the quest \"Fishing for Friendship\"?).");
            }
            if (ruby && !RubyUnlocked) throw new ToolException("The Ruby route is not unlocked yet.");
            if (WahToolsBridge.Busy && !OnBoat) throw new ToolException("WahTools is busy with something else (stop_fishing stops its fishing).");
            if (!WahToolsBridge.OceanRoute(ruby)) throw new ToolException("WahTools did not take the route. Its log in /xllog says why.");
            // Aboard already: WahTools fishes this voyage on; one voyage then ends with it.
            var started = OnBoat ? WahToolsBridge.AutoOcean(true) && (!one || WahToolsBridge.AutoOcean(false))
                          : one ? WahToolsBridge.CatchTheBoat() : WahToolsBridge.AutoOcean(true);
            if (!started) throw new ToolException("WahTools did not start the voyages (no Fisher gear set, or a trip already running). Its log in /xllog says why.");
            return true;
        }).ConfigureAwait(false);

        var log = new List<object>();
        var caughtTotal = new Dictionary<uint, int>();
        var points = 0;
        var progress = new OceanProgress(0, 0, caughtTotal);
        var wasOnBoat = false;
        (int Points, Dictionary<uint, (int Count, int Points)> Caught)? voyage = null;
        var idleSince = (DateTime?)null;
        var ended = false;
        try
        {
            while (true)
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);
                var (onBoat, busy, now) = await Game.Run(() => (OnBoat, WahToolsBridge.Busy, ReadVoyage())).ConfigureAwait(false);
                if (onBoat && now is { } read) voyage = read;
                // On the boat: the voyage under way; else waiting for the next boat. Counted against the voyages asked for, if any.
                var goal = target.Voyages ?? target.MaxVoyages;
                XivMcp.Jobs.CallStatus.Set(onBoat ? $"Ocean fishing: voyage {progress.Voyages + 1}" + (voyage is { Points: > 0 } v ? $", {v.Points:N0} points so far" : "")
                                                  : "Waiting for the next boat",
                                           goal is null ? null : progress.Voyages, goal, goal is null ? null : "voyages",
                                           onBoat ? XivMcp.Jobs.Activities.Fish : XivMcp.Jobs.Activities.Wait);
                if (wasOnBoat && !onBoat && voyage is { } done)
                {
                    points += done.Points;
                    foreach (var (fish, c) in done.Caught) caughtTotal[fish] = caughtTotal.GetValueOrDefault(fish) + c.Count;
                    progress = new OceanProgress(progress.Voyages + 1, points, caughtTotal);
                    log.Add(new { voyage = progress.Voyages, points = done.Points, caught = done.Caught.Select(c => $"{c.Value.Count} {Items.Name(c.Key)}") });
                    XivMcp.Jobs.CallStatus.Milestone($"{progress.Voyages} voyage{(progress.Voyages == 1 ? "" : "s")}, {points:N0} points");
                    voyage = null;
                    if (target.Reached(progress))
                    {
                        ended = true;
                        // Stopped by max_voyages before the target: short of it.
                        List<LeftOut> left = target.Met(progress) ? []
                            : [new LeftOut(Describe(target), $"max_voyages ({target.MaxVoyages}) used up first: {points:N0} points" +
                                           (target.Fish is { } wanted ? $", {caughtTotal.GetValueOrDefault(wanted)} of {target.FishCount} {Items.Name(wanted)}" : ""), LeftOutCodes.Missing)];
                        return ToolOutcome.Of(new
                        {
                            voyages = progress.Voyages,
                            points,
                            target = Describe(target),
                            fish = target.Fish is { } f ? new { fish = Items.Name(f), caught = caughtTotal.GetValueOrDefault(f) } : null,
                            log,
                        }, left, () => $"{progress.Voyages} voyages without reaching the target: {left[0].Why}.");
                    }
                }
                wasOnBoat = onBoat;
                idleSince = onBoat || busy ? null : idleSince ?? DateTime.UtcNow;
                if (DateTime.UtcNow - idleSince > IdleLimit)
                    throw new ToolException($"WahTools stopped the voyages after {progress.Voyages} ({points:N0} points) before {Describe(target)}. Its chat and log say why.");
            }
        }
        finally
        {
            // Done or not: no voyage after this one, and nothing left heading for the ferry.
            await Game.Run(() =>
            {
                try { WahToolsBridge.AutoOcean(false); } catch (Exception ex) { Svc.Log.Debug($"[MCP] WahTools.Feesh.AutoOcean: {ex.Message}"); }
                if (ended || !OnBoat) WahToolsBridge.StopFishing();
                return true;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The voyage's points and catches so far: the game's result (with bonuses) once it is filled in at the end, otherwise the points
    /// of the catches. Null when no voyage is loaded. Framework thread.
    /// </summary>
    private static unsafe (int Points, Dictionary<uint, (int Count, int Points)> Caught)? ReadVoyage()
    {
        var oc = Voyage();
        if (oc == null) return null;
        var c = Caught(oc);
        var result = (long)oc->IndividualResult.TotalPoints;
        var total = oc->Status == InstanceContentOceanFishing.OceanFishingStatus.Finished && result is > 0 and < 100_000 ? (int)result : c.Values.Sum(x => x.Points);
        return (total, c);
    }
}

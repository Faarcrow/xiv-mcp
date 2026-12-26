using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Excel.Sheets;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Util;
using static XivMcp.Util.Navigation;

namespace XivMcp.Tools;

/// <summary>
/// navigate_to and its destinations: summoning bell, FC chest, workshop, inn, properties, objects, NPCs and fishing spots. Moving is a
/// MappingTheRealm route (NavigationTools.Route); going into the inn room or a house is Lifestream's. Without them the player is shown
/// the way and XIV MCP waits (NavigationTools.Guided).
/// </summary>
internal static partial class NavigationTools
{
    private const float ArriveRange = 2.5f;

    /// <summary>How close to a place given by map coordinates (or the map flag) counts as there, unless 'radius' says otherwise, in yalms.</summary>
    private const float PlaceReach = 10f;

    private const float LocalSearchRange = 120f;

    /// <summary>The one running navigation (so stop_navigation and status can see it).</summary>
    private static CancellationTokenSource? running;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly string[] Destinations = ["summoning_bell", "company_chest", "workshop", "inn", "home", "fc_house", "apartment", "object", "npc", "place", "flag", "zone", "plot"];

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "navigate_to",
            Description = "Travels to an NPC, summoning bell, inn, house, FC chest or workshop, map spot, zone or housing plot.\n" +
                          "With MappingTheRealm every trip is its route (aetherytes, aethernet, zone doors, lifts, mount, flying); " +
                          "Lifestream enters the inn room, a house, the apartment or the workshop. Without them XIV MCP flags the " +
                          "map or asks in game and waits for the player. Destinations: summoning_bell (a bell loaded nearby, else this " +
                          "zone's without teleporting, else the nearest by travel cost; bell=preferred, or no MappingTheRealm: the spot set " +
                          "in /xivmcp, else the inn), company_chest (nearest as for bells; any opens your FC's; refused without chest access), workshop (voyage " +
                          "control panel), inn (stays put in an inn room), home, fc_house, apartment, object (by name in this zone, also " +
                          "unloaded ones its layout places, its aetherytes and aethernet shards), npc (anywhere, by name or id; when " +
                          "several unplaced NPCs share the name, one must be loaded nearby), place (map x/y, or a fishing spot by " +
                          "'name' or id), flag (the map flag), zone (anywhere in it), plot (a placard: 'zone' is the district, with 'ward' " +
                          "and 'plot'; this world only; needs MappingTheRealm). 'ward' also takes npc and object to that ward. Returns on " +
                          "arrival with the steps; a failure or timeout gives the reason (MappingTheRealm's for a failed route) and " +
                          "the steps so far. Teleports cost gil; MappingTheRealm's never go below the gil the player keeps in /xivmcp " +
                          "(Lifestream's entries don't check). Requires 'Game & navigation' in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "destination": { "type": "string", "enum": [{{string.Join(", ", Destinations.Select(d => $"\"{d}\""))}}] },
                    "name": { "type": "string", "description": "For destination=object: the object's name (e.g. \"Summoning Bell\", \"aetheryte\"). For destination=npc: the NPC's name or id (e.g. \"Masked Rose\", or an id from find_vendors). For destination=place: a fishing spot's name or id, instead of x/y." },
                    "x": { "type": "number", "description": "For destination=place: the map X coordinate, as the in-game map shows it (about 1 to 42)." },
                    "y": { "type": "number", "description": "For destination=place: the map Y coordinate." },
                    "ward": { "type": "integer", "description": "For destination=plot, or an npc or object in a housing district: the ward, 1 to 30." },
                    "plot": { "type": "integer", "description": "For destination=plot: the plot, 1 to 60 (31 to 60 are the subdivision's)." },
                    "radius": { "type": "number", "description": "For destination=place or flag: how close counts as there, in yalms (default 10; 30 for a fishing spot)." },
                    "bell": { "type": "string", "enum": ["nearest", "preferred"], "description": "For destination=summoning_bell: nearest (default) for a quick errand; preferred for the place the player set in /xivmcp (their inn room, house, FC house or apartment), e.g. for a longer stay at the bell." },
                    "zone": { "type": "string", "description": "For destination=npc: part of the zone's or area's name (e.g. \"Pillars\" or \"Ishgard\"), when NPCs of the same name stand in several places; without it the one the story has put up for you, stands there for good and is nearest is picked. For destination=place: the zone of x/y (default: the one the player is in). For destination=zone: the zone to go to (name or territory id). For destination=plot: the housing district." },
                    "timeout_seconds": { "type": "integer", "description": "Give up after this long (default 600, max 1800). The player may need a while when they walk or teleport themselves." }
                  },
                  "required": ["destination"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (!config.AllowGameNavigation)
                    throw new ToolException("Navigation is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
                var destination = args.String("destination")?.ToLowerInvariant() ?? throw new ToolException("'destination' is required.");
                if (!Destinations.Contains(destination)) throw new ToolException($"Unknown destination '{destination}'.");
                var name = args.String("name");
                if (destination is "object" or "npc" && name is null) throw new ToolException($"destination={destination} needs 'name'.");
                if (destination == "place" && name is null && (args.Float("x") is null || args.Float("y") is null))
                    throw new ToolException("destination=place needs 'x' and 'y' (with 'zone', or the zone you are in), or a fishing spot's 'name'.");
                if (destination == "zone" && args.String("zone") is null) throw new ToolException("destination=zone needs 'zone'.");
                if (destination == "plot" && (args.String("zone") is null || args.UInt("ward") is null || args.UInt("plot") is null))
                    throw new ToolException("destination=plot needs 'zone' (the housing district), 'ward' and 'plot'.");
                if (args.UInt("ward") is { } wardArg && wardArg is < 1 or > 30) throw new ToolException("'ward' is 1 to 30.");
                if (args.UInt("plot") is { } plotArg && plotArg is < 1 or > 60) throw new ToolException("'plot' is 1 to 60 (31 to 60 are the subdivision's).");
                var bell = args.String("bell")?.ToLowerInvariant() ?? "nearest";
                if (bell is not ("nearest" or "preferred")) throw new ToolException($"Unknown bell '{bell}': nearest or preferred.");

                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A navigation is already running; use stop_navigation first.");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(args.Int("timeout_seconds", 600, 10, 1800)));
                running = cts;
                navigating = XivMcp.Jobs.CallStatus.Current;
                var steps = new List<string>();
                try
                {
                    await WaitUntilFreeToTravel(cts.Token).ConfigureAwait(false);
                    var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
                    var result = await Navigate(destination, name, args.String("zone"), bell == "preferred", workarounds, config, args, steps, cts.Token).ConfigureAwait(false);
                    return new { arrived = true, destination, at = result, steps, workarounds = MappingTheRealmBridge.Used(workarounds) };
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    StopAll();
                    throw new ToolException($"Didn't arrive: timed out.{StepsSoFar(steps)}");
                }
                catch (OperationCanceledException)
                {
                    StopAll();
                    throw;
                }
                catch (ToolException ex)
                {
                    // Failing (instead of reporting arrived: false) keeps a job from going on as if the character were there.
                    StopAll();
                    throw new ToolException($"Didn't arrive: {ex.Message}{StepsSoFar(steps)}");
                }
                finally
                {
                    running = null;
                    navigating = null;
                    Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "get_navigation_status",
            Description = "Shows whether travel is automatic (MappingTheRealm, Lifestream) or done by the player, and what a trip waits for.\n" +
                          "Also whether something moves the character right now, the phase of a running navigate_to (e.g. \"waiting for " +
                          "you to walk to Summoning Bell\") and the preferred bell location. Lists only the navigation plugins installed.",
            Handler = (_, _) => Game.Run<object?>(() =>
            {
                // Plugins that aren't installed are left out, so the assistant doesn't learn about (and suggest) them.
                var plugins = new Dictionary<string, object?>();
                if (MappingTheRealmBridge.Loaded)
                    plugins["MappingTheRealm"] = new { ready = MappingTheRealmBridge.Available, moving = MappingTheRealmBridge.Moving };
                if (VnavmeshLoaded) plugins["vnavmesh"] = new { meshReady = SafeBool(() => NavReady), moving = SafeBool(() => PathRunning) };
                if (LifestreamLoaded) plugins["Lifestream"] = new { busy = SafeBool(() => LifestreamBusy) };
                return new
                {
                    travel = MappingTheRealmBridge.Available ? "automatic (MappingTheRealm)" : "the player goes to the map flag",
                    enteringHomes = LifestreamLoaded ? "automatic (Lifestream)" : "the player enters the inn room or house",
                    plugins,
                    navigation = running is null ? "idle" : navigating?.Snapshot.Line?.Text ?? "travelling",
                    preferredBellLocation = config.PreferredBellLocation,
                };
            }),
        };

        yield return new McpTool
        {
            Name = "stop_navigation",
            Description = "Stops travel at once: a running navigate_to and any walking or flying the navigation plugins do.",
            ReadOnly = false,
            Handler = (_, _) =>
            {
                running?.Cancel();
                StopAll();
                Svc.Framework.RunOnFrameworkThread(MappingTheRealmBridge.StopForAnyone);
                return Task.FromResult<object?>(new { stopped = true });
            },
        };
    }

    // ------------------------------------------------------------------ flow

    /// <summary>
    /// To the nearest of the objects the current zone's layout places (by MappingTheRealm's travel cost when there are several, else by
    /// distance), without teleporting: a summoning bell, a company chest. Null when the zone has none or MappingTheRealm finds no way
    /// there without a teleport. <paramref name="workaround"/> is the gap in MappingTheRealm's nearest search this fills.
    /// </summary>
    private static async Task<object?> InZone(IReadOnlySet<uint> ids, string name, Func<IGameObject, bool> isIt, Integrations.Workaround workaround,
                                              Integrations.WorkaroundLog workarounds, List<string> steps, CancellationToken ct)
    {
        var (here, at) = await Game.Run(() => ((uint)Svc.ClientState.TerritoryType, Svc.Objects.LocalPlayer?.Position ?? default)).ConfigureAwait(false);
        var placed = await Task.Run(() => ZoneLayout.EventObjects(here, ids.Contains), ct).ConfigureAwait(false);
        if (placed.Count == 0) return null;
        workarounds.Used(workaround);
        var pick = placed.Count == 1 ? 0 : await MappingTheRealmBridge.Closest(placed.Select(b => (here, b.Position)).ToArray(), ct).ConfigureAwait(false);
        if (pick < 0) pick = placed.Select((b, i) => (Distance: Vector3.Distance(b.Position, at), i)).Min().i;
        var target = placed[pick];
        try
        {
            await RouteWith($"this zone's {name.ToLowerInvariant()}", c => MappingTheRealmBridge.ToInteractable(here, target.Position, target.BaseId,
                MappingTheRealmBridge.InteractionRange, c, teleports: false), steps, ct).ConfigureAwait(false);
        }
        catch (ToolException e) when (!ct.IsCancellationRequested)
        {
            steps.Add($"{e.Message} Allowing teleports.");
            return null;
        }
        return await WalkToWhenLoaded(name, isIt, steps, ct).ConfigureAwait(false);
    }

    private static Task<object?> ZoneBell(Integrations.WorkaroundLog workarounds, List<string> steps, CancellationToken ct) =>
        InZone(InteractionTools.BellObjectIds.ToHashSet(), "Summoning Bell", InteractionTools.IsSummoningBell,
               Integrations.MappingTheRealmWorkarounds.BellInZone, workarounds, steps, ct);

    /// <summary>A housing district (Mist, The Lavender Beds, The Goblet, Shirogane, Empyreum) by name or territory id. Framework thread.</summary>
    private static uint HousingDistrict(string name)
    {
        var districts = Svc.Data.GetExcelSheet<TerritoryType>()
            .Where(t => t.TerritoryIntendedUse.RowId == PlayerGuidance.HousingAreaUse && Excel.Name(t.PlaceName) is { Length: > 0 }).ToList();
        if (uint.TryParse(name, out var id) && districts.Any(t => t.RowId == id)) return id;
        var q = name.Trim();
        var match = districts.Where(t => Excel.Name(t.PlaceName)!.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } exact ? exact
            : districts.Where(t => Game.Matches(Excel.Name(t.PlaceName), q)).ToList();
        if (match.Select(t => Excel.Name(t.PlaceName)).Distinct().Count() > 1)
            throw new ToolException($"'{name}' matches several housing districts: {string.Join(", ", match.Select(t => Excel.Name(t.PlaceName)).Distinct())}.");
        return match.OrderBy(t => t.RowId).FirstOrDefault().RowId is var found and not 0 ? found
            : throw new ToolException($"No housing district called '{name}': {string.Join(", ", districts.Select(t => Excel.Name(t.PlaceName)).Distinct())}.");
    }

    /// <summary>A housing district (outside the houses). Framework thread.</summary>
    private static bool IsHousingDistrict(uint territory) =>
        Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.TerritoryIntendedUse.RowId == PlayerGuidance.HousingAreaUse;

    /// <summary>The ward (1-30) the player is in, or 0 outside the housing districts. Framework thread.</summary>
    private static unsafe int CurrentWard()
    {
        var housing = FFXIVClientStructs.FFXIV.Client.Game.HousingManager.Instance();
        return housing == null || !IsHousingDistrict(Svc.ClientState.TerritoryType) ? 0 : housing->GetCurrentWard() + 1;
    }

    /// <summary>
    /// An object of that name the current zone has but that is not loaded: an event object its layout places (the nearest), or one of its
    /// aetherytes or aethernet shards (by their place names, or "aetheryte" / "aethernet shard"), which MappingTheRealm finds by id.
    /// Null when the zone has none of that name.
    /// </summary>
    private static async Task<object?> ObjectInZone(string name, int? ward, List<string> steps, CancellationToken ct)
    {
        var (here, map, at) = await Game.Run(() => ((uint)Svc.ClientState.TerritoryType, Svc.ClientState.MapId, Svc.Objects.LocalPlayer?.Position ?? default)).ConfigureAwait(false);
        var q = name.Trim();
        var (objects, aetherytes) = await Task.Run(() =>
        {
            var eobjNames = Svc.Data.GetExcelSheet<EObjName>();
            string EObjNameOf(uint id) => eobjNames.GetRowOrDefault(id)?.Singular.ExtractText() ?? "";
            var placed = ZoneLayout.EventObjects(here, id => EObjNameOf(id).Length > 0);
            var exact = placed.Where(o => EObjNameOf(o.BaseId).Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
            var named = exact.Count > 0 ? exact : placed.Where(o => Game.Matches(EObjNameOf(o.BaseId), q)).ToList();
            var objects = named.OrderBy(o => Vector3.Distance(o.Position, at)).Select(o => (o.BaseId, o.Position, Name: EObjNameOf(o.BaseId))).ToList();
            bool Generic(Aetheryte a) => a.IsAetheryte ? q.Equals("aetheryte", StringComparison.OrdinalIgnoreCase) : q.Equals("aethernet shard", StringComparison.OrdinalIgnoreCase);
            var aetherytes = Svc.Data.GetExcelSheet<Aetheryte>().Where(a => a.Territory.RowId == here &&
                    (Generic(a) || Game.Matches(Excel.Name(a.AethernetName), q) || Game.Matches(Excel.Name(a.PlaceName), q)))
                .OrderByDescending(a => a.IsAetheryte).Select(a => (a.RowId, Name: Excel.Name(a.AethernetName) ?? Excel.Name(a.PlaceName) ?? q)).ToList();
            return (objects, aetherytes);
        }, ct).ConfigureAwait(false);
        if (objects.FirstOrDefault() is { BaseId: not 0 } o)
            return await GoToNpc(new NpcSpot(o.BaseId, o.Name, here, map, o.Position, true), steps, ct, ward).ConfigureAwait(false);
        if (aetherytes.FirstOrDefault() is not { RowId: not 0 } a) return null;
        if (ward is { } w && await Game.Run(() => CurrentWard() != w).ConfigureAwait(false))
            throw new ToolException($"XIV MCP cannot take you to {a.Name} in another ward. Go to that ward first (an NPC there with 'ward', or destination plot).");
        if (!await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
            throw new ToolException($"{a.Name} is not in sight, and finding it needs MappingTheRealm. Go near it, then call again.");
        await RouteWith(a.Name, c => MappingTheRealmBridge.ToInteractable(here, null, a.RowId, MappingTheRealmBridge.InteractionRange, c), steps, ct).ConfigureAwait(false);
        return await Arrived(x => x.BaseId == a.RowId, steps, ct).ConfigureAwait(false)
               ?? throw new ToolException($"MappingTheRealm took you to {a.Name}, but it is not there.");
    }

    /// <summary>
    /// Goes to the nearest summoning bell, as navigate_to summoning_bell does: for a job step that works at a bell (the character state
    /// broker, <see cref="XivMcp.Util.CharacterState"/>). Returns what it did; fails like navigate_to when it doesn't arrive.
    /// </summary>
    internal static async Task<List<string>> GoToSummoningBell(Configuration config, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A navigation is already running; use stop_navigation first.");
        var steps = new List<string>();
        try
        {
            await WaitUntilFreeToTravel(ct).ConfigureAwait(false);
            var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
            await Navigate("summoning_bell", null, null, false, workarounds, config, new ToolArgs(null), steps, ct).ConfigureAwait(false);
            return steps;
        }
        catch (ToolException ex)
        {
            StopAll();
            throw new ToolException($"Didn't get to a summoning bell: {ex.Message}{StepsSoFar(steps)}") { Cause = ex.Cause };
        }
        finally { Gate.Release(); }
    }

    private static async Task<object> Navigate(string destination, string? name, string? zone, bool preferredBell, Integrations.WorkaroundLog workarounds,
                                               Configuration config, ToolArgs args, List<string> steps,
                                               CancellationToken ct)
    {
        switch (destination)
        {
            case "place":
            {
                var radius = args.Float("radius") is { } r ? Math.Clamp(r, 1f, 200f) : (float?)null;
                if (name is not null)
                {
                    // A fishing spot by name or id (as find_fish names it): the ground near it; fish_until fishes.
                    if (config.AllowOnlineData && FishingSources.Cached is null)
                        try { await FishingSources.Get(ct).ConfigureAwait(false); } catch (ToolException) { /* the sheet's position is used */ }
                    var spotId = await Task.Run(() => FishingTools.ResolveSpotName(name), ct).ConfigureAwait(false);
                    var spot = await Game.Run(() => FindFishingSpot(spotId)).ConfigureAwait(false)
                               ?? throw new ToolException($"Fishing spot '{name}' has no place in the game data.");
                    await TravelToArea(spot.Territory, spot.Centre, radius ?? SpotReach, spot.Name, steps, ct).ConfigureAwait(false);
                    return new { spot = new { id = spot.Spot, name = spot.Name }, zone = TerritoryName(spot.Territory) };
                }
                var (x, y) = (args.Float("x")!.Value, args.Float("y")!.Value);
                var (territory, map) = await Game.Run(() => MapTools.ResolveZone(zone)).ConfigureAwait(false);
                var zoneName = TerritoryName(territory.RowId);
                await TravelToArea(territory.RowId, MapToWorld(map, x, y), radius ?? PlaceReach, $"({x:0.0}, {y:0.0}) in {zoneName}", steps, ct).ConfigureAwait(false);
                return new { zone = zoneName, x, y };
            }

            case "plot":
            {
                var district = await Game.Run(() => HousingDistrict(zone!)).ConfigureAwait(false);
                var (ward, plot) = ((int)args.UInt("ward")!.Value, (int)args.UInt("plot")!.Value);
                var label = $"{TerritoryName(district)}, ward {ward}, plot {plot}";
                await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
                if (!await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                    throw new ToolException($"Going to a plot needs MappingTheRealm. Go there yourself: {label}.");
                await RouteWith(label, c => MappingTheRealmBridge.ToHousingPlot(district, ward, plot, c), steps, ct).ConfigureAwait(false);
                return new { district = TerritoryName(district), ward, plot };
            }

            case "flag":
            {
                var flag = await Game.Run(() =>
                {
                    unsafe
                    {
                        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
                        if (agent == null || agent->FlagMarkerCount == 0) return ((uint Territory, Vector3 At)?)null;
                        var f = agent->FlagMapMarkers[0];
                        return (f.TerritoryId, new Vector3(f.XFloat, 0, f.YFloat));
                    }
                }).ConfigureAwait(false) ?? throw new ToolException("There is no flag on the map. Set one (set_map_flag, or in game), then call again.");
                var radius = args.Float("radius") is { } r ? Math.Clamp(r, 1f, 200f) : PlaceReach;
                await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
                if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                    await RouteWith("the map flag", c => MappingTheRealmBridge.ToArea(flag.Territory, flag.At, radius, false, c), steps, ct).ConfigureAwait(false);
                else
                {
                    // The player's own flag stays as it is (a guided walk would set and clear one).
                    PlayerGuide.Ask(PlayerGuidance.GoToFlag, "Waiting for you to go to the map flag");
                    steps.Add("Asked you to go to the flag on your map.");
                    try
                    {
                        await WaitFor(() => Svc.ClientState.TerritoryType == flag.Territory && Svc.Objects.LocalPlayer is { } p &&
                                            MapMath.GroundDistance(p.Position.X, p.Position.Z, flag.At.X, flag.At.Z) <= radius, ct).ConfigureAwait(false);
                        steps.Add("You reached the flag.");
                    }
                    finally { PlayerGuide.Done(); }
                }
                return new { zone = TerritoryName(flag.Territory) };
            }

            case "zone":
            {
                var (territory, _) = await Game.Run(() => MapTools.ResolveZone(zone)).ConfigureAwait(false);
                var zoneName = TerritoryName(territory.RowId);
                if (await Game.Run(() => (uint)Svc.ClientState.TerritoryType).ConfigureAwait(false) == territory.RowId)
                {
                    steps.Add($"You are in {zoneName} already.");
                    return new { zone = zoneName };
                }
                await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
                if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                    await RouteWith(zoneName, c => MappingTheRealmBridge.ToTerritory(territory.RowId, c), steps, ct).ConfigureAwait(false);
                else
                {
                    PlayerGuide.Ask(PlayerGuidance.GoToZone(zoneName), $"Waiting for you to go to {zoneName}");
                    steps.Add($"Asked you to go to {zoneName}.");
                    try
                    {
                        await WaitFor(() => Svc.ClientState.TerritoryType == territory.RowId, ct).ConfigureAwait(false);
                        await WaitUntilSettled(ct).ConfigureAwait(false);
                        steps.Add($"You arrived in {zoneName}.");
                    }
                    finally { PlayerGuide.Done(); }
                }
                return new { zone = zoneName };
            }

            case "npc":
            {
                await Npcs.Warm().ConfigureAwait(false);
                var (territory, quests) = await Game.Run(() => ((uint)Svc.ClientState.TerritoryType, Npcs.Snapshot())).ConfigureAwait(false);
                var found = await Task.Run(() => Npcs.Find(name!, territory, zone, quests), ct).ConfigureAwait(false)
                            ?? throw new ToolException(zone is null ? $"No NPC is named '{name}'."
                                                                    : $"No NPC named '{name}' stands in a zone matching '{zone}' that the game data knows of. " +
                                                                      "Without 'zone', MappingTheRealm also looks for NPCs the game data does not place.");
                var ward = args.UInt("ward") is { } wd ? (int)wd : (int?)null;
                if (found.Spot is { } spot)
                {
                    if (ward is not null && spot.Territory == 0)
                        throw new ToolException($"The game data does not say where {spot.Name} stands, so 'ward' cannot be used for them.");
                    return await GoToNpc(spot, steps, ct, ward, workarounds).ConfigureAwait(false);
                }
                // Several NPCs of the name, none placed: one loaded around the player is the one; otherwise it would be a guess.
                var ids = found.Unplaced.ToHashSet();
                return await WalkTo(found.Name, o => ids.Contains(o.BaseId), steps, ct, float.MaxValue, workarounds).ConfigureAwait(false)
                       ?? throw new ToolException($"{ids.Count} NPCs are named {found.Name}, and the game data does not say where they stand, so the nearest " +
                                                  $"cannot be told. Go near one first, or name one by its id ({string.Join(", ", found.Unplaced.Take(6))}).");
            }

            case "object":
            {
                bool Named(IGameObject o) => o.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase) || Game.Matches(o.Name.TextValue, name);
                var ward = args.UInt("ward") is { } wd ? (int)wd : (int?)null;
                if (ward is not null && !await Game.Run(() => IsHousingDistrict(Svc.ClientState.TerritoryType)).ConfigureAwait(false))
                    throw new ToolException("'ward' is for an object in a housing district, and you are not in one. Go there first (destination plot or zone).");
                // Any loaded one, however far (an aetheryte 146 yalms off was missed with the 120-yalm limit), else one the zone has.
                // In another ward of a housing district, the loaded ones are this ward's.
                var loadedAreThere = ward is null || await Game.Run(() => CurrentWard() == ward).ConfigureAwait(false);
                return (loadedAreThere ? await WalkTo(name!, Named, steps, ct, float.MaxValue, workarounds).ConfigureAwait(false) : null)
                       ?? await ObjectInZone(name!, ward, steps, ct).ConfigureAwait(false)
                       ?? throw new ToolException($"No object named '{name}' in this zone.");
            }

            case "summoning_bell":
            {
                if (await Game.Run(RetainerUi.Visiting).ConfigureAwait(false) is { } visiting)
                    throw new ToolException(XivMcp.Ui.RetainerNavigation.AwayFromHome(visiting, await Game.Run(() => Excel.Name(Svc.PlayerState.HomeWorld)).ConfigureAwait(false)));
                if (await WalkTo("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } here) return here;
                // This zone's nearest bell without teleporting, else the nearest anywhere by travel cost (bell_in_zone: MappingTheRealm's
                // nearest bell has no "this zone only" choice and, without teleports, rides across zone borders; the zone's layout knows
                // its bells).
                if (!preferredBell && await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                {
                    if (await ZoneBell(workarounds, steps, ct).ConfigureAwait(false) is { } inZone) return inZone;
                    if (await TravelToNearest(InteractionTools.BellObjectIds, "the nearest summoning bell", steps, ct).ConfigureAwait(false) &&
                        await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } nearest)
                        return nearest;
                }
                var preference = config.PreferredBellLocation;
                try
                {
                    await TravelTo(preference, steps, ct).ConfigureAwait(false);
                    if (await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } bell) return bell;
                }
                catch (ToolException e) when (preference != "inn")
                {
                    // This character has no such property (another character's preference): the inn has a bell for everyone.
                    steps.Add(e.Message);
                }
                if (preference != "inn")
                {
                    steps.Add("No summoning bell at that property; going to the inn instead.");
                    await TravelTo("inn", steps, ct).ConfigureAwait(false);
                    if (await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } innBell) return innBell;
                }
                throw new ToolException("No summoning bell found at the destination.");
            }

            case "company_chest":
            {
                // Every free company's chest opens at any company chest (a Twin Adder headquarters' opened a Maelstrom company's,
                // 2026-12-07); the rank's Chest Access decides what may be done there.
                var standing = await Shopping.CompanyStatus.Read(open: false, ct).ConfigureAwait(false)
                               ?? throw new ToolException("The character is not in a free company, so there is no company chest to use.");
                if (standing.Rights is { Chest: false })
                    throw new ToolException("Your rank in the free company has No Access to every part of the company chest (Chest Access in its authorizations).");
                if (await WalkTo("Company Chest", IsCompanyChest, steps, ct) is { } here) return here;
                // The cities' chests (Grand Company headquarters, markets): this zone's without teleporting, else the nearest by travel cost.
                if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                {
                    if (await InZone(CompanyChestIds.Value, "Company Chest", IsCompanyChest, Integrations.MappingTheRealmWorkarounds.ChestInZone,
                                     workarounds, steps, ct).ConfigureAwait(false) is { } inZone) return inZone;
                    if (await TravelToNearest([.. CompanyChestIds.Value], "the nearest company chest", steps, ct).ConfigureAwait(false) &&
                        await WalkToWhenLoaded("Company Chest", IsCompanyChest, steps, ct).ConfigureAwait(false) is { } nearest)
                        return nearest;
                }
                // Without MappingTheRealm: the company's own house (Lifestream), whose chest the house's layout doesn't place.
                await TravelTo("fc", steps, ct).ConfigureAwait(false);
                if (await WalkToWhenLoaded("Company Chest", IsCompanyChest, steps, ct) is { } inHouse) return inHouse;
                // Many free companies keep the chest in the workshop rather than in the house itself.
                steps.Add("No company chest in the house; looking in the workshop.");
                await TravelTo("workshop", steps, ct).ConfigureAwait(false);
                return await WalkToWhenLoaded("Company Chest", IsCompanyChest, steps, ct)
                       ?? throw new ToolException("Neither the FC house nor its workshop has a company chest.");
            }

            case "workshop":
            {
                if (await WalkTo("Voyage Control Panel", IsObject(VoyagePanelIds), steps, ct) is { } here) return here;
                await TravelTo("workshop", steps, ct).ConfigureAwait(false);
                return await WalkToWhenLoaded("Voyage Control Panel", IsObject(VoyagePanelIds), steps, ct)
                       ?? throw new ToolException("Arrived at the workshop, but no voyage control panel was found.");
            }

            case "fc_house": await TravelTo("fc", steps, ct).ConfigureAwait(false); return await Where().ConfigureAwait(false);
            default: await TravelTo(destination, steps, ct).ConfigureAwait(false); return await Where().ConfigureAwait(false);
        }
    }

    /// <summary>To an NPC in the free company's workshop (the credit exchange's mammet): into the workshop, then a walk.</summary>
    internal static async Task GoToWorkshopNpc(uint npc, string name, List<string> steps, CancellationToken ct)
    {
        if (await WalkTo(name, o => o.BaseId == npc, steps, ct).ConfigureAwait(false) is not null) return;
        await TravelTo("workshop", steps, ct).ConfigureAwait(false);
        if (await WalkToWhenLoaded(name, o => o.BaseId == npc, steps, ct).ConfigureAwait(false) is null)
            throw new ToolException($"Arrived at the workshop, but {name} is not there.");
    }

    /// <summary>
    /// Travel to "lifestream" (Lifestream's property priority), "inn", "fc", "home", "apartment" or "workshop": with Lifestream, or by
    /// asking the player to go there and waiting.
    /// </summary>
    private static async Task TravelTo(string where, List<string> steps, CancellationToken ct)
    {
        // Lifestream's inn shortcut has no check for being in an inn room: it would teleport out to the city's aetheryte and walk back in.
        if (where == "inn" && await Game.Run(() => CurrentIntendedUse() == XivMcp.Maps.PlayerGuidance.InnUse).ConfigureAwait(false))
        {
            steps.Add("Already in an inn room.");
            return;
        }
        if (!LifestreamLoaded)
        {
            await GuidePlace(where, steps, ct).ConfigureAwait(false);
            return;
        }
        IDisposable? travelling = null;
        using var stopTravelStatus = new XivMcp.Windows.Ui.Popper(() => travelling?.Dispose());
        // Lifestream can ignore the request (right after a quest turn-in, say) and the wait below then "settles" at once: check the
        // zone really changed, ask again twice, and fail clearly instead of reporting an arrival that never happened.
        var (startZone, startUse) = await Game.Run(() => (Svc.ClientState.TerritoryType, CurrentIntendedUse())).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false) && await Recovery.Run(ct).ConfigureAwait(false) is { } freed)
                steps.AddRange(freed.Actions);
            await Game.RunLoggedIn(() =>
            {
                EnsureCanTravel();
                switch (where)
                {
                    case "inn": GoToInn(); break;
                    case "fc": EnsureOwns(HasFcHouse, "a free company house"); GoToProperty(PropertyType.FC, HouseEnterMode.Enter_house); break;
                    case "workshop": EnsureOwns(HasFcHouse, "a free company house"); GoToProperty(PropertyType.FC, HouseEnterMode.Enter_workshop); break;
                    case "home": EnsureOwns(HasHouse, "a private house"); GoToProperty(PropertyType.Home, HouseEnterMode.Enter_house); break;
                    case "apartment": EnsureOwns(HasApartment, "an apartment"); GoToProperty(PropertyType.Apartment, HouseEnterMode.Enter_house); break;
                    default: GoToProperty(PropertyType.Auto, HouseEnterMode.Enter_house); break; // Lifestream's own property priority
                }
                return true;
            }).ConfigureAwait(false);
            steps.Add($"Lifestream: travelling to {(where == "lifestream" ? "your preferred property (Lifestream's priority list)" : where)}.");
            travelling ??= TravelStatus(where switch { "lifestream" or "inn" => "an inn room", "fc" => "your free company house", _ => $"your {where}" });

            await Task.Delay(2000, ct).ConfigureAwait(false);
            await WaitUntilSettled(ct).ConfigureAwait(false);
            var now = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
            if (!XivMcp.Maps.PlayerGuidance.PropertyTripFailed(startZone, startUse, now)) break;
            if (attempt == 3)
                throw new ToolException($"Lifestream did not travel to {where}: still in {await Game.Run(ZoneName).ConfigureAwait(false)} after three tries.");
            steps.Add("Lifestream did not leave the zone; asking again.");
            await Task.Delay(3000, ct).ConfigureAwait(false);
        }

        if (where == "workshop" && !await InWorkshop().ConfigureAwait(false) && await Game.Run(() => CanMoveToWorkshop).ConfigureAwait(false))
        {
            await Game.Run(() => { MoveToWorkshop(); return true; }).ConfigureAwait(false);
            steps.Add("Lifestream: moving into the workshop.");
            await WaitUntilSettled(ct).ConfigureAwait(false);
        }
        steps.Add($"Arrived in {await Game.Run(ZoneName).ConfigureAwait(false)}.");
    }

    /// <summary>Waits for Lifestream to finish and the zone to be loaded and stable.</summary>
    internal static async Task WaitUntilSettled(CancellationToken ct)
    {
        await Task.Delay(1500, ct).ConfigureAwait(false);
        var stableSince = DateTime.MaxValue;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var settled = await Game.Run(() => !LifestreamBusy && Svc.Objects.LocalPlayer is not null &&
                                               !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51] &&
                                               !Svc.Condition[ConditionFlag.Casting]).ConfigureAwait(false);
            if (!settled) stableSince = DateTime.MaxValue;
            else if (stableSince == DateTime.MaxValue) stableSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - stableSince > TimeSpan.FromSeconds(2)) return;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="WalkTo"/> right after arriving somewhere: the zone's objects appear a moment after it has loaded, so it looks for
    /// a few seconds before giving up.
    /// </summary>
    private static async Task<object?> WalkToWhenLoaded(string label, Func<IGameObject, bool> match, List<string> steps, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (true)
        {
            if (await WalkTo(label, match, steps, ct).ConfigureAwait(false) is { } found) return found;
            if (DateTime.UtcNow > deadline) return null;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string StepsSoFar(List<string> steps) => steps.Count == 0 ? "" : " Steps so far: " + string.Join(" ", steps);

    /// <summary>
    /// Right after gathering, a cast or a zone change the character is busy for a moment (a job's next step starts at once),
    /// so wait a little for that to pass before refusing.
    /// </summary>
    private static async Task WaitUntilFreeToTravel(CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
                return;
            }
            catch (ToolException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits until the character has not been casting for a second (up to 15 seconds): a teleport asked for during a cast is refused.
    /// A cast can still begin right after; travel asks again when refused.
    /// Casts often come in a row right after a step, e.g. Saucy registering the cards that just dropped, one item use each.
    /// </summary>
    private static async Task WaitOutCasts(CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        var freeSince = DateTime.UtcNow;
        while (DateTime.UtcNow < until)
        {
            if (await Game.Run(() => Svc.Condition[ConditionFlag.Casting]).ConfigureAwait(false)) freeSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - freeSince >= TimeSpan.FromSeconds(1)) return;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    internal static void EnsureCanTravel()
    {
        InventoryActionTools.EnsureNotBusy();
        if (Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95])
            throw new ToolException("Can't navigate while in a duty.");
    }

    private static void EnsureOwns(bool? owns, string what)
    {
        if (owns == false) throw new ToolException($"This character doesn't have {what} (according to Lifestream).");
    }

    internal static void StopAll()
    {
        Svc.Framework.RunOnFrameworkThread(() => { StopMoving(); LifestreamAbort(); MappingTheRealmBridge.Stop(); });
    }

    private static Task<object> Where() => Game.Run<object>(() => new { zone = ZoneName() });

    private static string ZoneName() =>
        Excel.Name(Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.PlaceName ?? default) ?? Svc.ClientState.TerritoryType.ToString();

    /// <summary>In the FC workshop: a housing interior (intended use 14, shared with houses and apartments) with a voyage control panel.</summary>
    private static Task<bool> InWorkshop() =>
        Game.Run(() => Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.TerritoryIntendedUse.RowId == XivMcp.Maps.PlayerGuidance.HousingInteriorUse
                       && Svc.Objects.Any(o => VoyagePanelIds.Value.Contains(o.BaseId)));

    private static bool SafeBool(Func<bool> f)
    {
        try { return f(); }
        catch { return false; }
    }

    private static Func<IGameObject, bool> IsObject(Lazy<HashSet<uint>> ids) => o => ids.Value.Contains(o.BaseId);

    /// <summary>All event objects sharing a reference object's name (so every chest/panel variant is found, in any client language).</summary>
    private static Lazy<HashSet<uint>> SameNameAs(uint referenceId) => new(() =>
    {
        var names = Svc.Data.GetExcelSheet<EObjName>();
        var reference = names.GetRowOrDefault(referenceId)?.Singular.ExtractText();
        return reference is null ? [referenceId] : names.Where(e => e.Singular.ExtractText().Equals(reference, StringComparison.OrdinalIgnoreCase)).Select(e => e.RowId).ToHashSet();
    });

    private static readonly Lazy<HashSet<uint>> CompanyChestIds = SameNameAs(2000470);

    /// <summary>A company chest: in the free company's house or workshop, or one of those the cities place. Framework thread.</summary>
    internal static bool IsCompanyChest(IGameObject o) => CompanyChestIds.Value.Contains(o.BaseId);
    internal static readonly Lazy<HashSet<uint>> VoyagePanelIds = SameNameAs(2011587);
}

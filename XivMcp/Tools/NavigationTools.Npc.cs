using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;
using static XivMcp.Util.Navigation;

namespace XivMcp.Tools;

/// <summary>
/// Travelling to an NPC anywhere in the world. With MappingTheRealm, it plans and travels the whole route; otherwise (or when its
/// route fails) XIV MCP's own travel: teleport (aetheryte or aethernet shard closest to the NPC), then walk. Without Lifestream or
/// vnavmesh, the player is asked to teleport or to walk to the map flag, and XIV MCP waits.
/// </summary>
internal static partial class NavigationTools
{

    /// <summary>A place where an NPC stands.</summary>
    internal sealed record NpcSpot(uint NpcId, string Name, uint Territory, uint Map, Vector3 Position, bool ExactHeight);

    /// <summary>An NPC spot from a zone and map coordinates (as Item Vendor Location reports them, on the zone's default map). Framework thread.</summary>
    internal static NpcSpot? FindNpc(uint npcId, uint territory, float mapX, float mapY)
    {
        if (territory == 0 || Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Map.ValueNullable is not { } map) return null;
        return new NpcSpot(npcId, ItemSourceTools.NpcName(npcId), territory, map.RowId, MapToWorld(map, mapX, mapY), false);
    }

    /// <summary>Map coordinates (as shown on the in-game map) → world X/Z. Y is unknown (0).</summary>
    internal static Vector3 MapToWorld(Map map, double x, double y)
    {
        var scale = map.SizeFactor / 100.0;
        double World(double c, short offset) => ((c - 1) * scale * 2048 / 41 - 1024) / scale - offset;
        return new Vector3((float)World(x, map.OffsetX), 0, (float)World(y, map.OffsetY));
    }

    /// <summary>World X/Z → map coordinates.</summary>
    internal static (double X, double Y) WorldToMap(Map map, Vector3 p)
    {
        var scale = map.SizeFactor / 100.0;
        double Coord(float w, short offset) => Math.Round(41 / scale * (((w + offset) * scale + 1024) / 2048) + 1, 1);
        return (Coord(p.X, map.OffsetX), Coord(p.Z, map.OffsetY));
    }

    /// <summary>Travels to an NPC and walks up to it. Returns where it ended up.</summary>
    internal static async Task<object> GoToNpc(NpcSpot spot, List<string> steps, CancellationToken ct)
    {
        await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
        await WaitOutCasts(ct).ConfigureAwait(false);
        if (await RouteWithMappingTheRealm(spot, steps, ct).ConfigureAwait(false) is { } routed) return routed;
        // Map positions have no height: the nearest shard (or the spot the player stands at) can be on a level the NPC can't be
        // walked to from. Then travel once more, by another aetheryte or shard.
        var tried = new HashSet<uint>();
        var unreachable = new HashSet<uint>();
        try
        {
            return await GoToNpcOnce(spot, steps, retry: false, tried, unreachable, ct).ConfigureAwait(false);
        }
        catch (ToolException ex) when (ex.Message.Contains("runs into an obstacle", StringComparison.Ordinal) ||
                                       ex.Message.StartsWith("vnavmesh could not find a path", StringComparison.Ordinal))
        {
            steps.Add($"{ex.Message} Travelling there by another aetheryte or shard.");
            return await GoToNpcOnce(spot, steps, retry: true, tried, unreachable, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Has MappingTheRealm take the character into range of the NPC when it is installed: it plans the whole route (aetherytes, the
    /// aethernet, zone doors, walking). Null when it is not installed or its route failed: XIV MCP's own travel takes over then. The
    /// last step up to the NPC is XIV MCP's, as with its own travel.
    /// </summary>
    private static async Task<object?> RouteWithMappingTheRealm(NpcSpot spot, List<string> steps, CancellationToken ct)
    {
        var (available, busy) = await Game.Run(() => (MappingTheRealmBridge.Available, MappingTheRealmBridge.IsPathing)).ConfigureAwait(false);
        if (!available) return null;
        if (busy) throw MappingTheRealmBridge.Busy();
        // A window that holds the character (a shop, the retainer list) keeps any route from starting.
        if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false) && await Recovery.Run(ct).ConfigureAwait(false) is { } freed)
            steps.AddRange(freed.Actions);
        phase = $"MappingTheRealm: travelling to {spot.Name}";
        try
        {
            // Map coordinates carry no height: then MappingTheRealm finds the NPC's placement in the zone itself.
            if (spot.ExactHeight) await MappingTheRealmBridge.ToInteractable(spot.Territory, spot.Position, spot.NpcId, ct).ConfigureAwait(false);
            else await MappingTheRealmBridge.ToInteractable(spot.Territory, spot.NpcId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new ToolException($"MappingTheRealm's route to {spot.Name} was stopped.");
        }
        catch (Exception ex)
        {
            steps.Add($"MappingTheRealm could not take you to {spot.Name} ({MappingTheRealmBridge.Reason(ex)}); XIV MCP travels there itself.");
            return null;
        }
        steps.Add($"MappingTheRealm took you to {spot.Name}.");
        return await WalkTo(spot.Name, o => o.BaseId == spot.NpcId, steps, ct).ConfigureAwait(false)
               ?? throw new ToolException($"You are where {spot.Name} should be, but the NPC is not there (it may only appear during a quest or event).");
    }

    private static async Task<object> GoToNpcOnce(NpcSpot spot, List<string> steps, bool retry, HashSet<uint> tried, HashSet<uint> unreachable,
                                                  CancellationToken ct)
    {
        // Already close enough to see it?
        if (!retry && await WalkTo(spot.Name, o => o.BaseId == spot.NpcId, steps, ct).ConfigureAwait(false) is { } near) return near;

        await TravelNear(spot, steps, ct, retry, tried, unreachable).ConfigureAwait(false);

        if (await WalkTo(spot.Name, o => o.BaseId == spot.NpcId, steps, ct).ConfigureAwait(false) is { } arrived) return arrived;

        // Not in sight yet: walk towards where it stands, then look again.
        if (!VnavmeshLoaded)
        {
            await GuideWalk(spot.Territory, spot.Position, spot.Name, ArriveRange + 2,
                () => Svc.Objects.Any(o => o.BaseId == spot.NpcId && Game.DistanceToPlayer(o.Position) <= ArriveRange + 1), steps, ct).ConfigureAwait(false);
            return await WalkTo(spot.Name, o => o.BaseId == spot.NpcId, steps, ct).ConfigureAwait(false)
                   ?? throw new ToolException($"You are where {spot.Name} should be, but the NPC is not there (it may only appear during a quest or event).");
        }
        // Map coordinates carry no height: walk to the nearest reachable point at the player's height (the highest floor there can be
        // a roof in a city with several levels), and stop as soon as the NPC is close; the final approach uses its real position.
        if (spot.ExactHeight)
            await WalkTowardsExact(spot.Position, spot.Name, () => Svc.Objects.Any(o => o.BaseId == spot.NpcId && Game.DistanceToPlayer(o.Position) < 20), steps, ct).ConfigureAwait(false);
        else
            await WalkTowards(spot.Position, spot.Name, () => Svc.Objects.Any(o => o.BaseId == spot.NpcId && Game.DistanceToPlayer(o.Position) < 20), steps, ct).ConfigureAwait(false);
        return await WalkTo(spot.Name, o => o.BaseId == spot.NpcId, steps, ct).ConfigureAwait(false)
               ?? throw new ToolException($"Arrived where {spot.Name} should be, but the NPC isn't there (it may only appear during a quest or event).");
    }

    /// <summary>
    /// Gets into the zone of <paramref name="spot"/>, near it: with Lifestream by teleport or aethernet, otherwise by asking the player
    /// to teleport and waiting. Does nothing when walking from where the player is would be as quick.
    /// </summary>
    /// <param name="unreachable">In a zone with its own aethernet, the shards the player could not walk to, so a retry boards elsewhere.</param>
    internal static async Task TravelNear(NpcSpot spot, List<string> steps, CancellationToken ct, bool retry = false, ICollection<uint>? tried = null,
                                          ICollection<uint>? unreachable = null)
    {
        // Zones with their own aethernet that the Aetheryte sheet does not list (the Firmament, Cosmic Exploration, Eureka, Bozja, ...).
        // The field operations among them (Eureka, Bozja, Zadnor, the Occult Crescent) are duties (Eureka Anemos sets BoundByDuty and
        // BoundByDuty56), where EnsureCanTravel refuses before this runs.
        var shards = await Task.Run(() => ShardNetworks.Of(spot.Territory), ct).ConfigureAwait(false);
        if (shards.Count > 0)
        {
            if (await Game.Run(() => Svc.ClientState.TerritoryType != spot.Territory).ConfigureAwait(false))
            {
                var entry = await Task.Run(() => ShardNetworks.Entry(spot.Territory), ct).ConfigureAwait(false)
                            ?? throw new ToolException(await Task.Run(() => ShardNetworks.IsDuty(spot.Territory), ct).ConfigureAwait(false)
                                ? $"{TerritoryName(spot.Territory)} is a duty: enter it through the game first. XIV MCP does not travel or walk inside a duty."
                                : $"{TerritoryName(spot.Territory)} has no aetheryte to travel to; go there first, then retry.");
                await EnterThroughAethernet(spot, entry.Aetheryte, entry.Quest, steps, ct).ConfigureAwait(false);
            }
            await CrossZone(spot, shards, steps, ct, retry, tried, unreachable).ConfigureAwait(false);
            return;
        }

        // The zone's layout is read the first time it is needed; read it here, not on the framework thread.
        await Task.Run(() => ZoneLayout.Warm(spot.Territory), ct).ConfigureAwait(false);
        var plan = await Game.Run(() => PlanTeleport(spot, retry, tried)).ConfigureAwait(false);
        if (plan is null && retry) throw new ToolException($"No other attuned aetheryte or aethernet shard leads to {spot.Name}.");
        if (plan is { } chosen) tried?.Add(chosen.AetheryteId);
        if (plan is null) steps.Add(await Game.Run(() => WalkReason(spot)).ConfigureAwait(false));
        if (plan is not null && !LifestreamLoaded)
            await GuideTeleport(plan.Value.AetheryteId, plan.Value.Shard, spot.Territory, steps, ct).ConfigureAwait(false);
        else if (plan is not null)
        {
            // A window that holds the character (the retainer list AutoRetainer's retainer sense opens at a bell, a shop, a
            // conversation) makes the teleport fail silently: close it first.
            if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false) && await Recovery.Run(ct).ConfigureAwait(false) is { } freed)
                steps.AddRange(freed.Actions);
            phase = $"travelling to {plan.Value.Label}";
            // Lifestream can't leave an inn room, and "/li <shard>" can pick another city's shard of the same name: then the game's
            // own teleport goes to the right city first.
            var exit = await Game.Run(() =>
            {
                var sheet = Svc.Data.GetExcelSheet<Aetheryte>();
                var target = sheet.GetRow(plan.Value.AetheryteId);
                uint? city = plan.Value.Shard && target.AethernetGroup != 0 &&
                             sheet.FirstOrDefault(a => a.IsAetheryte && a.AethernetGroup == target.AethernetGroup) is { RowId: not 0 } c ? c.RowId : null;
                var ambiguous = false;
                if (plan.Value.Shard && target.AethernetGroup != 0)
                {
                    var here = Svc.ClientState.TerritoryType;
                    var inCity = CityZonesOf(target.AethernetGroup).Contains(here);
                    var shared = sheet.Any(a => a.RowId != target.RowId && a.AethernetName.RowId != 0 && a.AethernetGroup != target.AethernetGroup &&
                                                string.Equals(Excel.Name(a.AethernetName), plan.Value.Label, StringComparison.OrdinalIgnoreCase));
                    ambiguous = shared && !inCity;
                }
                return (Plan: XivMcp.Maps.InnExit.Plan(CurrentIntendedUse(), plan.Value.AetheryteId, plan.Value.Shard, city, ambiguous),
                        CityName: city is { } id ? Excel.Name(sheet.GetRow(id).PlaceName) : null,
                        FromInn: CurrentIntendedUse() == XivMcp.Maps.PlayerGuidance.InnUse);
            }).ConfigureAwait(false);
            if (exit.Plan.Teleport is { } first)
            {
                var room = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
                var teleported = await Game.Run(() => GameTeleport(first)).ConfigureAwait(false);
                var whereTo = exit.CityName ?? plan.Value.Label;
                if (!teleported) throw new ToolException($"The teleport to {whereTo} was refused (is the aetheryte attuned, is there enough gil?).");
                steps.Add(exit.FromInn ? $"Teleported out of the inn room to {whereTo}." : $"Teleported to {whereTo} (other cities have a shard named {plan.Value.Label} too).");
                await WaitForTeleport(room, whereTo, ct).ConfigureAwait(false);
                if (!exit.Plan.ThenAethernet)
                {
                    if (await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false) != spot.Territory)
                        throw new ToolException($"Ended up in {await Game.Run(() => TerritoryName(Svc.ClientState.TerritoryType)).ConfigureAwait(false)} instead of {TerritoryName(spot.Territory)}.");
                    return;
                }
            }
            // Lifestream can ignore a request made right after the previous trip or shop (the wait then settles at once, still in
            // the starting zone): when the zone didn't change at all, ask again, up to three times.
            var startZone = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
            for (var attempt = 1; ; attempt++)
            {
                var ok = await Game.Run(() =>
                {
                    try
                    {
                        // "/li <aethernet shard>" teleports to that city's aetheryte, walks to it and takes the aethernet.
                        if (plan.Value.Shard) { Svc.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(plan.Value.Label); return true; }
                        return Svc.PluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(plan.Value.AetheryteId, 0);
                    }
                    catch (Exception ex) { Svc.Log.Warning($"[MCP] Lifestream travel failed: {ex.Message}"); return false; }
                }).ConfigureAwait(false);
                if (!ok && attempt < 3)
                {
                    // Refused while casting: a cast can begin after the wait above (Saucy registers dropped cards a moment after
                    // its run ends), so wait it out and ask again.
                    steps.Add("Lifestream refused the trip; waiting out casts and asking again.");
                    await WaitOutCasts(ct).ConfigureAwait(false);
                    continue;
                }
                if (!ok) throw new ToolException($"Lifestream could not travel to {plan.Value.Label} (is the aetheryte attuned?).");
                steps.Add($"Lifestream: {(plan.Value.Shard ? "aethernet" : "teleport")} to {plan.Value.Label}.");
                await Task.Delay(2000, ct).ConfigureAwait(false);
                await WaitUntilSettled(ct).ConfigureAwait(false);
                var now = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
                if (now != startZone || now == spot.Territory || attempt == 3) break;
                steps.Add("Lifestream did not leave the zone; asking again.");
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
            if (await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false) != spot.Territory)
                throw new ToolException($"Ended up in {await Game.Run(() => TerritoryName(Svc.ClientState.TerritoryType)).ConfigureAwait(false)} instead of {TerritoryName(spot.Territory)}.");
        }
    }

    /// <summary>Waits until a teleport that was accepted has left the zone <paramref name="from"/> (30 seconds at most), and the new zone has loaded.</summary>
    private static async Task WaitForTeleport(uint from, string whereTo, CancellationToken ct)
    {
        var left = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false) == from)
        {
            if (DateTime.UtcNow > left) throw new ToolException($"The teleport to {whereTo} did not happen (interrupted?).");
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        await WaitUntilSettled(ct).ConfigureAwait(false);
    }

    /// <summary>Teleports with the game's own teleport, as the Teleport window does. Framework thread.</summary>
    private static unsafe bool GameTeleport(uint aetheryteId) =>
        FFXIVClientStructs.FFXIV.Client.Game.UI.Telepo.Instance()->Teleport(aetheryteId, 0);

    private static async Task WaitForMesh(CancellationToken ct)
    {
        var waited = DateTime.UtcNow;
        while (!await Game.Run(() => NavReady).ConfigureAwait(false))
        {
            if (DateTime.UtcNow - waited > TimeSpan.FromSeconds(90)) throw new ToolException("vnavmesh did not finish building the navmesh for this zone.");
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Why travel walks instead of teleporting: how far the player is, and the nearest aetheryte or shard with a known position. In a zone
    /// with its own network (<paramref name="network"/>), the shards the player can use, and the jump that would have been the best one.
    /// </summary>
    private static string WalkReason(NpcSpot spot, IReadOnlyList<XivMcp.Maps.Shard>? network = null, IReadOnlyList<XivMcp.Maps.Shard>? usable = null)
    {
        if (network is { Count: > 0 } && Svc.Objects.LocalPlayer is { } me)
        {
            var walk = Flat(me.Position, spot.Position);
            usable ??= network;
            if (usable.Count < 2)
                return $"Walking: {walk:0} yalms to {spot.Name}; {usable.Count} of the zone's {network.Count} aethernet shards can be used by this character.";
            var board = usable.MinBy(s => Flat(s.Position, me.Position))!;
            var end = usable.Where(s => s.Id != board.Id).MinBy(s => Flat(s.Position, spot.Position))!;
            return $"Walking: {walk:0} yalms to {spot.Name}; the aethernet would not save enough (nearest shard {board.Name} is " +
                   $"{Flat(board.Position, me.Position):0} yalms away, {end.Name} is {Flat(end.Position, spot.Position):0} yalms from {spot.Name}).";
        }
        var known = Svc.Data.GetExcelSheet<Aetheryte>()
            .Where(a => a.Territory.RowId == spot.Territory && (a.IsAetheryte || a.AethernetName.RowId != 0))
            .Select(a => (Name: a.IsAetheryte ? Excel.Name(a.PlaceName) : Excel.Name(a.AethernetName), Pos: AetherytePosition(a), Usable: Usable(a)))
            .ToList();
        var located = known.Where(k => k.Pos is not null).Select(k => (k.Name, k.Usable, Distance: Flat(k.Pos!.Value, spot.Position))).OrderBy(k => k.Distance).ToList();
        var attuned = located.Where(k => k.Usable).ToList();
        var player = Svc.Objects.LocalPlayer is { } p ? Flat(p.Position, spot.Position) : float.NaN;
        var nearer = located.Count > 0 && !located[0].Usable ? $" {located[0].Name} is nearer ({located[0].Distance:0} yalms) but not attuned." : "";
        return $"Walking: {player:0} yalms to {spot.Name}; " + (located.Count == 0
            ? $"none of the zone's {known.Count} aetherytes/shards has a known position."
            : attuned.Count == 0
                ? $"none of the zone's aetherytes/shards near it is attuned.{nearer}"
                : $"nearest attuned is {attuned[0].Name} ({attuned[0].Distance:0} yalms from it; {located.Count} of {known.Count} located).{nearer}");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, IReadOnlySet<uint>> CityZoneCache = new();

    /// <summary>The zones of an aethernet group that are its city (<see cref="XivMcp.Maps.AetheryteAccess.CityZones"/>).</summary>
    private static IReadOnlySet<uint> CityZonesOf(uint group) => CityZoneCache.GetOrAdd(group, g =>
        XivMcp.Maps.AetheryteAccess.CityZones(Svc.Data.GetExcelSheet<Aetheryte>()
            .Where(o => o.AethernetGroup == g && o.Territory.RowId != 0).GroupBy(o => o.Territory.RowId)
            .Select(z => new XivMcp.Maps.AethernetZone(z.Key,
                Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(z.Key)?.TerritoryIntendedUse.RowId ?? 0, z.Any(o => o.IsAetheryte)))));

    /// <summary>
    /// Whether the character can travel to this aetheryte or shard now: attuned, and a shard outside the player's city only when its
    /// city's aetheryte is attuned too (<see cref="XivMcp.Maps.AetheryteAccess.Usable"/>). Framework thread.
    /// </summary>
    private static unsafe bool Usable(Aetheryte a)
    {
        var ui = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        bool Unlocked(uint id) => ui == null || ui->IsAetheryteUnlocked(id);
        if (a.IsAetheryte || a.AethernetGroup == 0) return Unlocked(a.RowId);
        var city = Svc.Data.GetExcelSheet<Aetheryte>().FirstOrDefault(o => o.IsAetheryte && o.AethernetGroup == a.AethernetGroup);
        return XivMcp.Maps.AetheryteAccess.Usable(false, Unlocked(a.RowId), city.RowId == 0 || Unlocked(city.RowId),
                                                  CityZonesOf(a.AethernetGroup).Contains(Svc.ClientState.TerritoryType));
    }

    /// <summary>
    /// The aetheryte or aethernet shard to use, or null to just walk: the one nearest to the NPC in its zone, unless the player is
    /// already in that zone and closer than it.
    /// </summary>
    private static (uint AetheryteId, string Label, bool Shard)? PlanTeleport(NpcSpot spot, bool retry = false, ICollection<uint>? tried = null)
    {
        var rows = Svc.Data.GetExcelSheet<Aetheryte>()
            .Where(a => a.Territory.RowId == spot.Territory && (a.IsAetheryte || a.AethernetName.RowId != 0))
            .ToDictionary(a => a.RowId);
        var inZone = Svc.ClientState.TerritoryType == spot.Territory;
        var player = inZone ? Svc.Objects.LocalPlayer?.Position : null;
        if (rows.Count == 0)
            return inZone ? null : throw new ToolException($"{TerritoryName(spot.Territory)} has no aetheryte to travel to; go there first, then retry.");

        var options = rows.Values.Select(a => AetherytePosition(a) is { } pos
                ? new XivMcp.Maps.TeleportOption(a.RowId, a.IsAetheryte, Flat(pos, spot.Position), player is { } pp ? Flat(pos, pp) : null, Usable(a))
                : new XivMcp.Maps.TeleportOption(a.RowId, a.IsAetheryte, null, null, Usable(a)))
            .ToList();
        if (!inZone && XivMcp.Maps.TeleportPick.NoneAttuned(options))
            throw new ToolException($"This character cannot teleport to {TerritoryName(spot.Territory)} yet: none of its aetherytes is attuned (an aethernet shard also needs its city's aetheryte). Go there once and attune to it (some places open with a quest), then retry.");
        var choice = XivMcp.Maps.TeleportPick.Choose(options, player is { } pl ? Flat(pl, spot.Position) : null, retry, tried ?? []);
        if (choice is not { } c) return null;
        var best = rows[c.Id];
        if (best.IsAetheryte) return (best.RowId, Excel.Name(best.PlaceName) ?? $"aetheryte {best.RowId}", false);
        return (best.RowId, Excel.Name(best.AethernetName) ?? $"aethernet {best.RowId}", true);
    }

    /// <summary>
    /// Reads, off the framework thread, the layouts of the zones that <see cref="AetherytePosition"/> will look at for this aetheryte or
    /// shard: its own zone and that of its city's main aetheryte.
    /// </summary>
    internal static Task WarmLayouts(uint aetheryteId, CancellationToken ct) => Task.Run(() =>
    {
        var sheet = Svc.Data.GetExcelSheet<Aetheryte>();
        if (sheet.GetRowOrDefault(aetheryteId) is not { } row) return;
        ZoneLayout.Warm(row.Territory.RowId);
        if (row.AethernetGroup != 0 && sheet.FirstOrDefault(a => a.IsAetheryte && a.AethernetGroup == row.AethernetGroup) is { RowId: not 0 } city)
            ZoneLayout.Warm(city.Territory.RowId);
    }, ct);

    internal static Vector3? AetherytePosition(Aetheryte a)
    {
        Vector3? level = null;
        foreach (var l in a.Level)
            if (l.RowId != 0 && l.ValueNullable is { } row) { level = new Vector3(row.X, row.Y, row.Z); break; }
        return XivMcp.Maps.AetheryteSpot.Choose(ZoneLayout.Aetheryte(a.Territory.RowId, a.RowId), level, () => MarkerPosition(a));
    }

    /// <summary>Where the map marks an aetheryte or shard that has no object in its zone's layout and no Level row.</summary>
    private static Vector3? MarkerPosition(Aetheryte a)
    {
        // Shards have no map of their own: their marker is on the zone's map. Aetheryte markers point at the aetheryte (data type 3);
        // shard markers are plain markers named after the shard (in Solution Nine: data type 0, the aethernet icon, the shard's place
        // name), and in the cities such a name usually labels the district rather than the shard.
        // A shard's Map is row 0, which exists (an empty default row): only take a map that is really set.
        if ((a.Map.RowId != 0 ? a.Map.ValueNullable : a.Territory.ValueNullable?.Map.ValueNullable) is not { } map) return null;
        bool Points(MapMarker m) => m.DataType is 3 or 4 && m.DataKey.RowId == a.RowId;
        // The marker's place name is a different PlaceName row with the same text (e.g. "Nexus Arcade" 4647 vs the shard's 4738).
        var shardName = a.IsAetheryte ? null : Excel.Name(a.AethernetName);
        bool Named(MapMarker m) => !string.IsNullOrEmpty(shardName) && m.PlaceNameSubtext.RowId != 0
                                   && string.Equals(Excel.Name(m.PlaceNameSubtext), shardName, StringComparison.OrdinalIgnoreCase);
        var onMap = Svc.Data.GetSubrowExcelSheet<MapMarker>().GetRowOrDefault(map.MapMarkerRange);
        var found = onMap?.Where(Points).Select(m => (MapMarker?)m).FirstOrDefault()
                    ?? onMap?.Where(Named).Select(m => (MapMarker?)m).FirstOrDefault()
                    ?? Svc.Data.GetSubrowExcelSheet<MapMarker>().SelectMany(m => m).Where(Points).Select(m => (MapMarker?)m).FirstOrDefault();
        if (found is not { } marker) return null;
        // MapMarker X/Y are map pixels (0-2048).
        var scale = map.SizeFactor / 100f;
        return new Vector3((marker.X - 1024) / scale - map.OffsetX, 0, (marker.Y - 1024) / scale - map.OffsetY);
    }

    /// <summary>Where a map shows markers with this icon (world X/Z; Y unknown, 0). Framework thread.</summary>
    internal static List<Vector3> MarkerPositions(uint mapId, uint icon)
    {
        if (Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(mapId) is not { } map) return [];
        if (Svc.Data.GetSubrowExcelSheet<MapMarker>().GetRowOrDefault(map.MapMarkerRange) is not { } markers) return [];
        var scale = map.SizeFactor / 100f;
        return markers.Where(m => m.Icon == icon)
            .Select(m => new Vector3((m.X - 1024) / scale - map.OffsetX, 0, (m.Y - 1024) / scale - map.OffsetY)).ToList();
    }

    /// <summary>
    /// Walks towards a spot in the current zone that is too far away to be loaded as an object yet (its height unknown), until
    /// the path ends or <paramref name="seen"/> is true; without vnavmesh the player is asked to walk there.
    /// </summary>
    internal static async Task WalkTowards(Vector3 position, string label, Func<bool> seen, List<string> steps, CancellationToken ct)
    {
        var territory = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
        if (!VnavmeshLoaded)
        {
            await GuideWalk(territory, position, label, 10f, seen, steps, ct).ConfigureAwait(false);
            return;
        }
        await WaitForMesh(ct).ConfigureAwait(false);
        var target = await Game.Run(() =>
            Ipc<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPointReachable", position with { Y = PlayerHeight() }, 10f, 60f)
            ?? position).ConfigureAwait(false);
        await WalkTowardsExact(target, label, seen, steps, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Walks to a point whose height is known until the path ends or <paramref name="seen"/> is true; stops when the walk no longer
    /// gets closer (running into a wall keeps the path "running").
    /// </summary>
    private static async Task WalkTowardsExact(Vector3 target, string label, Func<bool> seen, List<string> steps, CancellationToken ct)
    {
        await WaitForMesh(ct).ConfigureAwait(false);
        if (!await StartPath(target, 3f, steps, ct).ConfigureAwait(false))
            throw new ToolException($"vnavmesh could not find a path to {label}.");
        steps.Add($"vnavmesh: walking towards {label}.");
        phase = $"walking to {label}";
        await Task.Delay(500, ct).ConfigureAwait(false);
        var approach = new Maps.Approach(TimeSpan.FromSeconds(4));
        while (await Game.Run(() => PathRunning && !seen()).ConfigureAwait(false))
        {
            // Computing a long path takes a while before the character moves: only judge progress while it walks.
            if (!await Game.Run(() => PathWalking).ConfigureAwait(false))
            {
                approach = new Maps.Approach(TimeSpan.FromSeconds(4));
                await Task.Delay(250, ct).ConfigureAwait(false);
                continue;
            }
            var (distance, left) = await Game.Run(() => Svc.Objects.LocalPlayer is { } p ? (Flat(p.Position, target), PathLeft(p.Position)) : (float.MaxValue, null))
                .ConfigureAwait(false);
            if (approach.Stalled(left ?? distance, DateTime.UtcNow))
            {
                await Game.Run(() => { StopMoving(); return true; }).ConfigureAwait(false);
                throw new ToolException($"Stuck on the way to {label} ({distance:0} yalms away): the path runs into an obstacle.");
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        await Game.Run(() => { StopMoving(); return true; }).ConfigureAwait(false);
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    internal static string TerritoryName(uint territory) =>
        Excel.Name(Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName ?? default) ?? $"territory {territory}";

    private static TResult? Ipc<T1, T2, T3, TResult>(string name, T1 a, T2 b, T3 c)
    {
        try { return Svc.PluginInterface.GetIpcSubscriber<T1, T2, T3, TResult>(name).InvokeFunc(a, b, c); }
        catch (Exception ex) { Svc.Log.Debug($"IPC {name} failed: {ex.Message}"); return default; }
    }
}

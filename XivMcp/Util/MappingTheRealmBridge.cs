using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc.Exceptions;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// MappingTheRealm (the travel plugin Questionable 16 moves with), through its IPC by name (IPC/MappingTheRealmIpc.cs in its repo;
/// the plugin is AGPL, so none of its code is copied). Every move XIV MCP makes is one of its routes: it plans the way across and
/// inside zones (aetherytes, the aethernet, zone doors, lifts, mount and flight by its own settings, walking on its own navigation
/// mesh) and travels it. Route calls return a task that ends when the travel is done or fails with MappingTheRealm's reason; one
/// route runs at a time, and Stop only ends a route XIV MCP started. The calls use the shapes of MappingTheRealm 2: every route ends
/// with movement options, which have to be passed even when null (null = its own settings; see <see cref="Options"/>), and the
/// interactable routes take a range before them. Its API number started again at 1 with version 2 (1.0.0.24 had 10), so the
/// plugin's version decides whether it is new enough.
/// </summary>
internal static class MappingTheRealmBridge
{
    public const string InternalName = "MappingTheRealm";

    /// <summary>The range to stop in for an interactable: 0 is the game's own interaction range.</summary>
    public const float InteractionRange = 0f;

    public static bool Loaded => PluginCompat.IsLoaded(InternalName);

    /// <summary>
    /// The gil every route must leave the player (the "Always keep" gil amount in /xivmcp), or null for none: MappingTheRealm then
    /// leaves out teleports that would spend below it. Set by the plugin at start.
    /// </summary>
    public static Func<int?> GilReserve { get; set; } = () => null;

    /// <summary>
    /// The options a route call passes. MappingTheRealm's MovementOptions, by its field names (Dalamud's IPC carries them over by name);
    /// a field left null keeps the player's own MappingTheRealm setting, and with nothing set the call passes null as before.
    /// </summary>
    private sealed class MovementOptions
    {
        public bool? StayInZone { get; init; }
        public bool? UseAetherytes { get; init; }
        public bool? UseFlight { get; init; }
        public int? MinimumGilReserve { get; init; }
    }

    /// <param name="teleports">False: no teleports for this route (the aethernet, mount and walking only).</param>
    /// <param name="flight">False: no flying for this route (MappingTheRealm lands first when the character flies).</param>
    /// <param name="stayInZone">True: a route that would leave the zone fails, and a nearest search only looks in it.</param>
    private static object? Options(bool teleports = true, bool flight = true, bool stayInZone = false)
    {
        var reserve = GilReserve();
        if (teleports && flight && !stayInZone && reserve is null) return null;
        return new MovementOptions
        {
            StayInZone = stayInZone ? true : null, UseAetherytes = teleports ? null : false, UseFlight = flight ? null : false, MinimumGilReserve = reserve,
        };
    }

    /// <summary>
    /// Loaded, new enough (<see cref="Integrations.PluginGuide.MinVersions"/>) and answering on its IPC; an older one is not used.
    /// Framework thread.
    /// </summary>
    public static bool Available =>
        Integrations.PluginGuide.Drives(InternalName, PluginCompat.Version(InternalName)) &&
        Svc.PluginInterface.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion").HasFunction;

    /// <summary>A MappingTheRealm route is moving the character (any plugin's). Framework thread.</summary>
    public static bool IsPathing => Says("MappingTheRealm.IsPathing");

    /// <summary>
    /// MappingTheRealm moves the character: on a route, or on a plain walk outside one (a plugin's over the vnavmesh channels, which it
    /// answers while vnavmesh is off, or the player's own). It starts no route during either. Framework thread.
    /// </summary>
    public static bool Moving => IsPathing || Says("MappingTheRealm.IsMoving");

    private static bool Says(string channel)
    {
        try { return Loaded && Svc.PluginInterface.GetIpcSubscriber<bool>(channel).InvokeFunc(); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Into <paramref name="range"/> of an NPC or object (its base id) in a zone (0: the game's interaction range; above 0: yalms to the
    /// loaded object). With a position, the placement there; without one, MappingTheRealm looks the id up in the zone itself.
    /// </summary>
    /// <param name="teleports">False: no teleports for this route (the aethernet, mount and walking only).</param>
    /// <param name="flight">False: no flying for this route.</param>
    public static Task ToInteractable(uint territory, Vector3? position, uint baseId, float range, CancellationToken ct, bool teleports = true,
                                      bool flight = true) =>
        position is { } at
            ? Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, float, object?, Task>("MappingTheRealm.PathToInteractable")
                .InvokeFunc(territory, at, baseId, range, Options(teleports, flight)), ct)
            : Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, uint, float, object?, Task>("MappingTheRealm.PathToInteractableById")
                .InvokeFunc(territory, baseId, range, Options(teleports, flight)), ct);

    /// <summary>
    /// Into reach of an NPC (its ENpc id) wherever MappingTheRealm has it placed, its placement in the current zone first. For an NPC
    /// the game data does not place (many town NPCs only stand in their zone's layout).
    /// </summary>
    public static Task ToEnpc(uint enpcId, CancellationToken ct, bool flight = true) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, object?, Task>("MappingTheRealm.PathToEnpc").InvokeFunc(enpcId, Options(flight: flight)), ct);

    /// <summary>To a place in a zone, into the game's interaction range of whichever of these NPCs or objects is there.</summary>
    public static Task ToAnyInteractable(uint territory, Vector3 position, uint[] baseIds, CancellationToken ct, bool flight = true) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint[], object?, Task>("MappingTheRealm.PathToAnyInteractable")
            .InvokeFunc(territory, position, baseIds, Options(flight: flight)), ct);

    /// <summary>
    /// To reachable ground within <paramref name="radius"/> of a point in a zone; <paramref name="withHeight"/> false measures on the
    /// ground only (map positions have no height).
    /// </summary>
    public static Task ToArea(uint territory, Vector3 centre, float radius, bool withHeight, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, float, bool, object?, Task>("MappingTheRealm.PathToArea")
            .InvokeFunc(territory, centre, radius, withHeight, Options()), ct);

    /// <summary>Into a zone (wherever MappingTheRealm's route into it ends).</summary>
    public static Task ToTerritory(uint territory, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, object?, Task>("MappingTheRealm.PathToTerritory").InvokeFunc(territory, Options()), ct);

    /// <summary>To a plot's placard in a ward of a housing district (wards 1-30, plots 1-60; 31-60 are the subdivision's).</summary>
    public static Task ToHousingPlot(uint territory, int ward, int plot, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, int, int, object?, Task>("MappingTheRealm.PathToHousingPlot")
            .InvokeFunc(territory, ward, plot, Options()), ct);

    /// <summary>Into the game's interaction range of an NPC or object near a position, in a given ward of a housing district.</summary>
    public static Task ToHousingInteractable(uint territory, Vector3 position, uint baseId, int ward, CancellationToken ct, bool flight = true) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, int, object?, Task>("MappingTheRealm.PathToHousingInteractable")
            .InvokeFunc(territory, position, baseId, ward, Options(flight: flight)), ct);

    /// <summary>
    /// To a world of the region (World Visit), through the World Visit hub set in MappingTheRealm; done once the character is on that
    /// world (at once when already there). Data Center Travel to another region is not World Visit, and not MappingTheRealm's.
    /// </summary>
    public static Task VisitWorld(uint worldId, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Task>("MappingTheRealm.VisitWorld").InvokeFunc(worldId), ct);

    /// <summary>
    /// Whether MappingTheRealm has a way from the player to a place (its transport graph: unlocked zones, attuned aetherytes, the gil
    /// reserve; no live navmesh check). Null when it can't be asked. Moves nothing.
    /// </summary>
    public static async Task<bool?> CanReach(uint territory, Vector3 position, CancellationToken ct)
    {
        var query = await Game.Run(() =>
        {
            if (!Available) return null;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, CancellationToken, object?, Task<bool>>("MappingTheRealm.CanReach")
                    .InvokeFunc(territory, position, ct, Options());
            }
            catch (Exception ex)
            {
                Svc.Log.Warning($"[MCP] MappingTheRealm.CanReach: {ex.Message}");
                return null;
            }
        }).ConfigureAwait(false);
        if (query is null) return null;
        try { return await query.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Svc.Log.Warning($"[MCP] MappingTheRealm.CanReach failed: {Reason(ex)}");
            return null;
        }
    }

    /// <summary>
    /// To the nearest of these event objects, by route cost across every zone MappingTheRealm knows them in; with
    /// <paramref name="thisZone"/>, only those of the current zone, and without teleporting.
    /// </summary>
    public static Task ToNearest(uint[] eventObjects, CancellationToken ct, bool thisZone = false) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint[], object?, Task>("MappingTheRealm.PathToNearestEobj")
            .InvokeFunc(eventObjects, Options(teleports: !thisZone, stayInZone: thisZone)), ct);

    /// <summary>
    /// Which of these places is nearest by MappingTheRealm's travel cost estimate from where the character is: its index, or -1 when
    /// none can be reached or it can't be asked. Moves nothing.
    /// </summary>
    public static async Task<int> Closest((uint Territory, Vector3 Position)[] places, CancellationToken ct)
    {
        if (places.Length == 0) return -1;
        var query = await Game.Run(() =>
        {
            if (!Available) return null;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<(uint, Vector3)[], CancellationToken, Task<int>>("MappingTheRealm.FindClosestDestination")
                    .InvokeFunc(places, ct);
            }
            catch (Exception ex)
            {
                Svc.Log.Warning($"[MCP] MappingTheRealm.FindClosestDestination: {ex.Message}");
                return null;
            }
        }).ConfigureAwait(false);
        if (query is null) return -1;
        try { return await query.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Svc.Log.Warning($"[MCP] MappingTheRealm.FindClosestDestination failed: {Reason(ex)}");
            return -1;
        }
    }

    /// <summary>Ends the route XIV MCP started, if one runs. Framework thread.</summary>
    public static void Stop()
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop").InvokeAction(); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] MappingTheRealm.Stop: {ex.Message}"); }
    }

    /// <summary>
    /// Ends whatever MappingTheRealm moves the character for, other plugins' routes and walks too, with its own command: over its IPC a
    /// plugin only ends its own route. Framework thread.
    /// </summary>
    public static void StopForAnyone()
    {
        if (Available) Svc.Commands.ProcessCommand("/mtr stop");
    }

    /// <summary>Starts a route on the framework thread and waits for it; cancelling stops it.</summary>
    private static async Task Route(Func<Task> start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var route = await Game.Run(() => Start(start)).ConfigureAwait(false);
        await using var stop = ct.Register(() => Svc.Framework.RunOnFrameworkThread(Stop));
        await route.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls a route. When a newer MappingTheRealm no longer takes the call in this shape, the reason says so (and the log has
    /// Dalamud's details) instead of Dalamud's argument count. Framework thread.
    /// </summary>
    private static Task Start(Func<Task> start)
    {
        try { return start(); }
        catch (Exception ex) when (ex is IpcLengthMismatchError or IpcTypeMismatchError)
        {
            var version = PluginCompat.Version(InternalName);
            Svc.Log.Warning($"[MCP] MappingTheRealm {version} refused a route call: {ex.Message}");
            throw new InvalidOperationException($"its IPC changed in {version}, which this XIV MCP does not know yet", ex);
        }
    }

    /// <summary>A log of the MappingTheRealm workarounds one tool call uses, with the installed version. Framework thread.</summary>
    public static Integrations.WorkaroundLog NewLog() => new(InternalName, PluginCompat.Version(InternalName));

    /// <summary>The log's report for a tool's answer, or null when no workaround was used.</summary>
    public static Integrations.WorkaroundReport? Used(Integrations.WorkaroundLog log) => log.Report() is { Used.Count: > 0 } report ? report : null;

    /// <summary>Why a route failed, from the task's exception, for the steps and errors.</summary>
    public static string Reason(Exception ex) => (ex is AggregateException { InnerException: { } inner } ? inner : ex).Message;

    public static ToolException Busy() =>
        new("MappingTheRealm is moving the character for another plugin (Questionable, say). Stop that first, then try again.");
}

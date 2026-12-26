using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using XivMcp.Jobs;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The one way XIV MCP moves the character: a MappingTheRealm route, across zones and inside one alike (it takes the aetherytes, the
/// aethernet, zone doors and lifts, and mounts and flies by its own settings). Without MappingTheRealm, XIV MCP puts the flag on the
/// map, asks the player to go there and waits (NavigationTools.Guided). A route that fails is the step's error, with MappingTheRealm's
/// reason: XIV MCP has no travel of its own to fall back on.
/// </summary>
internal static partial class NavigationTools
{
    /// <summary>
    /// Travels to an NPC anywhere in the world and gets into reach of it. Returns where it ended up. With <paramref name="ward"/>
    /// (1-30), an NPC or object in a housing district is gone to in that ward (each ward has the same layout). <paramref name="workarounds"/>
    /// counts a second try on the ground (<see cref="RouteToReach"/>).
    /// </summary>
    internal static async Task<object> GoToNpc(NpcSpot spot, List<string> steps, CancellationToken ct, int? ward = null,
                                               Integrations.WorkaroundLog? workarounds = null)
    {
        var ids = spot.Ids;
        await Npcs.Warm().ConfigureAwait(false);
        // An NPC the story has not put up for the player stands there untargetable: no trip. One the game lets the player target nearby
        // is there, whatever the story check says.
        if (await Game.RunLoggedIn(() =>
            {
                EnsureCanTravel();
                return Nearest(o => ids.Contains(o.BaseId)) is null ? Npcs.NotThere(ids, Npcs.Quests) : null;
            }).ConfigureAwait(false) is { } notThere)
            throw new ToolException($"{notThere}, so XIV MCP did not travel.");
        await WaitOutCasts(ct).ConfigureAwait(false);
        bool Is(IGameObject o) => ids.Contains(o.BaseId);
        if (ward is not null && !await Game.Run(() => IsHousingDistrict(spot.Territory)).ConfigureAwait(false))
            throw new ToolException($"'ward' is for a place in a housing district; {spot.Name} stands in {TerritoryName(spot.Territory)}.");
        var otherWard = ward is { } w && await Game.Run(() => CurrentWard() != w).ConfigureAwait(false);
        if (otherWard || !await Game.Run(() => Nearest(Is) is { Distance: <= ArriveRange + 0.5f }).ConfigureAwait(false))
        {
            if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
                await Untargetable(spot.Name, Is, () => RouteToReach(ward is { } inWard ? $"{spot.Name} in ward {inWard}" : spot.Name, (flight, c) => ward is { } wardNo
                    ? MappingTheRealmBridge.ToHousingInteractable(spot.Territory, spot.Position, spot.NpcId, wardNo, c, flight)
                    : !spot.ExactHeight
                    // No exact place (an NPC the game data does not place): MappingTheRealm finds the NPC by id.
                    ? MappingTheRealmBridge.ToEnpc(spot.NpcId, c, flight)
                    : ids.Count > 1
                        ? MappingTheRealmBridge.ToAnyInteractable(spot.Territory, spot.Position, [.. ids], c, flight)
                        : MappingTheRealmBridge.ToInteractable(spot.Territory, spot.Position, spot.NpcId, MappingTheRealmBridge.InteractionRange, c, flight: flight),
                    Is, steps, ct, workarounds, spot.Territory == 0 ? null : (spot.Territory, spot.Position))).ConfigureAwait(false);
            else if (spot.Territory == 0)
                throw new ToolException($"The game data does not say where {spot.Name} stands, so going there needs MappingTheRealm. Go there, then call again.");
            else
                await GuideWalk(spot.Territory, spot.Position, spot.Name, ArriveRange + 2,
                    () => Svc.Objects.Any(o => Is(o) && Game.DistanceToPlayer(o.Position) <= ArriveRange + 1), steps, ct).ConfigureAwait(false);
        }
        return await Arrived(Is, steps, ct).ConfigureAwait(false)
               ?? throw (await Game.Run(() => UntargetableNear(Is)).ConfigureAwait(false)
                   ? HereButUntargetable(spot.Name)
                   : new ToolException($"You are where {spot.Name} should be, but the NPC is not there (it may only appear during a quest or event)."));
    }

    /// <summary>
    /// A route that fails right by the NPC because it cannot be targeted (MappingTheRealm then reports a long path log): one short reason
    /// instead. The route's own reason goes to the log.
    /// </summary>
    private static async Task Untargetable(string name, Func<IGameObject, bool> match, Func<Task> route)
    {
        try { await route().ConfigureAwait(false); }
        catch (ToolException e)
        {
            if (!await Game.Run(() => UntargetableNear(match)).ConfigureAwait(false)) throw;
            Svc.Log.Information($"[MCP] {e.Message}");
            throw HereButUntargetable(name);
        }
    }

    /// <summary>
    /// A matching object is loaded close by but cannot be targeted, and no other match there can (Eulmore's two Aymarks always stand on
    /// one spot, one of them untargetable). Framework thread.
    /// </summary>
    private static bool UntargetableNear(Func<IGameObject, bool> match) =>
        Svc.Objects.Any(o => match(o) && !o.IsTargetable && Game.DistanceToPlayer(o.Position) <= UntargetableRange)
        && Game.NearestTargetable(match, UntargetableRange) is null;

    private const float UntargetableRange = 10f;

    private static ToolException HereButUntargetable(string name) =>
        new($"{name} stands here, but the game does not let you target them now (a quest, an event or the story has not put them up for you)");

    /// <summary>
    /// Gets into reach of the nearest matching object loaded in this zone, within <paramref name="range"/> (default 120 yalms, so a bell
    /// far off doesn't win over a better one elsewhere). Null when there is none. <paramref name="workarounds"/> counts a second try on
    /// the ground (<see cref="RouteToReach"/>).
    /// </summary>
    internal static async Task<object?> WalkTo(string label, Func<IGameObject, bool> match, List<string> steps, CancellationToken ct,
                                               float range = LocalSearchRange, Integrations.WorkaroundLog? workarounds = null)
    {
        var target = await Game.RunLoggedIn(() => Nearest(match, range)).ConfigureAwait(false);
        if (target is not { } t) return null;
        if (t.Distance > ArriveRange + 0.5f)
        {
            var territory = await Game.Run(() => (uint)Svc.ClientState.TerritoryType).ConfigureAwait(false);
            if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
            {
                if (t.Interactable)
                    await RouteToReach(t.Name, (flight, c) => MappingTheRealmBridge.ToInteractable(territory, t.Position, t.BaseId,
                        MappingTheRealmBridge.InteractionRange, c, flight: flight), match, steps, ct, workarounds, (territory, t.Position)).ConfigureAwait(false);
                else
                    await RouteWith(t.Name, c => MappingTheRealmBridge.ToArea(territory, t.Position, ArriveRange, true, c), steps, ct,
                        (territory, t.Position)).ConfigureAwait(false);
            }
            else
                await GuideWalk(territory, t.Position, t.Name, ArriveRange + 1,
                    () => Svc.Objects.Any(o => match(o) && Game.DistanceToPlayer(o.Position) <= ArriveRange + 1), steps, ct).ConfigureAwait(false);
        }
        return await Arrived(match, steps, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Travels to ground within <paramref name="radius"/> of a map position (no height) in a zone. Shown the way, the player is there
    /// within that radius or once <paramref name="arrived"/> holds.
    /// </summary>
    internal static async Task TravelToArea(uint territory, Vector3 centre, float radius, string label, List<string> steps, CancellationToken ct,
                                            Func<bool>? arrived = null)
    {
        await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
        if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
            await RouteWith(label, c => MappingTheRealmBridge.ToArea(territory, centre, radius, false, c), steps, ct, (territory, centre)).ConfigureAwait(false);
        else
            await GuideWalk(territory, centre, label, radius, arrived, steps, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// To the nearest of these event objects in any zone, by route cost (MappingTheRealm only); with <paramref name="thisZone"/>, only
    /// this zone's, without teleporting. False without MappingTheRealm.
    /// </summary>
    /// <param name="onStopped">Called when the route was stopped from outside rather than failed.</param>
    internal static async Task<bool> TravelToNearest(uint[] eventObjects, string label, List<string> steps, CancellationToken ct, bool thisZone = false,
                                                     Action? onStopped = null)
    {
        await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
        if (!await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false)) return false;
        await RouteWith(label, c => MappingTheRealmBridge.ToNearest(eventObjects, c, thisZone), steps, ct, onStopped: onStopped).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Steps right up to an object or player in this zone (when talking from where the character stands was ignored). False when
    /// MappingTheRealm is not there to do it.
    /// </summary>
    internal static async Task<bool> StepUpTo(nint address, float range, CancellationToken ct)
    {
        var found = await Game.Run(() => Svc.Objects.FirstOrDefault(o => o.Address == address) is { } o && MappingTheRealmBridge.Available &&
                                          !MappingTheRealmBridge.Moving
            ? ((uint)Svc.ClientState.TerritoryType, o.Position, o.BaseId, IsInteractable(o), o.Name.TextValue)
            : default((uint, Vector3, uint, bool, string)?)).ConfigureAwait(false);
        if (found is not var (territory, position, baseId, interactable, name)) return false;
        using var stepping = CallStatus.Push($"Stepping up to {name}", Activities.Walk);
        try
        {
            await (interactable
                ? MappingTheRealmBridge.ToInteractable(territory, position, baseId, range, ct)
                : MappingTheRealmBridge.ToArea(territory, position, range, true, ct)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Svc.Log.Information($"[MCP] MappingTheRealm could not step up to {name}: {MappingTheRealmBridge.Reason(ex)}");
            return false;
        }
    }

    /// <summary>
    /// Runs one MappingTheRealm route for XIV MCP: refused while it already moves the character; a window that holds the
    /// character (a shop, the retainer list) is closed first, since no route starts with it open. A failed route is the step's error.
    /// </summary>
    /// <param name="goal">Where the route ends, when known: the status then shows the distance left once in that zone.</param>
    /// <param name="onStopped">Called when the route was stopped from outside (stop_navigation, the player) rather than failed.</param>
    private static async Task RouteWith(string label, Func<CancellationToken, Task> route, List<string> steps, CancellationToken ct,
                                        (uint Territory, Vector3 At)? goal = null, Action? onStopped = null)
    {
        if (await Game.Run(() => MappingTheRealmBridge.Moving).ConfigureAwait(false)) throw MappingTheRealmBridge.Busy();
        if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false) && await Recovery.Run(ct).ConfigureAwait(false) is { } freed)
            steps.AddRange(freed.Actions);
        using var travelling = TravelStatus(label, goal?.Territory, goal?.At);
        try
        {
            await route(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            onStopped?.Invoke();
            throw new ToolException($"MappingTheRealm's route to {label} was stopped.");
        }
        catch (Exception ex) when (ex is not ToolException)
        {
            throw new ToolException($"MappingTheRealm could not take you to {label}: {MappingTheRealmBridge.Reason(ex)}");
        }
        steps.Add($"MappingTheRealm took you to {label}.");
    }

    /// <summary>
    /// A route into reach of an NPC or object (<paramref name="route"/> takes whether it may fly), tried once more on the ground when it
    /// fails close by: flying in, MappingTheRealm can land on a ledge above the NPC with no way down (Tataroga, Mor Dhona). Then it goes
    /// back to where the character came into the zone (flying allowed, to get off the ledge) and walks there without flying
    /// (<see cref="Integrations.MappingTheRealmWorkarounds.WalkAfterBadLanding"/>). Not when the route was stopped or failed elsewhere.
    /// </summary>
    private static async Task RouteToReach(string label, Func<bool, CancellationToken, Task> route, Func<IGameObject, bool> match,
                                           List<string> steps, CancellationToken ct, Integrations.WorkaroundLog? workarounds,
                                           (uint Territory, Vector3 At)? goal = null)
    {
        var entries = new ZoneEntries();
        void Watch(IFramework _)
        {
            if (!Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51] && Svc.Objects.LocalPlayer is { } self)
                entries.Seen(Svc.ClientState.TerritoryType, self.Position);
        }
        var stopped = false;
        ToolException failed;
        await Game.Run(() => { Svc.Framework.Update += Watch; return true; }).ConfigureAwait(false);
        try
        {
            await RouteWith(label, c => route(true, c), steps, ct, goal, () => stopped = true).ConfigureAwait(false);
            return;
        }
        catch (ToolException e) when (!stopped && !ct.IsCancellationRequested)
        {
            failed = e;
        }
        finally
        {
            await Game.Run(() => { Svc.Framework.Update -= Watch; return true; }).ConfigureAwait(false);
        }
        var (territory, player, target, zone) = await Game.Run(() => ((uint)Svc.ClientState.TerritoryType, Svc.Objects.LocalPlayer?.Position,
            Game.NearestTargetable(match, LocalSearchRange)?.Position, ZoneName())).ConfigureAwait(false);
        if (player is not { } at || target is not { } there || !GroundRetry.Worth(at, there) || entries.Of(territory) is not { } entry) throw failed;
        Svc.Log.Information($"[MCP] {failed.Message} Trying again on the ground from where the character came into {zone}.");
        workarounds?.Used(Integrations.MappingTheRealmWorkarounds.WalkAfterBadLanding);
        steps.Add($"MappingTheRealm stopped out of reach of {label}; going again on the ground from where you came into {zone}.");
        try
        {
            if (GroundRetry.GoBackFirst(at, entry))
                await RouteWith($"where you came into {zone}", c => MappingTheRealmBridge.ToArea(territory, entry, GroundRetry.AtEntry, true, c),
                    steps, ct, (territory, entry)).ConfigureAwait(false);
            await RouteWith($"{label} on the ground", c => route(false, c), steps, ct, goal).ConfigureAwait(false);
        }
        catch (ToolException e) when (!ct.IsCancellationRequested)
        {
            throw new ToolException($"{failed.Message} Going again on the ground from where you came into {zone} failed too: {e.Message}");
        }
    }

    /// <summary>
    /// Once there: gets off the mount for the talk. Null when no matching object is loaded. Reach is MappingTheRealm's judgement (the
    /// game's own interaction check, which counts both sizes and so allows more than a fixed distance), or the guide's.
    /// </summary>
    private static async Task<object?> Arrived(Func<IGameObject, bool> match, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => Nearest(match)).ConfigureAwait(false) is null) return null;
        await GetOffMount(steps, ct).ConfigureAwait(false);
        var (name, distance, zone) = await Game.Run(() => Nearest(match) is { } t ? (t.Name, t.Distance, ZoneName()) : ("", float.MaxValue, ZoneName())).ConfigureAwait(false);
        steps.Add($"At {name} ({distance:0.#} yalms).");
        return new { name, distance = MathF.Round(distance, 1), zone, next = $"interact_with_object \"{name}\"" };
    }

    private readonly record struct Target(string Name, Vector3 Position, float Distance, uint BaseId, bool Interactable);

    /// <summary>The nearest matching, targetable object within <paramref name="range"/> (default <see cref="LocalSearchRange"/>). Framework thread.</summary>
    private static Target? Nearest(Func<IGameObject, bool> match, float range = LocalSearchRange) =>
        Game.NearestTargetable(match, range) is { } o && Svc.Objects.LocalPlayer is { } self
            ? new Target(o.Name.TextValue, o.Position, Vector3.Distance(o.Position, self.Position), o.BaseId, IsInteractable(o))
            : null;

    /// <summary>MappingTheRealm routes into reach of NPCs, event objects and aetherytes by base id; anything else (a player) by area.</summary>
    private static bool IsInteractable(IGameObject o) => o.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj or ObjectKind.Aetheryte;
}

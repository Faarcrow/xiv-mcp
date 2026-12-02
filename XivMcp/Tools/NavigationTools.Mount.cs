using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Getting off the mount before talking or using something, and the farm's own walks (Mount Roulette for longer ones, flying where the
/// zone allows it) until WahTools' hunting replaces them. Every other move is a MappingTheRealm route, which mounts by its own settings.
/// </summary>
internal static partial class NavigationTools
{
    private const uint MountRoulette = 9, Dismount = 23; // GeneralAction rows

    /// <summary>
    /// Starts a vnavmesh path to <paramref name="target"/>; mounts up first for a longer walk and flies where the zone allows it.
    /// Returns whether vnavmesh started the path.
    /// </summary>
    internal static async Task<bool> StartPath(Vector3 target, float range, List<string> steps, CancellationToken ct, bool forceMount = false)
    {
        // forceMount: walking didn't get there, so mount up to fly over the obstacle however short the way (only where flying is allowed).
        var choice = await Game.Run(() => forceMount && !Mounted && CanMount() && CanFly()
            ? MountChoice.Mount
            : Mounting.Choose(Game.DistanceToPlayer(target) ?? 0, true, Mounted, CanMount(), CanFly())).ConfigureAwait(false);
        if (choice == MountChoice.Mount)
        {
            await Game.Run(() => { unsafe { return ActionManager.Instance()->UseAction(ActionType.GeneralAction, MountRoulette); } }).ConfigureAwait(false);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!await Game.Run(() => Mounted).ConfigureAwait(false) && DateTime.UtcNow < until) await Task.Delay(200, ct).ConfigureAwait(false);
            if (await Game.Run(() => Mounted).ConfigureAwait(false)) steps.Add("Mounted up.");
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        var fly = await Game.Run(() => Mounting.Fly(Mounted, CanFly())).ConfigureAwait(false);
        if (fly) steps.Add("Flying.");
        return await Game.Run(() => Navigation.MoveCloseTo(target, range, fly)).ConfigureAwait(false);
    }

    /// <summary>Gets off the mount (landing first when flying), so the player can talk, fish or use things.</summary>
    internal static async Task GetOffMount(List<string> steps, CancellationToken ct)
    {
        if (!await Game.Run(() => Mounted).ConfigureAwait(false)) return;
        // While flying, Dismount first lands; pressing again during the descent would cancel it, so wait for each stage.
        for (var attempt = 0; attempt < 4 && await Game.Run(() => Mounted).ConfigureAwait(false); attempt++)
        {
            // Touching down plays a landing that counts as jumping, and Dismount is refused then ("Unable to execute command while
            // jumping"): wait for it to end first.
            var settle = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < settle && await Game.Run(() => Landing).ConfigureAwait(false))
                await Task.Delay(100, ct).ConfigureAwait(false);
            var flying = await Game.Run(() => InFlight).ConfigureAwait(false);
            await Game.Run(() => { unsafe { return ActionManager.Instance()->UseAction(ActionType.GeneralAction, Dismount); } }).ConfigureAwait(false);
            var until = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < until && await Game.Run(() => flying ? InFlight : Mounted).ConfigureAwait(false))
                await Task.Delay(200, ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        if (await Game.Run(() => Mounted).ConfigureAwait(false))
            throw new ToolException("Could not get off the mount here (the ground below may be water or too steep). Move a bit and try again.");
        // The landing goes on for a moment after the mount is gone, and the game refuses talking to anyone until it ends.
        var landed = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < landed && await Game.Run(() => Landing).ConfigureAwait(false))
            await Task.Delay(100, ct).ConfigureAwait(false);
        steps.Add("Got off the mount.");
    }

    private static bool Mounted => Svc.Condition[ConditionFlag.Mounted];

    private static bool InFlight => Svc.Condition[ConditionFlag.InFlight] || Svc.Condition[ConditionFlag.Diving];

    private static bool Landing => Svc.Condition[ConditionFlag.Jumping] || Svc.Condition[ConditionFlag.MountOrOrnamentTransition];

    private static unsafe bool CanMount() => ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, MountRoulette) == 0;

    /// <summary>The zone allows flying and the player has all its aether currents.</summary>
    private static unsafe bool CanFly()
    {
        if (Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType) is not { } t) return false;
        var set = t.AetherCurrentCompFlgSet.RowId;
        return set != 0 && PlayerState.Instance()->IsAetherCurrentZoneComplete(set);
    }
}

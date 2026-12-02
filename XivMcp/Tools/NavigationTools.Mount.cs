using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>Getting off the mount before talking or using something. Mounting and flying on the way are MappingTheRealm's.</summary>
internal static partial class NavigationTools
{
    private const uint Dismount = 23; // GeneralAction row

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
}

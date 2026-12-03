using System;
using System.Collections.Generic;
using System.Linq;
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
    private const uint DismountAction = 23; // GeneralAction row

    /// <summary>
    /// Gets off the mount (landing first when flying) and waits until the character has landed, so the player can talk, fish or use
    /// things. Off the mount already, it only waits for a drop still going on (a frame when nothing is).
    /// </summary>
    internal static async Task GetOffMount(List<string> steps, CancellationToken ct)
    {
        var mounted = await Game.Run(() => Mounted).ConfigureAwait(false);
        if (mounted) await Dismount(ct).ConfigureAwait(false);
        // The character drops from the mount for a moment after it is gone, and the game refuses talking to anyone until it lands
        // ("Unable to execute command while jumping"). Checked every frame, so the talk goes out the frame it has landed.
        var started = DateTime.UtcNow;
        var seen = new HashSet<string>();
        var now = await Game.Run(LandingStates).ConfigureAwait(false);
        while (now.Count > 0 && DateTime.UtcNow - started < TimeSpan.FromSeconds(3))
        {
            seen.UnionWith(now);
            now = await Svc.Framework.RunOnTick(LandingStates, delayTicks: 1, cancellationToken: ct).ConfigureAwait(false);
        }
        if (mounted || seen.Count > 0)
            Svc.Log.Information($"[MCP] Dismount: waited {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms {(mounted ? "after the mount was gone" : "for a landing")}" +
                                (seen.Count > 0 ? $" for {string.Join(", ", seen)}." : "; nothing was in the way."));
        if (mounted) steps.Add("Got off the mount.");
    }

    /// <summary>Presses Dismount until the mount is gone; throws when the ground below doesn't allow it.</summary>
    private static async Task Dismount(CancellationToken ct)
    {
        // While flying, Dismount first lands; pressing again during the descent would cancel it, so wait for each stage.
        for (var attempt = 0; attempt < 4 && await Game.Run(() => Mounted).ConfigureAwait(false); attempt++)
        {
            // Touching down plays a landing that counts as jumping, and Dismount is refused then ("Unable to execute command while
            // jumping"): wait for it to end first.
            var settle = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < settle && await Game.Run(() => LandingStates().Count > 0).ConfigureAwait(false))
                await Task.Delay(100, ct).ConfigureAwait(false);
            var flying = await Game.Run(() => InFlight).ConfigureAwait(false);
            await Game.Run(() => { unsafe { return ActionManager.Instance()->UseAction(ActionType.GeneralAction, DismountAction); } }).ConfigureAwait(false);
            var until = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < until && await Game.Run(() => flying ? InFlight : Mounted).ConfigureAwait(false))
                await Task.Delay(200, ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        if (await Game.Run(() => Mounted).ConfigureAwait(false))
            throw new ToolException("Could not get off the mount here (the ground below may be water or too steep). Move a bit and try again.");
    }

    private static bool Mounted => Svc.Condition[ConditionFlag.Mounted];

    private static bool InFlight => Svc.Condition[ConditionFlag.InFlight] || Svc.Condition[ConditionFlag.Diving];

    /// <summary>
    /// The conditions under which the game refuses an action or a talk while getting on or off a mount: "while jumping" (Jumping,
    /// Jumping61), "while mounting" (Mounting, Mounting71) and the mount transition.
    /// </summary>
    private static readonly ConditionFlag[] LandingConditions =
        [ConditionFlag.Jumping, ConditionFlag.Jumping61, ConditionFlag.Mounting, ConditionFlag.Mounting71, ConditionFlag.MountOrOrnamentTransition];

    /// <summary>
    /// What still stops the player from acting after getting on or off a mount: those conditions, and the character still dropping to
    /// the ground (Character.IsJumping). The drop sets none of the conditions: at E'bolaff on 2026-12-03 a talk 350 ms after the
    /// mount was gone, with every condition off, was refused "Unable to execute command while jumping" (LogMessage 7748).
    /// </summary>
    private static unsafe List<string> LandingStates()
    {
        var states = LandingConditions.Where(c => Svc.Condition[c]).Select(c => c.ToString()).ToList();
        if (Svc.Objects.LocalPlayer is { } self && ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)self.Address)->IsJumping())
            states.Add("falling");
        return states;
    }
}

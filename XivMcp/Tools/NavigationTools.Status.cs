using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using XivMcp.Jobs;
using XivMcp.Maps;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>A trip as the call's status: what the character is doing on the way, read from the game while the trip runs.</summary>
internal static partial class NavigationTools
{
    /// <summary>The navigate_to call running now, for get_navigation_status: its status says what the trip waits for.</summary>
    private static StatusSink? navigating;

    /// <summary>Teleport and Return: the casts that start a trip.</summary>
    private const uint TeleportAction = 5, ReturnAction = 6;

    /// <summary>
    /// Shows the trip to <paramref name="label"/> as the call's status until disposed: teleporting, loading, flying, riding or walking,
    /// with the distance on the ground once the character is in <paramref name="territory"/> (when given) and <paramref name="at"/> is known.
    /// </summary>
    internal static IDisposable TravelStatus(string label, uint? territory = null, Vector3? at = null)
    {
        var handle = CallStatus.Push($"Travelling to {label}", Activities.Walk);
        if (CallStatus.Current is null) return handle;
        var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            Vector3? last = null;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var (look, position) = await Game.Run(() => Look(territory, at, last)).ConfigureAwait(false);
                    last = position ?? last;
                    var (text, activity) = TravelPhase.Describe(look, label);
                    handle.Set(text, activity: activity);
                    await Task.Delay(500, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Svc.Log.Debug($"[MCP] Travel status: {ex.Message}");
                    return;
                }
            }
        });
        return new Stopper(stop, handle);
    }

    private sealed class Stopper(CancellationTokenSource stop, IDisposable handle) : IDisposable
    {
        public void Dispose()
        {
            stop.Cancel();
            handle.Dispose();
        }
    }

    /// <summary>The trip as the game shows it now. Framework thread.</summary>
    private static (TravelLook Look, Vector3? Position) Look(uint? territory, Vector3? at, Vector3? last)
    {
        var c = Svc.Condition;
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51] || Svc.Objects.LocalPlayer is not { } self)
            return (new TravelLook(true, false, false, false, false, null), null);
        var here = self.Position;
        var teleporting = self.IsCasting && self.CastActionId is TeleportAction or ReturnAction;
        var moving = last is { } before && MapMath.GroundDistance(before.X, before.Z, here.X, here.Z) > 0.2f;
        float? distance = at is { } goal && (territory is null || territory == Svc.ClientState.TerritoryType)
            ? (float)MapMath.GroundDistance(here.X, here.Z, goal.X, goal.Z)
            : null;
        return (new TravelLook(false, teleporting, c[ConditionFlag.InFlight] || c[ConditionFlag.Diving], c[ConditionFlag.Mounted], moving, distance), here);
    }
}

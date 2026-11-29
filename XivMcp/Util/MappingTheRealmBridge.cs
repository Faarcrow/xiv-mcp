using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc.Exceptions;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// MappingTheRealm (Knightmore's travel plugin, which Questionable 16 moves with), through its IPC by name (its docs/IPC.md; the
/// plugin has no license, so none of its code is copied): it plans a route across zones (aetherytes, the aethernet, zone doors,
/// walking with vnavmesh) and moves the character into range of an NPC or object. Route calls return a task that ends when the
/// travel is done or fails with MappingTheRealm's reason; one route runs at a time, and Stop only ends a route XIV MCP started.
/// The calls use the shapes of API 6 (MappingTheRealm 1.0.0.13): every route ends with movement options, which have to be passed
/// even when null, and the interactable routes take a range before them.
/// </summary>
internal static class MappingTheRealmBridge
{
    public const string InternalName = "MappingTheRealm";

    /// <summary>The API version whose call shapes this bridge uses.</summary>
    private const int Api = 6;

    /// <summary>The range to stop in for an interactable: 0 is the game's own interaction range.</summary>
    private const float InteractionRange = 0f;

    public static bool Loaded => PluginCompat.IsLoaded(InternalName);

    /// <summary>Loaded and answering on its IPC with API 6 or newer; an older one is not used. Framework thread.</summary>
    public static bool Available => ApiVersion >= Api;

    /// <summary>MappingTheRealm's IPC version; 0 when it is not loaded or does not answer. Framework thread.</summary>
    private static int ApiVersion
    {
        get
        {
            try { return Loaded ? Svc.PluginInterface.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion").InvokeFunc() : 0; }
            catch (Exception) { return 0; }
        }
    }

    /// <summary>A MappingTheRealm route is moving the character (any plugin's). Framework thread.</summary>
    public static bool IsPathing
    {
        get
        {
            try { return Loaded && Svc.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing").InvokeFunc(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Into interaction range of an NPC or object (its base id) placed at <paramref name="position"/> in a zone.</summary>
    public static Task ToInteractable(uint territory, Vector3 position, uint baseId, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, float, Options?, Task>("MappingTheRealm.PathToInteractable")
            .InvokeFunc(territory, position, baseId, InteractionRange, Options.FromSettings()), ct);

    /// <summary>Into interaction range of an NPC or object by its base id, wherever MappingTheRealm has it placed in the zone.</summary>
    public static Task ToInteractable(uint territory, uint baseId, CancellationToken ct) =>
        Route(() => Svc.PluginInterface.GetIpcSubscriber<uint, uint, float, Options?, Task>("MappingTheRealm.PathToInteractableById")
            .InvokeFunc(territory, baseId, InteractionRange, Options.FromSettings()), ct);

    /// <summary>Ends the route XIV MCP started, if one runs. Framework thread.</summary>
    public static void Stop()
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop").InvokeAction(); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] MappingTheRealm.Stop: {ex.Message}"); }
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
    /// Calls a route. When a newer MappingTheRealm no longer takes the call in the API 6 shape, the reason says so (and the log has
    /// Dalamud's details) instead of Dalamud's argument count. Framework thread.
    /// </summary>
    private static Task Start(Func<Task> start)
    {
        try { return start(); }
        catch (Exception ex) when (ex is IpcLengthMismatchError or IpcTypeMismatchError)
        {
            var version = ApiVersion;
            Svc.Log.Warning($"[MCP] MappingTheRealm API {version} refused a route call in the API {Api} shape: {ex.Message}");
            throw new InvalidOperationException($"its IPC changed in API {version}, which this XIV MCP does not know yet", ex);
        }
    }

    /// <summary>Why a route failed, from the task's exception, for the steps and errors.</summary>
    public static string Reason(Exception ex) => (ex is AggregateException { InnerException: { } inner } ? inner : ex).Message;

    public static ToolException Busy() =>
        new("MappingTheRealm is moving the character for another plugin (Questionable, say). Stop that first, then try again.");

    /// <summary>
    /// The per-route movement options of MappingTheRealm's IPC, with only the one XIV MCP sets; Dalamud hands it over by property name
    /// (as JSON). A choice left null, or no options at all, follows MappingTheRealm's own settings.
    /// </summary>
    private sealed class Options
    {
        public bool? UseMount { get; init; }

        /// <summary>No mount (and so no flight) when the player turned off "Ride a mount for longer walks" in /xivmcp.</summary>
        public static Options? FromSettings() =>
            Plugin.Instance?.Config.UseMountForWalks == false ? new Options { UseMount = false } : null;
    }
}

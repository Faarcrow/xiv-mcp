using System;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// WahTools (wah's fishing and hunting plugin, which Questionable 16 fishes with), through its IPC by name (IPC.md in its repo; the
/// plugin is AGPL, so none of its code is copied). Feesh catches a fish end to end: it switches to Fisher, buys missing bait (its
/// own setting), travels, waits for the fish's window, fishes, and keeps the catch from being discarded until it is released. It also
/// runs ocean fishing voyages. Hunter travels to a monster and kills it a number of times, fighting with Boss Mod or Wrath Combo (its
/// own setting). Every call is answered on the framework thread; a refusal is logged by WahTools with its reason.
/// </summary>
internal static class WahToolsBridge
{
    public const string InternalName = "WahTools";

    public static bool Loaded => PluginCompat.IsLoaded(InternalName);

    /// <summary>Any of WahTools' modules is working (fishing, a voyage, hunting). Never throws.</summary>
    public static bool Busy
    {
        get
        {
            try { return Loaded && Svc.PluginInterface.GetIpcSubscriber<bool>("WahTools.IsBusy").InvokeFunc(); }
            catch (Exception) { return false; }
        }
    }

    public static void Require()
    {
        if (!Loaded) throw new ToolException("WahTools is not loaded.");
    }

    // ------------------------------------------------------------------ Feesh: catching a fish

    /// <summary>
    /// Has Feesh catch <paramref name="amount"/> more of a fish (not ocean fish); with <paramref name="minCollectability"/> above 0 only
    /// collectables at or above it count. False when Feesh refused (busy, the fish has no reachable spot, no bait it may buy, ...).
    /// </summary>
    public static bool Catch(uint fishId, int amount, int minCollectability) => minCollectability > 0
        ? Svc.PluginInterface.GetIpcSubscriber<uint, int, int, bool>("WahTools.Feesh.CatchCollectable").InvokeFunc(fishId, amount, minCollectability)
        : Svc.PluginInterface.GetIpcSubscriber<uint, int, bool>("WahTools.Feesh.Catch").InvokeFunc(fishId, amount);

    /// <summary>Feesh's line about the catch: "Idle", "fishing …", "finishing …", then "done|partial|failed|stopped …[: why]".</summary>
    public static string CatchStatus()
    {
        try { return Svc.PluginInterface.GetIpcSubscriber<string>("WahTools.Feesh.CatchStatus").InvokeFunc(); }
        catch (Exception ex) { return $"unreadable: {ex.Message}"; }
    }

    /// <summary>Lets Feesh discard the fish it kept for XIV MCP's catch again (its own clean-up settings). Never throws.</summary>
    public static void ReleaseHeldFish()
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<bool>("WahTools.Feesh.ReleaseHeldFish").InvokeFunc(); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] WahTools.Feesh.ReleaseHeldFish: {ex.Message}"); }
    }

    /// <summary>Stops everything Feesh does (a catch, a voyage trip). Never throws.</summary>
    public static void StopFishing()
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<bool>("WahTools.Feesh.Stop").InvokeFunc(); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] WahTools.Feesh.Stop: {ex.Message}"); }
    }

    /// <summary>Calls <paramref name="handler"/> (fish, done) when a catch ends, possibly off the framework thread. Until disposed.</summary>
    public static IDisposable OnCatchDone(Action<uint, bool> handler) => Subscribe("WahTools.Feesh.CatchDone", handler);

    // ------------------------------------------------------------------ Feesh: ocean fishing

    /// <summary>The route for the next voyages: "Indigo" or "Ruby". False when refused.</summary>
    public static bool OceanRoute(bool ruby) =>
        Svc.PluginInterface.GetIpcSubscriber<string, bool>("WahTools.Feesh.Route").InvokeFunc(ruby ? "Ruby" : "Indigo");

    /// <summary>Goes to the ferry docks for the next boarding and fishes that voyage. False when refused (already aboard, a trip running).</summary>
    public static bool CatchTheBoat() => Svc.PluginInterface.GetIpcSubscriber<bool>("WahTools.Feesh.CatchTheBoat").InvokeFunc();

    /// <summary>Voyages one after another (on), or none after the current one (off). False when refused.</summary>
    public static bool AutoOcean(bool on) => Svc.PluginInterface.GetIpcSubscriber<bool, bool>("WahTools.Feesh.AutoOcean").InvokeFunc(on);

    // ------------------------------------------------------------------ Hunter

    /// <summary>Has Hunter kill a monster (its BNpcName id) <paramref name="amount"/> times. False when refused (already hunting, ...).</summary>
    public static bool Hunt(uint nameId, int amount) => Svc.PluginInterface.GetIpcSubscriber<uint, int, bool>("WahTools.Hunter.Hunt").InvokeFunc(nameId, amount);

    /// <summary>Hunter's line: "Idle", or the monster, its progress and what it does now.</summary>
    public static string HuntStatus()
    {
        try { return Svc.PluginInterface.GetIpcSubscriber<string>("WahTools.Hunter.HuntStatus").InvokeFunc(); }
        catch (Exception ex) { return $"unreadable: {ex.Message}"; }
    }

    /// <summary>Stops the hunt. Never throws.</summary>
    public static void StopHunting()
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<bool>("WahTools.Hunter.Stop").InvokeFunc(); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] WahTools.Hunter.Stop: {ex.Message}"); }
    }

    /// <summary>Calls <paramref name="handler"/> (monster, done) when a hunt ends, possibly off the framework thread. Until disposed.</summary>
    public static IDisposable OnHuntDone(Action<uint, bool> handler) => Subscribe("WahTools.Hunter.HuntDone", handler);

    private static IDisposable Subscribe(string name, Action<uint, bool> handler)
    {
        var subscriber = Svc.PluginInterface.GetIpcSubscriber<uint, bool, object>(name);
        subscriber.Subscribe(handler);
        return new Unsubscribe(() => subscriber.Unsubscribe(handler));
    }

    private sealed class Unsubscribe(Action undo) : IDisposable
    {
        private Action? undo = undo;

        public void Dispose()
        {
            undo?.Invoke();
            undo = null;
        }
    }
}

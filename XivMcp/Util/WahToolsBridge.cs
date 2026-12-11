using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Fishing;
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

    // ------------------------------------------------------------------ what WahTools is up to, beyond its IPC (read only)

    /// <summary>The voyages booked in WahTools and whether it repeats voyages, from its saved settings (pluginConfigs/WahTools/Feesh.json).</summary>
    public static (IReadOnlyList<WahToolsBooking> Bookings, bool Repeats) Saved()
    {
        try
        {
            var file = Path.Combine(Svc.PluginInterface.ConfigDirectory.Parent!.FullName, InternalName, "Feesh.json");
            if (!File.Exists(file)) return ([], false);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
            // A voyage boards for 15 minutes after it leaves; WahTools heads there well before.
            return (WahToolsState.Bookings(text, DateTime.UtcNow.AddMinutes(-15)), WahToolsState.RepeatsVoyages(text));
        }
        catch (Exception ex)
        {
            // Only a message is built from it: an odd file must never stop what reads it (stop_fishing).
            Svc.Log.Debug($"[MCP] WahTools' Feesh.json unreadable: {ex.Message}");
            return ([], false);
        }
    }

    /// <summary>
    /// What WahTools is doing, in a few words for a message: its catch line (<see cref="CatchStatus"/>, read on the framework thread)
    /// when it isn't idle, the next voyage booked, and its repeat setting. Reads its saved settings: not on the framework thread.
    /// </summary>
    public static string Doing(string? line)
    {
        var parts = new List<string>();
        if (line is not null && !line.StartsWith("Idle", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("unreadable", StringComparison.Ordinal))
            parts.Add($"its catch: \"{line}\"");
        var (bookings, repeats) = Saved();
        if (bookings.Count > 0) parts.Add($"{WahToolsState.Describe(bookings[0])} is booked" + (bookings.Count > 1 ? $" (and {bookings.Count - 1} more)" : ""));
        if (repeats) parts.Add("it repeats voyages");
        return parts.Count == 0 ? "something it doesn't say" : string.Join("; ", parts);
    }

    /// <summary>
    /// WahTools' reason for refusing a call ("Catch", "CatchCollectable"), from its line in Dalamud's log (its IPC answers only yes or
    /// no), or null when it can't be found within a couple of seconds.
    /// </summary>
    public static async Task<string?> Refusal(string call, DateTime since, CancellationToken ct)
    {
        var log = Path.Combine(Svc.PluginInterface.ConfigDirectory.Parent?.Parent?.FullName ?? "", "dalamud.log");
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (File.Exists(log) && WahToolsState.Refusal(Tail(log, 64 * 1024), call, since.AddSeconds(-1)) is { } reason) return reason;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        return null;
    }

    private static IEnumerable<string> Tail(string file, int bytes)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - bytes), SeekOrigin.Begin);
        var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
        return text.Split('\n');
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

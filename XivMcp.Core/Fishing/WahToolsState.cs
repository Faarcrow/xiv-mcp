using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace XivMcp.Fishing;

/// <summary>An ocean voyage booked in WahTools: when it leaves (UTC), the route, and the mode it fishes in (null: its default).</summary>
public sealed record WahToolsBooking(DateTime DepartsUtc, bool Ruby, string? Mode);

/// <summary>
/// What WahTools is up to beyond its IPC's yes or no, from what it saves and logs (it has no IPC for it, and its author holds new IPC
/// back until Gather &amp; Chill's own scheduling, 2026-12-09). Its saved Feesh.json holds the voyages booked and the repeat setting;
/// its log line for a refused call holds the reason ("[Feesh] WahTools.Feesh.Catch refused: no attuned aetheryte in Yak T'el").
/// Only read: never written.
/// </summary>
public static class WahToolsState
{
    // FeeshConfig.EBoatMode (20.0.0.92), by value, as its window names them.
    private static readonly Dictionary<int, string> Modes = new()
    {
        [0] = "Score", [1] = "Log", [3] = "Blues", [4] = "Lure only", [5] = "Auto log", [6] = "Auto blues", [7] = "Achievement",
    };

    /// <summary>The voyages booked from <paramref name="feeshJson"/> leaving after <paramref name="after"/>, soonest first.</summary>
    public static IReadOnlyList<WahToolsBooking> Bookings(string feeshJson, DateTime after)
    {
        if (Root(feeshJson) is not { } root) return [];
        var fallback = Mode(root["Mode"]);
        return (root["Schedule"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(b => DateTime.TryParse(b["DepartsUtc"]?.ToString(), CultureInfo.InvariantCulture,
                                           DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                ? new WahToolsBooking(at, Flag(b["Ruby"]), Mode(b["Mode"]) ?? fallback)
                : null)
            .OfType<WahToolsBooking>()
            .Where(b => b.DepartsUtc > after)
            .OrderBy(b => b.DepartsUtc)
            .ToList();
    }

    /// <summary>Whether WahTools repeats voyages by itself (its "Repeat voyages" setting) in <paramref name="feeshJson"/>.</summary>
    public static bool RepeatsVoyages(string feeshJson) => Root(feeshJson) is { } root && Flag(root["AutoTrip"]);

    private static JsonObject? Root(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>A booking in a few words: "the Ruby voyage leaving 18:00 UTC (Achievement)".</summary>
    public static string Describe(WahToolsBooking b) =>
        $"the {(b.Ruby ? "Ruby" : "Indigo")} voyage leaving {b.DepartsUtc:yyyy-MM-dd HH:mm} UTC" + (b.Mode is { } m ? $" ({m} mode)" : "");

    /// <summary>
    /// The reason in WahTools' latest log line refusing <paramref name="call"/> (e.g. "Catch") at or after <paramref name="since"/>,
    /// from the end of Dalamud's log; null when there is none. Repeats it notes are left off.
    /// </summary>
    public static string? Refusal(IEnumerable<string> logLines, string call, DateTime since)
    {
        var marker = $"WahTools.Feesh.{call} refused: ";
        string? found = null;
        foreach (var line in logLines)
        {
            var at = line.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0 || !line.Contains("[WahTools]", StringComparison.Ordinal)) continue;
            // "2026-12-05 16:23:58.493 +00:00 [INF] ..."
            if (line.Length < 30 || !DateTimeOffset.TryParseExact(line[..30], "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture,
                                                                   DateTimeStyles.None, out var when) || when.UtcDateTime < since)
                continue;
            var reason = line[(at + marker.Length)..].Trim();
            var repeats = reason.LastIndexOf(" (", StringComparison.Ordinal) is var r and >= 0 && reason.EndsWith("since the last report)", StringComparison.Ordinal) ? r : -1;
            found = repeats >= 0 ? reason[..repeats] : reason;
        }
        return found;
    }

    private static string? Mode(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var m) ? Modes.GetValueOrDefault(m, $"mode {m}") : null;
}

using System;
using System.Diagnostics;
using System.Globalization;

namespace XivMcp.Util;

/// <summary>
/// This game process as a text ("pid:start time"), which outlives plugin reloads in the same game and differs between game clients and
/// game restarts, and whether the process a text names still runs.
/// </summary>
internal static class GameProcess
{
    public static readonly string Session = Of(Process.GetCurrentProcess());

    private static string Of(Process p) => $"{p.Id}:{p.StartTime.ToUniversalTime():O}";

    /// <summary>Whether the game process <paramref name="session"/> names is still running (this one included).</summary>
    public static bool Running(string session)
    {
        if (session == Session) return true;
        var colon = session.IndexOf(':');
        if (colon <= 0 || !int.TryParse(session[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return Of(p) == session;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

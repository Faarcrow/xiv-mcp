using System;
using System.Globalization;

namespace XivMcp.Permissions;

/// <summary>
/// How approval windows write numbers: grouped as the English client does (1,234), gil with the game's gil symbol after it. XIV MCP's
/// text is English, so the player's Windows region never decides.
/// </summary>
public static class PromptText
{
    /// <summary>The game's gil symbol (Dalamud's SeIconChar.Gil), drawn by the game's font in any Dalamud window.</summary>
    public const string GilIcon = "\uE049";

    public static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    public static string Gil(long n) => $"{Number(n)} {GilIcon}";

    /// <summary>A span of time as windows write it: "42 min", "17 h", "3 days" (cut down, not rounded).</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalMinutes < 90 ? $"{Math.Max(1, (int)t.TotalMinutes)} min" : t.TotalHours < 48 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalDays} days";
}

using System;
using System.Text.Json.Nodes;
using System.Linq;
using System.Collections.Generic;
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

    /// <summary>
    /// A tool call's arguments as facts, one per argument: a string as it is, anything else as compact JSON, each cut to
    /// <see cref="ArgumentMax"/> characters.
    /// </summary>
    public static IReadOnlyList<PromptFact> Arguments(JsonObject args) =>
        args.Select(a => new PromptFact(a.Key, Cut(a.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : a.Value?.ToJsonString() ?? "null"))).ToList();

    public const int ArgumentMax = 80;

    private static string Cut(string text) => text.Length <= ArgumentMax ? text : text[..(ArgumentMax - 1)] + "…";

    /// <summary>A span of time as windows write it: "42 min", "17 h", "3 days" (cut down, not rounded).</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalMinutes < 90 ? $"{Math.Max(1, (int)t.TotalMinutes)} min" : t.TotalHours < 48 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalDays} days";
}

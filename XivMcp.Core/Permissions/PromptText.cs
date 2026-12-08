using System;
using System.Text.Json.Nodes;
using System.Linq;
using System.Collections.Generic;
using XivMcp.Locale;

namespace XivMcp.Permissions;

/// <summary>
/// How approval windows write numbers and gil: as the game does for the player (<see cref="GameLocale.Current"/>, "1,234" with the
/// English client), gil with the game's gil symbol after it. The player's Windows region never decides.
/// </summary>
public static class PromptText
{
    /// <summary>The game's gil symbol (Dalamud's SeIconChar.Gil), drawn by the game's font in any Dalamud window.</summary>
    public const string GilIcon = "\uE049";

    public static string Number(long n) => GameLocale.Current.Number(n);

    public static string Gil(long n) => $"{Number(n)} {GilIcon}";

    /// <summary>
    /// A tool call's arguments as facts, one per argument: a string as it is, anything else as compact JSON. The call writes them, so
    /// line breaks and other control characters become spaces (they can't lay out the window), names are cut to
    /// <see cref="ArgumentNameMax"/> characters and values to <see cref="ArgumentMax"/> (a list of items wraps over a few lines).
    /// </summary>
    public static IReadOnlyList<PromptFact> Arguments(JsonObject args) =>
        args.Select(a => new PromptFact(Cut(Clean(a.Key), ArgumentNameMax),
                                        Cut(Clean(a.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : a.Value?.ToJsonString() ?? "null"), ArgumentMax))).ToList();

    public const int ArgumentMax = 200;
    public const int ArgumentNameMax = 40;

    private static string Clean(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>A span of time as windows write it: "42 min", "17 h", "3 days" (cut down, not rounded).</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalMinutes < 90 ? $"{Math.Max(1, (int)t.TotalMinutes)} min" : t.TotalHours < 48 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalDays} days";
}

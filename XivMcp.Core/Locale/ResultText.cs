using System;
using System.Globalization;

namespace XivMcp.Locale;

/// <summary>
/// How text for the assistant writes numbers and times: one fixed convention, whatever the player's Windows region or game client, so
/// a result reads the same on every machine. Numbers as in English ("1,234", "3.5"); times as ISO 8601 with their offset. Values in a
/// result's JSON are numbers and ISO dates already; this is for the text in it (messages, notes, errors).
/// <para>
/// The permission gate runs every tool call with <see cref="Culture"/> as the current culture (<see cref="Use"/>), so .NET's own
/// formatting ("N0", "0.#") inside a call follows it without each call site saying so. Text for the player follows
/// <see cref="GameLocale"/> instead.
/// </para>
/// </summary>
public static class ResultText
{
    public static CultureInfo Culture => CultureInfo.InvariantCulture;

    /// <summary>
    /// Makes the fixed convention the current culture for the rest of the calling async flow: everything the call awaits and runs on
    /// the game's thread follows it, and the caller's culture is back once the calling async method returns.
    /// </summary>
    public static void Use() => CultureInfo.CurrentCulture = Culture;

    public static string Number(long n) => n.ToString("N0", Culture);

    /// <summary>"2026-12-11T08:00+00:00": a moment as the local wall time with its offset, so it says both the time and the zone.</summary>
    public static string Time(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mmzzz", Culture);

    /// <summary>A UTC or local <see cref="DateTime"/> as <see cref="Time(DateTimeOffset)"/>; an unspecified kind counts as UTC.</summary>
    public static string Time(DateTime t) =>
        Time(t.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(t, TimeSpan.Zero) : new DateTimeOffset(t));
}

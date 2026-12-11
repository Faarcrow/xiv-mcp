using System.Text;
using System.Text.RegularExpressions;

namespace XivMcp.Mcp;

/// <summary>
/// Text outside the game: the game's own symbols (Unicode private use, U+E000-U+F8FF) are drawn only by its font, and read as nothing
/// in a log, a job's reason or an assistant's answer ("spend 481  more"). The gil symbol becomes "gil"; the others are dropped.
/// Applied where text leaves the plugin: tool answers, job logs and reasons, the player waits a job reports.
/// </summary>
public static partial class PlainText
{
    /// <summary>The game's gil symbol (Dalamud's SeIconChar.Gil).</summary>
    public const char Gil = '\uE049';

    public static bool IsGameSymbol(char c) => c is >= '\uE000' and <= '\uF8FF';

    /// <summary><paramref name="text"/> with the gil symbol as "gil" and the game's other symbols dropped.</summary>
    public static string Of(string text)
    {
        if (string.IsNullOrEmpty(text) || !HasSymbol(text)) return text;
        var sb = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == Gil) sb.Append("gil");
            else if (!IsGameSymbol(c)) sb.Append(c);
            // A dropped symbol between two spaces leaves one space.
            else if (sb.Length > 0 && sb[^1] == ' ' && i + 1 < text.Length && text[i + 1] == ' ') i++;
        }
        return sb.ToString();
    }

    /// <summary>Serialized JSON with the game's symbols written as plain text, raw or escaped ("\uE049").</summary>
    public static string OfJson(string json)
    {
        if (string.IsNullOrEmpty(json)) return json;
        var escaped = EscapedSymbol().Replace(json, m =>
        {
            string lead = m.Groups["lead"].Value, trail = m.Groups["trail"].Value;
            if (m.Groups["hex"].Value.Equals("E049", System.StringComparison.OrdinalIgnoreCase)) return lead + "gil" + trail;
            return lead.Length > 0 && trail.Length > 0 ? " " : lead + trail;
        });
        return Of(escaped);
    }

    private static bool HasSymbol(string text)
    {
        foreach (var c in text)
            if (IsGameSymbol(c)) return true;
        return false;
    }

    // \uE000-\uF8FF written as a JSON escape, not preceded by another backslash (an escaped backslash followed by "uE049"), with the
    // spaces around it.
    [GeneratedRegex(@"(?<lead> ?)(?<!\\)\\u(?<hex>[Ee][0-9A-Fa-f]{3}|[Ff][0-8][0-9A-Fa-f]{2})(?<trail> ?)")]
    private static partial Regex EscapedSymbol();
}

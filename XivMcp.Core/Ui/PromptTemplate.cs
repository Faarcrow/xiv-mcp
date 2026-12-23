using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XivMcp.Ui;

/// <summary>
/// Recognizes a game prompt by the text sheet row it was built from, in any client language: the row's fixed text pieces (the
/// parts around its placeholders, such as item names) must all appear in the prompt, in order. Whitespace, case and the game's
/// text macros (such as the line breaks a window inserts, read as raw \u0002…\u0003 bytes) don't count, since windows wrap lines.
/// </summary>
public static class PromptTemplate
{
    public static bool Matches(string prompt, IReadOnlyList<string> pieces)
    {
        var fixedPieces = pieces.Select(Normalize).Where(p => p.Length > 0).ToList();
        if (fixedPieces.Count == 0) return false;
        var text = Normalize(prompt);
        var at = 0;
        foreach (var piece in fixedPieces)
        {
            var found = text.IndexOf(piece, at, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;
            at = found + piece.Length;
        }
        return true;
    }

    /// <summary>
    /// Whether a prompt is exactly this text, as the game built it for one item: only whitespace, case, soft hyphens and text macros
    /// don't count (languages written without spaces get line breaks inside a sentence).
    /// </summary>
    public static bool Same(string prompt, string expected) =>
        Bare(expected) is { Length: > 0 } text && text.Equals(Bare(prompt), StringComparison.OrdinalIgnoreCase);

    private static string Bare(string s) => Normalize(s).Replace(" ", "").Replace("\u00AD", "");

    private static string Normalize(string s) => Regex.Replace(Regex.Replace(s, "\u0002[^\u0003]*\u0003", " "), @"\s+", " ").Trim();
}

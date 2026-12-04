using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.TripleTriad;

namespace XivMcp.Gear;

/// <summary>A dye color: its Stain row, its name in the client's language, and its English name.</summary>
public sealed record DyeColor(uint Id, string Name, string EnglishName);

/// <summary>Finding a dye color by name, in the client's language or in English (as guides and websites name them).</summary>
public static class DyeColors
{
    /// <summary>
    /// The color called <paramref name="query"/>: an exact name in the client's language first, then an exact English name, then part
    /// of a name in the client's language, then part of an English name. Throws <see cref="ArgumentException"/> when nothing matches
    /// or a part matches several.
    /// </summary>
    public static DyeColor Find(IReadOnlyList<DyeColor> colors, string query)
    {
        var q = query.Trim();
        if (colors.FirstOrDefault(c => c.Name.Equals(q, StringComparison.OrdinalIgnoreCase)) is { } local) return local;
        if (colors.FirstOrDefault(c => c.EnglishName.Equals(q, StringComparison.OrdinalIgnoreCase)) is { } english) return english;
        try { return NameMatch.Single(colors, q, c => c.Name); }
        catch (ArgumentException) when (colors.Any(c => c.EnglishName.Contains(q, StringComparison.OrdinalIgnoreCase)))
        {
            return NameMatch.Single(colors, q, c => c.EnglishName);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Permissions;

/// <summary>How a window's table shares its width among its columns, whatever their text: no column ever collapses.</summary>
public static class PromptLayout
{
    /// <summary>Each column's width, and whether even the narrowest layout is wider than the room (the table then scrolls sideways).</summary>
    public sealed record Fit(IReadOnlyList<float> Widths, bool TooWide);

    /// <summary>
    /// The columns' widths in <paramref name="room"/> (the table's width less the gaps between columns). <paramref name="natural"/> is
    /// each column's widest text unwrapped, <paramref name="minimum"/> the narrowest it can wrap to (its longest word, its header); a
    /// column whose minimum is its natural width never shrinks (numbers, which never wrap). When the text fits, the room left is
    /// shared equally. When it doesn't, the widest columns that can wrap shrink first, each down to its minimum at most, so a long cell
    /// in one column never squeezes another to nothing. When even the minimums don't fit, every column keeps its minimum and
    /// <see cref="Fit.TooWide"/> says so.
    /// </summary>
    public static Fit Columns(IReadOnlyList<float> natural, IReadOnlyList<float> minimum, float room)
    {
        if (natural.Count != minimum.Count) throw new ArgumentException("One minimum per column.");
        var n = natural.Count;
        if (n == 0) return new Fit([], false);
        var floor = Enumerable.Range(0, n).Select(c => Math.Min(Math.Max(0, minimum[c]), Math.Max(0, natural[c]))).ToArray();
        var full = Enumerable.Range(0, n).Select(c => Math.Max(0, natural[c])).ToArray();
        if (full.Sum() <= room)
        {
            var share = (room - full.Sum()) / n;
            return new Fit(full.Select(w => w + share).ToArray(), false);
        }
        if (floor.Sum() >= room) return new Fit(floor, floor.Sum() > room);
        // The widest columns shrink first: every column is held to at most a cap (never below its minimum), and the cap is the
        // largest that fits. The total grows with the cap, so halving the range finds it.
        float[] Capped(float cap) => Enumerable.Range(0, n).Select(c => Math.Max(floor[c], Math.Min(full[c], cap))).ToArray();
        float low = 0, high = full.Max();
        for (var i = 0; i < 60; i++)
        {
            var mid = (low + high) / 2;
            if (Capped(mid).Sum() <= room) low = mid;
            else high = mid;
        }
        return new Fit(Capped(low), false);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Mcp;

/// <summary>Finding one entry by a name the player or assistant typed: an exact name first, then a unique part of one.</summary>
public static class NameMatch
{
    public static T Single<T>(IEnumerable<T> items, string query, Func<T, string> name)
    {
        var all = items.ToList();
        var q = query.Trim();
        var exact = all.Where(i => string.Equals(name(i), q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count >= 1) return exact[0];
        var partial = all.Where(i => name(i).Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        return partial.Count switch
        {
            1 => partial[0],
            0 => throw new ArgumentException($"Nothing is called '{q}'."),
            _ => throw new ArgumentException($"'{q}' matches several: {string.Join(", ", partial.Select(name).Distinct().Take(10))}. Give the full name."),
        };
    }
}

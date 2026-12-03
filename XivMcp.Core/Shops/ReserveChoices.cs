using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A currency the player can set a reserve for: an id shops take as payment, its name and how much the player holds.</summary>
public sealed record ReserveChoice(uint Id, string Name, long Held);

/// <summary>What the "Always keep" picker lists.</summary>
public static class ReserveChoices
{
    /// <summary>
    /// The payments the player holds now that have no reserve yet, whose name contains <paramref name="filter"/> (any case), by name.
    /// </summary>
    public static List<ReserveChoice> Filter(IEnumerable<ReserveChoice> all, string filter, IEnumerable<uint> reserved)
    {
        var taken = reserved.ToHashSet();
        var text = filter.Trim();
        return all.Where(c => c.Held > 0 && !taken.Contains(c.Id) && c.Name.Length > 0)
                  .Where(c => text.Length == 0 || c.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                  .DistinctBy(c => c.Id)
                  .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                  .ToList();
    }
}

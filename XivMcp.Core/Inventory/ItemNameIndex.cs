using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using XivMcp.Mcp;

namespace XivMcp.Inventory;

/// <summary>How an item the assistant names is found.</summary>
public enum ItemMatch
{
    /// <summary>By id or exact name only: for tools that spend, sell, use up or give away ("Star Ruby" is not Raw Star Ruby).</summary>
    Exact,

    /// <summary>By id or exact name, else the one item whose name holds the text: for tools that only read.</summary>
    Partial,
}

/// <summary>
/// The items' names in the client's language and in English, built once from the Item sheets, to find the item the assistant names:
/// by id, by its exact name in either language (the client's first: an English name only counts when no item has it as its name in
/// the client's language), or with <see cref="ItemMatch.Partial"/> by a part of a name that only one item has. Several items with
/// one name resolve to the lowest id, as the sheet lists them.
/// </summary>
public sealed class ItemNameIndex
{
    private readonly List<(uint Id, string Name, string English)> items;
    private readonly Dictionary<uint, string> names = [];
    private readonly Dictionary<string, List<uint>> byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<uint>> byEnglish = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="items">Every item: its id, its name in the client's language and in English (empty names are left out).</param>
    public ItemNameIndex(IEnumerable<(uint Id, string Name, string English)> items)
    {
        this.items = items.Where(i => i.Name.Length > 0).OrderBy(i => i.Id).ToList();
        foreach (var (id, name, english) in this.items)
        {
            names[id] = name;
            Add(byName, name, id);
            Add(byEnglish, english, id);
        }
    }

    private static void Add(Dictionary<string, List<uint>> index, string name, uint id)
    {
        var key = name.Trim();
        if (key.Length == 0) return;
        if (!index.TryGetValue(key, out var ids)) index[key] = ids = [];
        ids.Add(id);
    }

    /// <summary>The item's name in the client's language, or null when it has none.</summary>
    public string? Name(uint id) => names.GetValueOrDefault(id);

    /// <summary>Every item with exactly this name: the client's language's, else English's (an id names that item). Empty when none.</summary>
    public IReadOnlyList<uint> Exact(string query)
    {
        var q = query.Trim();
        if (uint.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return names.ContainsKey(id) ? [id] : [];
        return byName.TryGetValue(q, out var ids) ? ids : byEnglish.TryGetValue(q, out var english) ? english : [];
    }

    /// <summary>The item with exactly this English name (lists written in English, such as guides), or null.</summary>
    public uint? English(string name) => byEnglish.TryGetValue(name.Trim(), out var ids) ? ids[0] : null;

    /// <summary>
    /// The item the assistant means, by <paramref name="match"/>, among the items <paramref name="among"/> allows (all when null; what
    /// they are is <paramref name="kind"/>, as in "No fish is named ..."); a <see cref="ToolException"/> naming near matches when none.
    /// </summary>
    public uint Resolve(string query, ItemMatch match, Func<uint, bool>? among = null, string kind = "item")
    {
        var q = query.Trim();
        if (q.Length == 0) throw new ToolException($"An {kind} name is empty.");
        if (uint.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return !names.ContainsKey(id) ? throw new ToolException($"No item {id}.")
                : among is null || among(id) ? id : throw new ToolException($"{names[id]} (item {id}) is not a {kind}.");
        if (Exact(q).FirstOrDefault(i => among is null || among(i)) is var exact and not 0) return exact;
        var near = items.Where(i => (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.English.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                                    (among is null || among(i.Id)))
            .Take(9).ToList();
        if (match == ItemMatch.Partial && near.Count == 1) return near[0].Id;
        throw new ToolException(near.Count == 0 ? $"No {kind} is named '{q}'."
            : match == ItemMatch.Exact ? $"No {kind} is named exactly '{q}'; did you mean {string.Join(", ", near.Take(5).Select(i => i.Name))}?"
            : $"'{q}' matches several: {string.Join(", ", near.Take(8).Select(i => i.Name))}. Be more specific.");
    }
}

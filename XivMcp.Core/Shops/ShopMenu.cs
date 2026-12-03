using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A menu entry to select: its index, and the name (menu path part or shop name) it matched, null for a guess.</summary>
public sealed record MenuChoice(int Index, string? Matched);

/// <summary>
/// Finding the way through a vendor's menus to the shop. Some vendors show a topic menu first ("Purchase Disciple of the Hand
/// Tools") and the shops behind it on a second menu ("Purchase Tools (Lv. 1-9)"); every level is matched against the caller's
/// menu path first, then against the names of the shops that sell the item (topic name before shop name).
/// </summary>
public static class ShopMenu
{
    /// <summary>Separates the levels in a menu_option path: "Purchase Disciple of the Hand Tools &gt; Purchase Tools (Lv. 1-9)".</summary>
    public const char PathSeparator = '>';

    /// <summary>The levels of a menu_option, trimmed; empty when none is given.</summary>
    public static List<string> ParsePath(string? menuOption) =>
        menuOption is null ? [] : menuOption.Split(PathSeparator).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();

    /// <summary>
    /// The entry to select on the menu that is shown, or null when it can't be told. The caller's path comes first: it may be in the
    /// game's language or in English (<paramref name="english"/> holds each entry's English text where it is known), and a path part
    /// that fits several entries can't be told. Then the names of the shops that sell the item, then the only entry that looks like
    /// buying (judged on its English text, so it works in every language). Names already used on an earlier level are skipped (so a
    /// level never picks the topic again).
    /// </summary>
    public static MenuChoice? Pick(IReadOnlyList<string> entries, IReadOnlyList<string> path, IReadOnlyList<string> shopNames,
                                   IReadOnlyCollection<string> used, IReadOnlyList<string?>? english = null)
    {
        bool Fresh(string n) => n.Length > 0 && !used.Contains(n, StringComparer.OrdinalIgnoreCase);
        foreach (var name in path.Where(Fresh))
        {
            var index = Match(entries, name);
            if (index == Ambiguous) return null;
            if (index < 0 && english is not null) index = Match(english, name);
            if (index == Ambiguous) return null;
            if (index >= 0) return new MenuChoice(index, name);
        }
        foreach (var name in shopNames.Where(Fresh))
            if (Match(entries, name) is var index and >= 0)
                return new MenuChoice(index, name);
        var buying = entries.Select((e, i) => (e, i))
            .Where(x => LooksLikeBuying(english is not null && x.i < english.Count && english[x.i] is { } en ? en : x.e) &&
                        !used.Contains(x.e, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return buying.Count == 1 ? new MenuChoice(buying[0].i, null) : null;
    }

    /// <summary>How many to buy in one go: up to the batch limit, but one at a time for items that don't stack (gear).</summary>
    public static int BatchSize(int remaining, int stackSize, int maxBatch) =>
        remaining <= 0 ? 0 : stackSize <= 1 ? 1 : Math.Min(maxBatch, remaining);

    private const int Ambiguous = -2;

    /// <summary>
    /// Exact match, then a prefix either way (entries carry level ranges), then containment; -1 for none, <see cref="Ambiguous"/> when
    /// a prefix or containment fits several entries (German shop names share a long prefix).
    /// </summary>
    private static int Match(IReadOnlyList<string?> entries, string name)
    {
        var list = entries.ToList();
        var exact = list.FindIndex(e => e is not null && e.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact >= 0) return exact;
        var prefix = Indexes(list, e => e.StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
                                        name.StartsWith(e, StringComparison.OrdinalIgnoreCase) && e.Length > 4);
        if (prefix.Count > 0) return prefix.Count == 1 ? prefix[0] : Ambiguous;
        var contains = Indexes(list, e => e.Contains(name, StringComparison.OrdinalIgnoreCase));
        return contains.Count switch { 0 => -1, 1 => contains[0], _ => Ambiguous };
    }

    private static List<int> Indexes(List<string?> list, Func<string, bool> fits) =>
        list.Select((e, i) => (e, i)).Where(x => x.e is not null && fits(x.e)).Select(x => x.i).ToList();

    private static bool LooksLikeBuying(string entry) =>
        entry.Contains("Purchase", StringComparison.OrdinalIgnoreCase) || entry.Contains("Buy", StringComparison.OrdinalIgnoreCase) ||
        entry.Contains("Exchange", StringComparison.OrdinalIgnoreCase) || entry.Contains("Trade", StringComparison.OrdinalIgnoreCase);
}

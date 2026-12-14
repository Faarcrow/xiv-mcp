using System;
using System.Linq;

namespace XivMcp.Inventory;

/// <summary>An item's plural as the player sees the item named in lists.</summary>
public static class ItemPlural
{
    /// <summary>
    /// The game's plural with the name's capitals: the sheet writes most plurals in lower case for chat ("black copper gil"), while
    /// lists show the name ("Black Copper Gil"). Word by word when both have as many words; else only the first letter.
    /// </summary>
    public static string Cased(string name, string plural)
    {
        if (plural.Length == 0) return name;
        var names = name.Split(' ');
        var words = plural.Split(' ');
        if (names.Length == words.Length)
            return string.Join(' ', words.Select((w, i) => w.Length > 0 && names[i].Length > 0 && char.IsUpper(names[i][0]) ? char.ToUpperInvariant(w[0]) + w[1..] : w));
        return char.IsUpper(name.FirstOrDefault()) ? char.ToUpperInvariant(plural[0]) + plural[1..] : plural;
    }
}

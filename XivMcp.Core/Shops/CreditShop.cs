using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>One item of the company credit exchange: its row in the window, the price in credits, how many the bags hold and the most one purchase buys.</summary>
public sealed record CreditShopRow(int Index, uint ItemId, string Name, int Price, int InBags, int PerPurchase);

/// <summary>
/// A free company credit exchange (FreeCompanyCreditShop: the workshop's mammet, the OIC Quartermasters, the resident caretakers),
/// as its window shows it: the company's credits, whether this character may spend them, and the items. Its values: [1] may spend,
/// [3] credits, [9] the number of items, then per item i the name at 10+i, the item id at 30+i, the bag count at 90+i, the most per
/// purchase at 110+i and the price at 130+i.
/// </summary>
public sealed record CreditShop(long Credits, bool MaySpend, IReadOnlyList<CreditShopRow> Rows)
{
    private const int MaxRows = 20;

    /// <summary>Mammet Voyager #004A, in the free company's workshop: reached through the company's house, not by a route.</summary>
    public const uint WorkshopMammet = 1011274;

    public CreditShopRow? Find(uint itemId) => Rows.FirstOrDefault(r => r.ItemId == itemId);

    public static CreditShop Read(Func<int, uint> number, Func<int, bool> flag, Func<int, string?> text)
    {
        var count = (int)Math.Min(number(9), MaxRows);
        var rows = Enumerable.Range(0, count)
            .Select(i => new CreditShopRow(i, number(30 + i), text(10 + i) ?? "", (int)number(130 + i), (int)number(90 + i), (int)number(110 + i)))
            .Where(r => r.ItemId != 0)
            .ToList();
        return new CreditShop(number(3), flag(1), rows);
    }

    /// <summary>The window's purchase of one row: [0, row index, quantity] (the game then asks to confirm).</summary>
    public static int[] BuyCommand(int rowIndex, int quantity) => [0, rowIndex, quantity];
}

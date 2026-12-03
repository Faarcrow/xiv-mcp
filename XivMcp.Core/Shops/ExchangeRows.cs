using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>What one trade of an exchange row costs: an item (or currency) id, how many, and how many the player has.</summary>
public readonly record struct ExchangeCost(uint ItemId, uint Amount, uint Owned);

/// <summary>A row of an open exchange window (ShopExchangeItem, ShopExchangeCurrency) that gives the wanted item.</summary>
public sealed record ExchangeRow(int Index, IReadOnlyList<ExchangeCost> Costs)
{
    /// <summary>The player holds every cost of one trade. Unknown costs (none read) don't count as affordable.</summary>
    public bool Affordable => Costs.Count > 0 && Costs.All(c => c.Owned >= c.Amount);

    /// <summary>The row is paid with exactly these items or currencies.</summary>
    public bool PaidWith(IReadOnlyCollection<uint> costIds) =>
        Costs.Count == costIds.Count && Costs.All(c => costIds.Contains(c.ItemId));
}

public static class ExchangeRows
{
    /// <summary>
    /// The row to buy from when an exchange lists the item more than once, once per currency (the Itinerant Moogle's exchanges: one row
    /// per irregular tomestone): with <paramref name="payWith"/> (the way the player chose to pay), only a row paid with exactly that,
    /// or, when no row's costs could be read, the first row (the way to pay was approved from the game data); otherwise the first one
    /// the player can pay for, else the first (the game then says what is missing).
    /// </summary>
    public static ExchangeRow? Pick(IReadOnlyList<ExchangeRow> rows, IReadOnlyCollection<uint>? payWith = null)
    {
        if (payWith is not null)
        {
            var paid = rows.Where(r => r.PaidWith(payWith)).ToList();
            if (paid.Count == 0 && rows.Count > 0 && rows.All(r => r.Costs.Count == 0)) return rows[0];
            rows = paid;
        }
        return rows.FirstOrDefault(r => r.Affordable) ?? rows.FirstOrDefault();
    }
}

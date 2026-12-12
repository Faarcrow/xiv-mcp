using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Deliveries;

/// <summary>What happens to the seals a hand-in would take past the cap (S79).</summary>
public enum OverflowWay { Buy, Lose, Leave }

/// <summary>
/// The player's answer about the seals past the cap: spend them first on an item of the seal shop (<paramref name="ItemId"/>), hand the
/// items in and lose them, or leave those items out. Kept as text (<see cref="Saved"/>) when the player says every time.
/// </summary>
public sealed record OverflowChoice(OverflowWay Way, uint ItemId = 0)
{
    public string Saved => Way switch { OverflowWay.Buy => $"buy:{ItemId}", OverflowWay.Lose => "lose", _ => "leave" };

    public static OverflowChoice? Parse(string? saved) => saved switch
    {
        "lose" => new(OverflowWay.Lose),
        "leave" => new(OverflowWay.Leave),
        { } s when s.StartsWith("buy:", StringComparison.Ordinal) && uint.TryParse(s[4..], out var id) && id != 0 => new(OverflowWay.Buy, id),
        _ => null,
    };
}

/// <summary>
/// An item of the seal shop as the overflow question shows it: its price in seals, whether it sells on the market board, how many the
/// player keeps, whether it stacks (something used up, not gear), and for one that sells, its average price and how many sold a day on
/// the home world over the past week.
/// </summary>
public sealed record SealBuy(uint ItemId, long Seals, bool Sellable, long Held, bool Stacks = true, double? GilEach = null, double? SoldADay = null);

public static class SealOverflow
{
    /// <summary>The saved decision's key: what to do with this currency past its cap.</summary>
    public static string Key(uint currency) => $"overflow:{currency}";

    /// <summary>How many to buy so the seals past the cap fit: the fewest whose price covers them.</summary>
    public static int ToBuy(long pastCap, long seals) => pastCap <= 0 || seals <= 0 ? 0 : (int)((pastCap + seals - 1) / seals);

    /// <summary>
    /// The items offered for the seals past the cap, in this order: items that sell, when at least as many sold a day on the home world
    /// over the past week as would be bought (at that pace they go within a day), most gil per seal first, at most
    /// <paramref name="sellable"/>; then items that can't be sold, stack and the player keeps some of (what they use up, such as
    /// aetheryte tickets and ventures; a piece of gear they wear is no reason for another), cheapest first.
    /// </summary>
    public static List<SealBuy> Options(IEnumerable<SealBuy> shop, long pastCap, int sellable = 4)
    {
        var items = shop.ToList();
        var selling = items.Where(i => i.Sellable && i.GilEach > 0 && i.SoldADay >= ToBuy(pastCap, i.Seals))
                           .OrderByDescending(i => i.GilEach!.Value / i.Seals).ThenBy(i => i.ItemId).Take(sellable);
        var kept = items.Where(i => !i.Sellable && i.Stacks && i.Held > 0).OrderBy(i => i.Seals).ThenBy(i => i.ItemId);
        return [.. selling, .. kept];
    }
}

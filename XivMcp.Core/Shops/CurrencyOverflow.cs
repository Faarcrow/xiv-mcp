using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>What happens to the part of a currency a hand-in would take past its cap (S79).</summary>
public enum OverflowWay { Buy, Lose, Leave }

/// <summary>
/// The player's answer about a currency past its cap: spend the overflow first on an item its shops sell (<paramref name="ItemId"/>),
/// hand the items in and lose it, or leave those items out. Kept as text (<see cref="Saved"/>) when the player says every time.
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
/// An item a currency buys, as the overflow question shows it: its price in the currency, whether it sells on the market board, how
/// many the player keeps, whether it stacks (something used up, not gear), and for one that sells, its average price and how many
/// sold a day on the home world over the past week.
/// </summary>
public sealed record OverflowBuy(uint ItemId, long Price, bool Sellable, long Held, bool Stacks = true, double? GilEach = null, double? SoldADay = null);

public static class CurrencyOverflow
{
    /// <summary>The saved decision's key: what to do with this currency past its cap.</summary>
    public static string Key(uint currency) => $"overflow:{currency}";

    /// <summary>How much of a currency would go past its cap.</summary>
    public static long PastCap(long have, long gains, long max) => Math.Max(0, have + gains - max);

    /// <summary>How many to buy so what is past the cap fits: the fewest whose price covers it.</summary>
    public static int ToBuy(long pastCap, long price) => pastCap <= 0 || price <= 0 ? 0 : (int)((pastCap + price - 1) / price);

    /// <summary>
    /// The items offered for what is past the cap, in this order: items that sell, when at least as many sold a day on the home world
    /// over the past week as would be bought (at that pace they go within a day), most gil per unit of the currency first, at most
    /// <paramref name="sellable"/>; then items that can't be sold, stack and the player keeps some of (what they use up, such as
    /// aetheryte tickets and ventures; a piece of gear they wear is no reason for another), cheapest first.
    /// </summary>
    public static List<OverflowBuy> Options(IEnumerable<OverflowBuy> shop, long pastCap, int sellable = 4)
    {
        var items = shop.ToList();
        var selling = items.Where(i => i.Sellable && i.GilEach > 0 && i.SoldADay >= ToBuy(pastCap, i.Price))
                           .OrderByDescending(i => i.GilEach!.Value / i.Price).ThenBy(i => i.ItemId).Take(sellable);
        var kept = items.Where(i => !i.Sellable && i.Stacks && i.Held > 0).OrderBy(i => i.Price).ThenBy(i => i.ItemId);
        return [.. selling, .. kept];
    }
}

/// <summary>
/// Spending a currency (seals, tomestones, scrips) on what a job needs is the player's decision: asked with four
/// answers, the lasting ones about the currency itself, said so ("every time" read as this item at this shop forever).
/// </summary>
public static class SpendChoice
{
    /// <summary>The answers, naming the currency (its plural: "Storm Seals").</summary>
    public static IReadOnlyList<string> Options(string currency) =>
        ["Yes, this time", $"Yes, and let jobs spend {currency} without asking", $"No, plan it without {currency}", $"No, and never let jobs spend {currency}"];

    /// <summary>The answer to <see cref="Options"/>: whether to spend, and whether it is kept for every time.</summary>
    public static (bool Yes, bool Always) Read(int pick) => (pick is 0 or 1, pick is 1 or 3);

    /// <summary>The saved decision's key for a currency.</summary>
    public static string Key(uint currency) => $"spend:{currency}";

    /// <summary>The saved answers as text: "always" or "never".</summary>
    public static string Saved(bool yes) => yes ? "always" : "never";
}

/// <summary>
/// What a hand-in later in a job would bring in one currency (S79): its name ("deliver_to_grand_company"), the currency held now, its
/// cap, and the gains.
/// </summary>
public sealed record HandInGain(string HandIn, uint Currency, long Now, long Max, long Gains);

public static class HandInGains
{
    /// <summary>
    /// Per currency, how much would pass its cap once every later hand-in is done: the gains of all of them together over the cap
    /// (two hand-ins paying the same currency add up).
    /// </summary>
    public static Dictionary<uint, long> PastCap(IEnumerable<HandInGain> gains) =>
        gains.GroupBy(g => g.Currency).Select(g => (g.Key, Past: CurrencyOverflow.PastCap(g.First().Now, g.Sum(x => x.Gains), g.First().Max)))
            .Where(x => x.Past > 0).ToDictionary(x => x.Key, x => x.Past);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using XivMcp.Permissions;

namespace XivMcp.Shops;

/// <summary>
/// One stack XIV MCP sold to a vendor, still in a buyback list. <paramref name="UnitValue"/> is the market value of one (the average
/// recent sale price on the home world); null when unknown: online lookups off, the lookup failed, no recent sales, or untradable.
/// </summary>
public sealed record BuybackSale(uint ItemId, string Name, bool Hq, int Quantity, long? UnitValue);

/// <summary>
/// Whether to ask before closing a place with buyback, what is in it, and their total market value (null: unknown).
/// </summary>
public sealed record BuybackCheck(bool Ask, IReadOnlyList<BuybackSale> Sales, long? Total);

/// <summary>Where sold items wait for buyback: the merchant's shop that is open, or a retainer (by name) until it is dismissed.</summary>
public static class BuybackPlace
{
    public const string Shop = "shop";
    private const string RetainerPrefix = "retainer:";

    /// <summary>
    /// How many sales a buyback list keeps, the oldest dropping first: a merchant's 10, a retainer's 20 (the game's notes in its buyback
    /// windows, Addon 365 and 382; seen in game 2026-12-16, 21 stacks sold through a retainer left the last 20).
    /// </summary>
    public const int ShopCapacity = 10, RetainerCapacity = 20;

    public static string Retainer(string name) => RetainerPrefix + name;
    public static bool IsRetainer(string place) => place.StartsWith(RetainerPrefix, StringComparison.Ordinal);
    public static string RetainerName(string place) => IsRetainer(place) ? place[RetainerPrefix.Length..] : place;
    public static int Capacity(string place) => IsRetainer(place) ? RetainerCapacity : ShopCapacity;
}

/// <summary>The rule for asking before XIV MCP gives up buyback, and the text of the question.</summary>
public static class BuybackRule
{
    /// <summary>The total market value, or null when any sale's value is unknown.</summary>
    public static long? Total(IEnumerable<BuybackSale> sales)
    {
        long total = 0;
        foreach (var s in sales)
        {
            if (s.UnitValue is not { } v) return null;
            total += v * s.Quantity;
        }
        return total;
    }

    /// <summary>
    /// Whether to ask before the buyback is lost. A threshold of 0 or less never asks (the player's off switch). Otherwise an unknown
    /// value asks (it may be worth anything), and a known one asks only above the threshold. Without sales of XIV MCP there, only a
    /// buyback list the game shows anyway (the player sold things themselves) asks.
    /// </summary>
    public static bool ShouldAsk(IReadOnlyList<BuybackSale> sales, long threshold, bool gameShowsBuyback)
    {
        if (threshold <= 0) return false;
        if (sales.Count == 0) return gameShowsBuyback;
        return Total(sales) is not { } total || total > threshold;
    }

    /// <summary>The market value of one: the average sale price of that quality, else of either, rounded; null when there is none.</summary>
    public static long? UnitValue(bool hq, double? averageNq, double? averageHq, double? average) =>
        ((hq ? averageHq : averageNq) ?? average) is double v and > 0 ? (long)Math.Round(v) : null;

    /// <summary>
    /// The approval window's line on what would be lost, <paramref name="where"/> being "here" or "through Name": how many items XIV MCP
    /// sold there (one named, with its count and icon) and their market value, a floor when some have no market price. The items
    /// themselves are in the game's buyback list, next to what the player sold, which XIV MCP knows nothing about.
    /// </summary>
    public static PromptParagraph Summary(IReadOnlyList<BuybackSale> sales, string where)
    {
        var items = sales.GroupBy(s => (s.ItemId, s.Hq)).ToList();
        var unpriced = items.Count(g => g.Any(s => s.UnitValue is null));
        var known = sales.Sum(s => (s.UnitValue ?? 0) * s.Quantity);
        PromptCell what = items.Count == 1
            ? new PromptCell($"{items[0].First().Name}{(items[0].Key.Hq ? " (HQ)" : "")}", items[0].Key.ItemId, items[0].Key.Hq, items[0].Sum(s => (long)s.Quantity))
            : new PromptCell($"{PromptText.Number(items.Count)} items");
        var worth = unpriced == 0 ? $", worth {PromptText.Gil(known)} on the market board."
                  : unpriced == items.Count ? (items.Count == 1 ? ", which has no market price." : ", none with a market price.")
                  : $", worth at least {PromptText.Gil(known)} ({PromptText.Number(unpriced)} {(unpriced == 1 ? "has" : "have")} no market price).";
        return PromptParagraph.Of("XIV MCP sold ", what, $" {where}{worth}");
    }
}

/// <summary>
/// What XIV MCP sold to vendors that can still be bought back, by place. A sale adds to it, and past the place's
/// <see cref="BuybackPlace.Capacity"/> the oldest is forgotten, as the game drops it. A place that is seen closed for
/// <see cref="ClosedFor"/> (the shop window closed by anyone, the retainer dismissed) forgets its sales. Thread-safe: sales are added
/// from tool calls, places are watched every frame.
/// </summary>
public sealed class BuybackLedger
{
    /// <summary>How long a place must be seen closed before its sales count as gone (a window can be hidden for a frame).</summary>
    public static readonly TimeSpan ClosedFor = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, List<BuybackSale>> sales = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> closedSince = new(StringComparer.Ordinal);
    private readonly Lock sync = new();

    public void Add(string place, BuybackSale sale)
    {
        lock (sync)
        {
            if (!sales.TryGetValue(place, out var list)) sales[place] = list = [];
            list.Add(sale);
            var over = list.Count - BuybackPlace.Capacity(place);
            if (over > 0) list.RemoveRange(0, over);
            closedSince.Remove(place);
        }
    }

    public IReadOnlyList<BuybackSale> At(string place)
    {
        lock (sync) return sales.TryGetValue(place, out var list) ? list.ToList() : [];
    }

    /// <summary>The places that hold sales.</summary>
    public IReadOnlyList<string> Places
    {
        get { lock (sync) return sales.Keys.ToList(); }
    }

    public void Clear(string place)
    {
        lock (sync)
        {
            sales.Remove(place);
            closedSince.Remove(place);
        }
    }

    /// <summary>Whether the place is open right now; once it was seen closed for <see cref="ClosedFor"/>, its sales are forgotten.</summary>
    public void Seen(string place, bool open, DateTime now)
    {
        lock (sync)
        {
            if (!sales.ContainsKey(place)) return;
            if (open) { closedSince.Remove(place); return; }
            if (!closedSince.TryGetValue(place, out var since)) { closedSince[place] = now; return; }
            if (now - since >= ClosedFor) Clear(place);
        }
    }

    /// <summary>Whether to ask before closing the place (see <see cref="BuybackRule.ShouldAsk"/>), with its sales and their total value.</summary>
    public BuybackCheck Check(string place, long threshold, bool gameShowsBuyback = false)
    {
        var list = At(place);
        return new BuybackCheck(BuybackRule.ShouldAsk(list, threshold, gameShowsBuyback), list, list.Count == 0 ? null : BuybackRule.Total(list));
    }
}

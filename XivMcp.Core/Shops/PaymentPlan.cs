using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>What one trade costs of one thing (an item or a currency), and how much of it the player holds.</summary>
public readonly record struct PaymentCost(uint ItemId, uint Amount, long Held);

/// <summary>
/// One way to buy an item at an exchange: what a trade costs and gives, the exchanges (SpecialShop ids) that offer it this way (several
/// when they share a name and price), the NPCs that open them, and the quest still needed, if any.
/// </summary>
public sealed record PaymentOption(string Shop, IReadOnlyList<uint> ShopIds, uint Units, IReadOnlyList<PaymentCost> Costs,
                                   IReadOnlyList<uint> Npcs, uint MissingQuest = 0)
{
    /// <summary>The cost item ids, which tell two ways of paying apart.</summary>
    public IReadOnlyList<uint> CostIds => Costs.Select(c => c.ItemId).ToList();

    /// <summary>Trades needed for <paramref name="quantity"/> items.</summary>
    public long Trades(int quantity) => (long)Math.Ceiling(quantity / (double)Math.Max(1u, Units));

    /// <summary>The player holds what <paramref name="trades"/> trades take.</summary>
    public bool Covers(long trades) => Costs.Count > 0 && Costs.All(c => c.Held >= c.Amount * trades);
}

public enum PaymentDecisionKind { Refuse, One, Choose }

/// <summary>What buy_item does about paying: refuse (with why), go with one way, or let the player choose among several.</summary>
public sealed record PaymentDecision(PaymentDecisionKind Kind, IReadOnlyList<PaymentOption> Options, string? Problem = null);

/// <summary>Deciding how to pay for an exchange item before travelling to a vendor.</summary>
public static class PaymentPlan
{
    /// <summary>
    /// Options with the same costs are one way of paying, wherever they are sold: the player chooses what to pay with, not the shop
    /// (the Itinerant Moogle's two "Newest" exchanges; a scrip item on a city exchange page and in a shop elsewhere). Options whose
    /// exchange still needs a quest stay apart from open ones, so a group never sends the player to a shop that won't sell yet. The
    /// first option's order is kept; the shop names are joined.
    /// </summary>
    public static List<PaymentOption> Group(IEnumerable<PaymentOption> options)
    {
        var groups = new List<PaymentOption>();
        foreach (var option in options)
        {
            var same = groups.FindIndex(g => g.Units == option.Units && SameCosts(g.Costs, option.Costs) &&
                                             (g.MissingQuest == 0) == (option.MissingQuest == 0));
            if (same < 0) { groups.Add(option); continue; }
            var g = groups[same];
            groups[same] = g with
            {
                Shop = g.Shop.Split(" or ").Contains(option.Shop) ? g.Shop : $"{g.Shop} or {option.Shop}",
                ShopIds = g.ShopIds.Concat(option.ShopIds).Distinct().ToList(),
                Npcs = g.Npcs.Concat(option.Npcs).Distinct().ToList(),
            };
        }
        return groups;
    }

    private static bool SameCosts(IReadOnlyList<PaymentCost> a, IReadOnlyList<PaymentCost> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => y.ItemId == x.ItemId && y.Amount == x.Amount));

    /// <summary>
    /// The ways the player can pay for <paramref name="quantity"/> (with <paramref name="upTo"/>, for at least one trade): only exchanges
    /// some NPC opens and whose quest is done, only those taking <paramref name="payWith"/> and the approval's currency when given. None:
    /// refuse, saying what each way costs and what the player holds.
    /// </summary>
    public static PaymentDecision Decide(IReadOnlyList<PaymentOption> options, int quantity, bool upTo, uint? payWith, uint? approvalCurrency,
                                         Func<uint, string> name)
    {
        var reachable = options.Where(o => o.Npcs.Count > 0).ToList();
        var open = reachable.Where(o => o.MissingQuest == 0).ToList();
        var candidates = open;
        if (payWith is { } pay) candidates = candidates.Where(o => o.CostIds.Contains(pay)).ToList();
        if (approvalCurrency is { } currency) candidates = candidates.Where(o => o.CostIds.Contains(currency)).ToList();

        if (candidates.Count == 0)
        {
            var why = payWith is { } p && open.All(o => !o.CostIds.Contains(p))
                ? $"No exchange sells it for {name(p)}."
                : approvalCurrency is { } c && open.All(o => !o.CostIds.Contains(c))
                    ? $"No exchange sells it for {name(c)}, the approval's currency."
                    : open.Count == 0 && reachable.Count > 0
                        ? "The exchanges that sell it need a quest first."
                        : "No exchange that an NPC opens sells it.";
            return new PaymentDecision(PaymentDecisionKind.Refuse, [], Explain(why, reachable, quantity, name));
        }

        var affordable = candidates.Where(o => o.Covers(upTo ? 1 : o.Trades(quantity))).ToList();
        if (affordable.Count == 0)
            return new PaymentDecision(PaymentDecisionKind.Refuse, [],
                Explain(upTo ? "You do not have enough for even one trade." : $"You do not have enough for {quantity}.", candidates, quantity, name));
        // A standing approval already says how the player pays: no choice to make.
        return affordable.Count == 1 || approvalCurrency is not null
            ? new PaymentDecision(PaymentDecisionKind.One, [affordable[0]])
            : new PaymentDecision(PaymentDecisionKind.Choose, affordable);
    }

    /// <summary>"1 Irregular Tomestone of Mendacity (you have 48)", for every cost of one trade, and the total for the quantity.</summary>
    public static string Describe(PaymentOption o, int quantity, Func<uint, string> name)
    {
        var trades = o.Trades(quantity);
        var costs = string.Join(" and ", o.Costs.Select(c => $"{c.Amount * trades:N0} {name(c.ItemId)} (you have {c.Held:N0})"));
        var per = o.Units > 1 ? $", {o.Units} per trade" : "";
        return $"{costs}: {o.Shop}{per}";
    }

    private static string Explain(string why, IReadOnlyList<PaymentOption> options, int quantity, Func<uint, string> name) =>
        options.Count == 0 ? why : why + " Ways to pay: " + string.Join("; ", options.Select(o =>
            Describe(o, quantity, name) + (o.MissingQuest != 0 ? " (needs a quest first)" : ""))) + ".";
}

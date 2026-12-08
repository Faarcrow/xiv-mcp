using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Permissions;

namespace XivMcp.Shops;

/// <summary>What one trade costs of one thing (an item or a currency), and how much of it the player holds.</summary>
public readonly record struct PaymentCost(uint ItemId, uint Amount, long Held);

/// <summary>The kind of shop a way to pay goes through: a gil shop, an exchange (SpecialShop), a Grand Company seal exchange or a free company credit exchange.</summary>
public enum ShopKind : byte { Gil, Exchange, GrandCompany, CompanyCredits }

/// <summary>An NPC that opens a shop but is not there for the player yet (the story has not put it up), and why.</summary>
public readonly record struct AbsentNpc(uint Npc, string Why);

/// <summary>
/// One way to buy an item: what a trade costs and gives, the shops (row ids) that offer it this way (several when they ask the same),
/// the NPCs that open them, and why it can't be used yet (a quest, rank or event), if so. <paramref name="Absent"/>: NPCs that open
/// them but are not there for the player yet (<see cref="PaymentPlan.Present"/>), left out of <paramref name="Npcs"/>.
/// </summary>
public sealed record PaymentOption(string Shop, IReadOnlyList<uint> ShopIds, uint Units, IReadOnlyList<PaymentCost> Costs,
                                   IReadOnlyList<uint> Npcs, string? Locked = null, ShopKind Kind = ShopKind.Exchange,
                                   IReadOnlyList<AbsentNpc>? Absent = null)
{
    public const uint Gil = 1;

    /// <summary>The free company's credits, which are no item: an id no item row has stands for them in costs.</summary>
    public const uint CompanyCredits = 0xFCC00000;

    /// <summary>The cost item ids, which tell two ways of paying apart.</summary>
    public IReadOnlyList<uint> CostIds => Costs.Select(c => c.ItemId).ToList();

    /// <summary>Paid with gil alone.</summary>
    public bool PaysGil => Costs.Count == 1 && Costs[0].ItemId == Gil;

    /// <summary>Trades needed for <paramref name="quantity"/> items.</summary>
    public long Trades(int quantity) => (long)Math.Ceiling(quantity / (double)Math.Max(1u, Units));

    /// <summary>The player holds what <paramref name="trades"/> trades take, above what they keep (<paramref name="keep"/>, per cost; none by default).</summary>
    public bool Covers(long trades, System.Func<uint, long>? keep = null) =>
        Costs.Count > 0 && Costs.All(c => c.Held - (keep?.Invoke(c.ItemId) ?? 0) >= c.Amount * trades);
}

public enum PaymentDecisionKind { Refuse, One, Choose }

/// <summary>What buy_item does about paying: refuse (with why), go with one way, or let the player choose among several.</summary>
public sealed record PaymentDecision(PaymentDecisionKind Kind, IReadOnlyList<PaymentOption> Options, string? Problem = null);

/// <summary>Deciding how to pay for an item before travelling to a vendor.</summary>
public static class PaymentPlan
{
    /// <summary>
    /// Options with the same costs are one way of paying, wherever they are sold: the player chooses what to pay with, not the shop
    /// (the Itinerant Moogle's two "Newest" exchanges; a scrip item on a city exchange page and in a shop elsewhere; one price at
    /// every gil merchant). Options that can't be used yet stay apart from open ones, so a group never sends the player to a shop that
    /// won't sell yet. The first option's order is kept; the shop names are joined (at most three, then "and N more").
    /// </summary>
    public static List<PaymentOption> Group(IEnumerable<PaymentOption> options) => GroupOptions(options);

    /// <summary>
    /// Leaves out the NPCs the travel plugin finds no way to (<paramref name="reachable"/> false; null is unknown, e.g. an NPC the game data
    /// does not place, and is kept). A way left without NPCs is locked with the reason, so it is not offered as a choice.
    /// </summary>
    public static List<PaymentOption> Reachable(IEnumerable<PaymentOption> options, Func<uint, bool?> reachable) =>
        options.Select(o =>
        {
            if (o.Npcs.Count == 0) return o;
            var kept = o.Npcs.Where(n => reachable(n) != false).ToList();
            if (kept.Count == o.Npcs.Count) return o;
            return kept.Count > 0 ? o with { Npcs = kept }
                 : o with { Locked = o.Locked ?? "no way is known to any NPC that sells it this way (a zone not unlocked yet, or an aetheryte not attuned)" };
        }).ToList();

    /// <summary>
    /// Leaves out the NPCs that are not there for the player yet (<paramref name="notThere"/> says why; null: there), keeping them in
    /// <see cref="PaymentOption.Absent"/> so the reason can be shown. A way left without NPCs keeps them all and is locked with the
    /// first reason, so it is not offered but says why.
    /// </summary>
    public static List<PaymentOption> Present(IEnumerable<PaymentOption> options, Func<uint, string?> notThere) =>
        options.Select(o =>
        {
            var absent = o.Npcs.Select(n => (Npc: n, Why: notThere(n))).Where(x => x.Why is not null).Select(x => new AbsentNpc(x.Npc, x.Why!)).ToList();
            if (absent.Count == 0) return o;
            var kept = o.Npcs.Where(n => absent.All(a => a.Npc != n)).ToList();
            return kept.Count > 0 ? o with { Npcs = kept, Absent = absent } : o with { Absent = absent, Locked = o.Locked ?? absent[0].Why };
        }).ToList();

    private static List<PaymentOption> GroupOptions(IEnumerable<PaymentOption> options)
    {
        var groups = new List<(PaymentOption Option, List<string> Names)>();
        foreach (var option in options)
        {
            var same = groups.FindIndex(g => g.Option.Kind == option.Kind && g.Option.Units == option.Units && SameCosts(g.Option.Costs, option.Costs) &&
                                             (g.Option.Locked is null) == (option.Locked is null));
            if (same < 0) { groups.Add((option, [option.Shop])); continue; }
            var (g, names) = groups[same];
            if (!names.Contains(option.Shop)) names.Add(option.Shop);
            groups[same] = (g with
            {
                ShopIds = g.ShopIds.Concat(option.ShopIds).Distinct().ToList(),
                Npcs = g.Npcs.Concat(option.Npcs).Distinct().ToList(),
            }, names);
        }
        return groups.Select(g => g.Option with { Shop = JoinNames(g.Names) }).ToList();
    }

    private static string JoinNames(List<string> names) =>
        names.Count <= 3 ? string.Join(" or ", names) : $"{string.Join(", ", names.Take(3))} and {names.Count - 3} more";

    private static bool SameCosts(IReadOnlyList<PaymentCost> a, IReadOnlyList<PaymentCost> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => y.ItemId == x.ItemId && y.Amount == x.Amount));

    /// <summary>
    /// The ways the player can pay for <paramref name="quantity"/> (with <paramref name="upTo"/>, for at least one trade) above what they
    /// keep (<paramref name="keep"/>, the "Always keep" amounts): only shops some NPC opens and that can be used now, only those taking
    /// <paramref name="payWith"/> and the approval's currency when given. Without either, gil wins when a gil shop sells it (gil
    /// purchases need no choice). None: refuse, saying what each way costs and what the player holds.
    /// </summary>
    public static PaymentDecision Decide(IReadOnlyList<PaymentOption> options, int quantity, bool upTo, uint? payWith, uint? approvalCurrency,
                                         Func<uint, string> name, Func<uint, long>? keep = null)
    {
        var reachable = options.Where(o => o.Npcs.Count > 0).ToList();
        var open = reachable.Where(o => o.Locked is null).ToList();
        var candidates = open;
        if (payWith is { } pay) candidates = candidates.Where(o => o.CostIds.Contains(pay)).ToList();
        if (approvalCurrency is { } currency) candidates = candidates.Where(o => o.CostIds.Contains(currency)).ToList();

        if (candidates.Count == 0)
        {
            string NoneFor(uint currency, string what) => reachable.Any(o => o.CostIds.Contains(currency))
                ? $"The shops that sell it for {what} cannot be used yet."
                : $"No shop sells it for {what}.";
            var why = payWith is { } p && open.All(o => !o.CostIds.Contains(p))
                ? NoneFor(p, name(p))
                : approvalCurrency is { } c && open.All(o => !o.CostIds.Contains(c))
                    ? NoneFor(c, $"{name(c)}, the approval's currency")
                    : open.Count == 0 && reachable.Count > 0
                        ? "The shops that sell it cannot be used yet."
                        : "No shop that an NPC opens sells it.";
            return new PaymentDecision(PaymentDecisionKind.Refuse, [], Explain(why, reachable, quantity, name));
        }

        long Trades(PaymentOption o) => upTo ? 1 : o.Trades(quantity);
        var affordable = candidates.Where(o => o.Covers(Trades(o), keep)).ToList();
        if (affordable.Count == 0)
        {
            var enough = upTo ? "enough for even one trade" : $"enough for {quantity}";
            var kept = keep is not null && candidates.Any(o => o.Covers(Trades(o))) ? " above what you keep (Always keep in /xivmcp)" : "";
            return new PaymentDecision(PaymentDecisionKind.Refuse, [], Explain($"You do not have {enough}{kept}.", candidates, quantity, name));
        }
        if (payWith is null && approvalCurrency is null && affordable.FirstOrDefault(o => o.PaysGil) is { } gil)
            return new PaymentDecision(PaymentDecisionKind.One, [gil]);
        // A standing approval already says how the player pays: no choice to make.
        return affordable.Count == 1 || approvalCurrency is not null
            ? new PaymentDecision(PaymentDecisionKind.One, [affordable[0]])
            : new PaymentDecision(PaymentDecisionKind.Choose, affordable);
    }

    /// <summary>"3 Irregular Tomestone of Mendacity (you have 48): Past Irregular Tomestone Exchange, 10 per trade", for the quantity.</summary>
    public static string Describe(PaymentOption o, int quantity, Func<uint, string> name)
    {
        var trades = o.Trades(quantity);
        var costs = string.Join(" and ", o.Costs.Select(c => $"{c.Amount * trades:N0} {name(c.ItemId)} (you have {c.Held:N0})"));
        var per = o.Units > 1 ? $", {o.Units} per trade" : "";
        return $"{costs}: {o.Shop}{per}";
    }

    /// <summary>A way to pay as a choice in the approval window: what it costs, what you have, where, and how many a trade gives.</summary>
    public static string Choice(PaymentOption o, int quantity, Func<uint, string> name)
    {
        var trades = o.Trades(quantity);
        var costs = string.Join(" and ", o.Costs.Select(c => $"{Amount(c.ItemId, c.Amount * trades, name)} (you have {(c.ItemId == PaymentOption.Gil ? PromptText.Gil(c.Held) : PromptText.Number(c.Held))})"));
        return $"{costs}: {o.Shop}" + (o.Units > 1 ? $", {PromptText.Number(o.Units)} per trade" : "");
    }

    /// <summary>
    /// A way to pay for <paramref name="quantity"/> as cells of the shop's pick table: with <paramref name="get"/> first how many of the
    /// item its trades give (next to the quantity asked, as it is about the item), then Pay with (the currency, with its icon), Cost
    /// and You have (plain numbers: the currency is named beside them).
    /// </summary>
    public static IReadOnlyList<PromptCell> Way(PaymentOption o, int quantity, Func<uint, string> name, bool get = false)
    {
        var trades = o.Trades(quantity);
        var first = o.Costs.Count > 0 ? o.Costs[0].ItemId : 0;
        var cells = new List<PromptCell>();
        if (get) cells.Add(PromptText.Number(Gets(o, quantity)));
        cells.Add(new(string.Join(" and ", o.Costs.Select(c => name(c.ItemId))), first is 0 or PaymentOption.CompanyCredits ? null : first));
        cells.Add(string.Join(" and ", o.Costs.Select(c => PromptText.Number(c.Amount * trades))));
        cells.Add(string.Join(" and ", o.Costs.Select(c => PromptText.Number(c.Held))));
        return cells;
    }

    /// <summary>How many of the item the trades for <paramref name="quantity"/> give (10 per trade, 15 wanted: 20).</summary>
    public static long Gets(PaymentOption o, int quantity) => o.Trades(quantity) * Math.Max(1, o.Units);

    /// <summary>Where a way to pay is bought, and how many a trade gives: what the pick table shows on hover.</summary>
    public static string Where(PaymentOption o) => o.Shop + (o.Units > 1 ? $", {PromptText.Number(o.Units)} per trade" : "");

    /// <summary>Whether its trades give more than <paramref name="quantity"/> (10 per trade, 15 wanted: 20).</summary>
    public static bool GivesMore(PaymentOption o, int quantity) => Gets(o, quantity) > quantity;

    /// <summary>
    /// What a shop list paying with several currencies costs in all, as a table under it: one row per currency (in the order the list
    /// first uses them) with its icon, what the ways chosen cost in it, and what the player has, so it shows at a glance whether
    /// there is enough. Null for one currency (its total is a row of the list) and when no currency pays for more than one item: then
    /// the list's own rows say it all.
    /// </summary>
    public static PromptTable? Totals(IReadOnlyList<(PaymentOption Way, int Quantity)> lines, Func<uint, string> name)
    {
        var currencies = new List<(uint ItemId, long Cost, long Held, int Uses)>();
        foreach (var (way, quantity) in lines)
            foreach (var c in way.Costs)
            {
                var i = currencies.FindIndex(x => x.ItemId == c.ItemId);
                var cost = c.Amount * way.Trades(quantity);
                if (i < 0) currencies.Add((c.ItemId, cost, c.Held, 1));
                else currencies[i] = currencies[i] with { Cost = currencies[i].Cost + cost, Uses = currencies[i].Uses + 1 };
            }
        if (currencies.Count < 2 || currencies.All(c => c.Uses == 1)) return null;
        return new PromptTable([new("Pay with"), new("Cost", PromptAlign.Right), new("You have", PromptAlign.Right)],
            currencies.Select(c => (IReadOnlyList<PromptCell>)
                [new PromptCell(name(c.ItemId), c.ItemId is 0 or PaymentOption.CompanyCredits ? null : c.ItemId), PromptText.Number(c.Cost), PromptText.Number(c.Held)])
                .ToList(),
            "Total");
    }

    private static string Amount(uint itemId, long amount, Func<uint, string> name) =>
        itemId == PaymentOption.Gil ? PromptText.Gil(amount) : $"{PromptText.Number(amount)} {name(itemId)}";

    private static string Explain(string why, IReadOnlyList<PaymentOption> options, int quantity, Func<uint, string> name) =>
        options.Count == 0 ? why : why + " Ways to pay: " + string.Join("; ", options.Select(o =>
            Describe(o, quantity, name) + (o.Locked is { } locked ? $" ({locked})" : ""))) + ".";
}

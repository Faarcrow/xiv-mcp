using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>A line of a shopping list once its way to pay is known: how many are still needed and how they are paid.</summary>
public sealed record PlannedLine(int Index, uint ItemId, string Name, int Need, PaymentOption Way);

/// <summary>A line left out of the purchase, and why.</summary>
public sealed record SkippedLine(int Index, string Name, string Reason);

/// <summary>One stop: an NPC and the lines (indexes) bought there.</summary>
public sealed record Visit(uint Npc, IReadOnlyList<int> Lines);

/// <summary>Planning a shopping list: what fits the player's currencies, and the fewest stops that sell all of it.</summary>
public static class ShoppingPlan
{
    /// <summary>
    /// Spends in list order. A line whose cost, added to the lines before it, would go below what the player keeps of a currency
    /// (<paramref name="reserve"/>) is left out, or with <paramref name="upTo"/> cut to the trades that still fit.
    /// </summary>
    public static (List<PlannedLine> Kept, List<SkippedLine> Skipped) Fit(IReadOnlyList<PlannedLine> lines, Func<uint, long> reserve, bool upTo,
                                                                          Func<uint, string> name)
    {
        var spent = new Dictionary<uint, long>();
        var kept = new List<PlannedLine>();
        var skipped = new List<SkippedLine>();
        foreach (var line in lines)
        {
            long Free(PaymentCost c) => Math.Max(0, c.Held - reserve(c.ItemId) - spent.GetValueOrDefault(c.ItemId));
            var trades = line.Way.Trades(line.Need);
            var fits = line.Way.Costs.Count == 0 ? 0 : line.Way.Costs.Min(c => Free(c) / Math.Max(1u, c.Amount));
            var take = line;
            if (fits < trades)
            {
                if (!upTo || fits <= 0)
                {
                    skipped.Add(new SkippedLine(line.Index, line.Name, Short(line, trades, Free, reserve, name)));
                    continue;
                }
                take = line with { Need = (int)Math.Min(line.Need, fits * Math.Max(1u, line.Way.Units)) };
                trades = fits;
            }
            foreach (var c in take.Way.Costs) spent[c.ItemId] = spent.GetValueOrDefault(c.ItemId) + c.Amount * trades;
            kept.Add(take);
        }
        return (kept, skipped);
    }

    private static string Short(PlannedLine line, long trades, Func<PaymentCost, long> free, Func<uint, long> reserve, Func<uint, string> name)
    {
        var c = line.Way.Costs.FirstOrDefault(c => free(c) < c.Amount * trades);
        if (c.ItemId == 0) return "It cannot be paid for.";
        var keep = reserve(c.ItemId) > 0 ? $", you keep {reserve(c.ItemId):N0}" : "";
        var before = c.Held - reserve(c.ItemId) - free(c) > 0 ? " and the items before it take the rest" : "";
        return $"It needs {c.Amount * trades:N0} {name(c.ItemId)}: you have {c.Held:N0}{keep}{before}.";
    }

    /// <summary>What the lines cost together, per currency or item.</summary>
    public static Dictionary<uint, long> Totals(IEnumerable<PlannedLine> lines)
    {
        var totals = new Dictionary<uint, long>();
        foreach (var line in lines)
            foreach (var c in line.Way.Costs)
                totals[c.ItemId] = totals.GetValueOrDefault(c.ItemId) + c.Amount * line.Way.Trades(line.Need);
        return totals;
    }

    /// <summary>
    /// The fewest NPCs that between them sell every line, each line bought from the first of them (in <paramref name="preference"/>
    /// order: nearest first) that sells it; of two equally short sets, the one nearer by that order. Lines nobody sells are left out.
    /// </summary>
    public static List<Visit> Visits(IReadOnlyList<PlannedLine> lines, IReadOnlyList<uint> preference)
    {
        var ranks = new Dictionary<uint, int>();
        for (var i = 0; i < preference.Count; i++) ranks.TryAdd(preference[i], i);
        int Rank(uint npc) => ranks.TryGetValue(npc, out var r) ? r : preference.Count + (int)(npc % 1_000_000);
        var sellable = lines.Where(l => l.Way.Npcs.Count > 0).ToList();
        List<uint>? best = null;
        long bestRank = long.MaxValue;
        var nodes = 0;

        void Search(List<PlannedLine> uncovered, List<uint> chosen)
        {
            if (++nodes > 20_000) return;
            if (uncovered.Count == 0)
            {
                long rank = chosen.Sum(n => (long)Rank(n));
                if (best is null || chosen.Count < best.Count || (chosen.Count == best.Count && rank < bestRank))
                {
                    best = [.. chosen];
                    bestRank = rank;
                }
                return;
            }
            if (best is not null && chosen.Count >= best.Count) return;
            var hardest = uncovered.OrderBy(l => l.Way.Npcs.Count).First();
            var options = hardest.Way.Npcs.Distinct()
                .OrderByDescending(n => uncovered.Count(l => l.Way.Npcs.Contains(n))).ThenBy(Rank).ToList();
            foreach (var npc in options)
            {
                chosen.Add(npc);
                Search(uncovered.Where(l => !l.Way.Npcs.Contains(npc)).ToList(), chosen);
                chosen.RemoveAt(chosen.Count - 1);
            }
        }

        Search(sellable, []);
        if (best is null) return [];
        var order = best.OrderBy(Rank).ToList();
        return order.Select(npc => new Visit(npc, sellable.Where(l => order.First(n => l.Way.Npcs.Contains(n)) == npc).Select(l => l.Index).ToList()))
                    .Where(v => v.Lines.Count > 0).ToList();
    }

    /// <summary>
    /// How many a line still needs: <paramref name="quantity"/> more, or with <paramref name="own"/> up to that many owned in all
    /// (0 when the player already has them). A <paramref name="unique"/> item (the game lets a player hold one) needs at most the one
    /// not held yet: the server refuses a second, and the market board still reports it bought.
    /// </summary>
    public static int Need(int quantity, int? own, int held, bool unique = false)
    {
        var need = own is { } total ? Math.Max(0, total - held) : quantity;
        return unique ? Math.Min(need, Math.Max(0, 1 - held)) : need;
    }

    /// <summary>
    /// How many trades what the player holds now (<paramref name="held"/>, one amount per cost) pays for without going below the
    /// reserves: checked again before each batch, since the plan was made before travelling. 0 or less when not even one.
    /// </summary>
    public static long TradesAbove(IReadOnlyList<PaymentCost> costs, IReadOnlyList<long> held, Func<uint, long> keep) =>
        costs.Count == 0 ? long.MaxValue : costs.Select((c, i) => (held[i] - keep(c.ItemId)) / Math.Max(1, c.Amount)).Min();
}

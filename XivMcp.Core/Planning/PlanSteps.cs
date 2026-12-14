using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace XivMcp.Planning;

/// <summary>
/// A job step a plan adds: its id, tool, arguments and title. <paramref name="BestEffort"/>: the job goes on whatever it does (the next
/// pass sees what is still missing).
/// </summary>
public sealed record PlannedStep(string Id, string Tool, JsonObject Args, string Note, bool BestEffort = true);

/// <summary>
/// The job steps that carry out a <see cref="SourcePlan"/>, worked out when the plan runs (S80: steps from the live state, not a list
/// written earlier): take from the armoury chest and the saddlebag, take from the retainers, buy at vendors and currency exchanges, buy
/// on the market board under the cap, gather, fish, then prepare and run
/// the crafts, and last the planning step again (<see cref="Again"/>). Each step that only gets things may fall short without stopping
/// the job: the next pass sees what is still missing and tries another way. Counts are "how many to have in the bags" where the tool
/// takes that ('own', gather_until's quantity), so a step run again doesn't get the same things twice.
/// </summary>
public static class PlanSteps
{
    /// <summary>Planning passes before the step says what it couldn't get (the first plan, then two more tries).</summary>
    public const int MaxPasses = 3;

    /// <summary>Runs of a duty for a random drop before the next pass looks again (random sources last, with a limit).</summary>
    public const int DutyRuns = 10;

    /// <param name="facts">The facts the plan was made from (bag counts, retainer stock).</param>
    /// <param name="listName">The Artisan list the crafts go to.</param>
    /// <param name="again">The planning step's arguments for the next pass (null: no next pass).</param>
    /// <param name="approvals">
    /// The job's spending approvals (S81) per currency, gil being 1: the purchase steps spend within them without asking again.
    /// </param>
    /// <param name="self">The planning step's id in its job: the steps it adds get "self-" before their ids, which a later step's
    /// "{{id.path}}" names (a venture's return).</param>
    public static List<PlannedStep> For(SourcePlan plan, IReadOnlyDictionary<uint, ItemFacts> facts, long? cap, string listName, JsonObject? again,
                                        IReadOnlyDictionary<uint, string>? approvals = null, string self = "obtain")
    {
        string? approval = approvals?.GetValueOrDefault(Gil);
        var steps = new List<PlannedStep>();
        var portions = plan.Decisions.SelectMany(d => d.From.Select(p => (Decision: d, Portion: p))).ToList();
        string Id(uint item) => item.ToString(CultureInfo.InvariantCulture);

        // What each item's bags will hold before each kind of step, so its count is "until you have" (bags now, plus whole retainer
        // stacks withdrawn, plus each source before it).
        var expected = plan.Decisions.ToDictionary(d => d.ItemId, d => facts.TryGetValue(d.ItemId, out var f) ? f.InBags : 0);

        // The armoury chest and the saddlebag (whole stacks, into any bag page with room); the saddlebag's window opens first.
        var unpack = portions.Where(x => x.Portion.Source is ItemSource.Armoury or ItemSource.Saddlebag).ToList();
        if (unpack.Any(x => x.Portion.Source == ItemSource.Saddlebag))
            steps.Add(new PlannedStep("saddlebag", "open_window", new JsonObject { ["window"] = "Chocobo Saddlebag" }, "Open the saddlebag"));
        if (unpack.Count > 0)
        {
            var moves = new JsonArray();
            foreach (var (d, p) in unpack)
                foreach (var (container, quantity) in p.Places ?? [])
                {
                    moves.Add(new JsonObject { ["item_id"] = d.ItemId, ["from_container"] = container, ["to_container"] = "bags" });
                    expected[d.ItemId] += quantity;
                }
            var where = unpack.Select(x => x.Portion.Source).Distinct().Select(s => s == ItemSource.Armoury ? "the armoury chest" : "the saddlebag");
            steps.Add(new PlannedStep("unpack", "move_items", new JsonObject { ["moves"] = moves, ["continue_on_error"] = true },
                                      $"Take {Count(unpack.Count)} from {string.Join(" and ", where)}"));
        }

        var fetch = portions.Where(x => x.Portion.Source == ItemSource.Retainers).ToList();
        // The company chest: the nearest one (any company chest opens the company's), its window open, whole stacks out.
        var chest = portions.Where(x => x.Portion.Source == ItemSource.FcChest).ToList();
        if (chest.Count > 0)
        {
            steps.Add(new PlannedStep("chest-go", "navigate_to", new JsonObject { ["destination"] = "company_chest" }, "Go to a company chest"));
            steps.Add(new PlannedStep("chest-open", "interact_with_object", new JsonObject { ["name"] = "Company Chest" }, "Open the company chest"));
            var moves = new JsonArray();
            foreach (var (d, p) in chest)
                foreach (var (container, quantity) in p.Places ?? [])
                {
                    moves.Add(new JsonObject { ["item_id"] = d.ItemId, ["from_container"] = container, ["to_container"] = "bags" });
                    expected[d.ItemId] += quantity;
                }
            steps.Add(new PlannedStep("chest", "move_items", new JsonObject { ["moves"] = moves, ["continue_on_error"] = true }, $"Take {Count(chest.Count)} from the company chest"));
        }

        if (fetch.Count > 0)
        {
            var transfers = new JsonArray();
            foreach (var (d, p) in fetch)
                foreach (var (retainer, _) in p.Places ?? [])
                {
                    transfers.Add(new JsonObject { ["item_id"] = d.ItemId, ["from"] = retainer, ["to"] = "player" });
                    // Whole stacks come back: all that retainer holds of it.
                    expected[d.ItemId] += facts[d.ItemId].OnRetainers?.Where(r => r.Retainer == retainer).Sum(r => r.Quantity) ?? 0;
                }
            steps.Add(new PlannedStep("fetch", "transfer_retainer_items", new JsonObject { ["transfers"] = transfers },
                                      $"Take {Count(fetch.Count)} from the retainers"));
        }

        // Ventures go out first, at the bell: the other steps run while the retainers are away. They are collected before the crafts.
        var ventures = portions.Where(x => x.Portion.Source == ItemSource.Venture).SelectMany(x => (x.Portion.Ventures ?? []).Select(v => (x.Decision, v))).ToList();
        foreach (var (d, v) in ventures)
            steps.Add(new PlannedStep($"venture-{Slug(v.Retainer)}", "assign_venture", new JsonObject { ["retainer"] = v.Retainer, ["venture_id"] = v.VentureId },
                                      $"Send {v.Retainer} for {d.Name}"));

        // A list names each item once (the tools refuse an item listed twice): an item with two portions of one kind, such as seals that
        // would pass the cap and then seals for the rest, is one entry for both.
        var vendor = OnePerItem(portions.Where(x => x.Portion.Source == ItemSource.Vendor));
        if (vendor.Count > 0)
            steps.Add(new PlannedStep("vendor", "buy_item", WithApproval(new JsonObject
            {
                ["items"] = new JsonArray(vendor.Select(g => (JsonNode)new JsonObject { ["item"] = Id(g.Key), ["own"] = expected[g.Key] += g.Sum(x => x.Portion.Quantity) }).ToArray()),
            }, approval), $"Buy {Count(vendor.Count)} from vendors"));

        // An exchange step per currency, each under its own approval; the currency is named, so buy_item pays with it.
        foreach (var byCurrency in portions.Where(x => x.Portion.Source == ItemSource.Currency).GroupBy(x => x.Portion.Currency))
        {
            var items = OnePerItem(byCurrency);
            steps.Add(new PlannedStep($"exchange{byCurrency.Key}", "buy_item", WithApproval(new JsonObject
            {
                ["items"] = new JsonArray(items.Select(g => (JsonNode)new JsonObject
                {
                    ["item"] = Id(g.Key), ["own"] = expected[g.Key] += g.Sum(x => x.Portion.Quantity), ["pay_with"] = Id(byCurrency.Key),
                }).ToArray()),
            }, approvals?.GetValueOrDefault(byCurrency.Key)), $"Buy {Count(items.Count)} with {CurrencyName(byCurrency.Key, facts)}"));
        }

        var market = OnePerItem(portions.Where(x => x.Portion.Source == ItemSource.Market));
        if (market.Count > 0)
            steps.Add(new PlannedStep("market", "buy_from_market_board", WithApproval(new JsonObject
            {
                ["items"] = new JsonArray(market.Select(g => (JsonNode)new JsonObject
                {
                    ["item"] = Id(g.Key),
                    ["own"] = expected[g.Key] += g.Sum(x => x.Portion.Quantity),
                    ["max_unit_price"] = g.Max(x => MaxUnitPrice(x.Portion, cap)),
                }).ToArray()),
            }, approval), $"Buy {Count(market.Count)} on the market board"));

        var gather = OnePerItem(portions.Where(x => x.Portion.Source == ItemSource.Gather));
        if (gather.Count > 0)
            steps.Add(new PlannedStep("gather", "gather_until", new JsonObject
            {
                ["items"] = new JsonArray(gather.Select(g => (JsonNode)new JsonObject { ["item"] = Id(g.Key), ["quantity"] = expected[g.Key] += g.Sum(x => x.Portion.Quantity) }).ToArray()),
            }, $"Gather {Count(gather.Count)}"));

        foreach (var (d, p) in portions.Where(x => x.Portion.Source == ItemSource.Fish))
            steps.Add(new PlannedStep($"fish{d.ItemId}", "fish_until", new JsonObject { ["fish"] = Id(d.ItemId), ["quantity"] = p.Quantity }, $"Fish {p.Quantity} {d.Name}"));

        foreach (var (d, p) in portions.Where(x => x.Portion.Source == ItemSource.Hunt))
            steps.Add(new PlannedStep($"hunt{d.ItemId}", "farm_monster_drops", new JsonObject { ["item"] = Id(d.ItemId), ["quantity"] = expected[d.ItemId] += p.Quantity },
                                      $"Hunt {p.Quantity} {d.Name}"));

        // Desynthesis and reduction are random: what the plan uses up (at most 10 items an item), one step each; approved in the start
        // window, they don't ask again. The next pass says what is still missing.
        foreach (var (source, id, tool, verb) in new[] { (ItemSource.Desynth, "desynth", "desynthesize_items", "Desynthesize"), (ItemSource.Reduce, "reduce", "reduce_items", "Reduce") })
        {
            var used = portions.Where(x => x.Portion.Source == source).SelectMany(x => x.Portion.Consumes ?? [])
                .GroupBy(c => c.Item).Select(g => (Item: g.Key, Count: g.Sum(c => c.Count))).ToList();
            if (used.Count > 0)
                steps.Add(new PlannedStep(id, tool, new JsonObject
                {
                    ["items"] = new JsonArray(used.Select(c => (JsonNode)new JsonObject { ["item"] = Id(c.Item), ["quantity"] = c.Count }).ToArray()),
                }, $"{verb} {Count(used.Count)}"));
        }

        // A duty's chests are random: a limit on runs, then the next pass says what is still missing.
        foreach (var (d, p) in portions.Where(x => x.Portion.Source == ItemSource.Duty))
            steps.Add(new PlannedStep($"duty{d.ItemId}", "farm_duty_item", new JsonObject
            {
                ["item"] = Id(d.ItemId), ["quantity"] = expected[d.ItemId] += p.Quantity, ["max_runs"] = DutyRuns,
            }, $"Run a duty for {p.Quantity} {d.Name}"));

        foreach (var (d, v) in ventures)
        {
            var id = $"venture-{Slug(v.Retainer)}";
            steps.Add(new PlannedStep($"{id}-wait", "wait", new JsonObject { ["until"] = $"{{{{{self}-{id}.returns}}}}" }, $"Wait for {v.Retainer}"));
            steps.Add(new PlannedStep($"{id}-collect", "collect_venture", new JsonObject { ["retainer"] = v.Retainer }, $"Collect {v.Retainer}'s venture"));
            steps.Add(new PlannedStep($"{id}-take", "transfer_retainer_items", new JsonObject
            {
                ["transfers"] = new JsonArray(new JsonObject { ["item_id"] = d.ItemId, ["from"] = v.Retainer, ["to"] = "player" }),
            }, $"Take {d.Name} from {v.Retainer}"));
            expected[d.ItemId] += v.Quantity;
        }

        // The crafts: exactly the plan's, intermediates included (deepest first in the list); an intermediate the plan buys or takes
        // from stock isn't crafted, even when a purchase fell short (the next pass decides again).
        var crafted = plan.Decisions.Where(d => d.Target && d.From.Any(p => p.Source == ItemSource.Craft)).ToList();
        if (crafted.Count > 0)
        {
            steps.Add(new PlannedStep("prepare", "prepare_craft_plan", new JsonObject
            {
                ["items"] = new JsonArray(crafted.Select(d => (JsonNode)new JsonObject { ["item"] = Id(d.ItemId), ["quantity"] = d.From.Where(p => p.Source == ItemSource.Craft).Sum(p => p.Quantity) }).ToArray()),
                ["exact_crafts"] = new JsonArray(plan.Decisions.Where(d => d.From.Any(p => p.Source == ItemSource.Craft))
                    .Select(d => (JsonNode)new JsonObject { ["item"] = Id(d.ItemId), ["crafts"] = d.From.Where(p => p.Source == ItemSource.Craft).Sum(p => p.Crafts) }).ToArray()),
                ["use_retainers"] = false,
                ["list_name"] = listName,
            }, "Prepare the crafts"));
            steps.Add(new PlannedStep("craft", "run_crafting_list", new JsonObject { ["list"] = listName }, "Craft"));
        }

        if (again is not null) steps.Add(new PlannedStep("check", "obtain_items", again, "Check what is still missing", BestEffort: false));
        return steps;
    }

    /// <summary>The portions by item, in the order the items first come.</summary>
    private static List<IGrouping<uint, (Decision Decision, Portion Portion)>> OnePerItem(IEnumerable<(Decision Decision, Portion Portion)> portions) =>
        [.. portions.GroupBy(x => x.Decision.ItemId)];

    /// <summary>
    /// The most a market step may pay per unit wanted, before tax (as buy_from_market_board takes it): the cap less the tax, or with no
    /// cap, a quarter over what the plan counted (prices move).
    /// </summary>
    public static long MaxUnitPrice(Portion p, long? cap) =>
        cap is { } c ? (long)Math.Floor(c / SourcePlanner.Tax) : (long)Math.Ceiling(p.Gil / SourcePlanner.Tax / Math.Max(1, p.Quantity) * 1.25);

    /// <summary>
    /// The most the plan's purchase steps may spend, in gil: each vendor line at its price, each market line at the most it may pay per
    /// unit with tax. What the player approves in the start window (S81): the steps can't pay more than their limits anyway.
    /// </summary>
    public static long Budget(SourcePlan plan, long? cap) =>
        plan.Decisions.SelectMany(d => d.From).Sum(p => p.Source switch
        {
            ItemSource.Vendor => p.Gil,
            ItemSource.Market => (long)Math.Ceiling(MaxUnitPrice(p, cap) * p.Quantity * SourcePlanner.Tax),
            _ => 0,
        });

    private const uint Gil = 1;

    /// <summary>A step id part from a name: letters and digits, lower case.</summary>
    private static string Slug(string name) => new([.. name.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    private static string CurrencyName(uint currency, IReadOnlyDictionary<uint, ItemFacts> facts) =>
        facts.Values.SelectMany(f => f.Exchanges ?? []).FirstOrDefault(e => e.Currency == currency)?.Name ?? $"currency {currency}";

    private static JsonObject WithApproval(JsonObject args, string? approval)
    {
        if (approval is not null) args["approval"] = approval;
        return args;
    }

    /// <summary>
    /// The next pass's exclusions: per item, the sources this pass tries that get things (vendor, exchange, market, gathering, fishing,
    /// hunting, a duty), added to
    /// the ones tried before. An item still missing next time is not sent the same way again; crafting is kept (its materials may come).
    /// </summary>
    public static Dictionary<uint, HashSet<ItemSource>> Tried(SourcePlan plan, IReadOnlyDictionary<uint, IReadOnlySet<ItemSource>>? before)
    {
        var tried = (before ?? new Dictionary<uint, IReadOnlySet<ItemSource>>()).ToDictionary(kv => kv.Key, kv => kv.Value.ToHashSet());
        foreach (var d in plan.Decisions)
            foreach (var p in d.From.Where(p => p.Source is ItemSource.Vendor or ItemSource.Currency or ItemSource.Market or ItemSource.Gather or ItemSource.Fish
                                                or ItemSource.Hunt or ItemSource.Duty or ItemSource.Desynth or ItemSource.Venture or ItemSource.Reduce))
            {
                if (!tried.TryGetValue(d.ItemId, out var set)) tried[d.ItemId] = set = [];
                set.Add(p.Source);
            }
        return tried;
    }

    /// <summary>The exclusions as the planning step's argument: [{ "item": id, "sources": ["market", ...] }].</summary>
    public static JsonArray TriedJson(Dictionary<uint, HashSet<ItemSource>> tried) =>
        new(tried.Where(kv => kv.Value.Count > 0).Select(kv => (JsonNode)new JsonObject
        {
            ["item"] = kv.Key,
            ["sources"] = new JsonArray(kv.Value.Select(s => (JsonNode)Code(s)).ToArray()),
        }).ToArray());

    /// <summary>Reads <see cref="TriedJson"/> back; unknown entries are skipped.</summary>
    public static Dictionary<uint, IReadOnlySet<ItemSource>> ParseTried(JsonNode? node)
    {
        var result = new Dictionary<uint, IReadOnlySet<ItemSource>>();
        foreach (var o in (node as JsonArray ?? []).OfType<JsonObject>())
        {
            // A number as written (from a uint, a long or parsed JSON alike), or a string of one.
            if (!uint.TryParse(o["item"]?.ToJsonString().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) continue;
            var sources = (o["sources"] as JsonArray ?? []).Select(s => FromCode(s?.ToString())).OfType<ItemSource>().ToHashSet();
            if (sources.Count > 0) result[id] = sources;
        }
        return result;
    }

    public static string Code(ItemSource s) => s.ToString().ToLowerInvariant();

    public static ItemSource? FromCode(string? code) => Enum.TryParse<ItemSource>(code, ignoreCase: true, out var s) ? s : null;

    private static string Count(int n) => n == 1 ? "1 item" : $"{n} items";
}

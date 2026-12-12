using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Planning;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Getting items by the player's rules (S75): the crafting planner decides where each item of the tree comes from, and obtain_items
/// carries the plan out as job steps it adds after itself, then plans again from what the bags hold until everything is there or it
/// says what it can't get.
/// </summary>
internal static class ObtainTools
{
    internal const string Tool = "obtain_items";

    /// <summary>The plan's rules as tool arguments, shared with plan_craft.</summary>
    internal const string PolicySchema = """
        "preset": { "type": "string", "enum": ["buy_first", "cheapest", "no_gil", "grand_company"], "description": "How to choose sources (default buy_first): buy_first = a gil vendor, then the market board under the cap, then craft, gather, fish (fewest steps); cheapest = the least gil among vendor, market and crafting, then gather and fish; no_gil = craft, gather and fish, vendors last, no market board; grand_company = buy_first with a 1,000 gil cap." },
        "max_unit_price": { "type": "integer", "minimum": 1, "description": "Most gil per unit wanted, vendor and market board alike (overrides the preset's cap)." },
        "keep": { "type": "array", "items": { "type": "string" }, "description": "Items never to use up from your bags or retainers (e.g. relic materials)." },
        "pins": { "type": "array", "items": { "type": "object", "properties": { "item": { "type": "string" }, "source": { "type": "string", "enum": ["vendor", "market", "craft", "gather", "fish"] } }, "required": ["item", "source"] }, "description": "Per item, the only source to use for it." }
        """;

    public static IEnumerable<McpTool> Create(Configuration config, RetainerTracker retainers, Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "obtain_items",
            Description = "Gets items into your bags by your rules: from retainers, gil vendors, the market board, gathering, fishing and crafting.\n" +
                          "'items': [{ item, quantity }], quantity = how many to have in your bags. Plans where each item of the recipe tree " +
                          "comes from (as plan_craft shows: 'preset', 'max_unit_price', 'keep', 'pins'), then adds the steps after itself in " +
                          "its job: take from retainers, buy at vendors, buy on the market board under the cap, gather, fish, prepare and run " +
                          "the crafts. Then it plans again from your bags: what is still missing is sent another way (a market buy that left " +
                          "an item out: crafted, or from a vendor), up to 3 passes; then it falls short naming what it couldn't get and why. " +
                          "Before buying, one window in game shows every purchase and the most it may spend; approved, the job's purchases " +
                          "within it don't ask again. Called directly it starts a job; as a job step it adds its steps after itself. " +
                          "Watch it with wait_for_job. Needs each step's module in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 30,
                      "items": { "type": "object", "properties": { "item": { "type": "string" }, "quantity": { "type": "integer", "minimum": 1, "description": "How many to have in your bags (default 1)." } }, "required": ["item"] }
                    },
                    {{PolicySchema}},
                    "use_retainers": { "type": "boolean", "description": "Take from your retainers (cached inventories, default true)." },
                    "craft_intermediates": { "type": "boolean", "description": "Craft intermediate materials instead of only getting them (default true)." },
                    "pass": { "type": "integer", "minimum": 1, "description": "Set by the tool for its own next pass." },
                    "approval": { "type": "string", "description": "Set by the tool for its own next pass: the job's spending approval from its start window." },
                    "tried": { "type": "array", "description": "Set by the tool for its own next pass: sources already tried per item." }
                  },
                  "required": ["items"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var targets = await Targets(args).ConfigureAwait(false);
                // Called directly: a job with this one step, which plans when it runs.
                if (!args.InJob)
                {
                    var step = new JobManager.Step { Id = "obtain", Tool = Tool, Args = (JsonObject)args.Raw.DeepClone() };
                    var launch = jobs().StartOrInsert(Tool, $"Obtain {string.Join(", ", targets.Select(t => $"{t.Quantity} {Items.Name(t.ItemId)}").Take(3))}", [step], client());
                    return new { started = launch.Started, added = launch.AddedText, next = launch.Next };
                }

                var pass = args.Int("pass", 1, 1, 99);
                var tried = PlanSteps.ParseTried(args.Node("tried"));
                var policy = await Policy(args, tried).ConfigureAwait(false);
                var (facts, marketNote) = await PlanFacts.Read(targets.Select(t => t.ItemId).ToList(), config, retainers, ct).ConfigureAwait(false);
                var plan = SourcePlanner.Plan(targets.Select(t => (t.ItemId, t.Quantity)).ToList(), facts, policy);
                var have = targets.Select(t => new { item = Items.Name(t.ItemId), wanted = t.Quantity, inBags = facts.TryGetValue(t.ItemId, out var f) ? f.InBags : 0 }).ToList();

                if (targets.All(t => facts.TryGetValue(t.ItemId, out var f) && f.InBags >= t.Quantity))
                    return new { done = true, pass, items = have };

                var acts = plan.Decisions.SelectMany(d => d.From).Any(p => p.Source != ItemSource.Bags);
                var missing = Missing(plan, targets, facts);
                if (pass >= PlanSteps.MaxPasses || !acts)
                    return ToolOutcome.Of(new { done = false, pass, items = have, plan = Describe(plan), marketNote }, missing,
                                          () => $"Couldn't get everything after {pass} pass(es): {ToolOutcome.List(missing)}.");

                // One window for the whole job's purchases (S81): approved, the purchase steps spend within it without asking again.
                // A later pass keeps the approval; its new purchases draw from what is left.
                var approval = args.String("approval") is { } kept && Approvals.Find(kept) is { Active: true } still ? still.Id : null;
                var budget = PlanSteps.Budget(plan, policy.MaxUnitPrice);
                if (budget > 0 && approval is null)
                    approval = await AskStart(plan, facts, policy, budget, targets, args.Caller, ct).ConfigureAwait(false);

                var again = (JsonObject)args.Raw.DeepClone();
                again["pass"] = pass + 1;
                again["tried"] = PlanSteps.TriedJson(PlanSteps.Tried(plan, tried));
                if (approval is not null) again["approval"] = approval;
                var listName = $"MCP: obtain {Items.Name(targets[0].ItemId)}";
                var planned = PlanSteps.For(plan, facts, policy.MaxUnitPrice, listName, again, approval);
                var steps = planned.Select(s => new JobManager.Step { Id = s.Id, Tool = s.Tool, Args = s.Args, Note = s.Note, BestEffort = s.BestEffort }).ToList();
                if (JobManager.Instance?.InsertAfterCurrent(Tool, steps) != true)
                    throw new ToolException("obtain_items adds its steps to the job it runs in, and no job step of it is running.");
                return new
                {
                    pass, items = have, plan = Describe(plan), marketNote,
                    added = planned.Select(s => s.Note).ToList(),
                    next = "Its steps run next in this job, then it checks what is still missing.",
                };
            },
        };
    }

    /// <summary>
    /// The job's start window: every purchase the plan makes and the most the steps may spend; approved, a spending approval bound to
    /// this job, covering the items of the recipe tree (a later pass may buy another of them instead). Declined, nothing is bought.
    /// </summary>
    private static async Task<string> AskStart(SourcePlan plan, IReadOnlyDictionary<uint, ItemFacts> facts, PlanPolicy policy, long budget,
                                               IReadOnlyList<(uint ItemId, int Quantity)> targets, Permissions.Caller? caller, CancellationToken ct)
    {
        var buys = plan.Decisions.SelectMany(d => d.From.Where(p => p.Source is ItemSource.Vendor or ItemSource.Market).Select(p => (d, p))).ToList();
        var what = string.Join(", ", targets.Select(t => Items.Name(t.ItemId)).Take(3)) + (targets.Count > 3 ? $" and {targets.Count - 3} more" : "");
        var prompt = new Permissions.ApprovalPrompt
        {
            Title = Permissions.PromptParagraph.Of("Buy what ", what, " needs, up to ", Permissions.PromptText.Gil(budget), "?"),
            Facts =
            [
                new("Planned", Permissions.PromptText.Gil(plan.Gil)),
                new("At most", $"{Permissions.PromptText.Gil(budget)} ({(policy.MaxUnitPrice is { } cap ? $"{Permissions.PromptText.Gil(cap)} a unit" : "a quarter over today's prices")})"),
                new("Then", plan.Crafts > 0 ? $"{Permissions.PromptText.Number(plan.Crafts)} crafts" : "no crafts"),
            ],
            Sections =
            [
                new Permissions.PromptTable([new("Item"), new("From"), new("Gil", Permissions.PromptAlign.Right)],
                    buys.Select(x => (IReadOnlyList<Permissions.PromptCell>)
                        [new(x.d.Name, x.d.ItemId, Count: x.p.Quantity), x.p.Source == ItemSource.Vendor ? "a vendor" : "the market board", Permissions.PromptText.Gil(x.p.Gil)]).ToList(),
                    "To buy"),
            ],
            IfApproved = "Purchases of these items within that total go ahead without asking again during this job; more gil, or other items, still ask.",
            IfDeclined = "Nothing is bought, and the job waits for your assistant.",
            Source = caller?.Name,
            Timeout = TimeSpan.FromMinutes(3),
        };
        (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow("nothing was bought");
        var validFor = TimeSpan.FromHours(24);
        var approval = Approvals.Add($"Job: {what}", 1, budget, facts.Keys.ToList(), validFor, caller?.ApprovalOwner ?? "assistant", JobManager.Instance?.RunningJobId);
        Approvals.SetAnswer(approval.Id, Shops.ApprovalAnswer.Approved, validFor);
        return approval.Id;
    }

    /// <summary>What the plan can't cover (with why, from the sources it considered), and targets still short of what is wanted.</summary>
    private static List<LeftOut> Missing(SourcePlan plan, IReadOnlyList<(uint ItemId, int Quantity)> targets, IReadOnlyDictionary<uint, ItemFacts> facts)
    {
        var left = plan.Decisions.Where(d => d.Missing > 0)
            .Select(d => new LeftOut(d.Name, string.Join("; ", d.Considered.Select(c => $"{SourcePlanner.Words(c.Source)}: {c.Why}").Distinct()), LeftOutCodes.Missing, d.Missing))
            .ToList();
        foreach (var (item, quantity) in targets)
        {
            var name = facts.TryGetValue(item, out var f) ? f.Name : $"item {item}";
            var inBags = f?.InBags ?? 0;
            if (inBags < quantity && left.All(l => l.What != name))
                left.Add(new LeftOut(name, $"{inBags} of {quantity} in your bags", LeftOutCodes.Missing, quantity - inBags));
        }
        return left;
    }

    /// <summary>The targets: items and how many to have in the bags.</summary>
    internal static Task<List<(uint ItemId, int Quantity)>> Targets(ToolArgs args) => Game.Run(() =>
    {
        var raw = (args.Array("items") ?? []).OfType<JsonObject>().ToList();
        if (raw.Count == 0) throw new ToolException("'items' needs at least one { item, quantity }.");
        return raw.Select(o => new ToolArgs(o))
            .Select(a => (Items.Resolve(a.String("item") ?? throw new ToolException("Each entry needs 'item'.")).RowId, a.Int("quantity", 1, 1, 99999)))
            .GroupBy(t => t.RowId).Select(g => (g.Key, g.Sum(t => t.Item2))).ToList();
    });

    /// <summary>The plan's rules from the arguments: the preset, the cap, items kept, pins, and sources tried by earlier passes.</summary>
    internal static Task<PlanPolicy> Policy(ToolArgs args, IReadOnlyDictionary<uint, IReadOnlySet<ItemSource>>? tried = null) => Game.Run(() =>
    {
        var preset = args.String("preset") ?? "buy_first";
        PlanPolicy policy;
        try { policy = PlanPolicy.Preset(preset, args.Node("max_unit_price") is null ? null : args.Int("max_unit_price", 1000, 1)); }
        catch (ArgumentException ex) { throw new ToolException(ex.Message); }
        var keep = args.StringList("keep").Select(n => Items.Resolve(n).RowId).ToHashSet();
        var pins = new Dictionary<uint, ItemSource>();
        foreach (var o in (args.Array("pins") ?? []).OfType<JsonObject>().Select(o => new ToolArgs(o)))
        {
            var item = Items.Resolve(o.String("item") ?? throw new ToolException("Each pin needs 'item'.")).RowId;
            pins[item] = PlanSteps.FromCode(o.String("source")) is { } s && s is not (ItemSource.Bags or ItemSource.Retainers)
                ? s : throw new ToolException($"Pin source must be vendor, market, craft, gather or fish, not '{o.String("source")}'.");
        }
        return policy with
        {
            UseRetainers = args.Bool("use_retainers", true),
            CraftIntermediates = args.Bool("craft_intermediates", true),
            Reserved = keep.Count > 0 ? keep : null,
            Pins = pins.Count > 0 ? pins : null,
            Excluded = tried is { Count: > 0 } ? tried : null,
        };
    });

    /// <summary>The plan for the assistant: per item where it comes from, with gil, what is missing and the sources considered.</summary>
    internal static object Describe(SourcePlan plan) => new
    {
        gil = plan.Gil,
        crafts = plan.Crafts,
        bought = new { vendor = plan.Units(ItemSource.Vendor), market = plan.Units(ItemSource.Market) },
        gathered = plan.Units(ItemSource.Gather) is var g && g > 0 ? g : (int?)null,
        fished = plan.Units(ItemSource.Fish) is var f && f > 0 ? f : (int?)null,
        items = plan.Decisions.Where(d => d.Needed > 0).Select(d => new
        {
            item = d.Name,
            needed = d.Needed,
            from = d.From.Select(p => new
            {
                source = PlanSteps.Code(p.Source),
                quantity = p.Quantity,
                gil = p.Gil > 0 ? p.Gil : (long?)null,
                crafts = p.Crafts > 0 ? p.Crafts : (int?)null,
                retainers = p.Retainers?.Select(r => $"{r.Retainer}: {r.Quantity}").ToList(),
            }).ToList(),
            missing = d.Missing > 0 ? d.Missing : (int?)null,
            considered = d.Considered.Count > 0 ? d.Considered.Select(c => new { source = PlanSteps.Code(c.Source), why = c.Why, gil = c.Gil }).ToList() : null,
        }).ToList(),
    };
}

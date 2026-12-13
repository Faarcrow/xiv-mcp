using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Planning;
using XivMcp.Shops;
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
        "preset": { "type": "string", "enum": ["buy_first", "cheapest", "no_gil", "grand_company"], "description": "How to choose sources (default buy_first): buy_first = a gil vendor, a currency exchange, then the market board under the cap, then craft, gather, fish (fewest steps); cheapest = the least gil among vendor, market and crafting (an exchange right after the gil vendor), then gather and fish; no_gil = craft, gather and fish, then exchanges, gil vendors last, no market board; grand_company = buy_first with a 1,000 gil cap. Spending a currency is the player's decision, asked in game." },
        "max_unit_price": { "type": "integer", "minimum": 1, "description": "Most gil per unit wanted, vendor and market board alike (overrides the preset's cap)." },
        "keep": { "type": "array", "items": { "type": "string" }, "description": "Items never to use up from what you own: bags, armoury chest, saddlebag, retainers (e.g. relic materials)." },
        "pins": { "type": "array", "items": { "type": "object", "properties": { "item": { "type": "string" }, "source": { "type": "string", "enum": ["vendor", "currency", "market", "craft", "gather", "fish", "hunt", "venture", "desynth", "reduce", "duty"] } }, "required": ["item", "source"] }, "description": "Per item, the only source to use for it (currency: an exchange that takes seals, tomestones, scrips and the like; hunt: monsters that drop it, with WahTools; venture: a free retainer's venture; desynth / reduce: desynthesizing or aetherially reducing items you own that nothing else uses; duty: a duty's chests, with AutoDuty)." }
        """;

    public static IEnumerable<McpTool> Create(Configuration config, RetainerTracker retainers, Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "obtain_items",
            Description = "Gets items into your bags by your rules: from what you own, vendors, the market board, gathering, fishing, crafting.\n" +
                          "'items': [{ item, quantity }], quantity = how many to have in your bags. Plans where each item of the recipe tree " +
                          "comes from (as plan_craft shows: 'preset', 'max_unit_price', 'keep', 'pins'), then adds the steps after itself in its " +
                          "job: take from the armoury chest, saddlebag, retainers and company chest; buy at vendors and exchanges, and on the " +
                          "market board under the cap; gather, fish, hunt; send free retainers on ventures (collected after the other steps); as " +
                          "a last resort, 10 a pass, desynthesize or reduce what you own and nothing else uses, or run a duty; then the crafts. It plans " +
                          "again from your bags: what is still missing is sent another way, up to 3 passes, then it falls short naming what it " +
                          "couldn't get and why. One window in game first shows every purchase and the most it may spend, and asks about each " +
                          "currency (unless saved), the company chest and items used up; a no plans again without it; a currency a later hand-in " +
                          "in the job would take past its cap is spent first. Approved, the job doesn't ask again within it. Called directly it " +
                          "starts a job; as a job step it adds its steps after itself. Watch it with wait_for_job. Needs each step's module in " +
                          "/xivmcp.",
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
                    "approvals": { "type": "array", "description": "Set by the tool for its own next pass: the job's spending approvals from its start window." },
                    "declined": { "type": "array", "description": "Set by the tool for its own next pass: currencies the player said not to spend this time." },
                    "fc_chest": { "type": "string", "description": "Set by the tool for its own next pass: the player's answer this time about the company chest (yes or no)." },
                    "no_use_up": { "type": "boolean", "description": "Set by the tool for its own next pass: the player said not to use up their items (desynthesis)." },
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
                var declined = (args.Array("declined") ?? []).Select(SpendDecisions.Number).OfType<uint>().ToHashSet();
                declined.UnionWith(SpendDecisions.Never());
                // The company chest: asked every time it is needed (shared with the company, no saved answer); "no" for this job.
                var chest = args.String("fc_chest");
                // Items used up (desynthesized): the player said no to it in this job.
                var noUseUp = args.Bool("no_use_up", false);
                var policy = await Policy(args, tried).ConfigureAwait(false) with
                {
                    Declined = declined,
                    UseFcChest = chest != "no",
                };
                if (noUseUp) policy = WithoutUseUp(policy);
                var (facts, marketNote) = await PlanFacts.Read(targets.Select(t => t.ItemId).ToList(), config, retainers, ct).ConfigureAwait(false);
                var plan = SourcePlanner.Plan(targets.Select(t => (t.ItemId, t.Quantity)).ToList(), facts, policy);
                // A hand-in later in this job that would pass a currency's cap: that part is spent first, and the plan made again.
                var (handIns, certainty) = await LaterHandIns(plan, facts, targets, ct).ConfigureAwait(false);
                if (HandInGains.PastCap(handIns) is { Count: > 0 } overflow)
                {
                    policy = policy with { Overflow = overflow };
                    plan = SourcePlanner.Plan(targets.Select(t => (t.ItemId, t.Quantity)).ToList(), facts, policy);
                }
                var have = targets.Select(t => new { item = Items.Name(t.ItemId), wanted = t.Quantity, inBags = facts.TryGetValue(t.ItemId, out var f) ? f.InBags : 0 }).ToList();

                if (targets.All(t => facts.TryGetValue(t.ItemId, out var f) && f.InBags >= t.Quantity))
                    return new { done = true, pass, items = have };

                var acts = plan.Decisions.SelectMany(d => d.From).Any(p => p.Source != ItemSource.Bags);
                var missing = Missing(plan, targets, facts);
                if (pass >= PlanSteps.MaxPasses || !acts)
                    return ToolOutcome.Of(new { done = false, pass, items = have, plan = Describe(plan), marketNote }, missing,
                                          () => $"Couldn't get everything after {pass} pass(es): {ToolOutcome.List(missing)}.");

                // One window for the whole job's purchases (S81): approved, the purchase steps spend within it without asking again.
                // A later pass keeps the approvals; its new purchases draw from what is left. A currency the player says no to is
                // planned around, and the window shows the new plan.
                var approvals = SpendDecisions.Kept(args.Array("approvals"));
                while (true)
                {
                    var (said, no, chestNo, useUpNo) = await AskStart(plan, facts, policy, targets, approvals, chest == "yes", handIns, args.Caller, ct).ConfigureAwait(false);
                    if (no.Count == 0 && !chestNo && !useUpNo)
                    {
                        approvals = said;
                        if (plan.Units(ItemSource.FcChest) > 0) chest = "yes";
                        break;
                    }
                    declined.UnionWith(no);
                    if (chestNo) chest = "no";
                    noUseUp |= useUpNo;
                    policy = policy with { Declined = declined, UseFcChest = chest != "no" };
                    if (noUseUp) policy = WithoutUseUp(policy);
                    plan = SourcePlanner.Plan(targets.Select(t => (t.ItemId, t.Quantity)).ToList(), facts, policy);
                    missing = Missing(plan, targets, facts);
                    if (!plan.Decisions.SelectMany(d => d.From).Any(p => p.Source != ItemSource.Bags))
                            return ToolOutcome.Of(new { done = false, pass, items = have, plan = Describe(plan), marketNote }, missing,
                                              () => $"Nothing left to get it with after what you said no to: {ToolOutcome.List(missing)}.");
                }

                var again = (JsonObject)args.Raw.DeepClone();
                again["pass"] = pass + 1;
                again["tried"] = PlanSteps.TriedJson(PlanSteps.Tried(plan, tried));
                again["approvals"] = SpendDecisions.Json(approvals);
                again["declined"] = new JsonArray(declined.Select(c => (JsonNode)c).ToArray());
                if (chest is not null) again["fc_chest"] = chest;
                if (noUseUp) again["no_use_up"] = true;
                var listName = $"MCP: obtain {Items.Name(targets[0].ItemId)}";
                var planned = PlanSteps.For(plan, facts, policy.MaxUnitPrice, listName, again, approvals, JobManager.Instance?.RunningStepId ?? "obtain");
                var steps = planned.Select(s => new JobManager.Step { Id = s.Id, Tool = s.Tool, Args = s.Args, Note = s.Note, BestEffort = s.BestEffort }).ToList();
                if (JobManager.Instance?.InsertAfterCurrent(Tool, steps) != true)
                    throw new ToolException("obtain_items adds its steps to the job it runs in, and no job step of it is running.");
                return new
                {
                    pass, items = have, plan = Describe(plan), marketNote,
                    laterHandIns = handIns.Count > 0 ? HandInsText(handIns) : null,
                    certainty = certainty.Count > 0 ? certainty : null,
                    added = planned.Select(s => s.Note).ToList(),
                    next = "Its steps run next in this job, then it checks what is still missing.",
                };
            },
        };
    }

    /// <summary>
    /// The job's start window (S81): every purchase the plan makes, the most the steps may spend in gil, a question per currency it would
    /// spend unless the player lets jobs spend it without asking (<see cref="SpendChoice"/>), and the company chest, asked every time it is
    /// needed unless said yes earlier in this job (only the chest: its buttons are the answer). Approved with every answer a yes, a spending approval per currency bound to this job (gil, and each
    /// currency for what the plan spends of it), covering the items of the recipe tree. A no comes back to plan without it. No window when
    /// there is nothing to ask. Declined, nothing is bought.
    /// </summary>
    /// <returns>
    /// The approvals per currency (gil is 1), the currencies the player said no to, whether they said no to the chest, and whether they
    /// said no to using up their items.
    /// </returns>
    private static async Task<(Dictionary<uint, string> Approvals, List<uint> No, bool ChestNo, bool UseUpNo)> AskStart(SourcePlan plan, IReadOnlyDictionary<uint, ItemFacts> facts,
        PlanPolicy policy, IReadOnlyList<(uint ItemId, int Quantity)> targets, Dictionary<uint, string> kept, bool chestYes, List<HandInGain> handIns,
        Permissions.Caller? caller, CancellationToken ct)
    {
        var approvals = new Dictionary<uint, string>(kept);
        var budget = PlanSteps.Budget(plan, policy.MaxUnitPrice);
        var spends = plan.Spends.Where(kv => !approvals.ContainsKey(kv.Key)).ToList();
        var asked = spends.Where(kv => !SpendDecisions.Always(kv.Key)).ToList();
        var chestUnits = plan.Units(ItemSource.FcChest);
        var askChest = chestUnits > 0 && !chestYes;
        var job = JobManager.Instance?.RunningJobId;
        // The player's items a random source uses up (desynthesis): can't be undone, so asked unless this job's window said yes already.
        var usedUp = UsedUp(plan);
        var askUse = usedUp.Any(u => !JobConsents.Has(job, u.Tool, u.Items));
        var what = string.Join(", ", targets.Select(t => Items.Name(t.ItemId)).Take(3)) + (targets.Count > 3 ? $" and {targets.Count - 3} more" : "");
        var gilNeeded = budget > 0 && !approvals.ContainsKey(1);
        // Only the chest, or only using up, to ask about: the window's buttons are the answer (the "no" plans without it), no question.
        var others = gilNeeded || asked.Count > 0;
        var chestOnly = askChest && !askUse && !others;
        var useOnly = askUse && !askChest && !others;
        var answers = new List<int>();
        if (others || askChest || askUse)
        {
            // Only what is the player's decision: what is bought (gil or a currency) and what the company chest gives. What the player
            // owns (bags, armoury chest, saddlebag, retainers) is moved without asking.
            var buys = plan.Decisions.SelectMany(d => d.From.Where(p => p.Source is ItemSource.Vendor or ItemSource.Market or ItemSource.Currency).Select(p => (d, p))).ToList();
            // The chest gives whole stacks: what leaves it is every stack taken, not only what the plan needs of it.
            var fromChest = plan.Decisions.SelectMany(d => d.From.Where(p => p.Source == ItemSource.FcChest)
                .Select(p => (d, p: p with { Quantity = p.Places?.Sum(s => s.Quantity) ?? p.Quantity }))).ToList();
            string From(Decision d, Portion p) => p.Source switch
            {
                ItemSource.Vendor => "a vendor",
                ItemSource.Market => "the market board",
                _ => facts.TryGetValue(d.ItemId, out var f) && f.Exchanges?.FirstOrDefault(e => e.Currency == p.Currency) is { } e ? e.Shop : "an exchange",
            };
            var prompt = await Game.Run(() =>
            {
                var sections = new List<Permissions.PromptSection>();
                if (buys.Count > 0)
                    sections.Add(new Permissions.PromptTable([new("Item"), new("From"), new("Cost", Permissions.PromptAlign.Right)],
                        buys.Select(x => (IReadOnlyList<Permissions.PromptCell>)
                        [
                            new(x.d.Name, x.d.ItemId, Count: x.p.Quantity), From(x.d, x.p),
                            x.p.Source == ItemSource.Currency ? new Permissions.PromptCell(Items.Name(x.p.Currency), x.p.Currency, Count: x.p.Spend) : Permissions.PromptText.Gil(x.p.Gil),
                        ]).ToList(), buys.Count > 1 ? "To buy" : null));
                if (fromChest.Count > 0 && buys.Count > 0)
                    sections.Add(new Permissions.PromptList(fromChest.Select(x => new Permissions.PromptCell(x.d.Name, x.d.ItemId, Count: x.p.Quantity)).ToList(), "From the company chest"));
                // A currency spent because it would pass its cap says so: it is the reason to spend it before gil.
                var past = plan.OverflowSpends;
                var questions = asked.Select(kv => new Permissions.PromptChoice($"Spend {Permissions.PromptText.Number(kv.Value)} {Items.NameFor(kv.Key, kv.Value)}?" +
                    (past.GetValueOrDefault(kv.Key) > 0 ? $" Otherwise {Permissions.PromptText.Number(Math.Min(kv.Value, HandInGains.PastCap(handIns).GetValueOrDefault(kv.Key)))} of them would pass the cap at the hand-in later in this job." : ""),
                    SpendDecisions.Options(kv.Key))).ToList();
                if (askChest && !chestOnly)
                    questions.Add(new Permissions.PromptChoice("Take those from the company chest too?", ["Yes", "No, plan them without the chest"]));
                if (askUse && !useOnly)
                    questions.Add(new Permissions.PromptChoice("Use those up too?", ["Yes", "No, plan them without it"]));
                var usedList = usedUp.SelectMany(u => u.Items.Select(i => new Permissions.PromptCell($"{Items.Name(i.Item)} ({u.Verb})", i.Item, Count: i.Count))).ToList();
                if (askUse && !useOnly) sections.Add(new Permissions.PromptList(usedList, "Used up (nothing else uses them; can't be undone)"));
                var sentList = plan.Decisions.SelectMany(d => d.From.Where(p => p.Ventures is not null).SelectMany(p => p.Ventures!)
                    .Select(v => new Permissions.PromptCell($"{v.Retainer} goes for {d.Name} (at least {v.Quantity}), back in about an hour", d.ItemId))).ToList();
                if (sentList.Count > 0) sections.Add(new Permissions.PromptList(sentList, "Ventures"));
                var facts_ = new List<Permissions.PromptFact>();
                if (budget > 0)
                {
                    facts_.Add(new("Gil planned", Permissions.PromptText.Gil(plan.Gil)));
                    facts_.Add(new("Gil at most", $"{Permissions.PromptText.Gil(budget)} ({(policy.MaxUnitPrice is { } cap ? $"{Permissions.PromptText.Gil(cap)} a unit" : "a quarter over today's prices")})"));
                }
                foreach (var g in handIns.GroupBy(h => h.Currency).Where(g => plan.Spends.ContainsKey(g.Key)))
                    facts_.Add(new(Items.NameFor(g.Key, 2), $"{Permissions.PromptText.Number(g.First().Now)} of {Permissions.PromptText.Number(g.First().Max)}, " +
                                                              $"{Permissions.PromptText.Number(g.First().Now + g.Sum(h => h.Gains))} after the hand-in"));
                foreach (var (currency, amount) in spends.Where(kv => SpendDecisions.Always(kv.Key)))
                    facts_.Add(new(Items.NameFor(currency, 2), $"{Permissions.PromptText.Number(amount)} (you said every time)"));
                if (fromChest.Count > 0 && !askChest) facts_.Add(new("Company chest", "you said yes earlier in this job"));
                // "Buy [icon] 1x Maelstrom Aetheryte Ticket?", "Buy 3 items?", with nothing to buy the chest's items, or what is used up.
                var title = buys.Count == 1 ? Permissions.PromptParagraph.Of("Buy ", new Permissions.PromptCell(buys[0].d.Name, buys[0].d.ItemId, Count: buys[0].p.Quantity), "?")
                          : buys.Count > 1 ? (Permissions.PromptParagraph)$"Buy {buys.Count} items?"
                          : fromChest.Count == 1 && askChest ? Permissions.PromptParagraph.Of("Take ", new Permissions.PromptCell(fromChest[0].d.Name, fromChest[0].d.ItemId, Count: fromChest[0].p.Quantity), " from the company chest?")
                          : fromChest.Count > 1 && askChest ? $"Take {fromChest.Count} items from the company chest?"
                          : usedList.Count == 1 ? Permissions.PromptParagraph.Of($"{Upper(usedUp[0].Verb)} ", new Permissions.PromptCell(Items.Name(usedUp[0].Items[0].Item), usedUp[0].Items[0].Item, Count: usedUp[0].Items[0].Count), "?")
                          : usedList.Count > 1 ? $"Use up {usedList.Count} items?"
                          : sentList.Count == 1 ? "Send a retainer on a venture?"
                          : $"Send {sentList.Count} retainers on ventures?";
                return new Permissions.ApprovalPrompt
                {
                    Title = title,
                    Context = askChest ? "The company chest is shared with your free company."
                            : useOnly ? $"For {what}: nothing else uses {(usedList.Count == 1 ? "it" : "them")}, and what comes out is random."
                            : null,
                    Facts = facts_,
                    Sections = buys.Count == 0 && fromChest.Count > 1 && askChest ? [new Permissions.PromptList(fromChest.Select(x => new Permissions.PromptCell(x.d.Name, x.d.ItemId, Count: x.p.Quantity)).ToList())]
                             : useOnly && usedList.Count > 1 ? [new Permissions.PromptList(usedList)]
                             : sections,
                    Irreversible = askUse,
                    Choices = questions,
                    IfApproved = (buys.Count > 0 ? "These purchases go ahead without asking again during this job; buying more, or other items, still asks. " : "") +
                                 (questions.Count > 0 ? "Answering no plans the items again without it, and shows you the new plan." : ""),
                    IfDeclined = chestOnly ? "The items are planned again without the company chest, and you see the new plan."
                               : useOnly ? "Nothing is used up; the items are planned again without it, and you see the new plan."
                               : "Nothing is bought or taken, and the job waits for your assistant.",
                    ApproveLabel = chestOnly ? "Take them" : useOnly ? Upper(usedUp[0].Verb) : null,
                    DeclineLabel = chestOnly ? "Don't take them" : useOnly ? "Don't" : null,
                    Source = caller?.Name,
                    Timeout = TimeSpan.FromMinutes(3),
                };
            }).ConfigureAwait(false);
            var answer = await Consent.Ask(prompt, ct).ConfigureAwait(false);
            // With only the chest (or only using up) asked, its decline button is the "no": plan without it. Closed or unanswered still stops.
            if (chestOnly && answer.How == Permissions.PromptEnd.Declined) return (approvals, [], true, false);
            if (useOnly && answer.How == Permissions.PromptEnd.Declined) return (approvals, [], false, true);
            answers = [.. answer.OrThrow("nothing was bought or taken").Picks];
        }

        var no = new List<uint>();
        for (var i = 0; i < asked.Count; i++)
        {
            var (yes, always) = SpendDecisions.Read(answers[i]);
            var currency = asked[i].Key;
            await Game.Run(() => { if (always) SpendDecisions.Keep(currency, yes); return true; }).ConfigureAwait(false);
            if (!yes) no.Add(currency);
        }
        var at = asked.Count;
        var chestNo = askChest && !chestOnly && answers[at++] == 1;
        var useUpNo = askUse && !useOnly && answers[at] == 1;
        if (no.Count > 0 || chestNo || useUpNo) return (approvals, no, chestNo, useUpNo);

        if (askUse && job is not null)
            foreach (var u in usedUp) JobConsents.Add(job, u.Tool, u.Items);
        var validFor = TimeSpan.FromHours(24);
        void Approve(uint currency, long max)
        {
            var a = Approvals.Add($"Job: {what}", currency, max, facts.Keys.ToList(), validFor, caller?.ApprovalOwner ?? "assistant", job);
            Approvals.SetAnswer(a.Id, Shops.ApprovalAnswer.Approved, validFor);
            approvals[currency] = a.Id;
        }
        if (gilNeeded) Approve(1, budget);
        foreach (var (currency, amount) in spends) Approve(currency, amount);
        return (approvals, no, false, false);
    }

    /// <summary>What the plan uses up of the player's items, per tool that does it: the tool, the verb the window says, the items.</summary>
    private static List<(string Tool, string Verb, List<(uint Item, int Count)> Items)> UsedUp(SourcePlan plan) =>
        plan.Decisions.SelectMany(d => d.From).Where(p => p.Consumes is { Count: > 0 }).GroupBy(p => p.Source)
            .Select(g => (Tool: g.Key switch { ItemSource.Desynth => "desynthesize_items", ItemSource.Reduce => "reduce_items", _ => g.Key.ToString() },
                          Verb: g.Key switch { ItemSource.Desynth => "desynthesize", ItemSource.Reduce => "aetherially reduce", _ => "use up" },
                          Items: g.SelectMany(p => p.Consumes!).GroupBy(c => c.Item).Select(c => (c.Key, c.Sum(x => x.Count))).ToList()))
            .ToList();

    /// <summary>The policy without the sources that use up the player's items.</summary>
    private static PlanPolicy WithoutUseUp(PlanPolicy policy) => policy with { Order = policy.Order.Where(s => s is not (ItemSource.Desynth or ItemSource.Reduce)).ToList() };

    private static string Upper(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>
    /// What the hand-ins later in this job would bring (S79), only those: deliver_to_grand_company the seals of today's missions the bags
    /// will hold, turn_in_collectables the scrips of the collectables. A crafted item counts at what its Raphael solution is certain to
    /// reach (HQ doubling a supply mission's seals, a collectable's tier), the solution built when none is cached; otherwise as NQ, or
    /// not at all for a collectable (undercounting is safe: the hand-in's own window settles the rest). Also why each crafted item
    /// counts as it does.
    /// </summary>
    private static async Task<(List<HandInGain> Gains, List<string> Certainty)> LaterHandIns(SourcePlan plan, IReadOnlyDictionary<uint, ItemFacts> facts,
                                                                                         IReadOnlyList<(uint ItemId, int Quantity)> targets, CancellationToken ct)
    {
        var later = JobManager.Instance?.StepsAfter(Tool) ?? [];
        var deliver = later.Where(s => s.Tool == "deliver_to_grand_company").ToList();
        var turnIn = later.Where(s => s.Tool == "turn_in_collectables").ToList();
        var gains = new List<HandInGain>();
        var certainty = new List<string>();
        if (deliver.Count == 0 && turnIn.Count == 0) return (gains, certainty);

        // What the crafts make: per target, how many and the recipe; each checked once, when a hand-in takes it.
        var crafted = plan.Decisions.Where(d => d.Target).Select(d => (d.ItemId, Units: d.From.Where(p => p.Source == ItemSource.Craft).Sum(p => p.Quantity)))
            .Where(c => c.Units > 0 && facts.TryGetValue(c.ItemId, out var f) && f.Recipe is not null).ToDictionary(c => c.ItemId, c => c.Units);
        var outcomes = new Dictionary<uint, Crafting.CraftOutcome?>();
        async Task<Crafting.CraftOutcome?> Outcome(uint item)
        {
            if (!outcomes.TryGetValue(item, out var o))
                outcomes[item] = o = await Certain(facts[item].Recipe!.RecipeId, Items.Name(item), certainty, ct).ConfigureAwait(false);
            return o;
        }

        var wanted = targets.ToDictionary(t => t.ItemId, t => t.Quantity);
        if (deliver.Count > 0)
        {
            var kinds = await Game.Run(() => deliver.SelectMany(s => GrandCompanyTools.KindsOf(new ToolArgs(s.Args))).ToHashSet()).ConfigureAwait(false);
            // Supply missions double for HQ: a crafted one counts as HQ only when its solution is certain to reach it.
            var hq = new Dictionary<uint, int>();
            var supply = (await GrandCompanyTools.OpenMissions(kinds, ct).ConfigureAwait(false) ?? []).Where(m => m.Tab == Deliveries.GcTab.Supply)
                .Select(m => m.ItemId).ToHashSet();
            foreach (var (item, units) in crafted.Where(c => supply.Contains(c.Key)))
                if (await Outcome(item).ConfigureAwait(false) is { } o)
                {
                    if (o.NotSureHq is { } why) certainty.Add($"{Items.Name(item)}: counted NQ, {why}.");
                    else
                    {
                        hq[item] = units;
                        certainty.Add($"{Items.Name(item)}: HQ for certain (its solution reaches quality {o.Quality:N0} of {o.QualityMax:N0} at worst).");
                    }
                }
            (int, int) After(uint item) =>
                (Math.Max(Items.CountInBags(item), wanted.GetValueOrDefault(item)), Items.CountHqInBags(item) + hq.GetValueOrDefault(item));
            if (await GrandCompanyTools.PlannedSeals(kinds, After, ct).ConfigureAwait(false) is { } seals)
                gains.Add(new HandInGain("deliver_to_grand_company", seals.Seal, seals.Now, seals.Max, seals.Gains));
        }
        if (turnIn.Count > 0)
        {
            var only = await Game.Run(() => turnIn.Any(s => new ToolArgs(s.Args).StringList("items").Count == 0) ? null
                : turnIn.SelectMany(s => new ToolArgs(s.Args).StringList("items")).Select(i => Items.Resolve(i, ItemMatch.Exact).RowId).ToHashSet()).ConfigureAwait(false);
            var collectables = new List<(uint, int, int)>();
            foreach (var (item, units) in crafted)
            {
                if (!await Game.Run(() => Collectables.RewardFor(item) is not null).ConfigureAwait(false) || await Outcome(item).ConfigureAwait(false) is not { } o) continue;
                if (o.SureCollectability > 0)
                {
                    collectables.Add((item, units, o.SureCollectability));
                    certainty.Add($"{Items.Name(item)}: collectability {o.SureCollectability} for certain.");
                }
                else certainty.Add($"{Items.Name(item)}: not counted, {o.Uncertain ?? "its solution reaches no collectable tier"}.");
            }
            foreach (var (currency, (now, max, add)) in await Game.Run(() => CollectableTools.PlannedScrips(collectables, only)).ConfigureAwait(false))
                gains.Add(new HandInGain("turn_in_collectables", currency, now, max, add));
        }
        return (gains, certainty);
    }

    /// <summary>
    /// What a craft is certain to reach: the cached Raphael solution simulated (<see cref="ArtisanBridge.Simulate"/>), built first when
    /// none is cached (up to 90 s). Null, with why in <paramref name="notes"/>, when it can't be known.
    /// </summary>
    private static async Task<Crafting.CraftOutcome?> Certain(uint recipeId, string name, List<string> notes, CancellationToken ct)
    {
        if (!CraftGatherTools.ArtisanLoaded)
        {
            notes.Add($"{name}: counted NQ, Artisan isn't loaded.");
            return null;
        }
        try
        {
            if (!await Game.Run(ArtisanBridge.CliAvailable).ConfigureAwait(false))
            {
                notes.Add($"{name}: counted NQ, Artisan's Raphael solver (raphael-cli) is missing.");
                return null;
            }
            var p = await Game.Run(() => ArtisanBridge.Predict(recipeId)).ConfigureAwait(false);
            if (!p.HasSolution)
            {
                XivMcp.Jobs.CallStatus.Set($"Solving {name} to see if it comes out HQ", null, null, null, XivMcp.Jobs.Activities.Wait);
                if (!p.InProgress) await Game.Run(() => { ArtisanBridge.Build(recipeId); return true; }).ConfigureAwait(false);
                for (var until = DateTime.UtcNow.AddSeconds(90); DateTime.UtcNow < until && !p.HasSolution;)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    p = await Game.Run(() => ArtisanBridge.Predict(recipeId)).ConfigureAwait(false);
                    if (!p.InProgress && !p.HasSolution) break;
                }
                if (!p.HasSolution)
                {
                    notes.Add($"{name}: counted NQ, no Raphael solution {(p.InProgress ? "within 90 s" : "came")}.");
                    return null;
                }
            }
            return await Game.Run(() => ArtisanBridge.Simulate(recipeId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            notes.Add($"{name}: counted NQ, Artisan couldn't simulate it ({ex.Message.TrimEnd('.')}).");
            return null;
        }
    }

    private static List<string> HandInsText(List<HandInGain> gains) => gains.Select(g =>
        $"{g.HandIn}: +{g.Gains:N0} {Items.NameFor(g.Currency, g.Gains)} ({g.Now:N0} now, cap {g.Max:N0})").ToList();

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
            .Select(a => (Items.Resolve(a.String("item") ?? throw new ToolException("Each entry needs 'item'."), ItemMatch.Exact).RowId, a.Int("quantity", 1, 1, 99999)))
            .GroupBy(t => t.RowId).Select(g => (g.Key, g.Sum(t => t.Item2))).ToList();
    });

    /// <summary>The plan's rules from the arguments: the preset, the cap, items kept, pins, and sources tried by earlier passes.</summary>
    internal static Task<PlanPolicy> Policy(ToolArgs args, IReadOnlyDictionary<uint, IReadOnlySet<ItemSource>>? tried = null) => Game.Run(() =>
    {
        var preset = args.String("preset") ?? "buy_first";
        PlanPolicy policy;
        try { policy = PlanPolicy.Preset(preset, args.Node("max_unit_price") is null ? null : args.Int("max_unit_price", 1000, 1)); }
        catch (ArgumentException ex) { throw new ToolException(ex.Message); }
        var keep = args.StringList("keep").Select(n => Items.Resolve(n, ItemMatch.Exact).RowId).ToHashSet();
        var pins = new Dictionary<uint, ItemSource>();
        foreach (var o in (args.Array("pins") ?? []).OfType<JsonObject>().Select(o => new ToolArgs(o)))
        {
            var item = Items.Resolve(o.String("item") ?? throw new ToolException("Each pin needs 'item'."), ItemMatch.Exact).RowId;
            pins[item] = PlanSteps.FromCode(o.String("source")) is { } s && s is not (ItemSource.Bags or ItemSource.Armoury or ItemSource.Saddlebag or ItemSource.Retainers)
                ? s : throw new ToolException($"Pin source must be vendor, currency, market, craft, gather, fish, hunt, venture, desynth, reduce or duty, not '{o.String("source")}'.");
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
        bought = new { vendor = plan.Units(ItemSource.Vendor), exchange = plan.Units(ItemSource.Currency) is var x && x > 0 ? x : (int?)null, market = plan.Units(ItemSource.Market) },
        spends = plan.Spends.Count > 0 ? plan.Spends.Select(kv => new { currency = Items.Name(kv.Key), amount = kv.Value }).ToList() : null,
        gathered = plan.Units(ItemSource.Gather) is var g && g > 0 ? g : (int?)null,
        fished = plan.Units(ItemSource.Fish) is var f && f > 0 ? f : (int?)null,
        hunted = plan.Units(ItemSource.Hunt) is var h && h > 0 ? h : (int?)null,
        fromDuties = plan.Units(ItemSource.Duty) is var u && u > 0 ? u : (int?)null,
        fromDesynthesis = plan.Units(ItemSource.Desynth) is var ds && ds > 0 ? ds : (int?)null,
        fromReduction = plan.Units(ItemSource.Reduce) is var rd && rd > 0 ? rd : (int?)null,
        fromVentures = plan.Units(ItemSource.Venture) is var vs && vs > 0 ? vs : (int?)null,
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
                pays = p.Spend > 0 ? $"{p.Spend:N0} {Items.Name(p.Currency)}" : null,
                pastCap = p.Overflow ? true : (bool?)null,
                usesUp = p.Consumes?.Select(c => $"{c.Count}x {Items.Name(c.Item)}").ToList(),
                ventures = p.Ventures?.Select(v => $"{v.Retainer}: at least {v.Quantity}").ToList(),
                places = p.Places?.Select(r => $"{r.Place}: {r.Quantity}").ToList(),
            }).ToList(),
            missing = d.Missing > 0 ? d.Missing : (int?)null,
            considered = d.Considered.Count > 0 ? d.Considered.Select(c => new { source = PlanSteps.Code(c.Source), why = c.Why, gil = c.Gil }).ToList() : null,
        }).ToList(),
    };
}

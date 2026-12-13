using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shopping;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>buy_item: plans a shopping list from the game data, asks the player once, then buys stop by stop.</summary>
internal static partial class ShopTools
{
    /// <summary>A direct call answers within about a minute: a list with more items, or more than one stop, belongs in a job step.</summary>
    private const int DirectCallLines = 6;

    private sealed record Wanted(string Query, int Quantity, int? Own, string? PayWith);

    /// <summary>One line of the list as it goes: what is needed, how it is paid, what came of it.</summary>
    private sealed class Line(int index, string name)
    {
        public int Index { get; } = index;
        public string Name { get; set; } = name;
        public uint ItemId { get; set; }
        public int Need { get; set; }
        public List<PaymentOption> Options { get; set; } = [];
        public PaymentDecision? Decision { get; set; }
        public uint? PayWith { get; set; }
        public uint? Approved { get; set; }
        public PaymentOption? Way { get; set; }
        public bool UsesApproval { get; set; }
        public string? Left { get; set; }
        public int Bought { get; set; }
        public string? From { get; set; }

        /// <summary>Not needed: already held (with 'own') or already learned. Not an error.</summary>
        public bool Satisfied { get; set; }

        /// <summary>Left out because the currency did not reach it: with up_to, that is how the list ends, not an error.</summary>
        public bool RanOut { get; set; }

        public bool Active => Left is null && Way is not null;
    }

    /// <summary>The shopping list from 'items'.</summary>
    private static List<Wanted> WantedList(ToolArgs args)
    {
        var items = args.Array("items") ?? throw new ToolException("'items' is required: the shopping list, one entry for a single item.");
        var list = new List<Wanted>();
        foreach (var node in items)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var text)) { list.Add(new Wanted(text, 1, null, null)); continue; }
            if (node is not JsonObject o) throw new ToolException("Each entry of 'items' is an item name or id, or { item, quantity | own, pay_with }.");
            var item = o["item"]?.ToString() ?? throw new ToolException("An entry of 'items' has no 'item'.");
            var own = o["own"] is { } ownNode ? JsonNumber.Int(ownNode) : null;
            var quantity = o["quantity"] is { } q ? JsonNumber.Int(q) ?? 0 : own is null ? 1 : 0;
            if (own is null && quantity <= 0) throw new ToolException($"'quantity' for {item} must be at least 1.");
            list.Add(new Wanted(item, Math.Min(quantity, 9999), own is { } n ? Math.Clamp(n, 0, 9999) : null, o["pay_with"]?.ToString()));
        }
        if (list.Count == 0) throw new ToolException("'items' is empty.");
        return list;
    }

    /// <param name="rehearse">Everything up to buying (asking, travelling, opening, showing the item and checking its row), then nothing is bought.</param>
    private static async Task<object?> Buy(Configuration config, PluginCompat compat, ToolArgs args, bool rehearse, CancellationToken ct)
    {
        var wanted = WantedList(args);
        // A list of one item can name the vendor and its menu, and be bought in a shop the player opens.
        var single = wanted.Count == 1;
        var steps = new List<string>();
        var upTo = args.Bool("up_to", false);
        var data = await ItemUseData.Get(ct).ConfigureAwait(false);
        var payWithAll = args.String("pay_with");
        var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
        var owner = args.Caller?.ApprovalOwner ?? "assistant";
        // The reserves as they are now: the settings window may change them while the purchase runs.
        var reserves = await Game.Run(() => new Dictionary<uint, long>(config.ShopReserves)).ConfigureAwait(false);
        long Keep(uint id) => reserves.GetValueOrDefault(id);

        // Items a credit exchange sells need the company's credits and the character's rights in it, from the Free Company window.
        var company = await Game.RunLoggedIn(() => wanted.Any(w => SoldForCredits(w.Query, data))).ConfigureAwait(false)
            ? await CompanyStatus.Read(open: true, ct).ConfigureAwait(false)
            : null;

        // 1. Every line: the item, how many are still needed, the ways to buy it and how to pay.
        var (lines, approval) = await Game.RunLoggedIn(() =>
        {
            Approvals.Approval? approval = null;
            if (args.String("approval") is { } approvalId)
            {
                approval = Approvals.Get(approvalId, 0, owner, anyItem: true);
                steps.Add($"Using standing approval {approval.Id} ({approval.Remaining:N0} {Items.Name(approval.CurrencyId)} left).");
            }
            return (wanted.Select((w, i) => Prepare(i, w, payWithAll, data, company)).ToList(), approval);
        }).ConfigureAwait(false);

        // Vendors MappingTheRealm finds no way to (a zone not unlocked, an aetheryte not attuned) are left out before asking. Only ways
        // that can be used are asked about: the zones asked are capped.
        var reach = await ShopVisit.Reach(lines.SelectMany(l => l.Options).Where(o => o.Locked is null).SelectMany(o => o.Npcs), ct).ConfigureAwait(false);
        await Game.Run(() =>
        {
            foreach (var line in lines.Where(l => l.Left is null && l.Options.Count > 0))
            {
                line.Options = PaymentPlan.Reachable(line.Options, reach);
                // A standing approval decides how to pay for the items it covers, when a shop that can be used now takes its currency.
                line.Approved = approval is not null && approval.Covers(line.ItemId) &&
                                line.Options.Any(o => o.Locked is null && o.Npcs.Count > 0 && o.CostIds.Contains(approval.CurrencyId))
                    ? approval.CurrencyId : null;
                line.Decision = PaymentPlan.Decide(line.Options, line.Need, upTo, line.PayWith, line.Approved, Items.Name, Keep);
            }
            return true;
        }).ConfigureAwait(false);

        // A shop the game data doesn't know: the player opens one, and the purchase goes on in it.
        if (single && lines[0].Left is null && lines[0].Options.Count == 0)
            return rehearse ? throw new ToolException($"No NPC in the game data sells {lines[0].Name}; a rehearsal needs one.")
                            : await BuyInOpenedShop(config, compat, args, lines[0], data, Keep, steps, ct).ConfigureAwait(false);
        foreach (var line in lines.Where(l => l.Left is null && l.Decision is { Kind: PaymentDecisionKind.Refuse }))
            line.Left = line.Decision!.Problem;
        foreach (var line in lines.Where(l => l.Left is null && l.Decision is null))
            line.Left = "No NPC in the game data sells it.";
        foreach (var line in lines.Where(l => l.Left is null && l.Decision is { Kind: PaymentDecisionKind.One }))
        {
            line.Way = line.Decision!.Options[0];
            line.UsesApproval = PurchaseRules.UsesApproval(line.Way, approval?.CurrencyId, approval?.Covers(line.ItemId) == true);
        }
        if (single && args.String("npc") is { } npcArg && lines[0].Way is { } way)
        {
            bool Named(uint n) => uint.TryParse(npcArg, out var id) ? n == id : Game.Matches(Npcs.Name(n), npcArg);
            var npcs = way.Npcs.Where(Named).ToList();
            if (npcs.Count == 0 && way.Absent?.FirstOrDefault(a => Named(a.Npc)) is { Why: not null } absent)
                throw new ToolException($"{absent.Why}, so nothing was bought and XIV MCP did not travel. find_vendors shows who else sells {lines[0].Name}.");
            lines[0].Way = npcs.Count > 0 ? way with { Npcs = npcs } : throw new ToolException($"'{npcArg}' doesn't sell {lines[0].Name} this way. find_vendors shows who does.");
        }
        var choosing = lines.Where(l => l.Left is null && l.Decision is { Kind: PaymentDecisionKind.Choose }).ToList();
        Fit(lines, Keep, upTo);
        if (single && lines[0].Left is { } why && !lines[0].Satisfied) throw new ToolException($"{lines[0].Name} can't be bought: {why}");
        if (!lines.Any(l => l.Active) && choosing.Count == 0) return Finish(lines, 0, null, steps, workarounds, upTo);

        // 2. Lists with several stops or many items take longer than a direct call may: a job step has no such limit.
        // A line still to choose counts as sold by any of its vendors: the fewest stops the list can take, counted again after the choice.
        var planned = Planned(lines).Concat(choosing.Select(l => PurchaseRules.Choosing(l.Index, l.ItemId, l.Name, l.Need, l.Decision!.Options))).ToList();
        var firstStops = ShoppingPlan.Visits(planned, await ShopVisit.Rank(planned.SelectMany(l => l.Way.Npcs).Distinct().ToList(), ct).ConfigureAwait(false));
        TooLongForACall(args, rehearse, planned.Count, firstStops.Count);

        // 3. How to pay is the player's decision, asked once for the whole list, before travelling.
        // The job's start-window approval answers the Ask the player set for this tool (S81): the purchases were in that window.
        var ask = rehearse || PurchaseRules.MustAsk(lines.Where(l => l.Active).Select(l => new AskedLine(l.Way!, l.Need, l.UsesApproval)).ToList(),
                                                    choosing.Count > 0, args.MustAsk && !Approvals.AnswersAsk(approval, args), config.AskAboveGil);
        if (ask)
        {
            string Describe(PaymentOption o, int need) => PaymentPlan.Describe(o, need, Items.Name);
            var active = lines.Where(l => l.Active).ToList();
            var sections = new List<PromptSection>();
            // One table for the whole list, the same columns for every item: an item with one way to pay shows it, an item with
            // several has a row per way to pick from (its pick answers its choice). You get only when a way gives more than asked.
            var listed = lines.Where(l => l.Active || choosing.Contains(l)).ToList();
            IReadOnlyList<PaymentOption> Ways(Line l) => choosing.Contains(l) ? l.Decision!.Options : [l.Way!];
            var get = listed.Any(l => Ways(l).Any(o => PaymentPlan.GivesMore(o, l.Need)));
            if (listed.Count > 0)
            {
                var totals = ShoppingPlan.Totals(Planned(lines)).ToList();
                // You get sits next to Qty: it is about the item, not the currency.
                var columns = new List<PromptColumn> { new("Item"), new("Qty", PromptAlign.Right) };
                if (get) columns.Add(new("You get", PromptAlign.Right));
                columns.AddRange([new("Pay with"), new("Cost", PromptAlign.Right), new("You have", PromptAlign.Right)]);
                // The total, once nothing is left to pick: in its currency's row when there is one currency; several get a table of
                // their own under the list (below).
                IReadOnlyList<PromptCell>? total = active.Count < 2 || choosing.Count > 0 || totals.Count != 1 ? null
                    : ["Total", "", new PromptCell(Items.Name(totals[0].Key), totals[0].Key == PaymentOption.CompanyCredits ? null : totals[0].Key),
                       PromptText.Number(totals[0].Value), ""];
                if (total is not null && get) total = [total[0], total[1], "", .. total.Skip(2)];
                sections.Add(new PromptPicks(columns, listed.Select(l => new PromptPickItem(
                    [new PromptCell(l.Name + (l.UsesApproval ? " (standing approval)" : ""), l.ItemId), PromptText.Number(l.Need)],
                    Ways(l).Select(o => PaymentPlan.Way(o, l.Need, Items.Name, get)).ToList(),
                    choosing.Contains(l) ? choosing.IndexOf(l) : null,
                    Ways(l).Select(o => (string?)PaymentPlan.Where(o)).ToList())).ToList(), Total: total) { PickAt = get ? 1 : 0 });
                if (choosing.Count == 0 && PaymentPlan.Totals(active.Select(l => (l.Way!, l.Need)).ToList(), Items.Name) is { } byCurrency)
                    sections.Add(byCurrency);
            }
            if (lines.Any(l => l.Left is not null))
                sections.Add(new PromptList(lines.Where(l => l.Left is not null).Select(l => new PromptCell($"{l.Name}: {l.Left}", l.ItemId)).ToList(), "Not bought"));
            var prompt = new ApprovalPrompt
            {
                Title = single ? PromptParagraph.Of((rehearse ? "Rehearse: " : "") + "Buy ", new PromptCell(lines[0].Name, lines[0].ItemId, Count: lines[0].Need), "?")
                               : (rehearse ? "Rehearse: " : "") + $"Buy {active.Count + choosing.Count} items?",
                Context = rehearse ? "Nothing is bought, but teleports cost gil as usual." : null,
                Sections = sections,
                Choices = choosing.Select(l => new PromptChoice($"{PromptText.Number(l.Need)}x {l.Name}: how to pay?",
                                                                l.Decision!.Options.Select(o => PaymentPlan.Choice(o, l.Need, Items.Name)).ToList())).ToList(),
                Source = args.Caller?.Name,
                Timeout = ConsentTimeout,
            };
            steps.Add("Waiting for approval in game.");
            var picks = (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow().Picks;
            for (var i = 0; i < choosing.Count; i++)
            {
                choosing[i].Way = choosing[i].Decision!.Options[picks[i]];
                choosing[i].UsesApproval = PurchaseRules.UsesApproval(choosing[i].Way!, approval?.CurrencyId, approval?.Covers(choosing[i].ItemId) == true);
                steps.Add($"You chose for {choosing[i].Name}: {Describe(choosing[i].Way!, choosing[i].Need)}.");
            }
            steps.Add("Approved in game.");
            Fit(lines, Keep, upTo);
        }

        // 4. The fewest stops that sell everything, nearest first; then each stop: go there, open each of its shops once, buy, close.
        var rank = await ShopVisit.Rank(lines.Where(l => l.Active).SelectMany(l => l.Way!.Npcs).Distinct().ToList(), ct, workarounds).ConfigureAwait(false);
        var visits = ShoppingPlan.Visits(Planned(lines), rank);
        if (choosing.Count > 0) TooLongForACall(args, rehearse, lines.Count(l => l.Active), visits.Count, afterChoice: true);
        string? shopLeftOpen = null;
        string? stopped = null; // why the rest of the list was left
        var path = single ? ShopMenu.ParsePath(args.String("menu_option")) : [];
        compat.PauseClickers();
        try
        {
            // The list's own line under what each stop does: where, and the items dealt with of the list.
            var listed = lines.Count(l => l.Active);
            int Handled() => lines.Count(l => l.Active && (l.Bought > 0 || l.Left is not null));
            foreach (var visit in visits)
            {
                var npcName = Npcs.Name(visit.Npc);
                var here = visit.Lines.Select(i => lines[i]).ToList();
                XivMcp.Jobs.CallStatus.Set($"{(rehearse ? "Rehearsing at" : "Shopping at")} {npcName}", listed > 1 ? Handled() : null, listed > 1 ? listed : null,
                                           listed > 1 ? "items" : null, XivMcp.Jobs.Activities.Shop);
                try { await ShopVisit.GoTo(visit.Npc, config.AllowGameNavigation, steps, ct, workarounds).ConfigureAwait(false); }
                catch (ToolException e)
                {
                    // One reason for the whole stop, naming the other vendors of its items: the player or the assistant picks one.
                    var others = here.SelectMany(l => l.Way!.Npcs).Distinct().Where(n => n != visit.Npc).Take(3).Select(VendorAndZone).ToList();
                    var reason = $"Could not get to {npcName}: {e.Message.TrimEnd('.')}." + (others.Count > 0 ? $" Also sold by {string.Join(", ", others)}." : "");
                    foreach (var l in here) l.Left = reason;
                    steps.Add(reason);
                    continue;
                }
                foreach (var group in here.GroupBy(l => Access(data, l, visit.Npc).Window))
                {
                    var access = Access(data, group.First(), visit.Npc);
                    var matched = new List<string>();
                    IShopWindow window;
                    try { window = await ShopVisit.Open(access, npcName, path, matched, steps, ct).ConfigureAwait(false); }
                    catch (ToolException e)
                    {
                        foreach (var l in group) l.Left = e.Message;
                        await CloseQuietly(args, ct).ConfigureAwait(false);
                        continue;
                    }
                    try
                    {
                        if (path.FirstOrDefault(p => !matched.Contains(p, StringComparer.OrdinalIgnoreCase)) is { } unmatched)
                            throw new ToolException($"menu_option \"{unmatched}\" matched no menu entry (the shop that opened was found another way), " +
                                                    "so nothing was bought. get_menu after talking to the vendor shows the entries.");
                        foreach (var line in group)
                        {
                            try { line.Bought = await BuyLine(window, line, approval, owner, upTo, npcName, rehearse, Keep, steps, ct).ConfigureAwait(false); }
                            catch (ToolException e) when (!single || rehearse)
                            {
                                line.Left = e.Message;
                                steps.Add($"{line.Name}: {e.Message}");
                                if (await Game.Run(Items.FreeBagSlots).ConfigureAwait(false) == 0) { stopped = "Not bought: the bags are full."; break; }
                            }
                            if (listed > 1) XivMcp.Jobs.CallStatus.Count(Handled(), listed);
                        }
                        try { await ShopVisit.Close(args.Caller, ct).ConfigureAwait(false); }
                        catch (ToolException e) when (Buyback.Declined(e))
                        {
                            // The shop stays open, so the next stop could not be reached: the rest of the list is left.
                            shopLeftOpen = e.Message;
                            stopped = $"Not bought: the shop at {npcName} stayed open (you kept its buyback), so the list stopped there.";
                        }
                    }
                    catch
                    {
                        // A refused purchase or a declined question: don't leave the shop open (the character stays busy until it closes).
                        await CloseQuietly(args, CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                    if (stopped is not null) break;
                }
                if (stopped is not null)
                {
                    foreach (var l in lines.Where(l => l.Active && l.Bought == 0)) l.Left ??= stopped;
                    break;
                }
            }
        }
        finally
        {
            compat.ResumeClickers();
        }
        if (rehearse) return Result(lines, visits.Count, shopLeftOpen, steps, workarounds, rehearsed: true);
        if (single)
        {
            var line = lines[0];
            if (line.Left is { } problem) throw new ToolException(problem);
            var now = await Game.Run(() => Items.CountReceived(line.ItemId)).ConfigureAwait(false);
            // Fewer than asked (a standing approval or 'up_to' ran out on the way) is short, unless up_to allowed it.
            return ToolOutcome.Of(new
            {
                bought = line.Bought, requested = line.Need, item = line.Name, from = line.From,
                paidWith = string.Join(" and ", line.Way!.CostIds.Select(Items.Name)), nowInBags = now, shopLeftOpen, steps,
                workarounds = MappingTheRealmBridge.Used(workarounds),
            }, Short(line, upTo), () => $"Bought {line.Bought} of {line.Need} {line.Name}.");
        }
        if (lines.All(l => l.Bought == 0) && lines.Any(l => l.Left is not null && l.Way is not null))
            throw new ToolException("Nothing was bought. " + string.Join(" ", lines.Where(l => l.Left is not null).GroupBy(l => l.Left)
                .Select(g => $"{string.Join(", ", g.Select(l => l.Name))}: {g.Key}")));
        return Finish(lines, visits.Count, shopLeftOpen, steps, workarounds, upTo);
    }

    /// <summary>
    /// The result, or an error when an item of the list was not bought in full (left out, refused or short), so a job waits instead of
    /// going on as if it were: what was bought stays bought, and with 'own' a retry buys only the rest. Items already held or learned
    /// are fine, and so, with up_to, are items the currency did not reach.
    /// </summary>
    private static object? Finish(List<Line> lines, int stops, string? shopLeftOpen, List<string> steps, Integrations.WorkaroundLog workarounds, bool upTo)
    {
        var result = Result(lines, stops, shopLeftOpen, steps, workarounds);
        var missing = lines.Where(l => !l.Satisfied && !(upTo && l.RanOut) && (l.Left is not null || l.Bought < l.Need)).ToList();
        if (missing.Count == 0) return result;
        var left = missing.SelectMany(l => Short(l, upTo)).ToList();
        var bought = lines.Count(l => l.Bought > 0);
        var summary = (bought > 0 ? $"Bought {bought} of {lines.Count} items." : "Nothing was bought.") + $" Not bought in full: {ToolOutcome.List(left)}.";
        if (bought == 0) throw new ToolException(summary) { Cause = FailureCause.Missing, Details = result };
        return ToolOutcome.Of(result, left, () => summary);
    }

    /// <summary>What a line fell short of: not bought in full, unless held or learned already, or 'up_to' let the currency run out.</summary>
    private static List<LeftOut> Short(Line l, bool upTo) =>
        l.Satisfied || upTo && l.RanOut || l.Left is null && l.Bought >= l.Need
            ? []
            : [new LeftOut(l.Name, l.Left ?? $"{l.Bought} of {l.Need} bought", LeftOutCodes.NotBought, Math.Max(0, l.Need - l.Bought))];

    /// <summary>
    /// One line, on the framework thread: the item (already learned unique items are left out), how many are still needed, the ways
    /// to buy it, and what to pay with if said (pay_with, or a standing approval's currency when it covers the item). How to pay is
    /// decided after the ways are checked for reachability (<see cref="PaymentPlan.Decide"/>).
    /// </summary>
    private static Line Prepare(int index, Wanted w, string? payWithAll, ItemUseData.Data data, CompanyStanding? company)
    {
        var line = new Line(index, w.Query);
        Item item;
        try { item = Items.Resolve(w.Query, ItemMatch.Exact); }
        catch (ToolException e) { line.Left = e.Message; return line; }
        line.ItemId = item.RowId;
        line.Name = item.Name.ExtractText();
        if (ShopUnlocks.AlreadyLearned(Svc.Unlocks.IsItemUnlockable(item), Svc.Unlocks.IsItemUnlocked(item), item.IsUnique))
        {
            line.Left = "It is already learned, so shops will not sell it again (and it is not needed).";
            line.Satisfied = true;
            return line;
        }
        var held = Items.CountReceived(item.RowId);
        line.Need = ShoppingPlan.Need(w.Quantity, w.Own, held);
        if (line.Need == 0)
        {
            line.Left = $"You already have {held}.";
            line.Satisfied = true;
            return line;
        }
        line.Options = ShopOffers.For(item.RowId, data, company, needCredits: true);
        if (line.Options.Count == 0) return line;
        line.PayWith = (w.PayWith ?? payWithAll) is { } p ? Items.Resolve(p, ItemMatch.Exact).RowId : (uint?)null;
        return line;
    }

    /// <summary>Whether a free company credit exchange sells the item (an unknown item: no). Framework thread.</summary>
    private static bool SoldForCredits(string query, ItemUseData.Data data)
    {
        try { return data.Catalog.CreditSales(Items.Resolve(query, ItemMatch.Exact).RowId).Count > 0; }
        catch (ToolException) { return false; }
    }

    /// <summary>Leaves out the lines that would spend past what the player holds less their reserves (in list order).</summary>
    private static void Fit(List<Line> lines, Func<uint, long> keep, bool upTo)
    {
        var (kept, skipped) = ShoppingPlan.Fit(Planned(lines), keep, upTo, Items.Name);
        foreach (var k in kept) lines[k.Index].Need = k.Need;
        foreach (var s in skipped)
        {
            lines[s.Index].Left = s.Reason;
            lines[s.Index].RanOut = upTo;
        }
    }

    /// <summary>A direct call has to answer within about a minute: more items or stops than that run as a job step. Nothing is bought yet.</summary>
    private static void TooLongForACall(ToolArgs args, bool rehearse, int items, int stops, bool afterChoice = false)
    {
        if (args.InJob || (items <= DirectCallLines && stops <= 1)) return;
        throw new ToolException($"This purchase takes {Math.Max(1, stops)} stops and {items} items{(afterChoice ? " with the ways to pay chosen" : "")}, " +
                                $"longer than a direct call may take: run it as a job step (start_job with one {(rehearse ? "rehearse_buy_item" : "buy_item")} " +
                                "step and the same arguments). Nothing was bought.");
    }

    private static List<PlannedLine> Planned(List<Line> lines) =>
        lines.Where(l => l.Active).Select(l => new PlannedLine(l.Index, l.ItemId, l.Name, l.Need, l.Way!)).ToList();

    /// <summary>How the NPC reaches the shop a line is bought in.</summary>
    private static ShopAccess Access(ItemUseData.Data data, Line line, uint npc) =>
        line.Way!.ShopIds.SelectMany(s => data.Catalog.AccessTo(s)).FirstOrDefault(a => a.Npc == npc)
        ?? new ShopAccess(npc, 0, line.Way.ShopIds[0], [line.Way.ShopIds[0]]);

    /// <summary>
    /// Buys one line in the open window: shows its page, checks the live price, then buys (a rehearsal stops before buying). A standing
    /// approval is read again first, so what earlier lines spent counts and a revoked or expired one stops the line. What arrived
    /// before an error is kept in <see cref="Line.Bought"/>.
    /// </summary>
    private static async Task<int> BuyLine(IShopWindow window, Line line, Approvals.Approval? approval, string owner, bool upTo, string npcName, bool rehearse,
                                           Func<uint, long> keep, List<string> steps, CancellationToken ct)
    {
        var way = line.Way!;
        if (window.PaysGil != way.PaysGil)
            throw new ToolException(window.PaysGil ? $"A gil shop opened, not {way.Shop}." : $"{window.Name} opened, not a gil shop.");
        await window.Show(line.ItemId, way.ShopIds, steps, ct).ConfigureAwait(false);
        if (await Game.Run(() => ShopVisit.RowProblem(window, line.ItemId, way)).ConfigureAwait(false) is { } problem)
            throw new ToolException($"{problem}; nothing was bought.");
        var (before, slots, free) = await Game.Run(() => (Items.CountReceived(line.ItemId), Items.SlotsNeeded(line.ItemId, line.Need), Items.FreeBagSlots())).ConfigureAwait(false);
        if (slots > free) throw new ToolException($"{line.Need}x {line.Name} needs {slots} free bag slots; only {free} are free.");
        if (rehearse)
        {
            line.From = npcName;
            var cost = await Game.Run(() => ShopVisit.CostLine(window, line.ItemId)).ConfigureAwait(false);
            steps.Add($"Rehearsal: {line.Name} is listed in {window.Name}" + (cost is null ? "" : $"; {cost.TrimEnd('.')}") + ". Not bought.");
            return 0;
        }
        var current = line.UsesApproval && approval is not null
            ? await Game.Run(() => Approvals.Get(approval.Id, line.ItemId, owner)).ConfigureAwait(false)
            : null;
        line.From = npcName;
        try
        {
            return await ShopVisit.Buy(window, line.ItemId, line.Need, (int)way.Units, before, steps, ct, current, upTo,
                                       way.Kind == ShopKind.Exchange ? way.CostIds : null, way.Costs, keep).ConfigureAwait(false);
        }
        catch (ToolException e)
        {
            line.Bought = await Game.Run(() => Items.CountReceived(line.ItemId)).ConfigureAwait(false) - before;
            if (line.Bought > 0 && !e.Message.Contains("bought ", StringComparison.Ordinal))
                throw new ToolException($"{e.Message} ({line.Bought} of {line.Need} were bought before that.)");
            throw;
        }
    }

    private static async Task CloseQuietly(ToolArgs args, CancellationToken ct)
    {
        try { await ShopVisit.Close(args.Caller, ct).ConfigureAwait(false); }
        catch (Exception e) { Svc.Log.Warning(e, "Closing the shop after a failed purchase failed"); }
    }

    /// <summary>The result. A reason several items share (a stop that could not be reached) is written once, under 'problems'.</summary>
    private static object Result(List<Line> lines, int stops, string? shopLeftOpen, List<string> steps, Integrations.WorkaroundLog workarounds,
                                 bool rehearsed = false)
    {
        var shared = lines.Where(l => l.Left is not null).GroupBy(l => l.Left!).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        string? Reason(string? left) => left is not null && shared.IndexOf(left) is var i and >= 0 ? $"problems[{i}]" : left;
        return new
        {
            rehearsal = rehearsed ? "Nothing was bought: each item marked readyAt was listed in its shop." : null,
            items = lines.Select(l => new
            {
                item = l.Name,
                wanted = l.Need > 0 ? l.Need : (int?)null,
                bought = l.Bought,
                readyAt = rehearsed && l.Left is null ? l.From : null,
                paidWith = l.Way is { } w ? string.Join(" and ", w.CostIds.Select(Items.Name)) : null,
                from = l.From,
                notBought = l.Bought == 0 ? Reason(l.Left) : null,
                note = l.Bought > 0 && l.Bought < l.Need ? Reason(l.Left) : null,
            }).ToList(),
            problems = shared.Count > 0 ? shared : null,
            stops,
            shopLeftOpen,
            steps,
            workarounds = MappingTheRealmBridge.Used(workarounds),
        };
    }

    /// <summary>"Mowen's Merchant (The Crystarium)", the zone where the game data places the NPC.</summary>
    private static string VendorAndZone(uint npc) =>
        Npcs.Locate(npc, "") is { } spot ? $"{Npcs.Name(npc)} ({NavigationTools.TerritoryName(spot.Territory)})" : Npcs.Name(npc);

    /// <summary>
    /// A single item no shop in the game data sells: the player opens a shop that sells it (unless one is open), and the purchase goes
    /// on there, asking in game with the price the window shows (gil only above the gil limit, or when the player set Ask).
    /// </summary>
    private static async Task<object?> BuyInOpenedShop(Configuration config, PluginCompat compat, ToolArgs args, Line line, ItemUseData.Data data,
                                                       Func<uint, long> keep, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(ShopWindows.Open).ConfigureAwait(false) is null)
        {
            PlayerGuide.Ask(Maps.PlayerGuidance.OpenShop(line.Name), $"Waiting for you to open a shop that sells {line.Name}");
            steps.Add($"Asked you to open the shop of a vendor that sells {line.Name}.");
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                while (await Game.Run(ShopWindows.Open).ConfigureAwait(false) is null)
                    await Task.Delay(500, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ToolException($"No shop was opened within 10 minutes, so nothing was bought. Ask the player to open a shop that sells {line.Name}, then try again.");
            }
            finally { PlayerGuide.Done(); }
            steps.Add("You opened a shop.");
        }
        compat.PauseClickers();
        try
        {
            var window = await Game.Run(ShopWindows.Open).ConfigureAwait(false) ?? throw new ToolException("The shop window closed.");
            try
            {
                var costLine = window.PaysGil ? null : await Game.Run(() => ShopVisit.CostLine(window, line.ItemId)).ConfigureAwait(false);
                if (costLine is not null) steps.Add(costLine);
                var units = await Game.Run(() => window.PaysGil ? 1 : (int)Math.Max(1u, data.Index.ShopsSelling(line.ItemId)
                    .SelectMany(s => Svc.Data.GetExcelSheet<SpecialShop>().GetRow(s).Item).SelectMany(e => e.ReceiveItems)
                    .Where(r => r.Item.RowId == line.ItemId).Select(r => r.ReceiveCount).DefaultIfEmpty(1u).Max())).ConfigureAwait(false);
                // What one trade costs, so the reserves hold and a paid batch is never bought twice: gil at the item's price (what a gil
                // shop charges), or the row the window shows (unknown for windows that don't show costs: then neither check can be made).
                var costs = await Game.Run(() => window.PaysGil
                    ? [new PaymentCost(PaymentOption.Gil, Math.Max(1u, Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(line.ItemId)?.PriceMid ?? 1),
                                       ShopOffers.Held(PaymentOption.Gil, false, 0))]
                    : ExchangeRows.Pick(window.Rows(line.ItemId)) is { Costs.Count: > 0 } row
                        ? row.Costs.Select(c => new PaymentCost(c.ItemId, c.Amount, c.Owned)).ToList()
                        : (IReadOnlyList<PaymentCost>?)null).ConfigureAwait(false);
                var gil = window.PaysGil ? costs![0].Amount * (long)line.Need : 0;
                if (args.MustAsk || !window.PaysGil || (config.AskAboveGil > 0 && gil > config.AskAboveGil))
                {
                    // What it costs, laid out like the shop list's ways: the currency with its icon, the cost, what you have, and what
                    // you get when a trade gives more than asked.
                    var way = costs is null ? null : new PaymentOption(window.Name, [], (uint)units, costs, []);
                    steps.Add("Waiting for approval in game.");
                    (await Consent.Ask(new ApprovalPrompt
                    {
                        Title = PromptParagraph.Of("Buy ", new PromptCell(line.Name, line.ItemId, Count: line.Need), "?"),
                        Context = "In the shop that is open now.",
                        Facts = way is null ? [new("Cost", "shown in the shop window")] : [],
                        Sections = way is null ? [] :
                        [
                            // What a trade gives more than asked is about the item, so it is said under the table, not in the currency's row.
                            new PromptTable([new("Pay with"), new("Cost", PromptAlign.Right), new("You have", PromptAlign.Right)],
                                [PaymentPlan.Way(way, line.Need, Items.Name)],
                                Note: PaymentPlan.GivesMore(way, line.Need)
                                    ? $"Trades give {PromptText.Number(units)} each: you get {PromptText.Number(PaymentPlan.Gets(way, line.Need))}."
                                    : null),
                        ],
                        Source = args.Caller?.Name,
                        Timeout = ConsentTimeout,
                    }, ct).ConfigureAwait(false)).OrThrow();
                    steps.Add("Approved in game.");
                }
                await window.Show(line.ItemId, data.Index.ShopsSelling(line.ItemId), steps, ct).ConfigureAwait(false);
                var before = await Game.Run(() => Items.CountReceived(line.ItemId)).ConfigureAwait(false);
                var bought = await ShopVisit.Buy(window, line.ItemId, line.Need, window.PaysGil ? 1 : units, before, steps, ct, costs: costs, keep: keep).ConfigureAwait(false);
                string? shopLeftOpen = null;
                try { await ShopVisit.Close(args.Caller, ct).ConfigureAwait(false); }
                catch (ToolException e) when (Buyback.Declined(e)) { shopLeftOpen = e.Message; }
                var now = await Game.Run(() => Items.CountReceived(line.ItemId)).ConfigureAwait(false);
                List<LeftOut> left = bought < line.Need ? [new LeftOut(line.Name, $"{bought} of {line.Need} bought", LeftOutCodes.NotBought, line.Need - bought)] : [];
                return ToolOutcome.Of(new { bought, requested = line.Need, item = line.Name, from = "the shop you opened", nowInBags = now, shopLeftOpen, steps },
                                      left, () => $"Bought {bought} of {line.Need} {line.Name} in the shop you opened.");
            }
            catch
            {
                await CloseQuietly(args, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            compat.ResumeClickers();
        }
    }
}

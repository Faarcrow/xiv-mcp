using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// buy_from_market_board: plans the list over the region's worlds (<see cref="MarketTrip"/>), asks once which plan, then goes stop by
/// stop: reads the board, plans the rest again with what it finds, buys that world's share, and ends on the base world.
/// </summary>
internal static partial class MarketBoardTools
{
    /// <summary>A direct call answers within about a minute: more items, or other worlds, run as a job step.</summary>
    private const int BuyDirectItems = 10;

    /// <summary>How often an item's planned listings may turn out gone or changed on one world before the plan stops buying it there.</summary>
    private const int ChangesPerItem = 3;

    private sealed class Line(uint itemId, string name, int wanted, int max, bool? hq)
    {
        public uint ItemId { get; } = itemId;
        public string Name { get; } = name;
        public int Wanted { get; } = wanted;
        public int Max { get; } = max;
        public bool? Hq { get; } = hq;
        public int Bought { get; set; }
        public long Gil { get; set; }
        public string? Stopped { get; set; }
        public List<object> Purchases { get; } = [];
        public int Need => Stopped is null ? Math.Max(0, Wanted - Bought) : 0;
        public int Missing => Math.Max(0, Wanted - Bought);
    }

    private static async Task<object?> Buy(Configuration config, ToolArgs args, CancellationToken ct)
    {
        if (!config.AllowMarketPurchases)
            throw new ToolException("Buying is disabled. Enable \"Market & purchases\" in the XIV MCP settings window (/xivmcp) in game.");
        var entries = args.Array("items") ?? throw new ToolException("'items' is required: the shopping list, one entry for a single item.");
        var vanishFirst = args.Bool("dev_vanish_first_listing", false);
        if (vanishFirst && !(Svc.PluginInterface.IsDev && config.EnableDevTools))
            throw new ToolException("dev_vanish_first_listing only works in development builds with Developer tools ticked in /xivmcp.");
        var owner = args.Caller?.ApprovalOwner ?? "assistant";
        var steps = new List<string>();
        var replans = new List<string>();
        var worldCost = (long)config.MarketTravelSavingGil;
        // Travelling to other worlds is navigation: with its changes denied, only the world the character is on.
        var noNavigation = !config.AllowGameNavigation;
        var thisWorldOnly = args.Bool("this_world_only", false) || noNavigation;

        // 1. The list, the worlds, what may be spent.
        var setup = await Game.RunLoggedIn(() =>
        {
            var lines = new List<Line>();
            var have = new List<string>();
            foreach (var node in entries)
            {
                if (node is not JsonObject o) throw new ToolException("Each entry of 'items' is { item, quantity | own, max_unit_price, hq }.");
                var query = o["item"]?.ToString() ?? throw new ToolException("An entry of 'items' has no 'item'.");
                var item = MarketBoardSession.ResolveTradable(query);
                var name = item.Name.ExtractText();
                var max = o["max_unit_price"] is { } m ? JsonNumber.Int(m) ?? 0 : 0;
                if (max <= 0) throw new ToolException($"{name} has no 'max_unit_price': the most gil to pay per item.");
                var own = o["own"] is { } ownNode ? JsonNumber.Int(ownNode) : null;
                var quantity = o["quantity"] is { } q ? JsonNumber.Int(q) ?? 0 : own is null ? 1 : 0;
                if (own is null && quantity <= 0) throw new ToolException($"'quantity' for {name} must be at least 1.");
                if (lines.Any(l => l.ItemId == item.RowId)) throw new ToolException($"{name} is on the list twice; give it once with the total.");
                var held = Items.CountReceived(item.RowId);
                var need = ShoppingPlan.Need(Math.Min(quantity, 9999), own is { } n ? Math.Clamp(n, 0, 9999) : null, held);
                if (need == 0) { have.Add($"{name}: you have {held} already."); continue; }
                bool? hq = o["hq"] is { } h ? h.GetValue<bool>() : null;
                lines.Add(new Line(item.RowId, name, need, max, hq));
            }
            var region = MarketWorlds.Region();
            var current = MarketWorlds.Current();
            if (region.All(w => w.Id != current.Id))
                throw new ToolException($"You are on {current.Name}, outside your home world's region: go back to your region first.");
            var home = MarketWorlds.Home();
            var baseWorld = args.String("base_world") is { } b && !b.Equals("home", StringComparison.OrdinalIgnoreCase)
                ? MarketWorlds.Parse(JsonValue.Create(b)) is [var one] ? one : throw new ToolException("'base_world' is one world: \"home\", \"current\" or a world name.")
                : home;
            // Only this world: nothing to travel to, and nothing to end on but here.
            if (thisWorldOnly)
            {
                if (args.String("base_world") is not null && baseWorld.Id != current.Id)
                    throw new ToolException(noNavigation
                        ? "Game & navigation is denied in /xivmcp, so XIV MCP can't travel to 'base_world'. The player can allow it there."
                        : "this_world_only buys on the world you are on, so 'base_world' can't be another world.");
                baseWorld = current;
            }
            Approvals.Approval? approval = null;
            if (args.String("approval") is { } approvalId)
            {
                approval = Approvals.Get(approvalId, 0, owner, anyItem: true);
                if (approval.CurrencyId != 1) throw new ToolException($"Approval {approval.Id} is for {Items.Name(approval.CurrencyId)}, not gil.");
                if (lines.FirstOrDefault(l => !approval.Covers(l.ItemId)) is { } uncovered) throw new ToolException($"Approval {approval.Id} doesn't cover {uncovered.Name}.");
            }
            return (Lines: lines, Have: have, Region: region, Current: current, Home: home, Base: baseWorld, Approval: approval,
                    Scope: Universalis.HomeScopes().Region, Own: MarketTools.OwnRetainerIds());
        }).ConfigureAwait(false);
        var lines = setup.Lines;
        if (lines.Count == 0) return new { bought = Array.Empty<object>(), notNeeded = setup.Have, steps };
        if (!args.InJob && lines.Count > BuyDirectItems)
            throw new ToolException($"{lines.Count} items take longer than a direct call may: run it as a job step (start_job with one buy_from_market_board step " +
                                    "and the same arguments). Nothing was bought.");
        var worldName = setup.Region.ToDictionary(w => w.Id, w => w.Name);
        var worldDc = setup.Region.ToDictionary(w => w.Id, w => w.DataCenterId);
        string WorldName(uint id) => worldName.GetValueOrDefault(id, $"world {id}");

        // 2. Other worlds' listings from Universalis; the world you are on, live.
        var known = new Dictionary<uint, List<TripListing>>();
        var uploaded = new Dictionary<uint, Dictionary<uint, DateTime>>();
        if (config.AllowOnlineData)
        {
            var offers = await Universalis.AllListings(lines.Select(l => l.ItemId).ToList(), setup.Scope, ct).ConfigureAwait(false);
            uploaded = offers.Uploaded;
            foreach (var l in offers.Listings.Where(l => worldName.ContainsKey(l.WorldId) && !setup.Own.Contains(l.RetainerId)))
                Known(known, l.WorldId).Add(new TripListing(l.ItemId, l.WorldId, l.ListingId, l.UnitPrice, l.Quantity, l.Tax, l.Hq));
            steps.Add($"Read the region's listings from Universalis ({offers.Listings.Count} listings).");
        }
        else steps.Add("'Online lookups' is off in /xivmcp, so only this world's market board is used.");
        if (noNavigation) steps.Add("Game & navigation is denied in /xivmcp, so only this world's market board is used.");

        var here = setup.Current.Id;
        var vanished = new HashSet<ulong>();
        var devVanishPending = vanishFirst;
        long spent = 0;
        string? tripWouldSave = null;
        try
        {
            await MarketBoardSession.Open(steps, ct).ConfigureAwait(false);
            await ReadHere(lines, here, known, setup.Own, vanished, ct).ConfigureAwait(false);
            steps.Add($"Read {lines.Count} item(s) on {WorldName(here)}.");

            // 3. The plans, those that fit the bags, the gil and the approval.
            var (gil, reserve, free) = await Game.Run(() => (Gil(), config.ShopReserves.GetValueOrDefault(1u), Items.FreeBagSlots())).ConfigureAwait(false);
            var needs = Needs(lines);
            // A plan that buys nothing is what declining does: not offered.
            // Planning can take a second: never on the game's thread (an awaited Game.Run may continue there).
            var everything = All(known);
            var options = (await Task.Run(() => new MarketTrip(needs, everything, setup.Base.Id, here, new HashSet<uint>(), worldCost,
                                                               thisWorldOnly ? new HashSet<uint>() : null).Options(), ct).ConfigureAwait(false))
                .Where(o => o.Buys.Count > 0).ToList();
            if (thisWorldOnly && config.AllowOnlineData)
            {
                var trip = await Task.Run(() => new MarketTrip(needs, everything, setup.Home.Id, here, new HashSet<uint>(), worldCost).Best(), ct).ConfigureAwait(false);
                tripWouldSave = TripWouldSave(options.LastOrDefault(), trip, here, setup.Home.Id, uploaded, WorldName, noNavigation);
            }
            if (options.Count == 0)
                throw new ToolException("Nothing can be bought within your limits" + (thisWorldOnly ? $" on {WorldName(here)}" : "") + ". " +
                                        string.Join(" ", lines.Select(l => $"{l.Name}: {Cheapest(l, known, WorldName)}.")) + (tripWouldSave is null ? "" : $" {tripWouldSave}"));
            var fitting = new List<TripOption>();
            string? why = null;
            foreach (var option in options)
            {
                var slots = await Game.Run(() => SlotsFor(option)).ConfigureAwait(false);
                if (slots > free) { why ??= $"it needs {slots} free bag slot(s), {free} are free"; continue; }
                if (option.Gil > gil - reserve) { why ??= $"it costs {option.Gil:N0} gil and you have {gil:N0}" + (reserve > 0 ? $", keeping {reserve:N0}" : ""); continue; }
                if (setup.Approval is { } a && option.Gil > a.Remaining) { why ??= $"it costs {option.Gil:N0} gil, more than the {a.Remaining:N0} left on approval {a.Id}"; continue; }
                fitting.Add(option);
            }
            if (fitting.Count == 0) throw new ToolException($"Nothing was bought: the cheapest plan doesn't fit ({why}). Make room or gil first, or buy fewer.");

            var leaves = fitting.Any(o => o.ExtraWorlds.Count > 0) || setup.Base.Id != here;
            if (!args.InJob && leaves)
                throw new ToolException($"Plans with other worlds: {string.Join("; ", fitting.Select(o => Describe(o, here, setup.Base.Id, uploaded, WorldName)))}. Travelling takes " +
                                        "longer than a direct call may: run it as a job step (start_job with one buy_from_market_board step and the same arguments), " +
                                        "and the player picks the plan in game; or pass this_world_only to buy only here. Nothing was bought.");

            // 4. Which plan: the player's choice (always when the player set this tool to Ask), or the best a standing approval covers.
            TripOption chosen;
            var asked = false;
            if (setup.Approval is not null && !args.MustAsk)
            {
                chosen = fitting[^1];
                steps.Add($"Standing approval {setup.Approval.Id}: {Describe(chosen, here, setup.Base.Id, uploaded, WorldName)}.");
            }
            else if (fitting.Count > 1 || args.MustAsk || (config.AskAboveGil > 0 && fitting[0].Gil > config.AskAboveGil))
            {
                asked = true;
                // One plan: approving is choosing it. Several: the player picks one.
                var one = fitting.Count == 1;
                var travels = setup.Base.Id != here || fitting.Any(o => o.ExtraWorlds.Count > 0);
                var prompt = new ApprovalPrompt
                {
                    Title = lines.Count == 1 ? $"Buy {lines[0].Wanted}x {lines[0].Name} on the market board?" : $"Buy {lines.Count} items on the market board?",
                    Context = !travels ? null
                            : setup.Base.Id != here ? $"The trip ends on {WorldName(setup.Base.Id)}. Prices on other worlds are from Universalis and are checked on arrival."
                            : $"Other worlds are reached by World Visit, and the trip comes back to {WorldName(here)}. Their prices are from Universalis and are checked on arrival.",
                    Facts = one && travels ? [new("Route", Route(fitting[0], here, setup.Base.Id, uploaded, WorldName))] : [],
                    Sections = [one ? PlanTable(fitting[0], lines, WorldName, "The plan") : WantedTable(lines)],
                    Choices = one ? [] : [new PromptChoice("Which plan?", fitting.Select(o => Describe(o, here, setup.Base.Id, uploaded, WorldName)).ToList())],
                    Source = args.Caller?.Name,
                    Timeout = ConsentTimeout,
                };
                steps.Add(one ? "Waiting for approval in game." : "Waiting for the plan to be picked in game.");
                var answer = (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow("nothing was bought");
                chosen = one ? fitting[0] : fitting[answer.Picks[0]];
                steps.Add($"You {(one ? "approved" : "picked")}: {Describe(chosen, here, setup.Base.Id, uploaded, WorldName)}.");
            }
            else chosen = fitting[0];
            var approvedWorlds = chosen.ExtraWorlds.ToHashSet();
            // What may be spent: what the player approved in the window; a standing approval's rest; else up to the gil limit (a listing
            // that turns out dearer than planned is bought without asking while the list stays under it).
            var cap = setup.Approval is { } standing && !asked ? standing.Remaining
                    : asked ? chosen.Gil
                    : config.AskAboveGil > 0 ? Math.Max(config.AskAboveGil, chosen.Gil) : long.MaxValue;
            // Whether the cap is gil the player approved in a window (else a standing approval's rest, the ask-above setting, or none).
            var capApproved = asked;
            var planned = chosen.ExtraWorlds;

            // 5. Stop by stop: this world first, then the worlds the plan goes to (this data center first), the base world last.
            var visited = new HashSet<uint>();
            var unreachable = new HashSet<uint>();
            var atStart = true;
            try
            {
                while (true)
                {
                    if (!atStart)
                    {
                        // Back on the base world with everything bought: no board to visit.
                        if (lines.All(l => l.Need == 0)) break;
                        await MarketBoardSession.Open(steps, ct).ConfigureAwait(false);
                        await ReadHere(lines, here, known, setup.Own, vanished, ct).ConfigureAwait(false);
                        steps.Add($"Read {lines.Count(l => l.Need > 0)} item(s) on {WorldName(here)}.");
                    }
                    atStart = false;
                    var last = here == setup.Base.Id && planned.All(w => visited.Contains(w) || unreachable.Contains(w) || w == here);
                    (cap, capApproved, spent, planned) = await BuyHere(config, lines, here, setup.Base.Id, last, known, vanished, visited, unreachable, approvedWorlds, cap, capApproved, spent,
                                                          reserve, setup.Approval, owner, worldCost, thisWorldOnly, uploaded, WorldName, setup.Own,
                                                          () => { var v = devVanishPending; devVanishPending = false; return v; }, args, steps, replans, ct).ConfigureAwait(false);
                    visited.Add(here);
                    if (last || lines.All(l => l.Need == 0) && here == setup.Base.Id) break;

                    // The next world: one the latest plan still goes to, else the base world.
                    var next = planned.Where(w => !visited.Contains(w) && !unreachable.Contains(w) && w != setup.Base.Id && lines.Any(l => l.Need > 0))
                                      .OrderBy(w => worldDc.GetValueOrDefault(w) != worldDc.GetValueOrDefault(here)).ThenBy(WorldName).Cast<uint?>().FirstOrDefault()
                               ?? setup.Base.Id;
                    if (next == here) break;
                    await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
                    try
                    {
                        await LoginTools.TravelToWorld(WorldName(next), TravelTimeout, ct).ConfigureAwait(false);
                        here = next;
                        steps.Add($"Travelled to {WorldName(next)}.");
                    }
                    catch (ToolException e)
                    {
                        // The travel plugin may have got there after all, late.
                        var now = await Game.RunLoggedIn(() => MarketWorlds.Current().Id).ConfigureAwait(false);
                        if (now == next)
                        {
                            here = next;
                            steps.Add($"Travelled to {WorldName(next)} (late: {e.Message}).");
                            continue;
                        }
                        if (next == setup.Base.Id) throw new ToolException($"Could not get back to {WorldName(next)}: {e.Message}");
                        unreachable.Add(next);
                        replans.Add($"{WorldName(next)} could not be reached; planning without it.");
                    }
                }
            }
            catch (ToolException e) when (spent > 0 || here != setup.Current.Id)
            {
                // Part of the list is bought, or the character is elsewhere: say what was bought (first, so a job does not retry it as
                // it was), and try to end on the base world.
                if (here != setup.Base.Id)
                {
                    await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
                    try { await LoginTools.TravelToWorld(WorldName(setup.Base.Id), TravelTimeout, ct).ConfigureAwait(false); steps.Add($"Back on {WorldName(setup.Base.Id)}."); }
                    catch (ToolException back) { steps.Add($"Could not get back to {WorldName(setup.Base.Id)}: {back.Message}"); }
                }
                throw new ToolException($"{Summary(lines)} Stopped: {e.Message} Steps: {string.Join(" → ", steps)}");
            }
        }
        finally
        {
            await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
        }

        var result = new
        {
            items = lines.Select(l => new
            {
                item = l.Name, wanted = l.Wanted, bought = l.Bought, gil = l.Gil,
                missing = l.Missing > 0 ? l.Missing : (int?)null, why = l.Missing > 0 ? l.Stopped ?? "not listed within your limits" : null,
                purchases = l.Purchases,
            }).ToList(),
            gilSpent = spent,
            notNeeded = setup.Have.Count > 0 ? setup.Have : null,
            tripWouldSave,
            replans = replans.Count > 0 ? replans : null,
            steps,
        };
        // Fewer than wanted: fail, so a job doesn't go on as if all were bought (with 'own', a retry only buys the rest).
        if (lines.Any(l => l.Missing > 0))
            throw new ToolException($"{Summary(lines)}{(tripWouldSave is null ? "" : $" {tripWouldSave}")} Details: " +
                                    System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return result;
    }

    /// <summary>
    /// Buys this world's share: plans the rest again with what is known now (this world live), takes the listings planned here, and
    /// reads each item once more right before buying (the game keeps only the last item's listings). A listing gone or changed means
    /// a new plan, at most <see cref="ChangesPerItem"/> times per item here. When the plan within what the player approved misses
    /// items other worlds have, or costs more gil than approved, the player is asked once per world (choices that fit the gil and
    /// bags only); declined, the trip keeps to what was approved. A standing approval caps only the gil. Returns the gil cap, whether
    /// the player approved it in a window, what was spent, and the worlds the latest plan still goes to.
    /// </summary>
    private static async Task<(long Cap, bool CapApproved, long Spent, IReadOnlyList<uint> Planned)> BuyHere(Configuration config, List<Line> lines, uint here,
        uint baseWorld, bool last, Dictionary<uint, List<TripListing>> known, HashSet<ulong> vanished, HashSet<uint> visited, HashSet<uint> unreachable,
        HashSet<uint> approvedWorlds, long cap, bool capApproved, long spent, long reserve, Approvals.Approval? approval, string owner, long worldCost, bool thisWorldOnly, Dictionary<uint, Dictionary<uint, DateTime>> uploaded,
        Func<uint, string> worldName, HashSet<ulong> own, Func<bool> devVanish, ToolArgs args, List<string> steps, List<string> replans, CancellationToken ct)
    {
        var changes = new Dictionary<uint, int>();
        var asked = false;
        // Where this round's log lines start: what the previous round noted (a listing gone or changed) is why it plans again.
        var roundStart = replans.Count;
        IReadOnlyList<uint> planned = [];
        // On the last stop, and with this_world_only, the plan can only use this world.
        var nowhere = new HashSet<uint>();
        while (lines.Any(l => l.Need > 0))
        {
            var cause = replans.Skip(roundStart).LastOrDefault(r => r.EndsWith("; planning again.", StringComparison.Ordinal));
            roundStart = replans.Count;
            var excluded = visited.Concat(unreachable).Where(w => w != here).ToHashSet();
            // Items that changed too often here are left to other worlds.
            var listings = All(known).Where(l => l.World != here || changes.GetValueOrDefault(l.ItemId) < ChangesPerItem).ToList();
            var needs = Needs(lines);
            var within = thisWorldOnly || last ? nowhere : approval is null ? approvedWorlds.ToHashSet() : null;
            var withinPicked = await Task.Run(() => new MarketTrip(needs, listings, baseWorld, here, excluded, worldCost, within).Best(), ct).ConfigureAwait(false);
            var plan = withinPicked;
            var dearer = spent + withinPicked.Gil > cap;
            if (approval is null && !thisWorldOnly && !asked && (dearer || !last))
            {
                var anywhere = await Task.Run(() => new MarketTrip(needs, listings, baseWorld, here, excluded, worldCost, last ? nowhere : null).Options(), ct).ConfigureAwait(false);
                var short_ = anywhere.Count > 0 && anywhere[^1].Missing < withinPicked.Missing;
                var (gil, free) = await Game.Run(() => (Gil(), Items.FreeBagSlots())).ConfigureAwait(false);
                // Better than what was approved: fewer items missing, or as many for less gil. When it costs more than approved, the
                // approved plan itself is a choice too. Each must fit the gil (less what the player keeps) and the bags.
                var better = anywhere.Where(o => o.Buys.Count > 0 && (o.Missing < withinPicked.Missing || o.Missing == withinPicked.Missing && o.Gil < withinPicked.Gil));
                var choices = (dearer && withinPicked.Buys.Count > 0 ? better.Prepend(withinPicked) : short_ ? better : []).ToList();
                var fits = new List<TripOption>();
                foreach (var o in choices)
                    if (o.Gil <= gil - reserve && await Game.Run(() => SlotsFor(o)).ConfigureAwait(false) <= free) fits.Add(o);
                if (fits.Count > 0)
                {
                    asked = true;
                    var prompt = ReplanPrompt(lines, fits, withinPicked, dearer, cap, capApproved, spent, here, baseWorld, approvedWorlds, visited, unreachable, uploaded, worldName, cause)
                                 with { Source = args.Caller?.Name, Timeout = ConsentTimeout };
                    var answer = await Consent.Ask(prompt, ct).ConfigureAwait(false);
                    if (answer.Approved)
                    {
                        plan = fits.Count == 1 ? fits[0] : fits[answer.Picks[0]];
                        approvedWorlds.UnionWith(plan.ExtraWorlds);
                        cap = spent + plan.Gil;
                        capApproved = true;
                        replans.Add($"You approved a new plan: {Describe(plan, here, baseWorld, uploaded, worldName)}.");
                    }
                    else replans.Add(answer.TimedOut ? "The new plan was not answered in time; keeping to what you approved." : "The new plan was declined; keeping to what you approved.");
                }
            }

            // A standing approval caps only the gil: the worlds its plan goes to are part of the trip.
            if (approval is not null) approvedWorlds.UnionWith(plan.ExtraWorlds);
            planned = plan.ExtraWorlds;
            var share = plan.Buys.Where(b => b.World == here).GroupBy(b => b.ItemId).ToList();
            if (share.Count == 0) return (cap, capApproved, spent, planned);
            var changed = false;
            foreach (var group in share)
            {
                var line = lines.First(l => l.ItemId == group.Key);
                var fresh = await MarketBoardSession.Read(line.ItemId, ct).ConfigureAwait(false);
                SetLive(known, here, line.ItemId, fresh, own, vanished);
                foreach (var listing in group.OrderBy(b => b.UnitPrice))
                {
                    if (line.Need <= 0) break;
                    var live = fresh.Listings.FirstOrDefault(l => l.ListingId == listing.Id);
                    if (devVanish())
                    {
                        vanished.Add(listing.Id);
                        live = null;
                        replans.Add($"Development: pretended the listing of {listing.Quantity} {line.Name} at {listing.UnitPrice:N0} on {worldName(here)} was gone.");
                    }
                    if (live is null || live.UnitPrice != listing.UnitPrice || live.Quantity != listing.Quantity)
                    {
                        replans.Add($"{worldName(here)}: the listing of {listing.Quantity} {line.Name} at {listing.UnitPrice:N0} " +
                                    (live is null ? "was gone" : $"changed to {live.Quantity} at {live.UnitPrice:N0}") + "; planning again.");
                        Forget(known, here, listing.Id);
                        changed = true;
                        changes[line.ItemId] = changes.GetValueOrDefault(line.ItemId) + 1;
                        break;
                    }
                    var cost = live.Cost;
                    var (gil, room) = await Game.Run(() => (Gil(), Items.SlotsNeeded(line.ItemId, (int)live.Quantity, live.Hq) <= Items.FreeBagSlots())).ConfigureAwait(false);
                    if (spent + cost > cap || gil - reserve < cost || !room)
                    {
                        line.Stopped = !room ? "the bags are full" : gil - reserve < cost ? "not enough gil left" + (reserve > 0 ? $" (you keep {reserve:N0})" : "")
                                     : approval is not null ? $"approval {approval.Id} is used up" : "it would go past the gil you approved";
                        replans.Add($"{line.Name}: stopped, {line.Stopped}.");
                        break;
                    }
                    if (approval is not null)
                    {
                        // Read again: it may have been revoked, expired, or spent by another job during the trip.
                        string? problem;
                        try { problem = await Game.Run(() => Approvals.Get(approval.Id, line.ItemId, owner).Remaining < cost ? $"approval {approval.Id} has too little left" : null).ConfigureAwait(false); }
                        catch (ToolException e) { problem = e.Message; }
                        if (problem is not null)
                        {
                            line.Stopped = problem;
                            replans.Add($"{line.Name}: stopped, {problem}");
                            break;
                        }
                    }
                    if (!await MarketBoardSession.Buy(line.ItemId, live.ListingId, live.Quantity, ct).ConfigureAwait(false))
                    {
                        replans.Add($"{worldName(here)}: the listing of {live.Quantity} {line.Name} at {live.UnitPrice:N0} could not be bought (sold or refused); planning again.");
                        vanished.Add(live.ListingId);
                        Forget(known, here, live.ListingId);
                        changed = true;
                        changes[line.ItemId] = changes.GetValueOrDefault(line.ItemId) + 1;
                        break;
                    }
                    Forget(known, here, live.ListingId);
                    vanished.Add(live.ListingId);
                    line.Bought += (int)live.Quantity;
                    line.Gil += cost;
                    spent += cost;
                    line.Purchases.Add(new { world = worldName(here), quantity = live.Quantity, unitPrice = live.UnitPrice, hq = live.Hq ? true : (bool?)null, gil = cost });
                    if (approval is not null) Approvals.Spend(approval.Id, cost);
                    steps.Add($"Bought {live.Quantity} {line.Name} at {live.UnitPrice:N0} on {worldName(here)}.");
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                }
                if (changed) break;
            }
            // Nothing bought, changed or stopped here this round: the plan has nothing more for this world.
            if (!changed && share.All(g => lines.First(l => l.ItemId == g.Key) is var l && (l.Need == 0 || l.Stopped is not null))) continue;
            if (!changed) return (cap, capApproved, spent, planned);
        }
        return (cap, capApproved, spent, planned);
    }

    /// <summary>Bag slots a plan needs, per item and NQ/HQ (they never share a stack). Framework thread.</summary>
    private static int SlotsFor(TripOption o) =>
        o.Buys.GroupBy(b => (b.ItemId, b.Hq)).Sum(g => Items.SlotsNeeded(g.Key.ItemId, (int)Math.Min(9999, g.Sum(b => (long)b.Quantity)), g.Key.Hq));

    /// <summary>Reads every item still needed on this world and replaces what is known of it with the live listings.</summary>
    private static async Task ReadHere(List<Line> lines, uint here, Dictionary<uint, List<TripListing>> known, HashSet<ulong> own, HashSet<ulong> vanished, CancellationToken ct)
    {
        foreach (var line in lines.Where(l => l.Need > 0))
            SetLive(known, here, line.ItemId, await MarketBoardSession.Read(line.ItemId, ct).ConfigureAwait(false), own, vanished);
    }

    private static void SetLive(Dictionary<uint, List<TripListing>> known, uint world, uint itemId, BoardRead read, HashSet<ulong> own, HashSet<ulong> vanished)
    {
        var list = Known(known, world);
        list.RemoveAll(l => l.ItemId == itemId);
        list.AddRange(read.Listings.Where(l => !own.Contains(l.RetainerId) && !vanished.Contains(l.ListingId))
                                   .Select(l => new TripListing(itemId, world, l.ListingId, l.UnitPrice, l.Quantity, l.Tax, l.Hq)));
    }

    private static List<TripListing> Known(Dictionary<uint, List<TripListing>> known, uint world) =>
        known.TryGetValue(world, out var list) ? list : known[world] = [];

    private static void Forget(Dictionary<uint, List<TripListing>> known, uint world, ulong id) => Known(known, world).RemoveAll(l => l.Id == id);

    private static List<TripListing> All(Dictionary<uint, List<TripListing>> known) => known.Values.SelectMany(l => l).ToList();

    private static List<TripNeed> Needs(List<Line> lines) => lines.Where(l => l.Need > 0).Select(l => new TripNeed(l.ItemId, l.Need, l.Max, l.Hq)).ToList();

    private static unsafe long Gil() => FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()->GetGil();

    /// <summary>
    /// A plan as the player reads it: the worlds it goes to (this one first, the base world last), how fresh the other worlds' prices
    /// are, what it costs, what it leaves missing.
    /// </summary>
    private static string Describe(TripOption o, uint here, uint baseWorld, Dictionary<uint, Dictionary<uint, DateTime>> uploaded, Func<uint, string> worldName)
    {
        var missing = o.Missing > 0 ? $", {o.Missing} still missing" : "";
        return $"{Route(o, here, baseWorld, uploaded, worldName)}: {o.Gil:N0} gil{missing}";
    }

    /// <summary>Where a plan goes: "Only Odin", or "Odin, Zodiark (prices 4 h old), back to Odin".</summary>
    private static string Route(TripOption o, uint here, uint baseWorld, Dictionary<uint, Dictionary<uint, DateTime>> uploaded, Func<uint, string> worldName)
    {
        var worlds = new List<string> { worldName(here) };
        worlds.AddRange(o.ExtraWorlds.Select(w => WithAge(o, w, uploaded, worldName)));
        return worlds.Count == 1 && baseWorld == here ? $"Only {worlds[0]}"
             : string.Join(", ", worlds) + (baseWorld == here ? ", back to " + worldName(here) : $", ending on {worldName(baseWorld)}");
    }

    /// <summary>A world of a plan, with how old the Universalis prices the plan uses there are.</summary>
    private static string WithAge(TripOption o, uint world, Dictionary<uint, Dictionary<uint, DateTime>> uploaded, Func<uint, string> worldName)
    {
        var ages = o.Buys.Where(b => b.World == world).Select(b => uploaded.GetValueOrDefault(b.ItemId)?.GetValueOrDefault(world)).OfType<DateTime>().ToList();
        return ages.Count == 0 ? worldName(world) : $"{worldName(world)} (prices {Age(DateTime.UtcNow - ages.Min())} old)";
    }

    /// <summary>"A", "A and B", "A, B and C".</summary>
    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>What a plan buys, per item and world, with the gil, a total row, and the units it can't find.</summary>
    private static PromptTable PlanTable(TripOption o, List<Line> lines, Func<uint, string> worldName, string heading)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var line in lines.Where(l => o.Items.Any(i => i.ItemId == l.ItemId)))
        {
            var name = line.Name + (line.Hq is { } hq ? hq ? " (HQ)" : " (NQ)" : "");
            foreach (var world in o.Buys.Where(b => b.ItemId == line.ItemId).GroupBy(b => b.World))
                rows.Add([name, $"{world.Sum(b => (long)b.Quantity):N0}", worldName(world.Key), $"{world.Sum(b => b.Cost):N0}"]);
            if (o.Items.First(i => i.ItemId == line.ItemId).Missing is > 0 and var missing)
                rows.Add([name, $"{missing:N0}", "not found", ""]);
        }
        return new PromptTable([new("Item"), new("Qty", PromptAlign.Right), new("World"), new("Gil", PromptAlign.Right)], rows, heading,
                               ["Total", "", "", $"{o.Gil:N0}"]);
    }

    /// <summary>The list as asked: how many of each, and the most per item.</summary>
    private static PromptTable WantedTable(List<Line> lines) => new(
        [new("Item"), new("Qty", PromptAlign.Right), new("At most each", PromptAlign.Right)],
        lines.Where(l => l.Need > 0).Select(l => (IReadOnlyList<string>)[l.Name + (l.Hq is { } hq ? hq ? " (HQ)" : " (NQ)" : ""), $"{l.Need:N0}", $"{l.Max:N0}"]).ToList(),
        "To buy");

    /// <summary>
    /// The question during a trip when the plan within what was approved misses items other worlds have, or costs more gil than was
    /// approved. <paramref name="fits"/> are the plans offered (with the approved worlds' own plan first when it only costs more).
    /// The title says what approving changes: more gil, more worlds, or both; declining keeps to what was approved, and says what
    /// that leaves missing. <paramref name="capApproved"/>: the cap is gil the player approved in a window; else it is the
    /// "Ask for gil purchases above" setting, or none (<see cref="long.MaxValue"/>), and the window says so.
    /// </summary>
    private static ApprovalPrompt ReplanPrompt(List<Line> lines, List<TripOption> fits, TripOption within, bool dearer, long cap, bool capApproved, long spent,
        uint here, uint baseWorld, HashSet<uint> approvedWorlds, HashSet<uint> visited, HashSet<uint> unreachable,
        Dictionary<uint, Dictionary<uint, DateTime>> uploaded, Func<uint, string> worldName, string? cause)
    {
        var capped = cap != long.MaxValue;
        var left = capped ? Math.Max(0, cap - spent) : long.MaxValue;
        var needed = lines.Sum(l => l.Need);
        // The worlds the trip keeps to: the player's choice when they approved it, else the plan XIV MCP made.
        var theWorlds = capApproved ? "the worlds you approved" : "the planned worlds";
        var thanLimit = capApproved ? "than you approved" : "than your \"ask above\" limit";
        static string Items(int n) => n == 1 ? "1 item" : $"{n} items";
        List<uint> NewWorlds(TripOption o) => o.ExtraWorlds.Where(w => !approvedWorlds.Contains(w)).ToList();
        string Option(TripOption o) =>
            (NewWorlds(o) is { Count: > 0 } added ? $"Also {Names(added.Select(w => WithAge(o, w, uploaded, worldName)).ToList())}" : $"Only {theWorlds}") +
            $": {o.Gil:N0} gil for the rest, {spent + o.Gil:N0} in all" + (o.Missing > 0 ? $", {o.Missing} still missing" : "");

        var context = new List<string>();
        if (cause is not null) context.Add(cause[..^"; planning again.".Length] + ".");
        // Only what the offered plans really do better: more items found, or the same for less gil.
        var found = within.Missing - fits.Min(o => o.Missing);
        var saved = within.Gil - fits.Where(o => o.Missing == within.Missing).Select(o => o.Gil).DefaultIfEmpty(within.Gil).Min();
        context.Add(dearer
            ? $"The rest of the list costs {within.Gil:N0} gil on {theWorlds}, more than the {left:N0} gil left."
            : found > 0 ? $"{Capital(theWorlds)} don't have {Items(within.Missing)} still needed; other worlds have {(found == within.Missing ? "them" : found.ToString())}."
            : $"Other worlds have the rest of the list for {saved:N0} gil less.");

        // What declining does: the plan within the approval, cheapest listings first while the gil left lasts.
        var bought = 0;
        long cost = 0;
        var still = lines.ToDictionary(l => l.ItemId, l => l.Need);
        foreach (var b in within.Buys.OrderBy(b => (double)b.Cost / b.Quantity))
        {
            if (cost + b.Cost > left || still.GetValueOrDefault(b.ItemId) <= 0) continue;
            cost += b.Cost;
            var units = Math.Min((int)b.Quantity, still[b.ItemId]);
            still[b.ItemId] -= units;
            bought += units;
        }
        var stay = approvedWorlds.Where(w => !visited.Contains(w) && !unreachable.Contains(w)).Append(here).Append(baseWorld).Distinct().ToList();
        var ifDeclined = within.Buys.Count == 0 ? $"Nothing more is bought; {Items(needed)} stay missing."
                       : dearer ? $"Stays on {theWorlds} and buys what fits in the {left:N0} gil left: about {Items(needed - bought)} stay missing."
                       : $"Stays on {theWorlds}: {within.Gil:N0} gil, {within.Missing} still missing.";
        IReadOnlyList<PromptFact> facts = !capped ? [new("Spent so far", $"{spent:N0} gil")]
            : [new(capApproved ? "Approved" : "Ask above", $"{cap:N0} gil"), new("Spent so far", $"{spent:N0} gil"), new("Left", $"{left:N0} gil")];
        var keep = capApproved ? "Keep to what I approved" : "Keep to the plan";

        if (fits.Count == 1)
        {
            var o = fits[0];
            var over = capped ? spent + o.Gil - cap : 0;
            var added = NewWorlds(o);
            var addedNames = added.Select(worldName).ToList();
            if (added.Count > 0)
                context.Add($"Prices on {Names(added.Select(w => WithAge(o, w, uploaded, worldName)).ToList())} are from Universalis and are checked on arrival.");
            return new ApprovalPrompt
            {
                Title = over > 0 ? $"Spend {over:N0} gil more {thanLimit}?" : added.Count > 0 ? $"Also visit {Names(addedNames)}?" : "Change the market board plan?",
                Context = string.Join(" ", context),
                Facts = [.. facts, new("New total", $"{spent + o.Gil:N0} gil")],
                Sections = [PlanTable(o, lines, worldName, "Still to buy")],
                IfDeclined = ifDeclined,
                ApproveLabel = added.Count > 0 ? $"Visit {string.Join(" + ", addedNames)}" + (over > 0 ? $" (+{over:N0} gil)" : "")
                             : over > 0 ? $"Spend {over:N0} gil more" : null,
                DeclineLabel = added.Count > 0 && stay.Count == 1 ? $"Stay on {worldName(stay[0])}" : keep,
            };
        }
        return new ApprovalPrompt
        {
            Title = dearer ? $"Spend more {thanLimit}?" : found > 0 ? "Visit more worlds for the missing items?" : "Visit other worlds to spend less?",
            Context = string.Join(" ", context),
            Facts = facts,
            Sections = [WantedTable(lines) with { Heading = "Still to buy" }],
            Choices = [new PromptChoice("Which plan?", fits.Select(Option).ToList())],
            IfDeclined = ifDeclined,
            DeclineLabel = keep,
        };
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>With this_world_only: what the best trip would do better than buying here only, or null when it would not.</summary>
    private static string? TripWouldSave(TripOption? hereOnly, TripOption trip, uint here, uint home, Dictionary<uint, Dictionary<uint, DateTime>> uploaded,
                                          Func<uint, string> worldName, bool noNavigation)
    {
        if (trip.ExtraWorlds.Count == 0 && home == here) return null;
        var hereMissing = hereOnly?.Missing ?? trip.Items.Sum(i => i.Wanted);
        var hereGil = hereOnly?.Gil ?? 0;
        var gets = hereMissing > trip.Missing ? $"get {hereMissing - trip.Missing} more item(s)" : null;
        var saves = hereMissing == trip.Missing && trip.Gil < hereGil ? $"save {hereGil - trip.Gil:N0} gil" : null;
        if (gets is null && saves is null) return null;
        return $"A trip would {gets ?? saves} ({Describe(trip, here, home, uploaded, worldName)}): " +
               (noNavigation ? "the player can allow Game & navigation in /xivmcp to go." : "run it without this_world_only as a job step to go.");
    }

    private static string Age(TimeSpan t) => t.TotalMinutes < 90 ? $"{Math.Max(1, (int)t.TotalMinutes)} min" : t.TotalHours < 48 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalDays} days";

    private static string Cheapest(Line l, Dictionary<uint, List<TripListing>> known, Func<uint, string> worldName)
    {
        var any = All(known).Where(x => x.ItemId == l.ItemId && (l.Hq is null || x.Hq == l.Hq)).OrderBy(x => x.UnitPrice).FirstOrDefault();
        return any is null ? "nobody sells it in your region right now" : $"the cheapest is {any.UnitPrice:N0} gil each on {worldName(any.World)}, your limit is {l.Max:N0}";
    }

    private static string Summary(List<Line> lines)
    {
        var bought = lines.Where(l => l.Bought > 0).Select(l => $"{l.Bought} {l.Name} ({l.Gil:N0} gil)").ToList();
        var missing = lines.Where(l => l.Missing > 0).Select(l => $"{l.Missing} {l.Name}{(l.Stopped is { } s ? $" ({s})" : "")}").ToList();
        return (bought.Count > 0 ? $"Bought {string.Join(", ", bought)}." : "Nothing was bought.") +
               (missing.Count > 0 ? $" Still missing: {string.Join(", ", missing)}." : "");
    }
}

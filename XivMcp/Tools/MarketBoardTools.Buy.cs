using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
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
        var thisWorldOnly = args.Bool("this_world_only", false);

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
                    throw new ToolException("this_world_only buys on the world you are on, so 'base_world' can't be another world.");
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
            var options = new MarketTrip(needs, All(known), setup.Base.Id, here, new HashSet<uint>(), worldCost, thisWorldOnly ? new HashSet<uint>() : null)
                .Options().Where(o => o.Buys.Count > 0).ToList();
            if (thisWorldOnly && config.AllowOnlineData)
                tripWouldSave = TripWouldSave(options.LastOrDefault(), new MarketTrip(needs, All(known), setup.Home.Id, here, new HashSet<uint>(), worldCost).Best(),
                                              here, setup.Home.Id, uploaded, WorldName);
            if (options.Count == 0)
                throw new ToolException("Nothing can be bought within your limits" + (thisWorldOnly ? $" on {WorldName(here)}" : "") + ". " +
                                        string.Join(" ", lines.Select(l => $"{l.Name}: {Cheapest(l, known, WorldName)}.")) + (tripWouldSave is null ? "" : $" {tripWouldSave}"));
            var fitting = new List<TripOption>();
            string? why = null;
            foreach (var option in options)
            {
                var slots = await Game.Run(() => option.Buys.GroupBy(b => b.ItemId).Sum(g => Items.SlotsNeeded(g.Key, (int)Math.Min(9999, g.Sum(b => (long)b.Quantity))))).ConfigureAwait(false);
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

            // 4. Which plan: the player's choice, or the cheapest a standing approval covers.
            TripOption chosen;
            if (setup.Approval is not null)
            {
                chosen = fitting[^1];
                steps.Add($"Standing approval {setup.Approval.Id}: {Describe(chosen, here, setup.Base.Id, uploaded, WorldName)}.");
            }
            else if (fitting.Count > 1 || args.MustAsk || (config.AskAboveGil > 0 && fitting[0].Gil > config.AskAboveGil))
            {
                var details = lines.Select(l => $"{l.Wanted}x {l.Name}{(l.Hq is { } hq ? hq ? " (HQ)" : " (NQ)" : "")}, at most {l.Max:N0} gil each.").ToList();
                details.Add(setup.Base.Id == here
                    ? $"Plans with other worlds go there by World Visit and come back to {WorldName(here)}. Prices on other worlds are from Universalis and are checked on arrival."
                    : $"The trip ends on {WorldName(setup.Base.Id)}. Prices on other worlds are from Universalis and are checked on arrival.");
                steps.Add("Waiting for the plan to be picked in game.");
                var pick = await Consent.Choose($"Buy {lines.Count} item(s) on the market board?", details,
                    [new Consent.Choice("Which plan?", fitting.Select(o => Describe(o, here, setup.Base.Id, uploaded, WorldName)).ToList())],
                    ConsentTimeout, ct, args.Caller?.Name).ConfigureAwait(false);
                chosen = fitting[pick[0]];
                steps.Add($"You picked: {Describe(chosen, here, setup.Base.Id, uploaded, WorldName)}.");
            }
            else chosen = fitting[0];
            var approvedWorlds = chosen.ExtraWorlds.ToHashSet();
            var cap = setup.Approval?.Remaining ?? chosen.Gil;

            // 5. Stop by stop: this world first, then the picked ones (this data center first), the base world last.
            var visited = new HashSet<uint>();
            var unreachable = new HashSet<uint>();
            var atStart = true;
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
                var last = here == setup.Base.Id && approvedWorlds.All(w => visited.Contains(w) || unreachable.Contains(w) || w == here);
                (cap, spent) = await BuyHere(config, lines, here, setup.Base.Id, last, known, vanished, visited, unreachable, approvedWorlds, cap, spent, reserve,
                                             setup.Approval, owner, worldCost, thisWorldOnly, uploaded, WorldName, setup.Own, () => { var v = devVanishPending; devVanishPending = false; return v; },
                                             args, steps, replans, ct).ConfigureAwait(false);
                visited.Add(here);
                if (last || lines.All(l => l.Need == 0) && here == setup.Base.Id) break;

                // The next world: a picked one not yet visited, else the base world.
                var next = approvedWorlds.Where(w => !visited.Contains(w) && !unreachable.Contains(w) && w != setup.Base.Id && lines.Any(l => l.Need > 0))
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
                    if (next == setup.Base.Id) throw new ToolException($"Could not get back to {WorldName(next)}: {e.Message} {Summary(lines)}");
                    unreachable.Add(next);
                    replans.Add($"{WorldName(next)} could not be reached ({e.Message}); planning without it.");
                }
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
    /// a new plan, at most <see cref="ChangesPerItem"/> times per item here. A plan that needs a world the player did not pick, or more
    /// gil than approved, asks again (a standing approval only caps the gil); declined, the trip goes on with what was approved.
    /// </summary>
    private static async Task<(long Cap, long Spent)> BuyHere(Configuration config, List<Line> lines, uint here, uint baseWorld, bool last,
        Dictionary<uint, List<TripListing>> known, HashSet<ulong> vanished, HashSet<uint> visited, HashSet<uint> unreachable, HashSet<uint> approvedWorlds,
        long cap, long spent, long reserve, Approvals.Approval? approval, string owner, long worldCost, bool thisWorldOnly, Dictionary<uint, Dictionary<uint, DateTime>> uploaded,
        Func<uint, string> worldName, HashSet<ulong> own, Func<bool> devVanish, ToolArgs args, List<string> steps, List<string> replans, CancellationToken ct)
    {
        var changes = new Dictionary<uint, int>();
        var asked = false;
        while (lines.Any(l => l.Need > 0))
        {
            var excluded = visited.Concat(unreachable).Where(w => w != here).ToHashSet();
            // Items that changed too often here are left to other worlds.
            var listings = All(known).Where(l => l.World != here || changes.GetValueOrDefault(l.ItemId) < ChangesPerItem).ToList();
            var needs = Needs(lines);
            // A standing approval caps only the gil, so its plan may go anywhere; this_world_only nowhere.
            var withinPicked = new MarketTrip(needs, listings, baseWorld, here, excluded, worldCost,
                                              thisWorldOnly ? new HashSet<uint>() : approval is null ? approvedWorlds : null).Best();
            var plan = withinPicked;
            if (approval is null && !last && !asked)
            {
                var anywhere = new MarketTrip(needs, listings, baseWorld, here, excluded, worldCost);
                var best = anywhere.Best();
                var short_ = best.Missing < withinPicked.Missing;
                var dearer = spent + withinPicked.Gil > cap;
                // Only plans that buy something and do better than what was approved; declining keeps to that.
                var choices = short_ || dearer
                    ? anywhere.Options().Where(o => o.Buys.Count > 0 && (o.Missing < withinPicked.Missing || o.Gil < withinPicked.Gil)).ToList()
                    : [];
                if (choices.Count > 0)
                {
                    asked = true;
                    var reason = short_ ? "Listings planned on the worlds you picked are gone, and other worlds have what is missing."
                                        : $"The listings left cost more than you approved ({spent:N0} spent, {cap:N0} approved).";
                    var keep = withinPicked.Buys.Count > 0
                        ? $"Decline to keep to what you approved: {Describe(withinPicked, here, baseWorld, uploaded, worldName)}."
                        : "Decline to keep to what you approved: nothing more is bought, and the rest stays missing.";
                    try
                    {
                        var pick = await Consent.Choose("Change the market board plan?", [reason, keep],
                            [new Consent.Choice("Which plan?", choices.Select(o => Describe(o, here, baseWorld, uploaded, worldName)).ToList())],
                            ConsentTimeout, ct, args.Caller?.Name).ConfigureAwait(false);
                        plan = choices[pick[0]];
                        approvedWorlds.UnionWith(plan.ExtraWorlds);
                        cap = spent + plan.Gil;
                        replans.Add($"You approved a new plan: {Describe(plan, here, baseWorld, uploaded, worldName)}.");
                    }
                    catch (ToolException) { replans.Add("The new plan was declined; keeping to what you approved."); }
                }
            }

            // A standing approval caps only the gil: the worlds its plan goes to are part of the trip.
            if (approval is not null) approvedWorlds.UnionWith(plan.ExtraWorlds);
            var share = plan.Buys.Where(b => b.World == here).GroupBy(b => b.ItemId).ToList();
            if (share.Count == 0) return (cap, spent);
            var changed = false;
            foreach (var group in share)
            {
                var line = lines.First(l => l.ItemId == group.Key);
                var fresh = await MarketBoardSession.Read(line.ItemId, ct).ConfigureAwait(false);
                SetLive(known, here, line.ItemId, fresh, own, vanished);
                foreach (var planned in group.OrderBy(b => b.UnitPrice))
                {
                    if (line.Need <= 0) break;
                    var live = fresh.Listings.FirstOrDefault(l => l.ListingId == planned.Id);
                    if (devVanish())
                    {
                        vanished.Add(planned.Id);
                        live = null;
                        replans.Add($"Development: pretended the listing of {planned.Quantity} {line.Name} at {planned.UnitPrice:N0} on {worldName(here)} was gone.");
                    }
                    if (live is null || live.UnitPrice != planned.UnitPrice || live.Quantity != planned.Quantity)
                    {
                        replans.Add($"{worldName(here)}: the listing of {planned.Quantity} {line.Name} at {planned.UnitPrice:N0} " +
                                    (live is null ? "was gone" : $"changed to {live.Quantity} at {live.UnitPrice:N0}") + "; planning again.");
                        Forget(known, here, planned.Id);
                        changed = true;
                        changes[line.ItemId] = changes.GetValueOrDefault(line.ItemId) + 1;
                        break;
                    }
                    var cost = live.Cost;
                    var (gil, room) = await Game.Run(() => (Gil(), Items.SlotsNeeded(line.ItemId, (int)live.Quantity) <= Items.FreeBagSlots())).ConfigureAwait(false);
                    if (spent + cost > cap || gil - reserve < cost || !room)
                    {
                        line.Stopped = !room ? "the bags are full" : gil - reserve < cost ? "not enough gil left" + (reserve > 0 ? $" (you keep {reserve:N0})" : "")
                                     : approval is not null ? $"approval {approval.Id} is used up" : "it would go past the gil you approved";
                        replans.Add($"{line.Name}: stopped, {line.Stopped}.");
                        break;
                    }
                    if (approval is not null && await Game.Run(() => Approvals.Get(approval.Id, line.ItemId, owner).Remaining).ConfigureAwait(false) < cost)
                    {
                        line.Stopped = $"approval {approval.Id} has too little left";
                        break;
                    }
                    if (!await MarketBoardSession.Buy(line.ItemId, live.ListingId, ct).ConfigureAwait(false))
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
        }
        return (cap, spent);
    }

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

    /// <summary>A plan as the player reads it: where, what it costs, how fresh the other worlds' prices are, what it leaves missing.</summary>
    private static string Describe(TripOption o, uint here, uint baseWorld, Dictionary<uint, Dictionary<uint, DateTime>> uploaded, Func<uint, string> worldName)
    {
        var where = o.ExtraWorlds.Count == 0
            ? baseWorld == here ? $"Only {worldName(here)}" : $"{worldName(here)} and {worldName(baseWorld)}"
            : "+ " + string.Join(", ", o.ExtraWorlds.Select(w =>
            {
                var ages = o.Buys.Where(b => b.World == w).Select(b => uploaded.GetValueOrDefault(b.ItemId)?.GetValueOrDefault(w)).OfType<DateTime>().ToList();
                return ages.Count == 0 ? worldName(w) : $"{worldName(w)} (prices {Age(DateTime.UtcNow - ages.Min())} old)";
            }));
        var missing = o.Missing > 0 ? $", {o.Missing} still missing" : "";
        return $"{where}: {o.Gil:N0} gil{missing}";
    }

    /// <summary>With this_world_only: what the best trip would do better than buying here only, or null when it would not.</summary>
    private static string? TripWouldSave(TripOption? hereOnly, TripOption trip, uint here, uint home, Dictionary<uint, Dictionary<uint, DateTime>> uploaded,
                                          Func<uint, string> worldName)
    {
        if (trip.ExtraWorlds.Count == 0 && home == here) return null;
        var hereMissing = hereOnly?.Missing ?? trip.Items.Sum(i => i.Wanted);
        var hereGil = hereOnly?.Gil ?? 0;
        var gets = hereMissing > trip.Missing ? $"get {hereMissing - trip.Missing} more item(s)" : null;
        var saves = hereMissing == trip.Missing && trip.Gil < hereGil ? $"save {hereGil - trip.Gil:N0} gil" : null;
        if (gets is null && saves is null) return null;
        return $"A trip would {gets ?? saves} ({Describe(trip, here, home, uploaded, worldName)}): run it without this_world_only as a job step to go.";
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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The live market board (<see cref="MarketBoardSession"/>): reading items' listings and sales on one or more worlds of the region, and
/// buying the cheapest fitting listings with the game's purchase request (SetLastPurchasedItem + SendPurchaseRequestPacket); Dalamud
/// reports each finished purchase. No window clicks needed. One market board tool at a time.
/// </summary>
internal static class MarketBoardTools
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static async Task<object?> OneAtATime(Func<Task<object?>> run, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another market board tool is running.");
        try { return await run().ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "refresh_market_prices",
            Description = "Reads items on the live market board, as opening each item there does, on your home world (default) or other worlds " +
                          "of your region, and returns per world and item: the number of listings and units, the lowest NQ and HQ price, the " +
                          "cheapest listings and the last sales. Use it to get current prices; Dalamud also uploads each read to Universalis (its " +
                          "\"Anonymously upload market board data\" setting, on by default), so get_market_prices shows them afterwards. It walks " +
                          "to a market board, and for other worlds travels there by World Visit (with Lifestream, else it asks the player) and " +
                          "back to the world it started on. Slow by nature: a few seconds per item (the server refuses faster searches) and a " +
                          "minute or two per world visit, so the whole region takes long. A direct call only reads up to 10 items on the world " +
                          "you are on; more, or other worlds, run as a job step (start_job). Buys nothing. Requires 'Market & purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": { "type": ["string", "integer"] }, "minItems": 1, "description": "Item names or ids." },
                    "worlds": {
                      "type": ["string", "array"], "items": { "type": "string" },
                      "description": "\"home\" (default), \"current\", \"data_center\" (your home world's), \"region\" (every world World Visit reaches), or world names; a string or a list."
                    }
                  },
                  "required": ["items"]
                }
                """,
            ReadOnly = false,
            Handler = (args, ct) => OneAtATime(() => Refresh(args, ct), ct),
        };

        yield return new McpTool
        {
            Name = "buy_from_market_board",
            Description = "Buys an item on the market board of the current world: walks to a market board in the current zone (where there is " +
                          "none, it travels to a town with one), opens it, reads the listings and buys the ones that reach 'quantity' for the least gil " +
                          "in total, never above 'max_unit_price' gil per item. Listings are bought whole, so it may buy a few more; a small listing " +
                          "at a higher price beats a big cheap stack when that costs less overall. With an 'approval' it never starts a purchase " +
                          "that costs more than is left of it. " +
                          "If fewer are listed within the limit, it buys those and then fails, saying how many are still missing (a job then waits). " +
                          "Gil purchases above the limit in /xivmcp ask in game first (or use a standing 'approval'). Requires 'Market & " +
                          "purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": ["string", "integer"], "description": "Item name or id." },
                    "quantity": { "type": "integer", "minimum": 1, "maximum": 9999, "description": "How many (default 1)." },
                    "max_unit_price": { "type": "integer", "minimum": 1, "description": "Highest gil per item to pay." },
                    "hq": { "type": "boolean", "description": "Only HQ (true) or only NQ (false) listings; both when left out." },
                    "approval": { "type": "string", "description": "Id of a standing gil approval (request_spending_approval) to use instead of asking." }
                  },
                  "required": ["item", "max_unit_price"]
                }
                """,
            ReadOnly = false,
            Handler = (args, ct) => OneAtATime(() => Buy(config, args, ct), ct),
        };
    }

    private static async Task<object?> Buy(Configuration config, ToolArgs args, CancellationToken ct)
    {
        var query = args.Node("item")?.ToString() ?? throw new ToolException("'item' is required.");
        var quantity = args.Int("quantity", 1, 1, 9999);
        var maxPrice = args.Int("max_unit_price", 0, 1, int.MaxValue);
        if (maxPrice == 0) throw new ToolException("'max_unit_price' is required: the most gil to pay per item.");
        bool? hq = args.Node("hq") is { } h ? h.GetValue<bool>() : null;

        var item = await Game.Run(() => MarketBoardSession.ResolveTradable(query)).ConfigureAwait(false);
        var name = item.Name.ExtractText();
        var steps = new List<string>();

        // 1. A market board here, opened.
        await MarketBoardSession.Open(steps, ct).ConfigureAwait(false);

        // 2. The listings for the item.
        var listings = (await MarketBoardSession.Read(item.RowId, ct).ConfigureAwait(false)).Listings;
        // Listings are bought whole: pick the set that reaches the quantity for the least gil in total, not cheapest-first
        // (for 2 wanted, a pair at 2,000 beats a stack of 96 at 1,897).
        var fitting = listings.Where(l => l.UnitPrice <= maxPrice && (hq is null || l.Hq == hq)).ToList();
        var byId = fitting.ToDictionary(l => l.ListingId);
        var plan = MarketPurchase.Cheapest(fitting.Select(l => new MarketOffer(l.ListingId, l.UnitPrice, l.Quantity, l.Tax)).ToList(), quantity)
            .Select(o => byId[o.Id]).OrderBy(l => l.UnitPrice).ToList();
        if (plan.Count == 0)
        {
            await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
            var cheapest = listings.Where(l => hq is null || l.Hq == hq).OrderBy(l => l.UnitPrice).FirstOrDefault();
            throw new ToolException(cheapest is null
                ? $"Nobody sells {name}{(hq is null ? "" : hq == true ? " HQ" : " NQ")} on this world right now."
                : $"The cheapest {name} costs {cheapest.UnitPrice:N0} gil each, above your limit of {maxPrice:N0}.");
        }
        var total = plan.Sum(p => (long)p.UnitPrice * p.Quantity + p.Tax);
        var planned = plan.Sum(p => (long)p.Quantity);
        // With full bags the game still takes the gil, and the items don't arrive in the bags.
        var (slotsNeeded, slotsFree) = await Game.Run(() => (Items.SlotsNeeded(item.RowId, (int)Math.Min(planned, 9999)), Items.FreeBagSlots())).ConfigureAwait(false);
        if (slotsNeeded > slotsFree)
        {
            await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
            throw new ToolException($"{planned} {name} need {slotsNeeded} free bag slot(s); only {slotsFree} are free. Make room first (sell or store items), then buy.");
        }
        if (MarketPurchase.TooDear(total, quantity, maxPrice))
        {
            await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
            throw new ToolException($"Under {maxPrice:N0} gil each only bigger stacks are listed: {planned} {name} for {total:N0} gil to get the {quantity} wanted, " +
                                    $"more than {quantity} at {maxPrice:N0} would cost. Stopped instead of buying the surplus; buy on another world, " +
                                    "get them another way, or raise max_unit_price to accept it.");
        }

        // 3. Approval, like buy_item: a standing approval, or ask above the gil limit.
        Approvals.Approval? approval = null;
        if (args.String("approval") is { } approvalId)
        {
            try { approval = Approvals.Get(approvalId, item.RowId, args.Caller?.ApprovalOwner ?? "assistant"); }
            catch (ToolException) { await Game.Run(MarketBoardSession.Close).ConfigureAwait(false); throw; }
            // An approval caps what may be spent: never start a purchase that would go past what is left of it.
            if (total > approval.Remaining)
            {
                await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
                throw new ToolException($"Buying {plan.Sum(p => p.Quantity)} {name} costs {total:N0} gil, more than the {approval.Remaining:N0} gil left " +
                                        $"on approval {approval.Id}. Ask for a new approval or buy fewer.");
            }
        }
        if (approval is null && config.AskAboveGil > 0 && total > config.AskAboveGil)
            await Consent.Require($"Buy {name} on the market board?",
                [$"{plan.Sum(p => p.Quantity)} × {name} for {total:N0} gil in total ({string.Join(", ", plan.Select(p => $"{p.Quantity} at {p.UnitPrice:N0}"))})."],
                ConsentTimeout, ct).ConfigureAwait(false);

        // 4. Buy listing by listing; Dalamud reports each finished purchase.
        var bought = new List<object>();
        long spent = 0;
        var got = 0;
        foreach (var listing in plan)
        {
            ct.ThrowIfCancellationRequested();
            var done = await MarketBoardSession.Buy(item.RowId, listing.ListingId, ct).ConfigureAwait(false);
            if (!done)
            {
                steps.Add($"A listing of {listing.Quantity} at {listing.UnitPrice:N0} was gone or refused.");
                continue;
            }
            var cost = (long)listing.UnitPrice * listing.Quantity + listing.Tax;
            spent += cost;
            got += (int)listing.Quantity;
            bought.Add(new { quantity = listing.Quantity, unitPrice = listing.UnitPrice, hq = listing.Hq, gil = cost });
            if (approval is not null) Approvals.Spend(approval.Id, cost);
            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
        await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
        if (bought.Count == 0) throw new ToolException($"No {name} could be bought: the listings changed. Try again.");
        // Fewer than wanted (the rest above the limit, or gone): fail, so a job doesn't go on as if all were bought.
        var nextPrice = listings.Where(l => l.UnitPrice > maxPrice && (hq is null || l.Hq == hq)).Select(l => (uint?)l.UnitPrice).Min();
        if (MarketPurchase.Shortfall(name, quantity, got, spent, nextPrice, maxPrice) is { } shortfall) throw new ToolException(shortfall);
        return new { item = name, bought, total = bought.Count, gilSpent = spent, steps };
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>A direct call answers within about a minute: more items, or other worlds, run as a job step.</summary>
    private const int RefreshDirectItems = 10;

    private static readonly TimeSpan TravelTimeout = TimeSpan.FromMinutes(10);

    private static async Task<object?> Refresh(ToolArgs args, CancellationToken ct)
    {
        var queries = args.StringList("items");
        if (queries.Count == 0) throw new ToolException("'items' is required: item names or ids.");
        var (items, skipped, worlds, start) = await Game.RunLoggedIn(() =>
        {
            var found = new List<(uint Id, string Name)>();
            var left = new List<object>();
            foreach (var q in queries)
            {
                try
                {
                    var item = MarketBoardSession.ResolveTradable(q);
                    if (found.All(i => i.Id != item.RowId)) found.Add((item.RowId, item.Name.ExtractText()));
                }
                catch (ToolException e) { left.Add(new { item = q, reason = e.Message }); }
            }
            return (found, left, MarketWorlds.Parse(args.Node("worlds")), MarketWorlds.Current());
        }).ConfigureAwait(false);
        if (items.Count == 0) throw new ToolException("None of these can be sold on the market board, so there is nothing to read.");

        // The world it is on first (no travel), then the others, home data center first.
        var order = worlds.OrderBy(w => w.Id != start.Id).ToList();
        var travels = order.Any(w => w.Id != start.Id);
        if (!args.InJob && (travels || items.Count > RefreshDirectItems))
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((order.Count * (30 + items.Count * 4) + (travels ? order.Count(w => w.Id != start.Id) * 90 + 90 : 0)) / 60.0));
            throw new ToolException($"Reading {items.Count} items on {order.Count} world(s) takes about {minutes} minutes, longer than a direct call may: run it " +
                                    "as a job step (start_job with one refresh_market_prices step and the same arguments). Nothing was read.");
        }

        var steps = new List<string>();
        var results = new List<object>();
        var here = start.Id;
        foreach (var world in order)
        {
            if (here != world.Id)
            {
                await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
                try
                {
                    await LoginTools.TravelToWorld(world.Name, TravelTimeout, ct).ConfigureAwait(false);
                    here = world.Id;
                    steps.Add($"Travelled to {world.Name}.");
                }
                catch (ToolException e)
                {
                    results.Add(new { world = world.Name, dataCenter = world.DataCenter, error = $"Could not get there: {e.Message}" });
                    steps.Add($"Could not get to {world.Name}: {e.Message}");
                    continue;
                }
            }
            try { await MarketBoardSession.Open(steps, ct).ConfigureAwait(false); }
            catch (ToolException e)
            {
                results.Add(new { world = world.Name, dataCenter = world.DataCenter, error = $"No market board: {e.Message}" });
                continue;
            }
            var read = new List<object>();
            foreach (var item in items)
            {
                try { read.Add(Describe(item.Name, await MarketBoardSession.Read(item.Id, ct).ConfigureAwait(false))); }
                catch (ToolException e) { read.Add(new { item = item.Name, error = e.Message }); }
            }
            results.Add(new { world = world.Name, dataCenter = world.DataCenter, items = read });
        }
        await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
        if (here != start.Id)
        {
            try
            {
                await LoginTools.TravelToWorld(start.Name, TravelTimeout, ct).ConfigureAwait(false);
                steps.Add($"Back on {start.Name}.");
            }
            catch (ToolException e) { steps.Add($"Could not get back to {start.Name}: {e.Message}"); }
        }
        return new
        {
            worlds = results,
            skipped = skipped.Count > 0 ? skipped : null,
            universalis = "Dalamud uploads each item read with its sale history to Universalis when \"Anonymously upload market board data\" is on in " +
                          "its settings (on by default); get_market_prices shows it there after a minute or so.",
            steps,
        };
    }

    private static object Describe(string name, BoardRead r) => new
    {
        item = name,
        listings = r.Listings.Count,
        units = r.Listings.Sum(l => (long)l.Quantity),
        lowestNq = r.Listings.Where(l => !l.Hq).Select(l => (uint?)l.UnitPrice).Min(),
        lowestHq = r.Listings.Where(l => l.Hq).Select(l => (uint?)l.UnitPrice).Min(),
        cheapest = r.Listings.OrderBy(l => l.UnitPrice).Take(5)
                    .Select(l => new { price = l.UnitPrice, quantity = l.Quantity, hq = l.Hq ? true : (bool?)null, retainer = l.Retainer }).ToList(),
        recentSales = r.Sales.Take(5).Select(s => new { price = s.UnitPrice, quantity = s.Quantity, hq = s.Hq ? true : (bool?)null, when = s.When }).ToList(),
        saleHistory = r.HistoryReceived ? null : "Not received, so Universalis did not get this item from this read.",
    };
}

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
internal static partial class MarketBoardTools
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
                          "minute per world (the World Visit and the walk to its board), so the whole region takes long. A direct call only reads " +
                          "up to 10 items on the world you are on; more, or other worlds, run as a job step (start_job). Other worlds also need " +
                          "'Game & navigation'. Buys nothing. Requires 'Market & purchases' in /xivmcp.",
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
            Handler = (args, ct) => OneAtATime(() => Refresh(config, args, ct), ct),
        };

        yield return new McpTool
        {
            Name = "buy_from_market_board",
            Description = "Buys a list of items on the market board, on your home world or on any world of your region (World Visit), wherever " +
                          "they cost least. Per item it takes the whole listings that get 'quantity' (or up to 'own') for the least gil in total, " +
                          "tax included, pooling every world it visits (a 3-stack on one world and a 2-stack on another make 5); it never pays more " +
                          "than 'max_unit_price' per item wanted, so it won't buy a big stack for a few. Prices of other worlds come from Universalis " +
                          "('Online lookups'; without it, only the world you are on), the world you are on is read live. Another world is visited " +
                          "only when it saves more than the player's gil amount over the whole list (/xivmcp, 1,000 by default), or has items " +
                          "the trip would otherwise go without; other worlds also need 'Game & navigation'. The player picks in game " +
                          "between plans with fewer or more worlds (a standing gil 'approval' takes the best plan it covers); bags, gil " +
                          "(less what the player keeps) and the approval are checked for the whole list before anything is bought. On each world it " +
                          "reads the board, plans the rest again with what it finds and buys that world's share; a listing that is gone means a new " +
                          "plan (a world not picked, or more gil, asks again). Ends on 'base_world' (home by default), where whatever is still " +
                          "missing is bought if it is within the limits. Fails at the end if items are still missing, saying which (a job then " +
                          "waits). A direct call whose plans visit other worlds is refused before buying: run it as a job step (start_job), or " +
                          "pass this_world_only to buy only on the world you are on and hear what a trip would save. More than 10 items also run " +
                          "as a job step. Requires 'Market & purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": {
                      "type": "array",
                      "minItems": 1,
                      "description": "The shopping list.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": ["string", "integer"], "description": "Item name or id." },
                          "quantity": { "type": "integer", "minimum": 1, "maximum": 9999, "description": "How many more (default 1)." },
                          "own": { "type": "integer", "minimum": 1, "maximum": 9999, "description": "Instead of quantity: until you have this many (bags and armoury chest)." },
                          "max_unit_price": { "type": "integer", "minimum": 1, "description": "Most gil to pay per item wanted, tax not included." },
                          "hq": { "type": "boolean", "description": "Only HQ (true) or only NQ (false); either when left out." }
                        },
                        "required": ["item", "max_unit_price"]
                      }
                    },
                    "base_world": { "type": "string", "description": "Where the trip ends and prices are compared with: \"home\" (default), \"current\", or a world of your region." },
                    "this_world_only": { "type": "boolean", "description": "Buy only on the world you are on, no travel (default false); the result says what a trip would save." },
                    "approval": { "type": "string", "description": "Id of a standing gil approval (request_spending_approval): no question, the best plan it covers, never more than is left of it." }DEV
                  },
                  "required": ["items"]
                }
                """.Replace("DEV", Svc.PluginInterface.IsDev
                    ? """
                    ,
                                        "dev_vanish_first_listing": { "type": "boolean", "description": "Development builds with Developer tools only: pretends the first listing it is about to buy is gone, to test planning again." }
                    """.TrimEnd()
                    : ""),
            ReadOnly = false,
            // The plan window is the approval: when the player set this tool to Ask, it is asked there, once.
            AsksInCall = true,
            Handler = (args, ct) => OneAtATime(() => Buy(config, args, ct), ct),
        };
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>A direct call answers within about a minute: more items, or other worlds, run as a job step.</summary>
    private const int RefreshDirectItems = 10;

    private static readonly TimeSpan TravelTimeout = TimeSpan.FromMinutes(10);

    private static async Task<object?> Refresh(Configuration config, ToolArgs args, CancellationToken ct)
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
            var current = MarketWorlds.Current();
            if (MarketWorlds.Region().All(w => w.Id != current.Id))
                throw new ToolException($"You are on {current.Name}, outside your home world's region: go back to your region first.");
            return (found, left, MarketWorlds.Parse(args.Node("worlds")), current);
        }).ConfigureAwait(false);
        if (items.Count == 0) throw new ToolException("None of these can be sold on the market board, so there is nothing to read.");

        // The world it is on first (no travel), then the others, home data center first.
        var order = worlds.OrderBy(w => w.Id != start.Id).ToList();
        var travels = order.Any(w => w.Id != start.Id);
        if (travels && !config.AllowGameNavigation)
            throw new ToolException("Reading other worlds means travelling there, and Game & navigation is denied in /xivmcp (the player can allow it " +
                                    "there); worlds: \"current\" reads only this one. Nothing was read.");
        if (!args.InJob && (travels || items.Count > RefreshDirectItems))
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((order.Count * (30 + items.Count * 3) + (travels ? order.Count(w => w.Id != start.Id) * 60 + 60 : 0)) / 60.0));
            throw new ToolException($"Reading {items.Count} items on {order.Count} world(s) takes about {minutes} minutes, longer than a direct call may: run it " +
                                    "as a job step (start_job with one refresh_market_prices step and the same arguments)" +
                                    (travels && order.Any(w => w.Id == start.Id) ? ", or read only this world with worlds: \"current\"" : "") + ". Nothing was read.");
        }

        var steps = new List<string>();
        var results = new List<object>();
        var here = start.Id;
        try
        {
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
                        // The travel plugin may have got there after all, late; else the world is left out.
                        here = await Game.RunLoggedIn(() => MarketWorlds.Current().Id).ConfigureAwait(false);
                        if (here != world.Id)
                        {
                            results.Add(new { world = world.Name, dataCenter = world.DataCenter, error = $"Could not get there: {e.Message}" });
                            steps.Add($"Could not get to {world.Name}: {e.Message}");
                            continue;
                        }
                        steps.Add($"Travelled to {world.Name} (late: {e.Message}).");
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
        }
        finally
        {
            // However it ends (a job cancelled or paused mid-read too): no board left open.
            await Game.Run(MarketBoardSession.Close).ConfigureAwait(false);
        }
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

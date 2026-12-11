using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Network.Structures;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The market board through retainers: prices (Universalis), sale notices, the retainer sale history, putting items up for sale and
/// repricing (undercutting) listings. Live competing listings come from the game's own "Compare prices" (Dalamud's market board
/// event, as Penny Pincher uses); the undercut rules are Penny Pincher's settings when it is installed.
/// </summary>
internal static class MarketTools
{
    private const uint AddonSaleHistory = 2382;       // "View sale history."

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
    private static readonly InventoryType[] RetainerPages =
        [InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
         InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7];

    public static IEnumerable<McpTool> Create(Configuration config, RetainerTracker tracker, SalesTracker sales, PluginCompat compat)
    {
        void RequireMarket()
        {
            if (!config.AllowMarketPurchases)
                throw new ToolException("Market actions are disabled. Enable \"Market & purchases\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "get_market_prices",
            Description = "Looks up items' market board prices on Universalis: cheapest listings, recent sales, average price, sales per day.\n" +
                          "Listings give NQ/HQ, retainer, world. Home world (default), data center or region. Crowd-sourced, so it can lag " +
                          "behind the live board. Requires 'Online lookups' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": { "type": "string" }, "description": "Item names or ids." },
                    "scope": { "type": "string", "enum": ["world", "datacenter", "region"], "description": "Default world (your home world)." },
                    "listings": { "type": "integer", "description": "Listings per item (default 5)." },
                    "sales": { "type": "integer", "description": "Recent sales per item (default 5)." }
                  },
                  "required": ["items"]
                }
                """,
            Handler = async (args, ct) =>
            {
                ItemSourceTools.RequireOnline(config);
                var (ids, scope) = await Game.RunLoggedIn(() =>
                {
                    var items = args.StringList("items").Select(i => Items.Resolve(i).RowId).ToList();
                    if (items.Count == 0) throw new ToolException("'items' is required.");
                    var s = Universalis.HomeScopes();
                    return (items, args.String("scope") switch { "datacenter" => s.DataCenter, "region" => s.Region, _ => s.World });
                }).ConfigureAwait(false);
                var data = await Universalis.Get(ids, scope, args.Int("listings", 5, 0, 50), args.Int("sales", 5, 0, 50), ct).ConfigureAwait(false);
                return ids.Select(id => data.TryGetValue(id, out var m) ? DescribeMarket(m) : new { item = Items.Name(id), untradeable = true }).ToList();
            },
        };

        yield return new McpTool
        {
            Name = "get_market_listings",
            Description = "Shows what your retainers have listed on the market board: item, quantity, price per unit, HQ.\n" +
                          "From the retainer cache, with when each retainer was last seen. compare=true adds Universalis' lowest competing " +
                          "price per item and flags listings that were undercut (needs 'Online lookups').",
            InputSchema = """
                { "type": "object", "properties": { "retainer": { "type": "string" }, "compare": { "type": "boolean", "description": "Compare with Universalis (default false)." } } }
                """,
            Handler = async (args, ct) =>
            {
                var filter = args.String("retainer");
                var (character, own) = await Game.RunLoggedIn(() => (tracker.Get(Svc.PlayerState.ContentId), OwnRetainerNames())).ConfigureAwait(false);
                if (character is null) throw new ToolException("No retainer data cached yet; open the retainer list at a summoning bell once.");
                var retainers = character.Retainers.Where(r => filter is null || Game.Matches(r.Name, filter)).ToList();
                Dictionary<uint, Universalis.ItemMarket>? market = null;
                if (args.Bool("compare", false))
                {
                    ItemSourceTools.RequireOnline(config);
                    var world = await Game.Run(() => Universalis.HomeScopes().World).ConfigureAwait(false);
                    market = await Universalis.Get(retainers.SelectMany(r => r.Market).Select(m => m.ItemId).ToList(), world, 10, 0, ct).ConfigureAwait(false);
                }
                return await Game.Run(() => (object?)retainers.Where(r => r.Market.Count > 0 || r.MarketItemCount > 0).Select(r => new
                {
                    retainer = r.Name,
                    listings = r.Market.Select(m =>
                    {
                        Universalis.Listing? lowest = null;
                        if (market?.TryGetValue(m.ItemId, out var mk) == true)
                            lowest = mk.Listings.Where(l => (!m.Hq || l.Hq) && !own.Contains(l.Retainer ?? "")).OrderBy(l => l.PricePerUnit).FirstOrDefault();
                        return new
                        {
                            item = Items.Name(m.ItemId),
                            hq = m.Hq ? true : (bool?)null,
                            quantity = m.Quantity,
                            pricePerUnit = m.Price,
                            lowestCompetitor = lowest is null ? null : new { price = lowest.PricePerUnit, retainer = lowest.Retainer, seen = lowest.Reviewed },
                            undercut = lowest is not null && m.Price is { } p ? lowest.PricePerUnit < (long)p : (bool?)null,
                        };
                    }).ToList(),
                    listingCount = r.MarketItemCount,
                    expires = r.MarketExpire == 0 ? (DateTime?)null : DateTimeOffset.FromUnixTimeSeconds(r.MarketExpire).UtcDateTime,
                    seen = r.InventoryCapturedUtc,
                }).ToList()).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "get_sales",
            Description = "Lists what your retainers sold on the market board: item, quantity, gil after fees and time.\n" +
                          "From the game's retainer sale notices seen while XIV MCP was running, including the ones shown at login.",
            InputSchema = """
                { "type": "object", "properties": { "since_hours": { "type": "integer", "description": "Only notices from the last N hours (default 168)." } } }
                """,
            Handler = (args, _) => Game.RunLoggedIn<object?>(() =>
            {
                var since = DateTime.UtcNow.AddHours(-args.Int("since_hours", 168, 1, 24 * 365));
                var notices = sales.For(Svc.PlayerState.ContentId, since);
                return new
                {
                    notices = notices.Select(n => new { when = n.Utc, item = n.Item, hq = n.Hq ? true : (bool?)null, quantity = n.Quantity, gil = n.Gil }).ToList(),
                    totalGil = notices.Sum(n => n.Gil ?? 0),
                    note = notices.Count == 0 ? "No sale notices recorded in that time (notices are only seen while the game and XIV MCP run)." : null,
                };
            }),
        };

        yield return new McpTool
        {
            Name = "get_sale_history",
            Description = "Reads a retainer's market sale history at a summoning bell: the last 20 sales, with item, price, buyer, date.\n" +
                          "Uses the summoning bell within reach if the retainer list isn't open; the retainer stays open afterwards. Requires " +
                          "'Market & purchases' in /xivmcp.",
            InputSchema = """
                { "type": "object", "properties": { "retainer": { "type": "string" } }, "required": ["retainer"] }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireMarket();
                var name = args.String("retainer") ?? throw new ToolException("'retainer' is required.");
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);
                    var retainer = await Game.Run(() => ResolveRetainer(name)).ConfigureAwait(false);
                    await RetainerUi.GoTo(RetainerTarget.Menu(retainer), compat, args.Caller, ct).ConfigureAwait(false);
                    await SelectAndWait(AddonSaleHistory, "RetainerHistory", ct).ConfigureAwait(false);
                    // The rows arrive from the server, sometimes after several seconds: read until some show up. A retainer
                    // that never sold anything keeps an empty list, so give up after a while.
                    var rows = new List<object>();
                    var until = DateTime.UtcNow.AddSeconds(5);
                    do
                    {
                        await Task.Delay(400, ct).ConfigureAwait(false);
                        rows = await Game.Run(ReadHistory).ConfigureAwait(false);
                    } while (rows.Count == 0 && DateTime.UtcNow < until);
                    await Game.Run(() => { CloseAddon("RetainerHistory"); return true; }).ConfigureAwait(false);
                    return new { retainer, sales = rows, count = rows.Count, retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false) };
                }
                finally
                {
                    InventoryActionTools.Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "sell_item",
            Description = "Lists items on the market board through a retainer, from your bags or that retainer's inventory.\n" +
                          "'items' lists several in one go, each from one stack: 'quantity' of it (default the whole stack), as 'split' " +
                          "equal listings (default 1). 'from': \"inventory\" (default: bags and crystals) or \"retainer\" (her inventory and " +
                          "crystals). At most 9,999 per listing and 20 listings per retainer, checked before anything is listed. Without " +
                          "'price' it reads the live board (\"Compare prices\") and undercuts the cheapest offer by Penny Pincher's settings " +
                          "if installed (amount, rounding, minimum, own retainers), else 1 gil below other players. Refuses under half the " +
                          "recent Universalis average unless allow_low_price; under 'min_price' nothing is listed. Uses the summoning bell " +
                          "within reach if the retainer list isn't open; the retainer stays open afterwards. An item not there, a listing " +
                          "a guard skipped, or a stop make the outcome partial; as a job step, running it again lists only what is left. " +
                          "Requires 'Market & purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainer": { "type": "string", "description": "The retainer who lists them." },
                    "from": { "type": "string", "enum": ["inventory", "retainer"], "description": "inventory (default): your bags; retainer: her inventory." },
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 20,
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": "string", "description": "Item name or id." },
                          "hq": { "type": "boolean", "description": "Sell the HQ stack (default: HQ if there is one)." },
                          "quantity": { "type": "integer", "minimum": 1, "description": "How many from the stack (default the whole stack)." },
                          "split": { "type": "integer", "minimum": 1, "maximum": 20, "description": "List them as this many equal listings (default 1)." },
                          "price": { "type": "integer", "description": "Price per unit; omit to undercut the live market. A listing totals at most 999,999,999 gil." },
                          "allow_low_price": { "type": "boolean", "description": "Allow a price under half the recent Universalis average (default false)." },
                          "min_price": { "type": "integer", "description": "Lowest price per unit to accept when undercutting: below it, nothing is listed." }
                        },
                        "required": ["item"]
                      }
                    }
                  },
                  "required": ["retainer", "items"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireMarket();
                var name = args.String("retainer") ?? throw new ToolException("'retainer' is required.");
                var fromRetainer = args.String("from")?.ToLowerInvariant() switch
                {
                    null or "inventory" => false,
                    "retainer" => true,
                    _ => throw new ToolException("'from' must be inventory or retainer."),
                };
                RefuseOldShape(args, "item", "hq", "quantity", "price", "allow_low_price", "min_price");
                var asked = Entries(args, required: true).Select(o => new ToolArgs(o)).ToList();
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                var steps = new List<string>();
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);
                    var (retainer, listed, items) = await Game.Run(() =>
                    {
                        var r = ResolveRetainer(name);
                        var resolved = asked.Select(a =>
                        {
                            var item = Items.Resolve(a.String("item") ?? throw new ToolException("Each entry of 'items' needs 'item'."));
                            if (item.IsUntradable) throw new ToolException($"{item.Name.ExtractText()} can't be sold on the market board.");
                            return (Id: item.RowId, Name: item.Name.ExtractText(), Args: a);
                        }).ToList();
                        return (r, RetainerListingCount(r), resolved);
                    }).ConfigureAwait(false);

                    await RetainerUi.GoTo(RetainerTarget.Menu(retainer), compat, args.Caller, ct).ConfigureAwait(false);
                    steps.Add($"Opened {retainer}.");
                    // A job step run again lists only the entries an earlier run didn't finish: their stack went to the market.
                    const string SellTool = "sell_item";
                    var entries = args.Node("items");
                    var done = XivMcp.Jobs.ListMemory.DoneBefore(JobManager.Instance?.StepMemory(SellTool), entries).ToHashSet();
                    var left = new List<LeftOut>();
                    // Each entry's stack and listings, all checked before anything is listed. The retainer's inventory is loaded once she is called.
                    // An item that isn't there is left out, the rest is listed.
                    var plans = await Game.Run(() => items.Select((i, index) => (i, index)).Where(x => !done.Contains(x.index)).Select(x =>
                    {
                        var (i, index) = x;
                        var hq = i.Args.Node("hq") is null ? (bool?)null : i.Args.Bool("hq", false);
                        if (FindStack(i.Id, hq, fromRetainer) is not { } stack)
                        {
                            left.Add(new LeftOut(i.Name, $"no {i.Name}{(hq == true ? " (HQ)" : "")} in {(fromRetainer ? $"{retainer}'s inventory" : "your bags")}", LeftOutCodes.NotFound));
                            return default;
                        }
                        var quantity = Math.Clamp(i.Args.Int("quantity", stack.Quantity, 1, 9999), 1, stack.Quantity);
                        var split = i.Args.Int("split", 1, 1, 9999);
                        if (ListingSplit.Problem(quantity, split) is { } bad) throw new ToolException($"{i.Name}: {bad}");
                        var sizes = ListingSplit.Sizes(quantity, split);
                        var price = i.Args.Node("price") is null ? (int?)null : i.Args.Int("price", 0, 1, 999_999_999);
                        if (price is { } p && ListingPrice.Problem(p, sizes[0]) is { } tooHigh) throw new ToolException($"{i.Name}: {tooHigh}");
                        return (Item: i, Stack: stack, Sizes: sizes, Price: price, Index: index);
                    }).Where(p => p.Stack is not null).ToList()).ConfigureAwait(false);
                    if (plans.Count == 0 && left.Count > 0) throw new ToolException(ToolOutcome.List(left) + ".") { Cause = FailureCause.Precondition };
                    if (ListingSplit.Room(retainer, listed, plans.Sum(p => p.Sizes.Count)) is { } full) throw new ToolException(full);

                    var results = new List<object>();
                    var listedCount = 0;
                    string? failed = null;
                    var toList = plans.Sum(p => p.Sizes.Count);
                    foreach (var plan in plans)
                    {
                        XivMcp.Jobs.CallStatus.Set($"Listing {plan.Item.Name}", listedCount, toList > 1 ? toList : null, toList > 1 ? "listings" : null, XivMcp.Jobs.Activities.Shop);
                        var listings = new List<object>();
                        try
                        {
                            foreach (var size in plan.Sizes)
                            {
                                ct.ThrowIfCancellationRequested();
                                // The stack again: what was listed left its slot, the rest stays.
                                var stack = await Game.Run(() => FindStack(plan.Item.Id, plan.Stack.Hq, fromRetainer)).ConfigureAwait(false)
                                            ?? throw new ToolException($"No {plan.Item.Name} left to list.");
                                var quantity = Math.Min(size, stack.Quantity);
                                await RetainerUi.GoTo(RetainerTarget.SellList(retainer, fromRetainer ? SellListKind.Retainer : SellListKind.Bags), compat, args.Caller, ct).ConfigureAwait(false);
                                await Game.Run(() => { unsafe { OpenRetainerSell(stack.Container, (ushort)stack.Slot); } return true; }).ConfigureAwait(false);
                                await WaitFor("RetainerSell", ct).ConfigureAwait(false);
                                steps.Add($"Selling {quantity}x {plan.Item.Name}{(stack.Hq ? " (HQ)" : "")} from {(fromRetainer ? "the retainer" : "your bags")}.");
                                var outcome = await PriceAndConfirm(plan.Item.Id, stack.Hq, quantity, plan.Price, currentPrice: null, plan.Item.Args.Bool("allow_low_price", false),
                                                                    maxDropPercent: null, MinPrice(plan.Item.Args), dryRun: false, config, steps, ct).ConfigureAwait(false);
                                listings.Add(new { quantity, outcome });
                                await Game.Run(() => { CloseAddon("RetainerSell"); CloseAddon("ItemSearchResult"); return true; }).ConfigureAwait(false);
                                // A price that was refused is refused for the rest too.
                                if (Action(outcome) != "listed")
                                {
                                    left.Add(new LeftOut(plan.Item.Name, outcome.GetType().GetProperty("reason")?.GetValue(outcome) as string ?? "not listed", LeftOutCodes.Refused));
                                    break;
                                }
                                listedCount++;
                                // The server takes the listing out of the stack before the next one comes from it.
                                if (!await GameWindows.WaitFor(() => SlotHolds(stack, plan.Item.Id) <= stack.Quantity - quantity, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                                    throw new ToolException($"The game did not take {quantity} {plan.Item.Name} out of the stack after listing them.");
                                await Task.Delay(400, ct).ConfigureAwait(false);
                            }
                        }
                        catch (ToolException e) { failed = $"{plan.Item.Name}: {e.Message}"; left.Add(new LeftOut(plan.Item.Name, e.Message, LeftOutCodes.Failed)); }
                        results.Add(new { item = plan.Item.Name, hq = plan.Stack.Hq ? true : (bool?)null, listings });
                        if (failed is null && !left.Any(l => l.What == plan.Item.Name))
                        {
                            done.Add(plan.Index);
                            JobManager.Instance?.SetStepMemory(SellTool, XivMcp.Jobs.ListMemory.For(entries, done));
                        }
                        // Whatever stopped this one (a window, the retainer) would stop the rest too.
                        if (failed is not null)
                        {
                            left.AddRange(plans.SkipWhile(p => p.Index != plan.Index).Skip(1)
                                .Select(p => new LeftOut(p.Item.Name, "not tried: listing stopped at an earlier item", LeftOutCodes.NotTried)));
                            break;
                        }
                    }
                    var data = new { retainer, listed = listedCount, results, steps, retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false) };
                    if (failed is not null && listedCount == 0)
                        throw new ToolException($"Nothing was listed: {failed}") { Details = data };
                    return ToolOutcome.Of(data, left, () => $"Listed {listedCount} listing(s); not listed: {ToolOutcome.List(left)}.");
                }
                finally
                {
                    // However the sale ended: no price window is left in front of the retainer's market list.
                    try { await Game.Run(() => { CloseAddon("RetainerSell"); CloseAddon("ItemSearchResult"); return true; }).ConfigureAwait(false); }
                    finally { InventoryActionTools.Gate.Release(); }
                }
            },
        };

        yield return new McpTool
        {
            Name = "reprice_listings",
            Description = "Undercuts your retainers' market board listings where someone sells cheaper, checking the live board.\n" +
                          "Per listing it opens \"Adjust price\" and \"Compare prices\" and sets your price just below the cheapest offer " +
                          "(Penny Pincher's settings if installed, else 1 gil below other players); listings already cheapest stay. A cut over " +
                          "max_drop_percent (default 30) is skipped and reported, so one dumped listing can't crash your price. 'items' limits " +
                          "it to those listings, each undercut or, with 'price', set to that exact price (no checks), so one call sets many; " +
                          "entries that match no listing, and listings it can't open, make the outcome partial. Each retainer is opened once. dry_run=true only reports. Uses the " +
                          "summoning bell within reach if the retainer list isn't open; the last retainer stays open. Requires 'Market & " +
                          "purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainer": { "type": "string", "description": "Only this retainer (default: every retainer with listings)." },
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 40,
                      "description": "Only these listings (default: all).",
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": "string", "description": "Item name or id." },
                          "price": { "type": "integer", "description": "Set this exact price per unit; omit to undercut." },
                          "retainer": { "type": "string", "description": "Only this retainer's listings of it." },
                          "hq": { "type": "boolean", "description": "Only the HQ (true) or NQ (false) listings." }
                        },
                        "required": ["item"]
                      }
                    },
                    "max_drop_percent": { "type": "integer", "description": "Skip cuts larger than this (default 30)." },
                    "dry_run": { "type": "boolean", "description": "Only report what would change (default false)." },
                    "min_price": { "type": "integer", "description": "Never undercut below this price per unit: such cuts are skipped and reported." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireMarket();
                RefuseOldShape(args, "item", "mode", "price");
                var asked = Entries(args, required: false).Select(o => new ToolArgs(o))
                    .Select(a => (Item: a.String("item") ?? throw new ToolException("Each entry of 'items' needs 'item'."),
                                  Price: a.Node("price") is null ? (int?)null : a.Int("price", 0, 1, 999_999_999),
                                  Retainer: a.String("retainer"),
                                  Hq: a.Node("hq") is null ? (bool?)null : a.Bool("hq", false)))
                    .ToList();
                var dryRun = args.Bool("dry_run", false);
                var maxDrop = args.Int("max_drop_percent", 30, 1, 99);
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                var results = new List<object>();
                var steps = new List<string>();
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);
                    var (retainers, entries) = await Game.Run(() =>
                    {
                        var only = args.String("retainer") is { } r ? ResolveRetainer(r) : null;
                        var list = asked.Select(a =>
                        {
                            var item = Items.Resolve(a.Item);
                            return new RepriceEntry(item.RowId, item.Name.ExtractText(), a.Price, a.Retainer is { } ar ? ResolveRetainer(ar) : null, a.Hq);
                        }).ToList();
                        return (RetainersWithListings().Where(n => only is null || n == only).ToList(), list);
                    }).ConfigureAwait(false);
                    if (Repricing.Problem(entries) is { } problem) throw new ToolException(problem);
                    var targets = Repricing.Retainers(retainers, entries);
                    if (targets.Count == 0) throw new ToolException("No retainer with market listings (or the named retainers have none).");

                    var used = new HashSet<RepriceEntry>();
                    var notAdjusted = new List<LeftOut>();
                    var retainerNumber = 0;
                    foreach (var retainer in targets)
                    {
                        ct.ThrowIfCancellationRequested();
                        XivMcp.Jobs.CallStatus.Set($"Repricing {retainer}'s listings", retainerNumber++, targets.Count > 1 ? targets.Count : null, targets.Count > 1 ? "retainers" : null, XivMcp.Jobs.Activities.Shop);
                        await RetainerUi.GoTo(RetainerTarget.SellList(retainer, SellListKind.Bags), compat, args.Caller, ct).ConfigureAwait(false);
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        var listings = await Game.Run(ReadListings).ConfigureAwait(false);
                        foreach (var listing in listings)
                        {
                            ct.ThrowIfCancellationRequested();
                            var entry = entries.Count == 0 ? null : Repricing.Match(entries, listing.ItemId, listing.Hq, retainer);
                            if (entries.Count > 0 && entry is null) continue;
                            if (entry is not null) used.Add(entry);
                            var itemName = Items.Name(listing.ItemId);
                            if (!await OpenAdjust(listing.Slot, ct).ConfigureAwait(false))
                            {
                                results.Add(new { retainer, item = itemName, skipped = "Could not open \"Adjust price\" for this listing." });
                                notAdjusted.Add(new LeftOut($"{itemName} ({retainer})", "could not open \"Adjust price\" for this listing", LeftOutCodes.Failed));
                                continue;
                            }
                            var set = entry?.Price;
                            var outcome = await PriceAndConfirm(listing.ItemId, listing.Hq, null, set, listing.Price, allowLow: set is not null,
                                                                maxDropPercent: set is null ? maxDrop : null, set is null ? MinPrice(args) : null, dryRun, config, steps, ct).ConfigureAwait(false);
                            results.Add(new { retainer, item = itemName, hq = listing.Hq ? true : (bool?)null, quantity = listing.Quantity, outcome });
                            await Game.Run(() => { CloseAddon("RetainerSell"); return true; }).ConfigureAwait(false);
                            await Task.Delay(400, ct).ConfigureAwait(false);
                        }
                    }
                    var notListed = entries.Where(e => !used.Contains(e))
                                           .Select(e => e.Name + (e.Retainer is null ? "" : $" ({e.Retainer})") + (e.Hq is { } q ? q ? " HQ" : " NQ" : "")).ToList();
                    var data = new
                    {
                        dryRun, rules = await Game.Run(() => Rules().Describe).ConfigureAwait(false), results,
                        notListed = notListed.Count > 0 ? notListed : null,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                    // A listing it couldn't open, and an item asked for by name that no retainer lists, fall short; a guard (max_drop_percent,
                    // min_price) skipping a cut does what was asked.
                    var left = notAdjusted.Concat(notListed.Select(n => new LeftOut(n, "no retainer lists it", LeftOutCodes.NotFound))).ToList();
                    return ToolOutcome.Of(data, left, () => $"Repriced; not repriced: {ToolOutcome.List(left)}.");
                }
                finally
                {
                    try { await Game.Run(() => { CloseAddon("RetainerSell"); return true; }).ConfigureAwait(false); }
                    finally { InventoryActionTools.Gate.Release(); }
                }
            },
        };

        yield return RetrieveListingTool(RequireMarket, compat);
    }

    private const uint ReturnToInventoryText = 976, ReturnToRetainerText = 958;

    private static McpTool RetrieveListingTool(System.Action RequireMarket, PluginCompat compat) => new()
    {
        Name = "retrieve_listing",
        Description = "Takes an item's market board listings back from a retainer, into your bags or the retainer's inventory.\n" +
                      "As the listing's \"Return Items to Inventory\" (or \"Return to Retainer\") does; crystals go to your crystals. " +
                      "Listings go one at a time, smallest first, while they fit (a crystal slot holds at most 9,999), up to 'max_quantity' " +
                      "in total; one that doesn't fit makes the outcome partial. Uses the summoning bell within reach if the retainer list " +
                      "isn't open; the retainer stays open afterwards. Requires 'Market & purchases' in /xivmcp.",
        InputSchema = """
            {
              "type": "object",
              "properties": {
                "retainer": { "type": "string" },
                "item": { "type": "string", "description": "Item name or id." },
                "to": { "type": "string", "enum": ["inventory", "retainer"], "description": "Default inventory." },
                "max_quantity": { "type": "integer", "minimum": 1, "description": "Take back at most this many in total (default: all that fit)." }
              },
              "required": ["retainer", "item"]
            }
            """,
        ReadOnly = false,
        Handler = async (args, ct) =>
        {
            RequireMarket();
            var name = args.String("retainer") ?? throw new ToolException("'retainer' is required.");
            var toRetainer = args.String("to") == "retainer";
            var maxTotal = args.Node("max_quantity") is null ? int.MaxValue : args.Int("max_quantity", 1, 1, 999_999);
            await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
            var taken = new List<object>();
            var skipped = new List<string>();
            try
            {
                await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);
                var plan = await Game.Run(() =>
                {
                    var item = Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."));
                    var retainer = ResolveRetainer(name);
                    return (Item: item.RowId, ItemName: item.Name.ExtractText(), Retainer: retainer);
                }).ConfigureAwait(false);

                await RetainerUi.GoTo(RetainerTarget.SellList(plan.Retainer, SellListKind.Bags), compat, args.Caller, ct).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
                var total = 0;
                var noRoom = new List<LeftOut>();
                var listings = (await Game.Run(ReadListings).ConfigureAwait(false)).Where(l => l.ItemId == plan.Item).OrderBy(l => l.Quantity).ToList();
                if (listings.Count == 0) throw new ToolException($"{plan.Retainer} has no {plan.ItemName} listed.");
                foreach (var listing in listings)
                {
                    ct.ThrowIfCancellationRequested();
                    if (total + listing.Quantity > maxTotal) { skipped.Add($"{listing.Quantity:N0} (over max_quantity)"); continue; }
                    var room = await Game.Run(() => CrystalRoom(plan.Item, toRetainer)).ConfigureAwait(false);
                    if (room is { } r && listing.Quantity > r)
                    {
                        skipped.Add($"{listing.Quantity:N0} (only {r:N0} fit)");
                        noRoom.Add(new LeftOut($"{listing.Quantity:N0} {plan.ItemName}", $"only {r:N0} fit", LeftOutCodes.NoRoom, listing.Quantity));
                        continue;
                    }
                    await Game.Run(() => OpenListingMenu(listing.Slot)).ConfigureAwait(false);
                    if (!await GameWindows.WaitFor(() => GameWindows.Ready("ContextMenu"), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
                        throw new ToolException("The listing's context menu did not open.");
                    await Game.Run(() => PickMenuEntry(GameWindows.Texts(toRetainer ? ReturnToRetainerText : ReturnToInventoryText))).ConfigureAwait(false);
                    var slot = listing.Slot;
                    if (!await GameWindows.WaitFor(() => ListingGone(slot, listing.ItemId), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                        throw new ToolException($"The game did not take back the listing of {listing.Quantity:N0} {plan.ItemName}.");
                    total += listing.Quantity;
                    taken.Add(new { quantity = listing.Quantity, price = listing.Price });
                    await Task.Delay(Random.Shared.Next(500, 800), ct).ConfigureAwait(false);
                }
                // Over max_quantity is what was asked; a listing that doesn't fit is not.
                return ToolOutcome.Of(new { retainer = plan.Retainer, item = plan.ItemName, to = toRetainer ? "retainer" : "inventory", total, taken, skipped,
                                            retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false) },
                                      noRoom, () => $"Took back {total:N0} {plan.ItemName}; left listed: {ToolOutcome.List(noRoom)}.");
            }
            finally
            {
                try { await Game.Run(() => { CloseAddon("ContextMenu"); return true; }).ConfigureAwait(false); }
                finally { InventoryActionTools.Gate.Release(); }
            }
        },
    };

    /// <summary>For crystals: how many more fit in the destination crystal slot (9,999 per slot); null for other items.</summary>
    private static unsafe int? CrystalRoom(uint itemId, bool toRetainer)
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(toRetainer ? InventoryType.RetainerCrystals : InventoryType.Crystals);
        if (container == null || !container->IsLoaded) return null;
        var isCrystal = false;
        var have = 0;
        for (var i = 0; i < container->Size; i++)
        {
            var s = container->GetInventorySlot(i);
            if (s == null || s->ItemId != itemId) continue;
            isCrystal = true;
            have += s->Quantity;
        }
        // An empty crystal slot doesn't show the item id; crystals are items 2-19.
        if (!isCrystal && itemId is >= 2 and <= 19) isCrystal = true;
        return isCrystal ? Math.Max(0, Transfers.CrystalMove.StackSize - have) : null;
    }

    /// <summary>
    /// Opens a listing's context menu like a click on its row in the market list (the list's callback 0, row, 1, as AutoRetainer
    /// uses). The list shows its rows in its own order (by item, not by slot): AtkValues[9] is the row count, and each row has 13
    /// values from index 10 on, the sixth being the market slot (recorded in game). AgentInventoryContext on the market slot opens
    /// the menu of a retainer item instead.
    /// </summary>
    private static unsafe bool OpenListingMenu(int slot)
    {
        var list = GameWindows.Addon("RetainerSellList");
        if (list == null || !list->IsVisible) throw new ToolException("The retainer's market list isn't open.");
        var rows = list->AtkValuesCount > 9 ? list->AtkValues[9].Int : 0;
        for (var row = 0; row < rows; row++)
        {
            var i = 10 + 13 * row + 5;
            if (i >= list->AtkValuesCount) break;
            if (list->AtkValues[i].Type != AtkValueType.Int || list->AtkValues[i].Int != slot) continue;
            RetainerUi.Fire(list, true, 0, row, 1);
            return true;
        }
        throw new ToolException($"Market slot {slot} isn't shown in the retainer's market list.");
    }

    private static unsafe bool PickMenuEntry(IReadOnlySet<string> texts)
    {
        var menu = GameWindows.Addon("ContextMenu");
        var count = (int)menu->AtkValues[0].UInt;
        var seen = new List<string>();
        for (var i = 0; i < count && 8 + i < menu->AtkValuesCount; i++)
        {
            var v = menu->AtkValues[8 + i];
            if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) continue;
            var text = Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue.Trim();
            seen.Add(text);
            if (texts.Contains(text)) { RetainerUi.Fire(menu, true, 0, i, 0u); return true; }
        }
        RetainerUi.Fire(menu, true, -1);
        throw new ToolException($"The listing's menu has no \"{string.Join("\" or \"", texts)}\" entry (it has: {string.Join(", ", seen)}).");
    }

    private static unsafe bool ListingGone(int slot, uint itemId)
    {
        var market = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null) return false;
        var s = market->GetInventorySlot(slot);
        return s == null || s->ItemId != itemId;
    }

    // ------------------------------------------------------------------ pricing

    private static long? MinPrice(ToolArgs args) =>
        args.Node("min_price") is null ? null : args.Int("min_price", 1, 1, 999_999_999);

    /// <summary>Undercut rules: Penny Pincher's settings when installed, else 1 gil below, own retainers excluded.</summary>
    private sealed record UndercutRules(int Delta, int Min, int Mod, int Multiple, bool UndercutSelf, bool HqOnlyForHq, string Source)
    {
        public long Apply(long lowest)
        {
            var price = lowest - lowest % Math.Max(1, Mod) - Delta;
            price -= price % Math.Max(1, Multiple);
            return Math.Max(price, Min);
        }

        public string Describe => $"{Source}: {Delta} gil below the cheapest competitor" + (Mod > 1 ? $", modulo {Mod}" : "") + (Multiple > 1 ? $", multiple of {Multiple}" : "") +
                                  $", minimum {Min}, {(UndercutSelf ? "including" : "never")} your own retainers, HQ listings compared with {(HqOnlyForHq ? "HQ only" : "all")}";
    }

    private static UndercutRules Rules()
    {
        if (PluginCompat.IsLoaded("PennyPincher"))
        {
            try
            {
                var c = PluginTools.ReadPluginJson("PennyPincher", null);
                return new UndercutRules(c["delta"]?.GetValue<int>() ?? 1, c["min"]?.GetValue<int>() ?? 1, c["mod"]?.GetValue<int>() ?? 1, c["multiple"]?.GetValue<int>() ?? 1,
                                         c["undercutSelf"]?.GetValue<bool>() ?? false, c["hq"]?.GetValue<bool>() ?? true, "Penny Pincher settings");
            }
            catch (Exception ex) { Svc.Log.Debug($"[MCP] Penny Pincher config unreadable: {ex.Message}"); }
        }
        return new UndercutRules(1, 1, 1, 1, false, true, "default");
    }

    /// <summary>
    /// With the RetainerSell window open: decide the price (given, or undercut from a live "Compare prices"), check it against the
    /// guards, set price/quantity and confirm. Returns a description of what happened.
    /// </summary>
    private static async Task<object> PriceAndConfirm(uint itemId, bool hq, int? quantity, int? price, long? currentPrice, bool allowLow, int? maxDropPercent, long? minPrice,
                                                      bool dryRun, Configuration config, List<string> steps, CancellationToken ct)
    {
        var rules = await Game.Run(Rules).ConfigureAwait(false);
        long? cheapest = null;
        string? cheapestRetainer = null;
        long newPrice;
        if (price is { } p)
        {
            if (currentPrice == p) return new { action = "kept", price = p, reason = "already at that price" };
            newPrice = p;
        }
        else
        {
            var offers = await ComparePrices(itemId, ct).ConfigureAwait(false);
            var own = await Game.Run(OwnRetainerIds).ConfigureAwait(false);
            var competitor = offers
                .Where(o => rules.UndercutSelf || !own.Contains(o.RetainerId))
                .Where(o => !(hq && rules.HqOnlyForHq) || o.IsHq)
                .OrderBy(o => o.PricePerUnit).FirstOrDefault();
            if (competitor is null)
            {
                if (currentPrice is { } keep) return new { action = "kept", price = keep, reason = "no competing listing" };
                // Nobody else sells it: the recent average sale price, when online lookups are allowed.
                var average = config.AllowOnlineData ? await RecentAverage(itemId, hq, ct).ConfigureAwait(false) : null;
                if (average is not { } avgPrice || avgPrice < 1)
                    throw new ToolException("No competing listing on the market board to undercut, and no recent sales to go by; give 'price'.");
                newPrice = (long)Math.Round(avgPrice);
                steps.Add($"Nobody else lists it; using the recent average sale price, {newPrice:N0} gil.");
            }
            else
            {
                cheapest = competitor.PricePerUnit;
                cheapestRetainer = competitor.RetainerName;
                if (currentPrice is { } cur && cur <= cheapest && !rules.UndercutSelf)
                    return new { action = "kept", price = cur, reason = $"already the cheapest (next: {cheapest:N0} by {cheapestRetainer})" };
                newPrice = rules.Apply(competitor.PricePerUnit);
            }
        }

        // Guards against dumping.
        if (price is null && minPrice is { } floor && newPrice < floor)
            return new { action = "skipped", price = currentPrice, wouldBe = newPrice, cheapest, cheapestRetainer, reason = $"below min_price {floor:N0}" };
        if (maxDropPercent is { } drop && currentPrice is { } before && newPrice < before * (100 - drop) / 100)
            return new { action = "skipped", price = before, wouldBe = newPrice, cheapest, cheapestRetainer,
                         reason = $"cut of {100 - newPrice * 100 / before}% exceeds max_drop_percent {drop}; rerun with a higher limit, or give this item a 'price' in 'items', if intended" };
        if (!allowLow && price is null && config.AllowOnlineData)
        {
            var world = await Game.Run(() => Universalis.HomeScopes().World).ConfigureAwait(false);
            try
            {
                var market = await Universalis.Get([itemId], world, 0, 10, ct).ConfigureAwait(false);
                if (market.TryGetValue(itemId, out var m) && (hq ? m.AveragePriceHq : m.AveragePriceNq) is { } avg && newPrice < avg / 2)
                    return new { action = "skipped", wouldBe = newPrice, recentAverage = avg, reason = "below half the recent average sale price; set allow_low_price or give 'price'" };
            }
            catch (ToolException ex)
            {
                // Without recent sales to compare, only a floor the caller set keeps a dumped listing from setting the price.
                if (minPrice is null)
                    return new { action = "skipped", wouldBe = newPrice, cheapest, cheapestRetainer,
                                 reason = $"{ex.Message} The price can't be checked against recent sales: give min_price, 'price' or allow_low_price." };
                steps.Add($"{ex.Message} Going by min_price instead.");
            }
        }

        if (dryRun) return new { action = "would set", from = currentPrice, to = newPrice, cheapest, cheapestRetainer };

        await Game.Run(() =>
        {
            unsafe
            {
                var sell = (AddonRetainerSell*)Svc.GameGui.GetAddonByName<AtkUnitBase>("RetainerSell", 1);
                if (sell == null) throw new ToolException("The sell window closed.");
                RetainerUi.Fire(&sell->AtkUnitBase, true, 2, (int)newPrice);
                if (quantity is { } q) RetainerUi.Fire(&sell->AtkUnitBase, true, 3, q);
            }
            return true;
        }).ConfigureAwait(false);
        await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false);
        var confirmed = await Game.Run(() =>
        {
            unsafe
            {
                var sell = (AddonRetainerSell*)Svc.GameGui.GetAddonByName<AtkUnitBase>("RetainerSell", 1);
                if (sell == null) return false;
                if (sell->AskingPrice != null && sell->AskingPrice->Value != newPrice) throw new ToolException($"The price field shows {sell->AskingPrice->Value}, not {newPrice}; nothing confirmed.");
                return VentureTools.Click(&sell->AtkUnitBase, sell->Confirm);
            }
        }).ConfigureAwait(false);
        if (!confirmed) throw new ToolException("Could not click Confirm in the sell window.");
        if (!await WaitGone("RetainerSell", ct).ConfigureAwait(false)) throw new ToolException("The sell window did not close after Confirm.");
        steps.Add($"Set {Items.Name(itemId)} to {newPrice:N0} gil.");
        return new { action = currentPrice is null ? "listed" : "repriced", from = currentPrice, to = newPrice, cheapest, cheapestRetainer };
    }

    private static async Task<double?> RecentAverage(uint itemId, bool hq, CancellationToken ct)
    {
        var world = await Game.Run(() => Universalis.HomeScopes().World).ConfigureAwait(false);
        var market = await Universalis.Get([itemId], world, 0, 10, ct).ConfigureAwait(false);
        return market.TryGetValue(itemId, out var m) ? (hq ? m.AveragePriceHq : m.AveragePriceNq) : null;
    }

    /// <summary>Clicks "Compare prices" in the open sell window and waits for the market board listings the server sends.</summary>
    private static async Task<List<IMarketBoardItemListing>> ComparePrices(uint itemId, CancellationToken ct)
    {
        // The server refuses market searches that come too fast ("Please wait and try your search again"), the board's own included.
        await MarketBoardSession.Pace(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

        var received = new TaskCompletionSource<List<IMarketBoardItemListing>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(IMarketBoardCurrentOfferings offers)
        {
            if (offers.ItemListings.Count == 0 || offers.ItemListings[0].ItemId == itemId) received.TrySetResult(offers.ItemListings.ToList());
        }
        Svc.MarketBoard.OfferingsReceived += Handler;
        using var feedback = new GameCommands.Feedback();
        try
        {
            // The sell window can take a moment before its button takes a click (it is still setting up after "Adjust price").
            var clicked = false;
            var clickUntil = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                clicked = await Game.Run(() =>
                {
                    unsafe
                    {
                        var sell = (AddonRetainerSell*)Svc.GameGui.GetAddonByName<AtkUnitBase>("RetainerSell", 1);
                        return sell != null && sell->AtkUnitBase.IsReady && VentureTools.Click(&sell->AtkUnitBase, sell->ComparePrices);
                    }
                }).ConfigureAwait(false);
                if (clicked || DateTime.UtcNow > clickUntil) break;
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            if (!clicked) throw new ToolException("Could not click \"Compare prices\".");
            MarketBoardSession.Searched();
            // Nobody selling: the server sends no offerings, the search window just shows no results. Tell that from a throttled search
            // (the game says "Please wait and try your search again").
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            DateTime? windowSince = null;
            while (DateTime.UtcNow < deadline)
            {
                if (received.Task.IsCompleted) return received.Task.Result;
                if (feedback.Messages.Any(m => m.Contains("Please wait", StringComparison.OrdinalIgnoreCase)))
                    throw new ToolException("The market board is throttling searches (\"Please wait and try your search again\"); retry shortly.");
                windowSince = await Game.Run(() => GameWindows.Ready("ItemSearchResult")).ConfigureAwait(false) ? windowSince ?? DateTime.UtcNow : null;
                if (DateTime.UtcNow - windowSince > TimeSpan.FromSeconds(3)) return [];
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            if (received.Task.IsCompleted) return received.Task.Result;
            throw new ToolException("The market board did not answer \"Compare prices\" (the server may be throttling searches; retry shortly).");
        }
        finally
        {
            Svc.MarketBoard.OfferingsReceived -= Handler;
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            await Game.Run(() => { CloseAddon("ItemSearchResult"); return true; }).ConfigureAwait(false);
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ listings and stacks

    private sealed record LiveListing(int Slot, uint ItemId, bool Hq, int Quantity, long Price);

    private static unsafe List<LiveListing> ReadListings()
    {
        var im = InventoryManager.Instance();
        var market = im->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded) throw new ToolException("The retainer's listings are not loaded.");
        var prices = im->RetainerMarketPrices;
        var list = new List<LiveListing>();
        for (var i = 0; i < market->Size; i++)
        {
            var slot = market->GetInventorySlot(i);
            if (slot == null || slot->ItemId == 0) continue;
            list.Add(new LiveListing(i, slot->ItemId, slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), slot->Quantity, i < prices.Length ? (long)prices[i] : 0));
        }
        return list;
    }

    private sealed record Stack(InventoryType Container, int Slot, int Quantity, bool Hq);

    /// <summary>Refuses the arguments the tool took before 'items' (saved job steps, an app's old copy of the tool list).</summary>
    private static void RefuseOldShape(ToolArgs args, params string[] keys)
    {
        if (keys.FirstOrDefault(k => args.Node(k) is not null) is { } old)
            throw new ToolException($"'{old}' now goes in an entry of 'items' ([{{ \"item\": ... }}]); nothing was done.");
    }

    /// <summary>The objects of 'items': refused when it is there but not a non-empty list of objects, so nothing is taken for "all".</summary>
    private static List<JsonObject> Entries(ToolArgs args, bool required)
    {
        var node = args.Node("items");
        if (node is null) return required ? throw new ToolException("'items' is required.") : [];
        if (node is not JsonArray list || list.Count == 0 || list.Any(n => n is not JsonObject))
            throw new ToolException("'items' must be a non-empty list of objects such as { \"item\": \"Wahoo\" }; nothing was done.");
        return list.Cast<JsonObject>().ToList();
    }

    /// <summary>How many of the item the stack's slot holds now (0 once it is gone). Framework thread.</summary>
    private static unsafe int SlotHolds(Stack stack, uint itemId)
    {
        var c = InventoryManager.Instance()->GetInventoryContainer(stack.Container);
        var s = c == null ? null : c->GetInventorySlot(stack.Slot);
        return s == null || s->ItemId != itemId ? 0 : (int)s->Quantity;
    }

    /// <summary>The 'action' of a <see cref="PriceAndConfirm"/> outcome ("listed", "skipped", ...).</summary>
    private static string? Action(object outcome) => outcome.GetType().GetProperty("action")?.GetValue(outcome) as string;

    /// <summary>
    /// The biggest stack of the item in the bags (and your crystals), or with <paramref name="fromRetainer"/> in the open retainer's
    /// pages (and her crystals); HQ preferred unless hq=false. Framework thread.
    /// </summary>
    private static unsafe Stack? FindStack(uint itemId, bool? hq, bool fromRetainer)
    {
        var im = InventoryManager.Instance();
        var found = new List<Stack>();
        // Crystals sell from your crystals or the retainer's, like any other stack.
        InventoryType[] types = fromRetainer ? [.. RetainerPages, InventoryType.RetainerCrystals] : [.. Bags, InventoryType.Crystals];
        foreach (var type in types)
        {
            var c = im->GetInventoryContainer(type);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s == null || s->ItemId != itemId) continue;
                found.Add(new Stack(type, i, s->Quantity, s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)));
            }
        }
        return found.Where(s => hq is null || s.Hq == hq).OrderByDescending(s => hq is null && s.Hq).ThenByDescending(s => s.Quantity).FirstOrDefault();
    }

    /// <summary>
    /// The game's "put up for sale / adjust price" for an inventory slot (AgentRetainer.OpenRetainerSell). Called through its
    /// signature: ClientStructs only has it on Dalamud's staging track, and a plugin built against that breaks on the release track.
    /// </summary>
    private static unsafe delegate* unmanaged<AgentRetainer*, InventoryType, ushort, void> openRetainerSell;

    private const string OpenRetainerSellSignature = "E8 ?? ?? ?? ?? EB ?? 48 83 BF ?? ?? ?? ?? ?? 74 ?? 8B CE";

    private static unsafe void OpenRetainerSell(InventoryType container, ushort slot)
    {
        if (openRetainerSell == null)
        {
            if (!Svc.SigScanner.TryScanText(OpenRetainerSellSignature, out var address))
                throw new ToolException("This game version's retainer sell function wasn't found; XIV MCP needs an update for it.");
            openRetainerSell = (delegate* unmanaged<AgentRetainer*, InventoryType, ushort, void>)address;
        }
        openRetainerSell(AgentRetainer.Instance(), container, slot);
    }

    /// <summary>Opens the price adjustment for a listing (slot in the retainer's market list).</summary>
    private static async Task<bool> OpenAdjust(int slot, CancellationToken ct)
    {
        await Game.Run(() => { unsafe { OpenRetainerSell(InventoryType.RetainerMarket, (ushort)slot); } return true; }).ConfigureAwait(false);
        return await WaitFor("RetainerSell", ct, throwOnTimeout: false).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ sale history

    private static unsafe List<object> ReadHistory()
    {
        var addon = Svc.GameGui.GetAddonByName<AtkUnitBase>("RetainerHistory", 1);
        if (addon == null) throw new ToolException("The sale history window is not open.");
        var rows = new List<object>();
        var listNode = addon->GetNodeById(10);
        if (listNode == null || (int)listNode->Type < 1000) return rows;
        var list = ((AtkComponentNode*)listNode)->Component;
        for (var i = 0; i < list->UldManager.NodeListCount; i++)
        {
            var rowNode = list->UldManager.NodeList[i];
            if (rowNode == null || (int)rowNode->Type < 1000 || !rowNode->IsVisible()) continue;
            var row = ((AtkComponentNode*)rowNode)->Component;
            string? Text(uint id)
            {
                var n = row->UldManager.SearchNodeById(id);
                return n == null || n->Type != NodeType.Text ? null : Dalamud.Game.Text.SeStringHandling.SeString.Parse(((AtkTextNode*)n)->NodeText).TextValue.Trim();
            }
            var date = Text(8);
            var name = Text(3);
            if (string.IsNullOrEmpty(date) || string.IsNullOrEmpty(name)) continue;
            int quantity = 1;
            uint iconId = 0;
            var icon = row->UldManager.SearchNodeById(2);
            if (icon != null && (int)icon->Type >= 1000)
            {
                iconId = ((AtkComponentIcon*)((AtkComponentNode*)icon)->Component)->IconId;
                var qtyNode = ((AtkComponentNode*)icon)->Component->UldManager.SearchNodeById(7);
                if (qtyNode != null && qtyNode->Type == NodeType.Text && qtyNode->IsVisible() &&
                    int.TryParse(((AtkTextNode*)qtyNode)->NodeText.ToString(), out var q)) quantity = q;
            }
            var hq = name.Contains('');
            var clean = name.Replace("", "").Trim();
            rows.Add(new
            {
                item = clean.EndsWith("...") ? ResolveTruncated(clean, iconId) ?? clean : clean,
                hq = hq ? true : (bool?)null,
                quantity,
                priceTotal = ParseGil(Text(6)),
                buyer = Text(7),
                when = date,
            });
        }
        return rows;
    }

    /// <summary>Long item names are cut in the history list ("Grade 4 Gemdraught of..."); find the item if the prefix is unique.</summary>
    private static string? ResolveTruncated(string shown, uint iconId)
    {
        var prefix = shown[..^3].TrimEnd();
        var icon = iconId % 1_000_000; // HQ icons are offset by 1,000,000
        var candidates = Svc.Data.GetExcelSheet<Item>().Where(i => !i.IsUntradable && i.Name.ExtractText().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (icon != 0 && candidates.Count(i => i.Icon == icon) is 1) return candidates.First(i => i.Icon == icon).Name.ExtractText();
        var matches = candidates
            .Select(i => i.Name.ExtractText()).Distinct().Take(3).ToList();
        return matches.Count == 1 ? matches[0] : matches.Count > 1 ? $"{shown} (one of: {string.Join(", ", matches)})" : null;
    }

    private static long? ParseGil(string? s) =>
        s is null ? null : long.TryParse(Regex.Replace(s, @"[^\d]", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    // ------------------------------------------------------------------ helpers

    private static unsafe string ResolveRetainer(string name)
    {
        var rm = RetainerManager.Instance();
        if (rm == null || !rm->IsReady) throw new ToolException("Retainer data is not loaded. Open the retainer list at a summoning bell.");
        string? fuzzy = null;
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r == null || r->RetainerId == 0) continue;
            if (r->NameString.Equals(name, StringComparison.OrdinalIgnoreCase)) return r->NameString;
            if (r->NameString.StartsWith(name, StringComparison.OrdinalIgnoreCase)) fuzzy ??= r->NameString;
        }
        return fuzzy ?? throw new ToolException($"No retainer named '{name}'.");
    }

    private static unsafe int RetainerListingCount(string name)
    {
        var rm = RetainerManager.Instance();
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->NameString == name) return r->MarketItemCount;
        }
        return 0;
    }

    private static unsafe List<string> RetainersWithListings()
    {
        var rm = RetainerManager.Instance();
        var list = new List<string>();
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId != 0 && r->MarketItemCount > 0) list.Add(r->NameString);
        }
        return list;
    }

    internal static unsafe HashSet<ulong> OwnRetainerIds()
    {
        var rm = RetainerManager.Instance();
        var ids = new HashSet<ulong>();
        if (rm == null) return ids;
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId != 0) ids.Add(r->RetainerId);
        }
        return ids;
    }

    private static unsafe HashSet<string> OwnRetainerNames()
    {
        var rm = RetainerManager.Instance();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rm == null) return names;
        for (var i = 0u; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId != 0) names.Add(r->NameString);
        }
        return names;
    }

    private static object DescribeMarket(Universalis.ItemMarket m) => new
    {
        item = Items.Name(m.ItemId),
        scope = m.Scope,
        lowestNq = m.Listings.Where(l => !l.Hq).OrderBy(l => l.PricePerUnit).Select(l => (long?)l.PricePerUnit).FirstOrDefault(),
        lowestHq = m.Listings.Where(l => l.Hq).OrderBy(l => l.PricePerUnit).Select(l => (long?)l.PricePerUnit).FirstOrDefault(),
        listings = m.Listings.Select(l => new { l.PricePerUnit, l.Quantity, hq = l.Hq ? true : (bool?)null, l.Retainer, l.World }).ToList(),
        recentSales = m.RecentSales.Select(s => new { s.PricePerUnit, s.Quantity, hq = s.Hq ? true : (bool?)null, s.When, s.World }).ToList(),
        averagePrice = m.AveragePrice,
        averageNq = m.AveragePriceNq,
        averageHq = m.AveragePriceHq,
        salesPerDay = m.SalesPerDay,
        totalListings = m.ListingCount,
        updated = m.LastUpload,
    };

    private static async Task SelectAndWait(uint menuRow, string window, CancellationToken ct)
    {
        await Game.Run(() =>
        {
            if (!RetainerUi.SelectMenuEntry(menuRow)) throw new ToolException($"The retainer menu has no \"{Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(menuRow).Text.ExtractText()}\" entry.");
            return true;
        }).ConfigureAwait(false);
        await WaitFor(window, ct).ConfigureAwait(false);
    }

    private static async Task<bool> WaitFor(string window, CancellationToken ct, bool throwOnTimeout = true)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            if (await Game.Run(() => RetainerUi.Ready(window)).ConfigureAwait(false)) return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return throwOnTimeout ? throw new ToolException($"The {window} window did not open.") : false;
    }

    private static async Task<bool> WaitGone(string window, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (!await Game.Run(() => RetainerUi.Ready(window)).ConfigureAwait(false)) return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static unsafe void CloseAddon(string name)
    {
        var addon = Svc.GameGui.GetAddonByName<AtkUnitBase>(name, 1);
        if (addon != null && addon->IsVisible) addon->Close(true);
    }
}

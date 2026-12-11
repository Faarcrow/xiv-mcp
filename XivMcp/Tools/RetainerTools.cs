using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Inventory;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>Reading cached retainer inventories, opening/closing retainers and moving items between them.</summary>
internal static class RetainerTools
{
    private const string Player = "player";

    /// <summary>Where items move, as the player reads it: "your bags" for the player, else the retainer's name.</summary>
    private static string Place(string where) => where.Equals(Player, StringComparison.OrdinalIgnoreCase) ? "your bags" : where;

    private static readonly GameInventoryType[] Bags =
        [GameInventoryType.Inventory1, GameInventoryType.Inventory2, GameInventoryType.Inventory3, GameInventoryType.Inventory4];

    private static readonly GameInventoryType[] RetainerPages =
        [GameInventoryType.RetainerPage1, GameInventoryType.RetainerPage2, GameInventoryType.RetainerPage3, GameInventoryType.RetainerPage4,
         GameInventoryType.RetainerPage5, GameInventoryType.RetainerPage6, GameInventoryType.RetainerPage7];

    public static IEnumerable<McpTool> Create(Configuration config, RetainerTracker tracker, PluginCompat compat)
    {
        void RequireEnabled()
        {
            if (!config.AllowItemsRetainers)
                throw new ToolException("Inventory actions are disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "get_retainer_inventories",
            Description = "Shows what your retainers hold: items, gear, crystals and market listings with prices, from the retainer cache.\n" +
                          "The game sends a retainer's inventory only while that retainer is open, so each retainer has its own snapshot " +
                          "age; each result's 'cache' block gives the age, a stale flag and how to refresh. Filter by retainer and/or item " +
                          "name.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainer": { "type": "string", "description": "Retainer name (default: all retainers)." },
                    "query": { "type": "string", "description": "Only items whose name contains this text." },
                    "include_market": { "type": "boolean", "description": "Include market board listings (default true)." },
                    "include_equipment": { "type": "boolean", "description": "Include retainer gear and crystals (default false)." },
                    "all_characters": { "type": "boolean", "description": "Include retainers of all characters seen by the plugin (default false)." }
                  }
                }
                """,
            Handler = (args, _) => Svc.Framework.RunOnFrameworkThread<object?>(() =>
            {
                var retainerFilter = args.String("retainer");
                var query = args.String("query");
                var includeMarket = args.Bool("include_market", true);
                var includeEquip = args.Bool("include_equipment", false);
                var characters = SelectCharacters(tracker, args.Bool("all_characters", false));

                return characters.Select(c => new
                {
                    character = c.Label,
                    retainerList = CacheFreshness.Describe(c.ListCapturedUtc, IsLive(c), RetainerTracker.ListRefreshHint),
                    retainers = c.Retainers
                        .Where(r => retainerFilter is null || r.Name.Equals(retainerFilter, StringComparison.OrdinalIgnoreCase) || Game.Matches(r.Name, retainerFilter))
                        .Select(r => new
                        {
                            name = r.Name,
                            gil = r.Gil,
                            itemCount = r.ItemCount,
                            cache = r.InventoryCapturedUtc is { } t
                                ? CacheFreshness.Describe(t, IsLive(c) && RetainerUi.InventoryOpenFor(r.Name), RetainerTracker.InventoryRefreshHint(r.Name))
                                : new { notCaptured = true, suggestion = "No inventory snapshot yet. To capture it: " + RetainerTracker.InventoryRefreshHint(r.Name) },
                            items = Items(r.Items, query),
                            market = includeMarket ? Items(r.Market, query) : null,
                            equipment = includeEquip ? Items(r.Equipped, query) : null,
                            crystals = includeEquip ? Items(r.Crystals, query) : null,
                        }).ToList(),
                }).ToList();
            }),
        };

        yield return new McpTool
        {
            Name = "open_retainer",
            Description = "Opens a retainer's inventory at a summoning bell, or her menu with menu_only.\n" +
                          "Uses the bell within reach if the retainer list isn't open, closes windows in front of her menu, and dismisses " +
                          "another retainer first. Clicks through the greeting and chooses \"Entrust or withdraw items\". Opening refreshes " +
                          "that retainer's cached inventory. The retainer stays open afterwards. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainer": { "type": "string", "description": "Retainer name." },
                    "menu_only": { "type": "boolean", "description": "Stop at the retainer's menu instead of opening the inventory (then use get_menu / select_menu_option)." }
                  },
                  "required": ["retainer"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var name = args.String("retainer") ?? throw new ToolException("'retainer' is required.");
                var menuOnly = args.Bool("menu_only", false);
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.GoTo(menuOnly ? RetainerTarget.Menu(name) : RetainerTarget.Inventory(name), compat, args.Caller, ct).ConfigureAwait(false);
                    await Task.Delay(1200, ct).ConfigureAwait(false); // give the tracker a poll to capture the inventory
                    return new { opened = await RetainerUi.OpenRetainer().ConfigureAwait(false) };
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "close_retainer",
            Description = "Closes the open retainer, back to the retainer list; close_list=true also leaves the summoning bell.\n" +
                          "Retainer tools leave the retainer open for the next one. Closes the windows in front of the retainer's menu, " +
                          "then \"Quit\". Leaving the bell resumes a paused retainer automation plugin. A retainer that sold items to a vendor for you (sell_to_vendor) can buy them back only until " +
                          "it is dismissed: the player is asked in game first, and if they decline, the retainer stays open. Requires " +
                          "'Items & retainers' in /xivmcp.",
            InputSchema = """
                { "type": "object", "properties": { "close_list": { "type": "boolean", "description": "Also close the retainer list / leave the bell (default false)." } } }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var name = await RetainerUi.OpenRetainer().ConfigureAwait(false);
                    var closeList = args.Bool("close_list", false);
                    if (closeList) await RetainerUi.GoTo(RetainerTarget.Away, compat, args.Caller, ct).ConfigureAwait(false);
                    else await RetainerUi.Close(compat, args.Caller, ct).ConfigureAwait(false);
                    return new { closed = name, retainerListClosed = closeList };
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "transfer_retainer_items",
            Description = "Moves whole item stacks between retainers, or between a retainer and your bags, at a summoning bell.\n" +
                          "Each transfer is { item (exact name or id), from, to, stacks?, hq? }; from/to is a retainer name or \"player\". Retainer to " +
                          "retainer goes through the bags (the game has no direct transfer), so it needs free bag slots for the stacks in " +
                          "flight. Uses the bell within reach if the retainer list isn't open; the last retainer stays open. Each move is " +
                          "confirmed by the server before the next. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "transfers": {
                      "type": "array",
                      "description": "Transfers, executed in order (max 50).",
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": ["string", "integer"], "description": "The item's exact name or id." },
                          "item_id": { "type": "integer", "description": "Instead of item: its id." },
                          "from": { "type": "string", "description": "Retainer name or \"player\"." },
                          "to": { "type": "string", "description": "Retainer name or \"player\"." },
                          "stacks": { "type": "integer", "description": "Number of stacks to move (default: all stacks of that item)." },
                          "hq": { "type": "boolean", "description": "Only HQ (true) or only NQ (false) stacks." }
                        },
                        "required": ["from", "to"]
                      }
                    }
                  },
                  "required": ["transfers"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                if (args.Node("transfers") is not JsonArray list || list.Count == 0) throw new ToolException("'transfers' must be a non-empty array.");
                if (list.Count > 50) throw new ToolException("At most 50 transfers per call.");
                var transfers = list.Select((n, i) => Transfer.Parse(n as JsonObject, i)).ToList();

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);

                    var results = new List<object>();
                    foreach (var t in transfers)
                    {
                        XivMcp.Jobs.CallStatus.Set($"Moving {XivMcp.Util.Items.Name(t.ItemId)} from {Place(t.From)} to {Place(t.To)}", results.Count, transfers.Count > 1 ? transfers.Count : null,
                                transfers.Count > 1 ? "items" : null, XivMcp.Jobs.Activities.Work);
                        var result = await RunTransfer(t, config, compat, args.Caller, ct).ConfigureAwait(false);
                        results.Add(result);
                        if (!result.Ok) break;
                    }
                    return new
                    {
                        completed = results.Cast<TransferResult>().Count(r => r.Ok), requested = transfers.Count, results,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "refresh_retainer_inventories",
            Description = "Refreshes the cached retainer inventories by opening each retainer once at a summoning bell.\n" +
                          "The game only sends a retainer's inventory when it is opened (automation plugins usually don't open it). Uses the " +
                          "bell within reach if the retainer list isn't open (stand within ~8 yalms). Only opens and closes windows, never " +
                          "moves items. Pick retainers by name, or those whose snapshot is older than older_than_hours. Retainer automation " +
                          "and dialogue-skipping plugins are paused while it runs. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainers": { "type": "array", "items": { "type": "string" }, "description": "Retainer names (default: all)." },
                    "older_than_hours": { "type": "number", "description": "Only retainers whose snapshot is older than this (or missing)." },
                    "close_bell": { "type": "boolean", "description": "Leave the bell at the end (default true); false leaves the last retainer open." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var wanted = args.StringList("retainers");
                var olderThan = args.Float("older_than_hours");
                var closeBell = args.Bool("close_bell", true);

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // At the bell: use it ourselves if needed (with AutoRetainer etc. paused first).
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);
                    await Task.Delay(1500, ct).ConfigureAwait(false); // the retainer list data arrives right after opening

                    var character = await Game.RunLoggedIn(() => tracker.Get(Svc.PlayerState.ContentId)).ConfigureAwait(false)
                                    ?? throw new ToolException("Retainer list not captured yet; try again in a moment.");
                    var now = DateTime.UtcNow;
                    var targets = character.Retainers.OrderBy(r => r.SortIndex)
                        .Where(r => wanted.Count == 0 || wanted.Any(w => r.Name.Equals(w, StringComparison.OrdinalIgnoreCase)))
                        .Where(r => olderThan is not { } h || r.InventoryCapturedUtc is not { } t || (now - t).TotalHours > h)
                        .Select(r => r.Name).ToList();
                    foreach (var w in wanted.Where(w => !character.Retainers.Any(r => r.Name.Equals(w, StringComparison.OrdinalIgnoreCase))))
                        throw new ToolException($"No retainer named '{w}'.");

                    var results = new List<RefreshResult>();
                    var declined = false;
                    foreach (var name in targets)
                    {
                        ct.ThrowIfCancellationRequested();
                        XivMcp.Jobs.CallStatus.Set($"Looking through {name}'s inventory", results.Count, targets.Count > 1 ? targets.Count : null, targets.Count > 1 ? "retainers" : null, XivMcp.Jobs.Activities.Talk);
                        var started = DateTime.UtcNow;
                        try
                        {
                            await RetainerUi.GoTo(RetainerTarget.Inventory(name), compat, args.Caller, ct).ConfigureAwait(false);
                            var captured = await WaitFor(() => tracker.Get(Svc.PlayerState.ContentId)?.Retainers
                                .FirstOrDefault(r => r.Name == name)?.InventoryCapturedUtc > started, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                            var snap = tracker.Get(Svc.PlayerState.ContentId)?.Retainers.FirstOrDefault(r => r.Name == name);
                            results.Add(new RefreshResult(name, captured, snap?.Items.Count, snap?.Market.Count, null));
                        }
                        catch (ToolException ex)
                        {
                            results.Add(new RefreshResult(name, false, null, null, ex.Message));
                            declined = RetainerUi.DismissalDeclined(ex);
                            break;
                        }
                        await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
                    }
                    // A declined dismissal stays declined: leaving the bell would only show the player the same question again.
                    string? bellLeftOpen = closeBell && declined ? "the player kept the retainer (buyback)" : null;
                    if (closeBell && !declined)
                    {
                        try { await RetainerUi.GoTo(RetainerTarget.Away, compat, args.Caller, ct).ConfigureAwait(false); }
                        catch (ToolException ex) { bellLeftOpen = ex.Message; }
                    }

                    return new
                    {
                        refreshed = results.Count(r => r.Refreshed),
                        selected = targets.Count,
                        skipped = character.Retainers.Count - targets.Count,
                        results,
                        bellClosed = closeBell && bellLeftOpen is null,
                        bellLeftOpen,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    private sealed record RefreshResult(string Retainer, bool Refreshed, int? Items, int? Market, string? Error);

    private static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Svc.Framework.RunOnFrameworkThread(condition).ConfigureAwait(false)) return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return false;
    }

    private sealed record Transfer(int Index, uint ItemId, string From, string To, int? Stacks, bool? Hq)
    {
        public static Transfer Parse(JsonObject? o, int index)
        {
            if (o is null) throw new ToolException($"Transfer #{index}: must be an object.");
            var a = new ToolArgs(o);
            var item = a.UInt("item_id")
                       ?? (o["item"]?.ToString() is { Length: > 0 } name ? XivMcp.Util.Items.ResolveAnyLanguage(name).RowId : (uint?)null)
                       ?? throw new ToolException($"Transfer #{index}: 'item' (name or id) is required.");
            var from = a.String("from") ?? throw new ToolException($"Transfer #{index}: 'from' is required.");
            var to = a.String("to") ?? throw new ToolException($"Transfer #{index}: 'to' is required.");
            if (from.Equals(to, StringComparison.OrdinalIgnoreCase)) throw new ToolException($"Transfer #{index}: from and to are the same.");
            return new Transfer(index, item, from, to, o.ContainsKey("stacks") ? a.Int("stacks", 1, 1, 175) : null, o.ContainsKey("hq") ? a.Bool("hq", false) : null);
        }
    }

    private sealed record TransferResult(int Index, bool Ok, string Item, string From, string To, int StacksMoved, int QuantityMoved, string? Error, List<InventoryActionTools.MoveResult> Moves);

    private static async Task<TransferResult> RunTransfer(Transfer t, Configuration config, PluginCompat compat, Permissions.Caller? caller, CancellationToken ct)
    {
        var itemName = InventoryTools.ItemName(t.ItemId) ?? t.ItemId.ToString();
        var moves = new List<InventoryActionTools.MoveResult>();
        TransferResult Fail(string error, int stacks = 0, int qty = 0) => new(t.Index, false, itemName, t.From, t.To, stacks, qty, error, moves);

        var fromPlayer = t.From.Equals(Player, StringComparison.OrdinalIgnoreCase);
        var toPlayer = t.To.Equals(Player, StringComparison.OrdinalIgnoreCase);


        try
        {
            // 1) Get the stacks into the player's bags (withdraw from the source retainer if needed).
            List<(GameInventoryType Container, int Slot, int Quantity)> inBags;
            if (fromPlayer)
            {
                inBags = await Svc.Framework.RunOnFrameworkThread(() => FindStacks(Bags, t.ItemId, t.Hq, t.Stacks)).ConfigureAwait(false);
                if (inBags.Count == 0) return Fail($"{itemName} is not in your bags.");
                if (toPlayer) return Fail("from and to are both the player.");
            }
            else
            {
                await RetainerUi.GoTo(RetainerTarget.Inventory(t.From), compat, caller, ct).ConfigureAwait(false);
                var stacks = await Svc.Framework.RunOnFrameworkThread(() => FindStacks(RetainerPages, t.ItemId, t.Hq, t.Stacks)).ConfigureAwait(false);
                if (stacks.Count == 0) return Fail($"{t.From} has no {itemName}.");
                var free = await Svc.Framework.RunOnFrameworkThread(() => CountEmpty(Bags)).ConfigureAwait(false);
                if (free < stacks.Count) return Fail($"Need {stacks.Count} free bag slots, you have {free}.");

                inBags = [];
                foreach (var s in stacks)
                {
                    var target = await Svc.Framework.RunOnFrameworkThread(() => FirstEmpty(Bags)).ConfigureAwait(false);
                    if (target is null) return Fail("Bags are full.", inBags.Count, inBags.Sum(b => b.Quantity));
                    var r = await InventoryActionTools.ExecuteMove(
                        new InventoryActionTools.MoveRequest(moves.Count, s.Container, s.Slot, null, null, target.Value.Container, target.Value.Slot), ct).ConfigureAwait(false);
                    moves.Add(r);
                    if (!r.Ok) return Fail($"Withdrawing failed: {r.Reason}", inBags.Count, inBags.Sum(b => b.Quantity));
                    inBags.Add((target.Value.Container, target.Value.Slot, s.Quantity));
                    await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
                }
                if (toPlayer) return new TransferResult(t.Index, true, itemName, t.From, t.To, inBags.Count, inBags.Sum(b => b.Quantity), null, moves);
            }

            // 2) Entrust the stacks to the target retainer.
            await RetainerUi.GoTo(RetainerTarget.Inventory(t.To), compat, caller, ct).ConfigureAwait(false);
            var entrusted = 0;
            var quantity = 0;
            foreach (var b in inBags)
            {
                var target = await Svc.Framework.RunOnFrameworkThread(() => FirstEmpty(RetainerPages)).ConfigureAwait(false);
                if (target is null)
                    return Fail($"{t.To}'s inventory is full; {inBags.Count - entrusted} stack(s) stayed in your bags.", entrusted, quantity);
                var r = await InventoryActionTools.ExecuteMove(
                    new InventoryActionTools.MoveRequest(moves.Count, b.Container, b.Slot, null, null, target.Value.Container, target.Value.Slot), ct).ConfigureAwait(false);
                moves.Add(r);
                if (!r.Ok) return Fail($"Entrusting failed: {r.Reason}. {inBags.Count - entrusted} stack(s) are in your bags.", entrusted, quantity);
                entrusted++;
                quantity += b.Quantity;
                await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
            }
            return new TransferResult(t.Index, true, itemName, t.From, t.To, entrusted, quantity, null, moves);
        }
        catch (ToolException ex)
        {
            return Fail(ex.Message);
        }
    }

    private static List<(GameInventoryType Container, int Slot, int Quantity)> FindStacks(GameInventoryType[] containers, uint itemId, bool? hq, int? max)
    {
        var result = new List<(GameInventoryType, int, int)>();
        foreach (var c in containers)
            foreach (var item in Svc.Inventory.GetInventoryItems(c))
            {
                if (item.IsEmpty || item.BaseItemId != itemId || (hq is { } h && item.IsHq != h)) continue;
                result.Add((c, (int)item.InventorySlot, item.Quantity));
                if (max is { } m && result.Count >= m) return result;
            }
        return result;
    }

    private static (GameInventoryType Container, int Slot)? FirstEmpty(GameInventoryType[] containers)
    {
        foreach (var c in containers)
            if (InventoryActionTools.FirstEmptySlot(Svc.Inventory.GetInventoryItems(c)) is { } slot) return (c, slot);
        return null;
    }

    private static int CountEmpty(GameInventoryType[] containers)
    {
        var n = 0;
        foreach (var c in containers)
            foreach (var item in Svc.Inventory.GetInventoryItems(c))
                if (item.IsEmpty) n++;
        return n;
    }

    private static List<CharacterRetainers> SelectCharacters(RetainerTracker tracker, bool all)
    {
        if (all) return tracker.All();
        if (!Svc.ClientState.IsLoggedIn || !Svc.PlayerState.IsLoaded)
            throw new ToolException("No character is logged in. Use all_characters=true to see saved retainer data.");
        return tracker.Get(Svc.PlayerState.ContentId) is { } c
            ? [c]
            : throw new ToolException("No retainer data recorded yet for this character. To capture it: " + RetainerTracker.ListRefreshHint +
                                      " Each retainer's inventory is captured when that retainer is opened.");
    }

    private static bool IsLive(CharacterRetainers c) =>
        Svc.ClientState.IsLoggedIn && Svc.PlayerState.ContentId == c.ContentId && (RetainerUi.RetainerListOpen || RetainerUi.InventoryOpen);

    private static List<object> Items(List<RetainerItem> items, string? query) =>
        items.Select(i => (i, name: InventoryTools.ItemName(i.ItemId)))
             .Where(x => Game.Matches(x.name, query))
             .Select(x => (object)new
             {
                 container = x.i.Container,
                 slot = x.i.Slot,
                 itemId = x.i.ItemId,
                 name = x.name,
                 quantity = x.i.Quantity,
                 hq = x.i.Hq ? true : (bool?)null,
                 price = x.i.Price,
             }).ToList();
}

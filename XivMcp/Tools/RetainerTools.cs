using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Inventory;
using Lumina.Excel.Sheets;
using XivMcp.Inventory;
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
                          "flight. As the game's Entrust to Retainer and Retrieve from Retainer do, a stack joins one of the same item where it " +
                          "fits. Uses the bell within reach if the retainer list isn't open; the last retainer stays open. Each move is " +
                          "confirmed by the server before the next. A transfer with nothing to move (the item is gone) or no room is left " +
                          "out and the rest go on; a move the game refuses stops the list. Anything left out makes the outcome partial, " +
                          "with what and why; as a job step, running it again moves only what is left. Requires 'Items & retainers' in /xivmcp.",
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
                const string TransferTool = "transfer_retainer_items";

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                    await RetainerUi.EnsureBell(compat, args.Caller, ct).ConfigureAwait(false);

                    // A job step run again (retry, resume) goes on with the transfers an earlier run didn't finish.
                    var done = XivMcp.Jobs.ListMemory.DoneBefore(JobManager.Instance?.StepMemory(TransferTool), list).ToHashSet();
                    var results = new List<TransferResult>();
                    TransferResult? stoppedAt = null;
                    foreach (var t in transfers)
                    {
                        var name = XivMcp.Util.Items.Name(t.ItemId);
                        if (done.Contains(t.Index)) { results.Add(TransferResult.DoneBefore(t, name)); continue; }
                        if (stoppedAt is not null) { results.Add(TransferResult.NotTried(t, name, stoppedAt.Index)); continue; }
                        XivMcp.Jobs.CallStatus.Set($"Moving {name} from {Place(t.From)} to {Place(t.To)}", results.Count, transfers.Count > 1 ? transfers.Count : null,
                                transfers.Count > 1 ? "items" : null, XivMcp.Jobs.Activities.Work);
                        var result = await RunTransfer(t, config, compat, args.Caller, ct).ConfigureAwait(false);
                        results.Add(result);
                        if (result.Ok)
                        {
                            done.Add(t.Index);
                            JobManager.Instance?.SetStepMemory(TransferTool, XivMcp.Jobs.ListMemory.For(list, done));
                        }
                        // Nothing to move or no room changes nothing, so the rest can go on; a move the game refused leaves the state
                        // uncertain, so the list stops there.
                        else if (result.Code == LeftOutCodes.Failed) stoppedAt = result;
                    }
                    var data = new
                    {
                        completed = results.Count(r => r.Ok), requested = transfers.Count, results,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                    var left = results.Where(r => !r.Ok)
                        .Select(r => new LeftOut($"{r.Item}, {Place(r.From)} to {Place(r.To)}", r.Error ?? "not moved", r.Code ?? LeftOutCodes.Failed)).ToList();
                    return ToolOutcome.Of(data, left, () => $"Moved {data.completed} of {data.requested}: not moved: {ToolOutcome.List(left)}.");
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
                          "and dialogue-skipping plugins are paused while it runs. A retainer not read makes the outcome partial, naming her. " +
                          "Requires 'Items & retainers' in /xivmcp.",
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
                            var captured = await GameWindows.WaitFor(() => tracker.Get(Svc.PlayerState.ContentId)?.Retainers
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

                    var data = new
                    {
                        refreshed = results.Count(r => r.Refreshed),
                        selected = targets.Count,
                        skipped = character.Retainers.Count - targets.Count,
                        results,
                        bellClosed = closeBell && bellLeftOpen is null,
                        bellLeftOpen,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                    // A retainer not read (no snapshot came, an error, or not reached after one) keeps its old snapshot.
                    var left = targets.Select(name => (name, r: results.FirstOrDefault(r => r.Retainer == name)))
                        .Where(x => x.r is not { Refreshed: true })
                        .Select(x => new LeftOut(x.name, x.r?.Error ?? (x.r is null ? "not reached: the refresh stopped at an earlier retainer" : "her inventory didn't come in 6 s"),
                                                 x.r?.Error is not null ? LeftOutCodes.Failed : x.r is null ? LeftOutCodes.NotTried : LeftOutCodes.Failed))
                        .ToList();
                    return ToolOutcome.Of(data, left, () => $"Refreshed {data.refreshed} of {data.selected} retainers; not refreshed: {ToolOutcome.List(left)}.");
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    private sealed record RefreshResult(string Retainer, bool Refreshed, int? Items, int? Market, string? Error);

    private sealed record Transfer(int Index, uint ItemId, string From, string To, int? Stacks, bool? Hq)
    {
        public static Transfer Parse(JsonObject? o, int index)
        {
            if (o is null) throw new ToolException($"Transfer #{index}: must be an object.");
            var a = new ToolArgs(o);
            var item = a.UInt("item_id")
                       ?? (o["item"]?.ToString() is { Length: > 0 } name ? XivMcp.Util.Items.Resolve(name, ItemMatch.Exact).RowId : (uint?)null)
                       ?? throw new ToolException($"Transfer #{index}: 'item' (name or id) is required.");
            var from = a.String("from") ?? throw new ToolException($"Transfer #{index}: 'from' is required.");
            var to = a.String("to") ?? throw new ToolException($"Transfer #{index}: 'to' is required.");
            if (from.Equals(to, StringComparison.OrdinalIgnoreCase)) throw new ToolException($"Transfer #{index}: from and to are the same.");
            return new Transfer(index, item, from, to, o.ContainsKey("stacks") ? a.Int("stacks", 1, 1, 175) : null, o.ContainsKey("hq") ? a.Bool("hq", false) : null);
        }
    }

    /// <summary>
    /// One transfer's outcome. <paramref name="Code"/> (<see cref="LeftOutCodes"/>) when it didn't happen: not_found and no_room change
    /// nothing in the game, so the list goes on; failed (the game refused a move) stops it. <paramref name="Earlier"/>: an earlier run of
    /// the same job step did it.
    /// </summary>
    private sealed record TransferResult(int Index, bool Ok, string Item, string From, string To, int StacksMoved, int QuantityMoved, string? Error,
                                         List<InventoryActionTools.MoveResult> Moves, string? Code = null, bool? Earlier = null)
    {
        public static TransferResult DoneBefore(Transfer t, string item) => new(t.Index, true, item, t.From, t.To, 0, 0, null, [], Earlier: true);

        public static TransferResult NotTried(Transfer t, string item, int stoppedAt) =>
            new(t.Index, false, item, t.From, t.To, 0, 0, $"not tried: the transfers stopped at #{stoppedAt}", [], LeftOutCodes.NotTried);
    }

    private static async Task<TransferResult> RunTransfer(Transfer t, Configuration config, PluginCompat compat, Permissions.Caller? caller, CancellationToken ct)
    {
        var itemName = InventoryTools.ItemName(t.ItemId) ?? t.ItemId.ToString();
        var moves = new List<InventoryActionTools.MoveResult>();
        TransferResult Fail(string error, string code, int stacks = 0, int qty = 0) => new(t.Index, false, itemName, t.From, t.To, stacks, qty, error, moves, code);

        // Asked for more stacks than there were: what was there moved, and the transfer says it fell short.
        TransferResult Moved(int stacks, int qty) => t.Stacks is { } wanted && stacks < wanted
            ? Fail($"Only {stacks} of {wanted} stacks of {itemName} were there; those moved.", LeftOutCodes.NotFound, stacks, qty)
            : new(t.Index, true, itemName, t.From, t.To, stacks, qty, null, moves);

        var fromPlayer = t.From.Equals(Player, StringComparison.OrdinalIgnoreCase);
        var toPlayer = t.To.Equals(Player, StringComparison.OrdinalIgnoreCase);


        try
        {
            // 1) Get the stacks into the player's bags (withdraw from the source retainer if needed).
            List<(GameInventoryType Container, int Slot, int Quantity)> inBags;
            if (fromPlayer)
            {
                inBags = await Svc.Framework.RunOnFrameworkThread(() => FindStacks(Bags, t.ItemId, t.Hq, t.Stacks)).ConfigureAwait(false);
                if (inBags.Count == 0) return Fail($"{itemName} is not in your bags.", LeftOutCodes.NotFound);
                if (toPlayer) return Fail("from and to are both the player.", LeftOutCodes.NotFound);
            }
            else
            {
                await RetainerUi.GoTo(RetainerTarget.Inventory(t.From), compat, caller, ct).ConfigureAwait(false);
                var stacks = await Svc.Framework.RunOnFrameworkThread(() => FindStacks(RetainerPages, t.ItemId, t.Hq, t.Stacks)).ConfigureAwait(false);
                if (stacks.Count == 0) return Fail($"{t.From} has no {itemName}.", LeftOutCodes.NotFound);
                var free = await Svc.Framework.RunOnFrameworkThread(() => CountEmpty(Bags)).ConfigureAwait(false);
                if (free < stacks.Count) return Fail($"Need {stacks.Count} free bag slots, you have {free}.", LeftOutCodes.NoRoom);

                if (toPlayer)
                {
                    var retrieved = 0;
                    var retrievedQuantity = 0;
                    foreach (var s in stacks)
                    {
                        var r = await Hand(moves.Count, s, t.ItemId, itemName, entrust: false, t.From, ct).ConfigureAwait(false);
                        moves.Add(r);
                        if (!r.Ok) return Fail($"Retrieving failed: {r.Reason}", LeftOutCodes.Failed, retrieved, retrievedQuantity);
                        retrieved++;
                        retrievedQuantity += s.Quantity;
                        await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
                    }
                    return Moved(retrieved, retrievedQuantity);
                }

                // On to another retainer: each stack to an empty bag slot of its own, as a drag puts it, so that entrusting that slot
                // takes only this transfer's items (retrieving could add them to a stack the player already had).
                inBags = [];
                foreach (var s in stacks)
                {
                    var target = await Svc.Framework.RunOnFrameworkThread(() => FirstEmpty(Bags)).ConfigureAwait(false);
                    if (target is null) return Fail("Bags are full.", LeftOutCodes.NoRoom, inBags.Count, inBags.Sum(b => b.Quantity));
                    var r = await InventoryActionTools.ExecuteMove(
                        new InventoryActionTools.MoveRequest(moves.Count, s.Container, s.Slot, null, null, target.Value.Container, target.Value.Slot), ct).ConfigureAwait(false);
                    moves.Add(r);
                    if (!r.Ok) return Fail($"Withdrawing failed: {r.Reason}", LeftOutCodes.Failed, inBags.Count, inBags.Sum(b => b.Quantity));
                    inBags.Add((target.Value.Container, target.Value.Slot, s.Quantity));
                    await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
                }
            }

            // 2) Entrust the stacks to the target retainer.
            await RetainerUi.GoTo(RetainerTarget.Inventory(t.To), compat, caller, ct).ConfigureAwait(false);
            var entrusted = 0;
            var quantity = 0;
            foreach (var b in inBags)
            {
                if (await Svc.Framework.RunOnFrameworkThread(() => FirstEmpty(RetainerPages)).ConfigureAwait(false) is null)
                    return Fail($"{t.To}'s inventory is full; {inBags.Count - entrusted} stack(s) stayed in your bags.", LeftOutCodes.NoRoom, entrusted, quantity);
                var r = await Hand(moves.Count, b, t.ItemId, itemName, entrust: true, t.To, ct).ConfigureAwait(false);
                moves.Add(r);
                if (!r.Ok) return Fail($"Entrusting failed: {r.Reason}. {inBags.Count - entrusted} stack(s) are in your bags.", LeftOutCodes.Failed, entrusted, quantity);
                entrusted++;
                quantity += b.Quantity;
                await Task.Delay(config.NextMoveDelay(), ct).ConfigureAwait(false);
            }
            return Moved(entrusted, quantity);
        }
        catch (ToolException ex)
        {
            return Fail(ex.Message, LeftOutCodes.Failed);
        }
    }

    /// <summary>
    /// Entrusts a stack in the bags to the retainer called, or retrieves one of hers into the bags, as "Entrust to Retainer" /
    /// "Retrieve from Retainer" do (<see cref="RetainerUi.Move"/>): the game picks where it goes. A refusal is reported at once with the
    /// game's reason; otherwise done once the server took the stack from its slot and the other side holds that many more of the item.
    /// </summary>
    private static async Task<InventoryActionTools.MoveResult> Hand(int index, (GameInventoryType Container, int Slot, int Quantity) stack, uint itemId,
                                                                    string itemName, bool entrust, string retainer, CancellationToken ct)
    {
        var from = $"{stack.Container}[{stack.Slot}]";
        var to = entrust ? retainer : "bags";
        InventoryActionTools.MoveResult Fail(string reason) => InventoryActionTools.MoveResult.Fail(index, reason, itemName, from, to);
        if (!await InventoryActionTools.WaitForNoPendingOperation(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            return Fail("The game is still processing an earlier inventory operation; try again in a moment.");
        var targets = entrust ? RetainerPages : Bags;
        (bool Hq, int Before, RetainerMove Result)? start;
        try
        {
            start = await Game.RunLoggedIn(() =>
            {
                InventoryActionTools.EnsureNotBusy();
                var item = Svc.Inventory.GetInventoryItems(stack.Container)[stack.Slot];
                if (item.IsEmpty || item.BaseItemId != itemId || item.Quantity != stack.Quantity) return ((bool, int, RetainerMove)?)null;
                var before = Count(targets, itemId, item.IsHq);
                var result = RetainerUi.Move((FFXIVClientStructs.FFXIV.Client.Game.InventoryType)stack.Container, stack.Slot, stack.Quantity, entrust);
                return (item.IsHq, before, result);
            }).ConfigureAwait(false);
        }
        catch (ToolException ex) { return Fail(ex.Message); }
        if (start is not { } s) return Fail($"{from} no longer holds the {stack.Quantity} {itemName} it held.");
        if (s.Result != RetainerMove.Sent)
        {
            Svc.Log.Info($"[Retainers] {(entrust ? "Entrust" : "Retrieve")} of {itemName} from {from} refused: {s.Result} ({(int)s.Result}).");
            return Fail($"The game refused it: {RetainerUi.Why(s.Result)}.");
        }

        var deadline = DateTime.UtcNow.AddSeconds(4);
        var arrived = 0;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            var (gone, now) = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                var item = Svc.Inventory.GetInventoryItems(stack.Container)[stack.Slot];
                var left = !item.IsEmpty && item.BaseItemId == itemId && item.IsHq == s.Hq ? (int)item.Quantity : 0;
                return (!InventoryActionTools.HasPendingOperation() && left == 0, Count(targets, itemId, s.Hq));
            }).ConfigureAwait(false);
            arrived = now - s.Before;
            if (gone && arrived >= stack.Quantity) return new InventoryActionTools.MoveResult(index, true, "moved", itemName, from, to, null);
        }
        Svc.Log.Info($"[Retainers] {(entrust ? "Entrust" : "Retrieve")} of {itemName} from {from} was sent but {arrived} of {stack.Quantity} arrived in 4 s.");
        return Fail(arrived > 0 ? $"Only {arrived} of {stack.Quantity} arrived within 4 seconds."
                                : "The game took the request but the server didn't move it within 4 seconds.");
    }

    /// <summary>How many of the item, HQ or not, the containers hold. Framework thread.</summary>
    private static int Count(GameInventoryType[] containers, uint itemId, bool hq) =>
        containers.SelectMany(c => Svc.Inventory.GetInventoryItems(c).ToArray())
                  .Where(i => !i.IsEmpty && i.BaseItemId == itemId && i.IsHq == hq).Sum(i => (int)i.Quantity);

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

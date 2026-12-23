using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>discard_items: throwing items away, whole stacks, after the player approved the list in game (<see cref="ItemDiscard"/>).</summary>
internal static class DiscardTools
{
    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "discard_items",
            Description = "Discards items from the bags or armoury chest for good, like their context menu's Discard.\n" +
                          "All of an item, at most 'quantity', or all but 'keep' ('hq' for only HQ or only NQ stacks). The game discards whole " +
                          "stacks: small ones go first, and a stack bigger than what should go is left alone and reported. The player approves " +
                          "the whole list in game first, every time: it can't be undone and there is no buyback. The window shows what each item " +
                          "is worth and still used for, and warns about gear a gear set uses, melded materia and glamours. Unique, untradable and " +
                          "collectable items go too; ones the game doesn't let go, worn gear, and copies in the saddlebag don't. A stack moved or " +
                          "changed after the player was asked is left alone. Returns how many of each were discarded; an item left alone, not " +
                          "there or stopped makes the outcome partial. Not in combat, crafting or gathering. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 50,
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": "string", "description": "Item name or id." },
                          "quantity": { "type": "integer", "minimum": 1, "description": "Discard at most this many (whole stacks; default all)." },
                          "keep": { "type": "integer", "minimum": 0, "description": "Keep at least this many (default 0)." },
                          "hq": { "type": "boolean", "description": "Only HQ (true) or only NQ (false) stacks." }
                        },
                        "required": ["item"]
                      }
                    }
                  },
                  "required": ["items"]
                }
                """,
            ReadOnly = false,
            Destructive = true,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                if (!config.AllowItemsRetainers)
                    throw new ToolException("Discarding is disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
                var wanted = Items.List(args.Node("items"), new(99_999, Quantity: null, PerQuality: true), ItemMatch.Exact);

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var plans = await Game.RunLoggedIn(() =>
                    {
                        InventoryActionTools.EnsureNotBusy();
                        return wanted.Select(PlanItem).ToList();
                    }).ConfigureAwait(false);
                    var left = plans.Where(p => p.Code is not null).Select(p => new LeftOut(p.Name, p.Why!, p.Code!)).ToList();
                    var results = plans.Where(p => p.Stacks.Count == 0).Select(p => (object)new { item = p.Name, itemId = p.Item.RowId, discarded = 0, note = p.Why }).ToList();
                    object? Outcome() => ToolOutcome.Of(new { discarded = results }, left, () => $"Not discarded: {ToolOutcome.List(left)}.");
                    var todo = plans.Where(p => p.Stacks.Count > 0).ToList();
                    if (todo.Count == 0) return Outcome();

                    var uses = await ItemUseData.Get(ct).ConfigureAwait(false);
                    var market = await Buyback.MarketValues(todo.Where(p => p.Marketable).Select(p => p.Item.RowId).Distinct().ToList(), config.AllowOnlineData, ct).ConfigureAwait(false);
                    var lines = await Game.Run(() =>
                    {
                        var gearsets = Gearsets.ItemIds();
                        return todo.Select(p => p.Line(market, uses, gearsets)).ToList();
                    }).ConfigureAwait(false);
                    (await Consent.Ask(Discarding.Approval(lines) with { Source = args.Caller?.Name }, ct).ConfigureAwait(false)).OrThrow("nothing was discarded");

                    var total = todo.Sum(p => p.Stacks.Count);
                    var done = 0;
                    string? stopped = null;
                    foreach (var plan in todo)
                    {
                        if (stopped is not null)
                        {
                            results.Add(new { item = plan.Name, itemId = plan.Item.RowId, discarded = 0, note = "Not started: discarding stopped at an earlier item." });
                            left.Add(new LeftOut(plan.Name, "not started: discarding stopped at an earlier item", LeftOutCodes.NotTried));
                            continue;
                        }
                        var discarded = 0;
                        var skipped = new List<string>();
                        foreach (var stack in plan.Stacks)
                        {
                            XivMcp.Jobs.CallStatus.Set($"Discarding {plan.Name}", done++, total > 1 ? total : null, total > 1 ? "stacks" : null, XivMcp.Jobs.Activities.Work);
                            try
                            {
                                if (await ItemDiscard.Discard(stack, plan.Name, ct).ConfigureAwait(false) is { } changed)
                                {
                                    skipped.Add($"A stack of {stack.Content.Quantity} was left alone: {changed}.");
                                    continue;
                                }
                                discarded += stack.Content.Quantity;
                            }
                            catch (ToolException e) { stopped = e.Message; break; }
                            await Task.Delay(Random.Shared.Next(350, 650), ct).ConfigureAwait(false);
                        }
                        Svc.Log.Information($"[MCP] Discarded {discarded}x {plan.Name}");
                        // Counted again: the player may have moved or used some while the window was open.
                        var held = await Game.Run(() => Held(plan.Item.RowId, plan.Hq, ItemDiscard.From).Sum(s => s.Content.Quantity)).ConfigureAwait(false);
                        results.Add(new { item = plan.Name, itemId = plan.Item.RowId, discarded, left = held, stopped, skipped = skipped.Count > 0 ? skipped : null });
                        if (stopped is not null) left.Add(new LeftOut(plan.Name, stopped, LeftOutCodes.Failed));
                        else if (skipped.Count > 0) left.Add(new LeftOut(plan.Name, string.Join(" ", skipped), LeftOutCodes.NotFound));
                    }
                    return Outcome();
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    /// <summary>An item asked for (<paramref name="Hq"/>: only that quality): the stacks that go, and why none go (with a code unless that was asked).</summary>
    private sealed record Plan(Lumina.Excel.Sheets.Item Item, bool? Hq, List<ItemDiscard.Stack> Stacks, string? Why, string? Code)
    {
        public string Name { get; } = Item.Name.ExtractText();

        public bool Marketable => !Item.IsUntradable && Item.ItemSearchCategory.RowId != 0;

        /// <summary>The item as the approval window shows it. Framework thread.</summary>
        public DiscardLine Line(IReadOnlyDictionary<uint, (long? Nq, long? Hq)> market, ItemUseData.Data uses, IReadOnlySet<uint> gearsets)
        {
            var count = Stacks.Sum(s => s.Content.Quantity);
            var hq = Stacks.Where(s => s.Content.Hq).Sum(s => s.Content.Quantity);
            var unit = market.GetValueOrDefault(Item.RowId);
            var value = hq > 0 && unit.Hq is null || hq < count && unit.Nq is null ? (long?)null : hq * (unit.Hq ?? 0) + (count - hq) * (unit.Nq ?? 0);
            return new DiscardLine(Name, Item.RowId, count, hq, ItemDiscard.Care(Item.RowId, Stacks, gearsets),
                                   Discarding.Worth((long)Item.PriceLow * count, value, Marketable),
                                   Discarding.Uses(ItemUseTools.Open(Item.RowId, uses).Select(u => u.Kind)));
        }
    }

    /// <summary>The item's stacks in these containers, of one quality when <paramref name="hq"/> says which. Framework thread.</summary>
    private static List<ItemDiscard.Stack> Held(uint itemId, bool? hq, IEnumerable<FFXIVClientStructs.FFXIV.Client.Game.InventoryType> containers) =>
        ItemDiscard.StacksOf(itemId, containers).Where(s => hq is null || s.Content.Hq == hq).ToList();

    /// <summary>The stacks of the item to discard. Framework thread.</summary>
    private static Plan PlanItem(ItemEntry entry)
    {
        var item = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(entry.ItemId);
        var stacks = Held(entry.ItemId, entry.Hq, ItemDiscard.From);
        var inSaddlebag = Held(entry.ItemId, entry.Hq, Containers.Saddlebag).Sum(s => s.Content.Quantity);
        var pick = Discarding.Pick(!item.IsIndisposable, stacks.Select(s => s.Content.Quantity).ToList(), inSaddlebag, entry.Quantity, entry.Args.Int("keep", 0, 0));
        return new Plan(item, entry.Hq, pick.Stacks.Select(i => stacks[i]).ToList(), pick.Why, pick.Code);
    }
}

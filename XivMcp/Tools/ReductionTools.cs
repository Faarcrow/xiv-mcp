using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// reduce_items: aetherial reduction of collectables in the bags, one copy at a time through the game's reduction agent (as WahTools
/// reduces fish: AgentPurify.ReduceItem on the copy's slot, then the copy leaves the bags; one still there after a while was refused),
/// closing the result window after each. Asked in game every time (it can't be undone), unless the job's start window listed it.
/// </summary>
internal static class ReductionTools
{
    private const string Tool = "reduce_items";
    private const string ResultWindow = "PurifyResult";

    /// <summary>How long a copy may stay in the bags after the reduction was asked before the game counts as having refused it.</summary>
    private static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(8);

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "reduce_items",
            Description = "Aetherially reduces collectables from the bags into their materials, one copy at a time, like their context menu.\n" +
                          "'items': [{ item, quantity }] (quantity: at most this many copies; default all). Only collectable copies of items " +
                          "that can be reduced; aetherial reduction must be unlocked; not mounted, out of combat, with free bag slots for the " +
                          "results. The player approves the list in game first, every time: reduction can't be undone (as a step of an " +
                          "obtain_items job whose start window listed the items, it doesn't ask again). Waits while WahTools is busy. Returns " +
                          "how many of each were reduced and what came into the bags; a copy the game refused (it stays in the bags), an item " +
                          "without a collectable copy, or a stop makes the outcome partial. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 30,
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": "string", "description": "Item name or id." },
                          "quantity": { "type": "integer", "minimum": 1, "description": "Reduce at most this many copies (default all)." }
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
                    throw new ToolException("Reduction is disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
                var asked = await Game.Run(() => (args.Array("items") ?? throw new ToolException("'items' is required.")).OfType<JsonObject>()
                    .Select(o => new ToolArgs(o))
                    .Select(a => (Items.Resolve(a.String("item") ?? throw new ToolException("Each entry needs 'item'."), ItemMatch.Exact).RowId,
                                  a.Node("quantity") is null ? (int?)null : a.Int("quantity", 1, 1)))
                    .ToList()).ConfigureAwait(false);

                // WahTools reduces fish by itself while fishing: wait until it is done rather than run into it.
                for (var until = DateTime.UtcNow.AddMinutes(5); await Game.Run(() => WahToolsBridge.Busy).ConfigureAwait(false);)
                {
                    if (DateTime.UtcNow > until) throw new ToolException("WahTools has been busy for 5 minutes; reduce once it is done.");
                    XivMcp.Jobs.CallStatus.Set("Waiting for WahTools to finish", null, null, null, XivMcp.Jobs.Activities.Wait);
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var (copies, left) = await Game.RunLoggedIn(() =>
                    {
                        if (!QuestManager.IsQuestComplete(Reduction.UnlockQuest)) throw new ToolException("This character hasn't unlocked aetherial reduction yet.");
                        if (Svc.Condition[ConditionFlag.Mounted] || Svc.Condition[ConditionFlag.InCombat])
                            throw new ToolException("Can't reduce while mounted or in combat.");
                        InventoryActionTools.EnsureNotBusy();
                        return Reduction.Pick(asked, Copies());
                    }).ConfigureAwait(false);
                    var leftOut = left.Select(l => new LeftOut(Items.Name(l.ItemId), l.Why, LeftOutCodes.NotFound)).ToList();
                    if (copies.Count == 0) return ToolOutcome.Of(new { reduced = Array.Empty<object>(), obtained = Array.Empty<object>() }, leftOut,
                                                                 () => $"Nothing reduced: {ToolOutcome.List(leftOut)}.");

                    var counts = copies.GroupBy(c => c.ItemId).Select(g => (g.Key, g.Count())).ToList();
                    if (!JobConsents.Use(args, Tool, counts))
                        await Approve(counts, args.Caller, ct).ConfigureAwait(false);

                    var before = await Game.Run(DesynthTools.BagCounts).ConfigureAwait(false);
                    var reduced = new Dictionary<uint, int>();
                    string? stopped = null;
                    using (PluginCompat.PauseYesAlready("aetherial reduction"))
                        for (var i = 0; i < copies.Count; i++)
                        {
                            var copy = copies[i];
                            XivMcp.Jobs.CallStatus.Set($"Reducing {Items.Name(copy.ItemId)}", i, copies.Count, "copies", XivMcp.Jobs.Activities.Craft);
                            if (await ReduceOne(copy, ct).ConfigureAwait(false) is { } why)
                            {
                                stopped = why;
                                leftOut.AddRange(copies.Skip(i).GroupBy(c => c.ItemId)
                                    .Select(g => new LeftOut(Items.Name(g.Key), g.First() == copy ? why : "not tried: the reduction stopped", g.First() == copy ? LeftOutCodes.Refused : LeftOutCodes.NotTried, g.Count())));
                                break;
                            }
                            reduced[copy.ItemId] = reduced.GetValueOrDefault(copy.ItemId) + 1;
                        }
                    await Game.Run(() => { CloseResult(); return true; }).ConfigureAwait(false);
                    var after = await Game.Run(DesynthTools.BagCounts).ConfigureAwait(false);
                    var obtained = after.Where(kv => kv.Value > before.GetValueOrDefault(kv.Key))
                        .Select(kv => new { item = Items.Name(kv.Key), count = kv.Value - before.GetValueOrDefault(kv.Key) }).ToList();
                    return ToolOutcome.Of(new
                    {
                        reduced = reduced.Select(r => new { item = Items.Name(r.Key), copies = r.Value }).ToList(),
                        obtained,
                        stopped,
                    }, leftOut, () => $"Reduced {reduced.Values.Sum()}; not reduced: {ToolOutcome.List(leftOut)}.");
                }
                finally
                {
                    InventoryActionTools.Gate.Release();
                }
            },
        };
    }

    /// <summary>Every collectable copy in the bags, and whether its item can be reduced. Framework thread.</summary>
    private static unsafe List<ReducibleCopy> Copies()
    {
        var im = InventoryManager.Instance();
        var sheet = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var list = new List<ReducibleCopy>();
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || !slot->IsCollectable()) continue;
                list.Add(new ReducibleCopy(slot->ItemId, (uint)bag, i, sheet.GetRowOrDefault(slot->ItemId)?.AetherialReduce > 0));
            }
        }
        return list;
    }

    /// <summary>Reduces one copy: asks the agent, waits out the animation, closes the result. Why it failed, or null.</summary>
    private static async Task<string?> ReduceOne(ReducibleCopy copy, CancellationToken ct)
    {
        var started = await Game.Run(() =>
        {
            unsafe
            {
                CloseResult();
                var slot = InventoryManager.Instance()->GetInventoryContainer((InventoryType)copy.Container)->GetInventorySlot(copy.Slot);
                if (slot == null || slot->ItemId != copy.ItemId || !slot->IsCollectable()) return "the copy is no longer where it was";
                var agent = AgentPurify.Instance();
                if (agent == null) return "aetherial reduction isn't available now (close other windows and retry)";
                agent->ReduceItem(slot);
                return null;
            }
        }).ConfigureAwait(false);
        if (started is not null) return started;
        var asked = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(300, ct).ConfigureAwait(false);
            var state = await Game.Run(() =>
            {
                unsafe
                {
                    if (Svc.Condition[ConditionFlag.Occupied39]) return "busy";
                    CloseResult();
                    var slot = InventoryManager.Instance()->GetInventoryContainer((InventoryType)copy.Container)->GetInventorySlot(copy.Slot);
                    return slot == null || slot->ItemId != copy.ItemId ? "gone" : "there";
                }
            }).ConfigureAwait(false);
            if (state == "gone")
            {
                await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false);
                return null;
            }
            if (state == "there" && DateTime.UtcNow - asked > ConfirmWait) return "the game didn't reduce it";
        }
    }

    /// <summary>Closes the reduction's result window when it shows. Framework thread.</summary>
    private static unsafe void CloseResult()
    {
        var addon = GameWindows.Addon(ResultWindow);
        if (addon != null && addon->IsVisible) addon->Close(true);
    }

    /// <summary>Asks the player in game to approve reducing the list; reduction can't be undone, so this is asked every time.</summary>
    private static async Task Approve(List<(uint Item, int Count)> counts, Caller? caller, CancellationToken ct)
    {
        var prompt = await Game.Run(() => new ApprovalPrompt
        {
            Title = counts.Count == 1
                ? PromptParagraph.Of("Aetherially reduce ", new PromptCell(Items.Name(counts[0].Item), counts[0].Item, Count: counts[0].Count), "?")
                : $"Aetherially reduce {counts.Sum(c => c.Count)} collectables?",
            Sections = counts.Count == 1 ? [] : [new PromptList(counts.Select(c => new PromptCell(Items.Name(c.Item), c.Item, Count: c.Count)).ToList())],
            Irreversible = true,
            Source = caller?.Name,
        }).ConfigureAwait(false);
        (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow("nothing was reduced");
    }
}

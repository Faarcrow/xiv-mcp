using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Inventory;
using XivMcp.Mcp;
using XivMcp.Transfers;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Free company chest: read its contents, and — when FCCH is installed — deposit/withdraw through FCCH's IPC, so its own
/// rules, logging and pacing apply instead of XIV MCP sending competing moves.
/// </summary>
internal static class FcChestTools
{
    private static readonly GameInventoryType[] ChestPages =
        [GameInventoryType.FreeCompanyPage1, GameInventoryType.FreeCompanyPage2, GameInventoryType.FreeCompanyPage3,
         GameInventoryType.FreeCompanyPage4, GameInventoryType.FreeCompanyPage5];

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "get_fc_chest",
            Description = "Shows what the free company chest holds: items per tab, crystals and gil; filter by item name.\n" +
                          "Live while the game has it loaded, otherwise the last snapshot with its age (the game only sends the chest when " +
                          "it is opened). With the chest window open, tabs the game hasn't sent yet are selected first, like looking into each.",
            InputSchema = """
                { "type": "object", "properties": { "query": { "type": "string", "description": "Only items whose name contains this text." } } }
                """,
            Handler = async (args, ct) =>
            {
                // With the chest window open, select the tabs the game hasn't sent yet, like the player looking into each.
                var unreadable = await LoadPages(Enumerable.Range(1, ChestTabs.Pages), ct).ConfigureAwait(false);
                var result = await Game.RunLoggedIn(() => Read(args.String("query"))).ConfigureAwait(false);
                return unreadable.Count == 0 ? result
                    : new { chest = result, unreadableTabs = unreadable.Select(p => $"FreeCompanyPage{p}").ToList(),
                            note = "The chest window doesn't show these tabs (the company rank gives no access to them), so their contents may be old." };
            },
        };

        // The chest as the game has it loaded, or the last snapshot. Framework thread.
        static object Read(string? query)
        {
                if (!StorageTracker.IsLoaded("fc_chest"))
                {
                    // Not loaded right now: answer from the last snapshot, with its age.
                    var group = StorageTracker.Groups["fc_chest"];
                    var stored = StorageTracker.Instance?.Get("fc_chest")
                        ?? throw new ToolException("The free company chest is not loaded and was never captured. To capture it: " + group.Hint);
                    return new
                    {
                        gil = stored.Gil,
                        tabs = stored.Items.Where(i => i.Container.StartsWith("FreeCompanyPage", StringComparison.Ordinal))
                            .Select(i => (i, name: InventoryTools.ItemName(i.ItemId))).Where(x => Game.Matches(x.name, query))
                            .GroupBy(x => x.i.Container).OrderBy(g => g.Key)
                            .Select(g => new { tab = g.Key, items = g.Select(x => new { itemId = x.i.ItemId, name = x.name, quantity = x.i.Quantity, hq = x.i.Hq ? true : (bool?)null }).ToList() })
                            .ToList(),
                        crystals = stored.Items.Where(i => i.Container == "FreeCompanyCrystals")
                            .Select(i => new { itemId = i.ItemId, name = InventoryTools.ItemName(i.ItemId), quantity = i.Quantity }).ToList(),
                        cache = CacheFreshness.Describe(stored.CapturedUtc, false, group.Hint),
                        fcch = PluginCompat.FcchLoaded ? "installed: use fc_chest_transfer to deposit or withdraw" : null,
                    };
                }
                var tabs = ChestPages.Select(page => new
                {
                    tab = page.ToString(),
                    items = Svc.Inventory.GetInventoryItems(page).ToArray().Where(i => !i.IsEmpty)
                        .Select(i => (i, name: InventoryTools.ItemName(i.BaseItemId)))
                        .Where(x => Game.Matches(x.name, query))
                        .Select(x => new { itemId = x.i.BaseItemId, name = x.name, quantity = x.i.Quantity, hq = x.i.IsHq ? true : (bool?)null })
                        .ToList(),
                }).ToList();
                var crystals = Svc.Inventory.GetInventoryItems(GameInventoryType.FreeCompanyCrystals).ToArray().Where(i => !i.IsEmpty)
                    .Select(i => new { itemId = i.BaseItemId, name = InventoryTools.ItemName(i.BaseItemId), quantity = i.Quantity }).ToList();
                unsafe
                {
                    var gil = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()->GetFreeCompanyGil();
                    return new { gil, tabs, crystals, fcch = PluginCompat.FcchLoaded ? "installed: use fc_chest_transfer to deposit or withdraw" : null };
                }
        }

        yield return new McpTool
        {
            Name = "fc_chest_transfer",
            Description = "Deposits or withdraws many items, or gil, at once in the free company chest with FCCH.\n" +
                          "action: deposit | withdraw | withdraw_missing (withdraw up to the given amounts) | stop. Give 'items' as " +
                          "{\"itemId\": quantity}, or a preset: all, duplicates (deposit only), custom (your FCCH list), workshop (withdraw " +
                          "workshop materials); or 'gil': 15k, 5m, 50% or all. FCCH opens the chest when you stand at it. Waits until FCCH " +
                          "is done; less moved than asked (or nothing, or FCCH still busy at the timeout) makes the outcome partial. Single " +
                          "items, crystals and gil need no plugin (move_items, move_gil with the chest open). Requires FCCH and its module in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "action": { "type": "string", "enum": ["deposit", "withdraw", "withdraw_missing", "stop"] },
                    "items": { "type": "object", "description": "Item id → quantity, e.g. {\"5111\": 999}." },
                    "preset": { "type": "string", "enum": ["all", "duplicates", "custom", "workshop"] },
                    "gil": { "type": "string", "description": "Gil amount: e.g. 15k, 5m, 50%, all." },
                    "timeout_seconds": { "type": "integer", "description": "How long to wait for FCCH to finish (default 180, max 900)." }
                  },
                  "required": ["action"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (!PluginCompat.FcchLoaded)
                    throw new ToolException("Free company chest transfers use FCCH, which is not installed. Without it, open the chest and move items in game.");

                var action = args.String("action")?.ToLowerInvariant() ?? throw new ToolException("'action' is required.");
                if (action == "stop")
                {
                    var stopped = await Game.Run(() => Svc.PluginInterface.GetIpcSubscriber<bool>("FCCH.Stop").InvokeFunc()).ConfigureAwait(false);
                    return new { stopped };
                }

                var items = ParseItems(args.Node("items"));
                var preset = args.String("preset")?.ToLowerInvariant();
                var gil = args.String("gil");
                var given = (items is null ? 0 : 1) + (preset is null ? 0 : 1) + (gil is null ? 0 : 1);
                if (given != 1) throw new ToolException("Give exactly one of 'items', 'preset' or 'gil'.");

                var (ipc, call) = (action, items, preset, gil) switch
                {
                    ("deposit", not null, _, _) => ("FCCH.DepositItems", Call<Dictionary<uint, int>>("FCCH.DepositItems", items)),
                    ("withdraw", not null, _, _) => ("FCCH.WithdrawItems", Call<Dictionary<uint, int>>("FCCH.WithdrawItems", items)),
                    ("withdraw_missing", not null, _, _) => ("FCCH.WithdrawMissingItems", Call<Dictionary<uint, int>>("FCCH.WithdrawMissingItems", items)),
                    ("deposit", _, "all", _) => ("FCCH.DepositAll", Call("FCCH.DepositAll")),
                    ("deposit", _, "duplicates", _) => ("FCCH.DepositDuplicates", Call("FCCH.DepositDuplicates")),
                    ("deposit", _, "custom", _) => ("FCCH.DepositCustom", Call("FCCH.DepositCustom")),
                    ("withdraw", _, "all", _) => ("FCCH.WithdrawAll", Call("FCCH.WithdrawAll")),
                    ("withdraw", _, "custom", _) => ("FCCH.WithdrawCustom", Call("FCCH.WithdrawCustom")),
                    ("withdraw", _, "workshop", _) => ("FCCH.WithdrawWorkshop", Call("FCCH.WithdrawWorkshop")),
                    ("deposit", _, _, not null) => ("FCCH.DepositGil", Call<string>("FCCH.DepositGil", gil)),
                    ("withdraw", _, _, not null) => ("FCCH.WithdrawGil", Call<string>("FCCH.WithdrawGil", gil)),
                    _ => throw new ToolException($"'{action}' can't be combined with that ({(preset ?? (gil is not null ? "gil" : "items"))})."),
                };

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var before = await Game.RunLoggedIn(() => Measure(items)).ConfigureAwait(false);
                    var accepted = await Game.RunLoggedIn(() =>
                    {
                        if (PluginCompat.FcchBusy) throw new ToolException("FCCH is already busy with another chest operation.");
                        return call();
                    }).ConfigureAwait(false);
                    if (!accepted)
                        throw new ToolException("FCCH refused the command (e.g. not at the company chest, invalid amount, or no access to that chest tab); nothing moved. Its chat message has details.")
                        { Cause = FailureCause.GameRefused };

                    // Wait until FCCH has finished its queued moves.
                    var started = DateTime.UtcNow;
                    var timeout = TimeSpan.FromSeconds(args.Int("timeout_seconds", 180, 10, 900));
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    var finished = false;
                    while (DateTime.UtcNow - started < timeout)
                    {
                        if (!await Game.Run(() => PluginCompat.FcchBusy).ConfigureAwait(false)) { finished = true; break; }
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                    // FCCH accepting a command doesn't mean anything moved (its own rules may skip items), so measure the effect.
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    var after = await Game.RunLoggedIn(() => Measure(items)).ConfigureAwait(false);
                    var itemChanges = after.Items.Where(kv => kv.Value != before.Items.GetValueOrDefault(kv.Key))
                        .Select(kv => new { itemId = kv.Key, name = InventoryTools.ItemName(kv.Key), inBagsBefore = before.Items.GetValueOrDefault(kv.Key), inBagsAfter = kv.Value })
                        .ToList();
                    var bagDelta = after.BagTotal - before.BagTotal;
                    var gilDelta = (long)after.PlayerGil - before.PlayerGil;
                    var nothingMoved = items is not null ? itemChanges.Count == 0 : gil is not null ? gilDelta == 0 : bagDelta == 0;

                    var data = new
                    {
                        accepted = true,
                        via = ipc,
                        finished,
                        seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
                        moved = nothingMoved ? "nothing" : null,
                        items = itemChanges.Count > 0 ? itemChanges : null,
                        itemsInBagsChange = items is null && gil is null ? bagDelta : (long?)null,
                        gilChange = gil is not null ? gilDelta : (long?)null,
                        note = !finished ? "FCCH is still working; check again later or use action=stop."
                             : nothingMoved ? NothingMovedReason(action) : null,
                    };
                    var left = new List<LeftOut>();
                    if (!finished) left.Add(new LeftOut("the transfer", $"FCCH was still working after {timeout.TotalSeconds:0} s", LeftOutCodes.NotTried));
                    if (items is not null)
                        foreach (var (id, wanted) in items)
                        {
                            int had = (int)before.Items.GetValueOrDefault(id), now = (int)after.Items.GetValueOrDefault(id);
                            var got = action switch { "deposit" => had - now, "withdraw" => now - had, _ => now };
                            if (got < wanted)
                                left.Add(new LeftOut(InventoryTools.ItemName(id) ?? id.ToString(),
                                                     action == "withdraw_missing" ? $"{now} in the bags of the {wanted} wanted" : $"{Math.Max(0, got)} of {wanted} moved",
                                                     LeftOutCodes.NotFound, wanted - Math.Max(0, got)));
                        }
                    else if (nothingMoved && finished) left.Add(new LeftOut(preset ?? "gil", NothingMovedReason(action), LeftOutCodes.NotFound));
                    return ToolOutcome.Of(data, left, () => $"The chest {action} fell short: {ToolOutcome.List(left)}.");
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    /// <summary>
    /// Selects the chest window's item tabs, like clicking them, and waits until the game sent their items: it only sends a tab when
    /// it is selected, and keeps an older copy (marked loaded) until then, so every tab asked for is selected. Does nothing when the
    /// chest window is closed. Returns the pages that could not be selected (tabs the window doesn't show, for the company rank).
    /// </summary>
    public static async Task<List<int>> LoadPages(IEnumerable<int> pages, CancellationToken ct)
    {
        var failed = new List<int>();
        if (!await Game.Run(() => GameWindows.Ready("FreeCompanyChest")).ConfigureAwait(false)) return failed;
        foreach (var page in pages)
        {
            // While a tab loads, the window disables the other tabs: wait for them, then click, then wait until it has loaded.
            await GameWindows.WaitFor(TabsIdle, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (!await Game.Run(() => SelectTab(page)).ConfigureAwait(false)) { failed.Add(page); continue; }
            await Task.Delay(300, ct).ConfigureAwait(false);
            await GameWindows.WaitFor(TabsIdle, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        return failed;
    }

    /// <summary>The chest window's item tab buttons, by page; null where the window doesn't show that tab. Framework thread.</summary>
    private static unsafe FFXIVClientStructs.FFXIV.Component.GUI.AtkComponentButton* TabButton(int page)
    {
        var addon = GameWindows.Addon("FreeCompanyChest");
        if (addon == null) return null;
        var node = addon->GetNodeById(ChestTabs.TabNode(page));
        if (node == null || (int)node->Type < 1000 || !node->IsVisible()) return null;
        var component = ((FFXIVClientStructs.FFXIV.Component.GUI.AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != FFXIVClientStructs.FFXIV.Component.GUI.ComponentType.RadioButton) return null;
        return (FFXIVClientStructs.FFXIV.Component.GUI.AtkComponentButton*)component;
    }

    /// <summary>True when no tab is loading: every shown item tab can be clicked. Framework thread.</summary>
    private static unsafe bool TabsIdle()
    {
        for (var page = 1; page <= ChestTabs.Pages; page++)
            if (TabButton(page) is var b && b != null && !b->IsEnabled) return false;
        return true;
    }

    private static unsafe bool SelectTab(int page) => VentureTools.Click(GameWindows.Addon("FreeCompanyChest"), TabButton(page));

    private sealed record Measurement(Dictionary<uint, long> Items, long BagTotal, uint PlayerGil);

    private static readonly GameInventoryType[] Bags =
        [GameInventoryType.Inventory1, GameInventoryType.Inventory2, GameInventoryType.Inventory3, GameInventoryType.Inventory4];

    /// <summary>Counts in the player's bags (given items, or everything), plus gil. Call on the framework thread.</summary>
    private static unsafe Measurement Measure(Dictionary<uint, int>? items)
    {
        var counts = new Dictionary<uint, long>();
        long total = 0;
        foreach (var bag in Bags)
            foreach (var item in Svc.Inventory.GetInventoryItems(bag))
            {
                if (item.IsEmpty) continue;
                total += item.Quantity;
                if (items is not null && items.ContainsKey(item.BaseItemId))
                    counts[item.BaseItemId] = counts.GetValueOrDefault(item.BaseItemId) + item.Quantity;
            }
        if (items is not null)
            foreach (var id in items.Keys) counts.TryAdd(id, 0);
        return new Measurement(counts, total, FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()->GetGil());
    }

    /// <summary>Why FCCH may have accepted a command without moving anything — including its own settings that commonly cause it.</summary>
    private static string NothingMovedReason(string action)
    {
        var reasons = new List<string>();
        if (action.StartsWith("withdraw", StringComparison.Ordinal) && FcchSetting("LeaveOneItemPerStack") == true)
            reasons.Add("FCCH's \"Leave one item per stack\" setting is on, so it keeps one item in every chest stack (a stack of 1 can't be withdrawn)");
        reasons.Add("the item may not be in the chest / your bags in that quality");
        reasons.Add("you may lack access to that chest tab, or your bags / the chest are full");
        return "FCCH accepted the command but nothing moved. Possible reasons: " + string.Join("; ", reasons) +
               ". Without FCCH's rules, move_items can move single stacks between FreeCompanyPage1-5 and your bags while the chest is open.";
    }

    /// <summary>Reads a boolean from FCCH's own settings file (to explain its behaviour; never changed).</summary>
    private static bool? FcchSetting(string key)
    {
        try
        {
            var file = System.IO.Path.Combine(Svc.PluginInterface.ConfigFile.Directory?.FullName ?? "", "FCCH.json");
            return System.IO.File.Exists(file) && JsonNode.Parse(System.IO.File.ReadAllText(file))?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        }
        catch { return null; }
    }

    private static Func<bool> Call(string name) => () => Svc.PluginInterface.GetIpcSubscriber<bool>(name).InvokeFunc();

    private static Func<bool> Call<T>(string name, T arg) => () => Svc.PluginInterface.GetIpcSubscriber<T, bool>(name).InvokeFunc(arg);

    private static Dictionary<uint, int>? ParseItems(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonObject o || o.Count == 0) throw new ToolException("'items' must be an object like {\"5111\": 999}.");
        var result = new Dictionary<uint, int>();
        foreach (var (key, value) in o)
        {
            if (!uint.TryParse(key, out var id) || value is not JsonValue v || !v.TryGetValue<int>(out var qty) || qty <= 0)
                throw new ToolException($"Invalid entry '{key}': use item id → positive quantity.");
            result[id] = qty;
        }
        return result;
    }
}

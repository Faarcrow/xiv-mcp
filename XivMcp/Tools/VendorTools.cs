using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Selling items for gil, as a player does with a merchant's shop open (the context menu's "Sell") or with a retainer's
/// inventory open at a summoning bell ("Have Retainer Sell Items", on items in the bags and on the retainer's own), and the game's
/// own confirmation where it asks. Whole stacks only (the game sells the stack the menu was opened on).
/// </summary>
internal static class VendorTools
{
    /// <summary>
    /// The context menu's "Sell" entry (Addon rows that read "Sell"), and "Have Retainer Sell Items" (5480), which the game only
    /// shows while a retainer is open at a summoning bell.
    /// </summary>
    private static readonly uint[] SellTexts = [93, 516, 530, 3886, 9520, 17655, 5480];

    /// <summary>"Sell … for … gil?": the confirmation the game shows for some items.</summary>
    private const uint SellPrompt = 3407;

    /// <summary>"This item is unique and untradable. Are you certain you wish to sell it?"</summary>
    private const uint UntradableWarning = 399;

    private static readonly string[] InventoryAddons = ["InventoryExpansion", "InventoryLarge", "Inventory"];

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    /// <summary>
    /// The saddlebag, whose context menu offers neither Sell nor Have Retainer Sell Items (checked in game at a merchant, and at a
    /// retainer with the saddlebag window open). Only read to tell the player that what they asked for is there.
    /// </summary>
    private static readonly InventoryType[] Saddlebag =
        [InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2];

    /// <summary>A place items are sold from: its containers, and the windows the player right-clicks them in (the menu's owner).</summary>
    private sealed record Source(InventoryType[] Containers, string[] Windows);

    /// <summary>
    /// Where items are sold from, in this order, as the game's context menu allows: the bags, then the armoury chest (gear bought from
    /// a vendor often lands there). Never what is worn, nor the saddlebag (see <see cref="Saddlebag"/>).
    /// </summary>
    private static readonly Source[] Sources =
    [
        new(Bags, InventoryAddons),
        new(Items.Armoury, ["ArmouryBoard"]),
    ];

    /// <summary>The open retainer's inventory, whose items' menus offer "Have Retainer Sell Items" too (seen in game 2026-12-07).</summary>
    private static readonly Source RetainerSource = new(
        [InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
         InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7],
        ["InventoryRetainerLarge", "InventoryRetainer"]);

    public static IEnumerable<McpTool> Create(Configuration config, PluginCompat compat)
    {
        yield return new McpTool
        {
            Name = "sell_to_vendor",
            Description = "Sells items for gil to an NPC merchant or through a retainer, from your bags or a retainer's inventory.\n" +
                          "As the item's context menu does: 'Sell' while a merchant's shop is open, or 'Have Retainer Sell Items' through " +
                          "a retainer at a summoning bell, which saves walking to a merchant. 'retainer' names the one to sell through (the " +
                          "bell within reach is used; she stays open); without it, the open shop or retainer. 'from': \"inventory\" " +
                          "(default: bags, then armoury chest) or \"retainer\" (that retainer's own inventory, nothing moved to the bags; she " +
                          "keeps the gil). " +
                          "Whole stacks, smallest first: all of an item, at most 'quantity', or all but 'keep'. Vendors pay little. Items a " +
                          "vendor doesn't buy, and items a gear set uses (every copy you carry), are reported and left alone. " +
                          "The game doesn't sell from the saddlebag: copies there are reported with how to move them to the bags. " +
                          "Untradable items are sold only after the player approves them in game (one question per call). A stack moved " +
                          "or changed meanwhile is left alone and reported under 'skipped'. Sold items can be bought back from a merchant's " +
                          "buyback tab until the shop closes, or the retainer's \"Item buyback\" until it is dismissed; before XIV MCP " +
                          "closes that shop or dismisses that retainer, the player is asked in game when they are worth more than their " +
                          "market board limit (default 15,000 gil) or their value is unknown. An item left unsold (refused, not approved, " +
                          "stopped) makes the outcome partial. Requires 'Market & purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "retainer": { "type": "string", "description": "Sell through this retainer (opened at the bell within reach); default: the open shop or retainer." },
                    "from": { "type": "string", "enum": ["inventory", "retainer"], "description": "inventory (default): bags and armoury chest; retainer: the retainer's own inventory." },
                    "items": {
                      "type": "array", "minItems": 1, "maxItems": 50,
                      "items": {
                        "type": "object",
                        "properties": {
                          "item": { "type": "string", "description": "Item name or id." },
                          "quantity": { "type": "integer", "minimum": 1, "description": "Sell at most this many (whole stacks; default all)." },
                          "keep": { "type": "integer", "minimum": 0, "description": "Keep at least this many (default 0)." }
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
            Handler = async (args, ct) =>
            {
                if (!config.AllowMarketPurchases)
                    throw new ToolException("Selling is disabled. Enable \"Market & purchases\" in the XIV MCP settings window (/xivmcp) in game.");
                var wanted = (args.Array("items") ?? throw new ToolException("'items' is required.")).OfType<JsonObject>()
                    .Select(o => new ToolArgs(o))
                    .Select(a => (Query: a.String("item") ?? throw new ToolException("Each entry needs 'item'."),
                                  Quantity: a.Node("quantity") is null ? (int?)null : a.Int("quantity", 1, 1),
                                  Keep: a.Int("keep", 0, 0)))
                    .ToList();
                var fromRetainer = args.String("from")?.ToLowerInvariant() switch
                {
                    null or "inventory" => false,
                    "retainer" => true,
                    _ => throw new ToolException("'from' must be inventory or retainer."),
                };
                var retainerName = args.String("retainer");

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Through a retainer: hers named, or the one called already, with her inventory open (her menu or market list may be up).
                    var (shop, called) = await Game.RunLoggedIn(() => (GameWindows.Ready("Shop"), RetainerUi.ActiveRetainerName)).ConfigureAwait(false);
                    if (shop && retainerName is not null)
                        throw new ToolException("A merchant's shop is open: leave out 'retainer' to sell to the merchant, or close the shop (close_window) to sell through the retainer.");
                    if (retainerName is not null || (!shop && called is not null))
                    {
                        await Game.Run(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
                        await RetainerUi.GoTo(RetainerTarget.Inventory(retainerName ?? called!), compat, args.Caller, ct).ConfigureAwait(false);
                    }
                    var (resolved, sellingRetainer) = await Game.RunLoggedIn(() =>
                    {
                        if (!CanSell()) throw new ToolException("No shop or retainer is open. Name a 'retainer' next to a summoning bell, or talk to a merchant and open its shop first (navigate_to destination npc or object), then sell.");
                        var through = GameWindows.Ready("Shop") ? null : RetainerUi.ActiveRetainerName;
                        if (fromRetainer && through is null) throw new ToolException("from=retainer sells a retainer's own items: name the 'retainer' (next to a summoning bell).");
                        return (wanted.Select(w => (Item: Items.Resolve(w.Query, ItemMatch.Exact), w.Quantity, w.Keep)).ToList(), through);
                    }).ConfigureAwait(false);
                    Source[] sources = fromRetainer ? [RetainerSource] : Sources;
                    var plans = new List<(Lumina.Excel.Sheets.Item Item, List<Stack> Stacks, IReadOnlyList<int> Pick, string? Refused, int InSaddlebag)>();
                    var gearsets = await Game.Run(Gearsets.ItemIds).ConfigureAwait(false);
                    // What to do with saddlebag copies depends on it: a merchant's shop keeps the saddlebag from opening.
                    var atShop = await Game.Run(() => Buyback.ShopOpen).ConfigureAwait(false);
                    foreach (var (item, quantity, keep) in resolved)
                    {
                        var (stacks, inSaddlebag) = await Game.Run(() => (StacksIn(sources.SelectMany(s => s.Containers), item.RowId),
                                                                           fromRetainer ? 0 : StacksIn(Saddlebag, item.RowId).Sum(s => s.Quantity)))
                                                              .ConfigureAwait(false);
                        var refused = VendorSale.Refusal(item.PriceLow > 0, stacks.Sum(s => s.Quantity), inSaddlebag, gearsets.Contains(item.RowId), atShop,
                                                         fromRetainer ? sellingRetainer : null);
                        try { plans.Add((item, stacks, refused is null ? VendorSale.Pick(stacks.Select(s => s.Quantity).ToList(), quantity, keep) : [], refused, inSaddlebag)); }
                        catch (ArgumentOutOfRangeException e) { throw new ToolException($"{item.Name.ExtractText()}: {e.Message}"); }
                    }
                    // Only what would really be sold is asked about.
                    var untradableApproved = await ApproveUntradable(plans.Where(p => p.Pick.Count > 0)
                                                                              .Select(p => (p.Item, p.Pick.Sum(i => p.Stacks[i].Quantity), p.Pick.All(i => p.Stacks[i].Hq))),
                                                                          sellingRetainer, args.Caller, ct).ConfigureAwait(false);
                    // What is sold stays in the shop's or the retainer's buyback; its market value decides whether XIV MCP asks before
                    // closing that shop or dismissing that retainer. One lookup for everything; untradable items have no market value.
                    var place = await Game.Run(Buyback.SalePlace).ConfigureAwait(false);
                    var tradable = plans.Where(p => p.Pick.Count > 0 && !p.Item.IsUntradable && p.Item.PriceLow > 0).Select(p => p.Item.RowId).Distinct().ToList();
                    var values = await Buyback.MarketValues(tradable, config.AllowOnlineData, ct).ConfigureAwait(false);
                    long? UnitValue(Lumina.Excel.Sheets.Item item, bool hq) =>
                        !item.IsUntradable && values.TryGetValue(item.RowId, out var v) ? (hq ? v.Hq : v.Nq) : null;

                    // A retainer selling her own items keeps the gil (seen in game 2026-12-07); items from the bags pay the player.
                    var gilBefore = await Game.Run(() => Gil(fromRetainer)).ConfigureAwait(false);
                    var results = new List<object>();
                    var left = new List<LeftOut>();
                    foreach (var (item, stacks, pick, refused, inSaddlebag) in plans)
                    {
                        var name = item.Name.ExtractText();
                        if (left.Any(l => l.Code == LeftOutCodes.Failed))
                        {
                            left.Add(new LeftOut(name, "not tried: selling stopped at an earlier item", LeftOutCodes.NotTried));
                            continue;
                        }
                        XivMcp.Jobs.CallStatus.Set($"Selling {name}", results.Count, plans.Count > 1 ? plans.Count : null, plans.Count > 1 ? "items" : null, XivMcp.Jobs.Activities.Shop);
                        if (refused is not null)
                        {
                            results.Add(new { item = name, sold = 0, note = refused });
                            left.Add(new LeftOut(name, refused, LeftOutCodes.Refused));
                            continue;
                        }
                        if (item.IsUntradable && pick.Count > 0 && !untradableApproved.Contains(item.RowId))
                        {
                            results.Add(new { item = name, sold = 0, note = "Untradable: the player did not approve selling it in game, so it was left alone." });
                            left.Add(new LeftOut(name, "untradable, and the player did not approve selling it", LeftOutCodes.Declined));
                            continue;
                        }
                        var sold = 0;
                        string? stopped = null;
                        var skipped = new List<string>();
                        foreach (var stack in pick.Select(i => stacks[i]))
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                if (await SellStack(stack, name, untradableApproved, ct).ConfigureAwait(false) is { } changed)
                                {
                                    skipped.Add($"A stack of {stack.Quantity} was not sold: {changed}.");
                                    continue;
                                }
                                sold += stack.Quantity;
                                if (place is not null)
                                    Buyback.Ledger.Add(place, new BuybackSale(item.RowId, name, stack.Hq, stack.Quantity, UnitValue(item, stack.Hq)));
                            }
                            catch (ToolException e)
                            {
                                stopped = e.Message;
                                break;
                            }
                            await Task.Delay(Random.Shared.Next(350, 650), ct).ConfigureAwait(false);
                        }
                        results.Add(new
                        {
                            item = name, sold, left = stacks.Sum(s => s.Quantity) - sold, vendorPrice = item.PriceLow, stopped, skipped = skipped.Count > 0 ? skipped : null,
                            saddlebag = VendorSale.LeftInSaddlebag(inSaddlebag, atShop),
                        });
                        if (stopped is not null) left.Add(new LeftOut(name, stopped, LeftOutCodes.Failed));
                        else if (skipped.Count > 0) left.Add(new LeftOut(name, string.Join(" ", skipped), LeftOutCodes.NotFound));
                    }
                    var gilAfter = await Game.Run(() => Gil(fromRetainer)).ConfigureAwait(false);
                    var data = new
                    {
                        sold = results, gilGained = gilAfter - gilBefore, gil = gilAfter, gilWentTo = fromRetainer ? sellingRetainer : null,
                        retainerOpen = await RetainerUi.OpenRetainer().ConfigureAwait(false),
                    };
                    return ToolOutcome.Of(data, left, () => $"Sold for {data.gilGained:N0} gil; not sold: {ToolOutcome.List(left)}.");
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    private sealed record Stack(InventoryType Container, int Slot, uint ItemId, bool Hq, int Quantity)
    {
        public SlotContent Planned => new(ItemId, Hq, Quantity);
    }

    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Asks the player in game once whether the untradable items of this call may be sold (with how many of each, and whether all
    /// are HQ): once gone (and no longer in a buyback list), the market board can't replace them. <paramref name="retainer"/> is the
    /// retainer they are sold through, whose "Item buyback" keeps them, or null for a merchant's shop. "For this session" (offered to
    /// the assistant only) covers just these items. Returns the untradable items that may be sold: all of them if approved, none if not.
    /// </summary>
    private static async Task<IReadOnlySet<uint>> ApproveUntradable(IEnumerable<(Lumina.Excel.Sheets.Item Item, int Count, bool Hq)> sold, string? retainer,
                                                                    Permissions.Caller? caller, CancellationToken ct)
    {
        var all = sold.ToList();
        static bool Untradable(Lumina.Excel.Sheets.Item i) => i.IsUntradable && i.PriceLow > 0;
        var untradable = all.Where(s => Untradable(s.Item)).GroupBy(s => s.Item.RowId).ToList();
        if (untradable.Count == 0) return new HashSet<uint>();
        var others = all.Any(s => !Untradable(s.Item));
        // "5x [icon] Name", the HQ icon when every one sold is HQ.
        var cells = untradable.Select(g => new Permissions.PromptCell(g.First().Item.Name.ExtractText(), g.Key, g.All(s => s.Hq), g.Sum(s => s.Count))).ToList();
        var one = cells.Count == 1;
        var them = one ? "it" : "them";
        Permissions.ApprovalPrompt Prompt(bool offerSession) => new()
        {
            Title = one ? Permissions.PromptParagraph.Of("Sell ", cells[0], "?") : $"Sell {cells.Count} untradable items?",
            Context = retainer is null ? $"Until you close the shop, its buyback tab has {them}."
                                       : $"Until you dismiss {retainer}, \"Item buyback\" in the retainer's menu has {them}.",
            Sections = one ? [] : [new Permissions.PromptList(cells)],
            Warning = one ? "It's untradable: the market board can't replace it." : "The market board can't replace them.",
            IfDeclined = others ? "Only the rest of the list is sold." : null,
            Risk = Permissions.RiskLevel.High,
            OfferSession = offerSession,
            Source = caller?.Name,
            Timeout = ConsentTimeout,
        };
        var approved = await Consent.AskDuringCall("sell_to_vendor", untradable.Select(g => $"untradable:{g.Key}").ToList(), caller, Prompt, ct)
                                    .ConfigureAwait(false);
        return approved ? untradable.Select(g => g.Key).ToHashSet() : new HashSet<uint>();
    }

    /// <summary>
    /// Sells one stack: its context menu, "Sell", the confirmation if the game asks; waits until it is gone from its slot. Returns
    /// why it was left alone when its slot no longer holds the planned stack (the player may have sorted or moved items while the
    /// approval was open), else null. That is checked in the same frame the context menu opens, so nothing else can be sold.
    /// </summary>
    private static async Task<string?> SellStack(Stack stack, string name, IReadOnlySet<uint> untradableApproved, CancellationToken ct)
    {
        var changed = await Game.Run(() =>
        {
            if (VendorSale.Changed(stack.Planned, ReadSlot(stack)) is { } why) return why;
            OpenContextMenu(stack);
            return null;
        }).ConfigureAwait(false);
        if (changed is not null) return changed;
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("ContextMenu"), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
            throw new ToolException($"The context menu of {name} did not open.");
        var noSell = $"{name}'s context menu has no Sell entry: the shop or retainer window may have closed, or merchants do not buy it.";
        if (!await Game.Run(PickSell).ConfigureAwait(false))
        {
            // The inventory window on its "Key Items & Crystals" tab makes the menu leave out Sell: close it and open the menu
            // without an owner window, as the game does when the inventory isn't shown. That tab has nothing to do with the armoury chest.
            if (!Bags.Contains(stack.Container)) throw new ToolException(noSell);
            await Game.Run(CloseInventoryWindows).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
            changed = await Game.Run(() =>
            {
                if (VendorSale.Changed(stack.Planned, ReadSlot(stack)) is { } why) return why;
                OpenContextMenu(stack, withOwner: false);
                return null;
            }).ConfigureAwait(false);
            if (changed is not null) return changed;
            if (!await GameWindows.WaitFor(() => GameWindows.Ready("ContextMenu"), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
                throw new ToolException($"The context menu of {name} did not open.");
            if (!await Game.Run(PickSell).ConfigureAwait(false)) throw new ToolException(noSell);
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
            string? question = null;
            var state = await Game.Run(() =>
            {
                if (SlotQuantity(stack) != stack.Quantity) return "sold";
                return GameWindows.Ready("SelectYesno") ? AnswerPrompt(stack, untradableApproved, out question) : "waiting";
            }).ConfigureAwait(false);
            if (state == "sold") return null;
            if (state == "untradable") throw new ToolException($"The game warned that {name} is unique and untradable, and the player had not approved selling what is in that slot; it was answered No.");
            if (state == "refused") throw new ToolException($"Selling {name} asked something unexpected (\"{question}\"); it was answered No and nothing more was sold.");
        }
        throw new ToolException($"{name} was not sold (the merchant may not buy it, or the shop closed).");
    }

    /// <summary>
    /// Answers the yes/no that came up: Yes when it asks to sell ("Sell … for … gil?"), Yes to the unique and untradable warning
    /// only when the player approved selling this item and its slot still holds the planned stack, else No.
    /// </summary>
    private static unsafe string AnswerPrompt(Stack stack, IReadOnlySet<uint> untradableApproved, out string question)
    {
        var yesno = GameWindows.Addon("SelectYesno");
        var texts = GameWindows.AllTexts(yesno);
        question = string.Join(" ", texts.Where(t => !string.IsNullOrWhiteSpace(t)));
        var sellPrompt = GameWindows.TemplatePieces(SellPrompt);
        var untradable = GameWindows.TemplatePieces(UntradableWarning);
        var sellUntradable = VendorSale.MayConfirmUntradable(stack.Planned, ReadSlot(stack), untradableApproved);
        var yes = texts.Any(t => VendorSale.Confirms(t, sellPrompt, untradable, sellUntradable));
        RetainerUi.Fire(yesno, true, yes ? 0 : 1);
        if (yes) return "confirmed";
        return texts.Any(t => VendorSale.IsUntradableWarning(t, untradable)) ? "untradable" : "refused";
    }

    private static unsafe bool CloseInventoryWindows()
    {
        foreach (var name in InventoryAddons)
        {
            var a = GameWindows.Addon(name);
            if (a != null && a->IsVisible) a->Close(true);
        }
        return true;
    }

    private static unsafe void OpenContextMenu(Stack stack, bool withOwner = true)
    {
        AtkUnitBase* owner = null;
        var owners = Sources.Append(RetainerSource).First(s => s.Containers.Contains(stack.Container)).Windows;
        foreach (var name in withOwner ? owners : [])
        {
            var a = GameWindows.Addon(name);
            if (a != null && a->IsVisible) { owner = a; break; }
        }
        AgentInventoryContext.Instance()->OpenForItemSlot(stack.Container, stack.Slot, 0, owner == null ? 0u : (uint)owner->Id);
    }

    /// <summary>Picks the context menu's "Sell" entry by its text; closes the menu and returns false when there is none.</summary>
    private static unsafe bool PickSell()
    {
        var texts = GameWindows.Texts(SellTexts);
        var menu = GameWindows.Addon("ContextMenu");
        var count = (int)menu->AtkValues[0].UInt;
        for (var i = 0; i < count && 8 + i < menu->AtkValuesCount; i++)
        {
            var v = menu->AtkValues[8 + i];
            if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) continue;
            if (texts.Contains(Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue.Trim()))
            {
                RetainerUi.Fire(menu, true, 0, i, 0u);
                return true;
            }
        }
        RetainerUi.Fire(menu, true, -1);
        return false;
    }

    /// <summary>A merchant's shop, or a retainer's inventory (whose context menu offers "Have Retainer Sell Items"), is open.</summary>
    private static bool CanSell() => GameWindows.Ready("Shop") || RetainerUi.InventoryOpen;

    private static unsafe long Gil(bool retainer) => retainer ? InventoryManager.Instance()->GetRetainerGil() : InventoryManager.Instance()->GetGil();

    private static unsafe List<Stack> StacksIn(IEnumerable<InventoryType> containers, uint itemId)
    {
        var im = InventoryManager.Instance();
        var stacks = new List<Stack>();
        foreach (var container in containers)
        {
            var c = im->GetInventoryContainer(container);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId && slot->Quantity > 0)
                    stacks.Add(new Stack(container, i, itemId, slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), (int)slot->Quantity));
            }
        }
        return stacks;
    }

    /// <summary>What the stack's slot holds right now; null when it can't be read. Framework thread.</summary>
    private static unsafe SlotContent? ReadSlot(Stack stack)
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(stack.Container);
        var slot = container == null ? null : container->GetInventorySlot(stack.Slot);
        return slot == null ? null : new SlotContent(slot->ItemId, slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), (int)slot->Quantity);
    }

    private static unsafe int SlotQuantity(Stack stack)
    {
        var slot = InventoryManager.Instance()->GetInventoryContainer(stack.Container)->GetInventorySlot(stack.Slot);
        return slot == null || slot->ItemId != stack.ItemId ? 0 : (int)slot->Quantity;
    }
}

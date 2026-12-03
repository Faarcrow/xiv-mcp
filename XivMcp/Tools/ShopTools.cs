using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Maps;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shops;
using XivMcp.Ui;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Buying from NPC vendors. Which NPCs sell an item and where they stand comes from the Item Vendor Location plugin (its public
/// IPC); XIV MCP travels there, opens the shop through the NPC's menu and buys in batches of up to 99 like a player would. Without
/// that plugin, the player opens a shop that sells the item, and XIV MCP buys from it.
/// Whether a purchase costs gil is decided by the shop window that actually opens: gil shops run directly, every other shop
/// (tomestones, scrips, seals, items) only buys after the player approved it in game — with that shop window open in front of them.
/// </summary>
internal static class ShopTools
{
    public const string ItemVendorLocation = "ItemVendorLocation";
    public static bool ItemVendorLocationLoaded => PluginCompat.IsLoaded(ItemVendorLocation);

    private const int MaxBatch = 99;
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long a standing approval question stays up in game (the call that asks returns long before).</summary>
    private static readonly TimeSpan ApprovalQuestionTimeout = TimeSpan.FromMinutes(5);
    private static readonly string[] ShopAddons = ["Shop", "ShopExchangeItem", "ShopExchangeCurrency", "InclusionShop", "GrandCompanyExchange"];
    private static readonly string[] ConfirmAddons = ["ShopExchangeItemDialog", "ShopExchangeCurrencyDialog"];

    /// <summary>
    /// The prompts whose "Proceed" box XIV MCP ticks (Addon rows): the game's two warnings that the item can't be equipped, "You cannot
    /// currently equip this item." and "You will never be able to equip this item.", which different windows ask from their own rows
    /// (a gil shop asked 2436 or 11502 in game). They only warn about the item buy_item was asked to buy; any other prompt with that box
    /// (bait above the fisher's level, a weapon already owned) is answered No.
    /// </summary>
    private static readonly uint[] EquipWarnings = [1939, 1962, 2436, 2437, 11502, 11503];

    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>A vendor of the item. GilPrice is set when one of the NPC's own gil shops lists the item.</summary>
    private sealed record Offer(uint NpcId, string Npc, uint Territory, (float X, float Y)? Coords, int? GilPrice, List<string> ShopNames);

    public static IEnumerable<McpTool> Create(Configuration config, PluginCompat compat)
    {
        void RequireEnabled()
        {
            if (!config.AllowMarketPurchases)
                throw new ToolException("Buying is disabled. Enable \"Market & purchases\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "find_vendors",
            Description = "Lists NPCs that sell an item, with zone and map coordinates, from the Item Vendor Location plugin (required). Gil vendors " +
                          "show their price; other vendors are exchanges (tomestones, scrips, seals, items) whose cost the shop window shows.",
            InputSchema = """
                { "type": "object", "properties": { "item": { "type": "string", "description": "Item name or id." } }, "required": ["item"] }
                """,
            Handler = async (args, _) =>
            {
                var item = await Game.Run(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
                var offers = await Game.Run(() => Offers(item.RowId)).ConfigureAwait(false);
                return await Game.Run(() => (object?)new
                {
                    item = new { id = item.RowId, name = item.Name.ExtractText() },
                    offers = offers.Take(25).Select(Describe).ToList(),
                    none = offers.Count == 0 ? "No NPC vendor sells this item (according to Item Vendor Location)." : null,
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "buy_item",
            Description = "Buys an item from an NPC vendor (needs a vendor-location plugin to know where vendors stand): picks a vendor (gil vendors " +
                          "in a city first, then the current zone, or the one you name), travels there if needed (with the navigation plugins installed, needs 'Game & navigation'), " +
                          "opens the shop through the NPC's menus (also a topic menu in front of the shops) and buys the quantity in batches of up to 99 " +
                          "(gear, which doesn't stack, one piece at a time), confirming like a player; on the warning that the item can't be equipped " +
                          "it ticks the Proceed box. Checks free " +
                          "bag slots (and gil for gil shops) first and verifies what arrived. Gil shops buy directly. For an exchange (tomestones, " +
                          "scrips, items such as irregular tomestones) it works out every way to pay from the game data with what the player holds, " +
                          "before travelling: with one way the player approves it in game, with several the player picks one in the approval window " +
                          "(pay_with narrows them to one currency or item; a standing approval's currency decides by itself); then it opens that " +
                          "exchange and buys from the row paid that way. Exchanges the game data does not describe (the Grand Company seal exchange) " +
                          "ask in game once the shop is open. Supported shop windows: gil shops, the common exchange windows and the scrip exchanges with several pages, where " +
                          "it picks the page and sub-page that sell the item, and the Grand Company seal exchange (your own company's Quartermaster; " +
                          "it picks the rank and category tab). Requires 'Market & purchases' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": "string", "description": "Item name or id." },
                    "quantity": { "type": "integer", "description": "How many to buy." },
                    "npc": { "type": "string", "description": "Vendor NPC name or id (from find_vendors); default: a gil vendor, in a city first, the current zone first." },
                    "menu_option": { "type": "string", "description": "The NPC menu entry that opens the right shop, if it can't be found automatically, in the game's language or in English. For nested menus give the path, separated by '>', e.g. \"Purchase Disciple of the Hand Tools > Purchase Tools (Lv. 1-9)\"; levels the path doesn't name are matched against the shops that sell the item. A part that matches no entry, or several, stops the purchase." },
                    "pay_with": { "type": "string", "description": "The item or currency to pay with (name or id), e.g. \"Irregular Tomestone of Mendacity\" or \"gil\", when it can be bought several ways; the player still approves in game." },
                    "approval": { "type": "string", "description": "Id of a standing approval (request_spending_approval) to use instead of asking per purchase; it caps what can be spent." },
                    "up_to": { "type": "boolean", "description": "With an approval: buy as many as the currency in hand pays for, at most 'quantity', and finish without an error when it runs out (default false: not enough currency is an error). For job steps after farming a currency whose yield varies." }
                  },
                  "required": ["item", "quantity"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var quantity = args.Int("quantity", 0, 0, 9999);
                if (quantity <= 0) throw new ToolException("'quantity' must be at least 1.");
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another purchase is running.");
                var steps = new List<string>();
                try
                {
                    var item = await Game.RunLoggedIn(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
                    var data = await ItemUseData.Get(ct).ConfigureAwait(false);
                    var selling = data.Index.ShopsSelling(item.RowId);
                    await Game.Run(() => RequireUnlocked(item.RowId, selling)).ConfigureAwait(false);
                    var name = item.Name.ExtractText();
                    var upTo = args.Bool("up_to", false);

                    // A standing approval (request_spending_approval) replaces asking for non-gil purchases; it is checked again per batch.
                    Approvals.Approval? approval = null;
                    if (args.String("approval") is { } approvalId)
                    {
                        approval = Approvals.Get(approvalId, item.RowId, args.Caller?.ApprovalOwner ?? "assistant");
                        steps.Add($"Using standing approval {approval.Id} ({approval.Remaining:N0} {Items.Name(approval.CurrencyId)} left).");
                    }
                    var payWith = args.String("pay_with") is { } pw ? await Game.Run(() => Items.ResolveAnyLanguage(pw).RowId).ConfigureAwait(false) : (uint?)null;

                    // How to pay is the player's decision, asked before travelling: the game data knows every exchange that sells the item
                    // and what one trade costs. Gil shops stay first unless the caller names another way to pay.
                    PaymentOption? paying = null;
                    var soldForGil = FishingTools.SoldForGil(item.RowId);
                    if (payWith == 1 && !soldForGil) throw new ToolException($"No vendor sells {name} for gil.");
                    if (payWith is not (null or 1) || approval is not null || !soldForGil)
                    {
                        var options = await Game.RunLoggedIn(() => PaymentOptions(item.RowId, data)).ConfigureAwait(false);
                        if (options.Count > 0)
                        {
                            var decision = PaymentPlan.Decide(options, quantity, upTo, payWith, approval?.CurrencyId, Items.Name);
                            if (decision.Kind == PaymentDecisionKind.Refuse) throw new ToolException($"{name} can't be bought: {decision.Problem}");
                            paying = await ChoosePayment(name, quantity, decision, approval, steps, ct).ConfigureAwait(false);
                        }
                        else if (payWith is not null)
                            steps.Add($"The game data lists no exchange for {name}, so pay_with was not checked; the shop shows the price.");
                    }

                    var offer = ItemVendorLocationLoaded
                        ? await Game.Run(() => PickOffer(item.RowId, args.String("npc"), paying)).ConfigureAwait(false)
                        : await AskForShop(item, steps, ct).ConfigureAwait(false);

                    // Does it fit, and (for a known gil price) can we afford it?
                    var check = await Game.RunLoggedIn(() =>
                    {
                        InventoryActionTools.EnsureNotBusy();
                        var slots = Items.SlotsNeeded(item.RowId, quantity);
                        if (slots > Items.FreeBagSlots()) throw new ToolException($"{quantity}x {name} needs {slots} free bag slots; only {Items.FreeBagSlots()} are free.");
                        var gil = Gil();
                        if (offer.GilPrice is { } p && (long)p * quantity > gil) throw new ToolException($"Not enough gil: about {(long)p * quantity:N0} needed, {gil:N0} owned.");
                        return (Gil: gil, Before: Items.CountReceived(item.RowId));
                    }).ConfigureAwait(false);

                    // Get to the vendor.
                    var near = await Game.Run(() => AnyVisible(ShopAddons) is not null ||
                                                    Svc.Objects.Any(o => o.BaseId == offer.NpcId && Game.DistanceToPlayer(o.Position) < 4)).ConfigureAwait(false);
                    if (!near)
                    {
                        if (!config.AllowGameNavigation) throw new ToolException($"{offer.Npc} is not nearby and 'Game & navigation' is off; go there first ({Location(offer)}).");
                        var spot = await Game.Run(() => offer.Coords is { } c ? NavigationTools.FindNpc(offer.NpcId, offer.Territory, c.X, c.Y) : null).ConfigureAwait(false)
                                   ?? throw new ToolException($"Item Vendor Location doesn't know where {offer.Npc} stands; go there first.");
                        await NavigationTools.GoToNpc(spot, steps, ct).ConfigureAwait(false);
                    }

                    compat.PauseClickers();
                    try
                    {
                        var path = ShopMenu.ParsePath(args.String("menu_option"));
                        var matched = new List<string>();
                        var window = await OpenShop(offer, path, matched, steps, ct).ConfigureAwait(false);
                        try
                        {
                            // A menu_option part that matched nothing means the shop open now was picked another way: maybe not the one meant.
                            if (path.FirstOrDefault(p => !matched.Contains(p, StringComparer.OrdinalIgnoreCase)) is { } unmatched)
                                throw new ToolException($"menu_option \"{unmatched}\" matched no menu entry (the shop that opened was found another way), " +
                                                        "so nothing was bought. get_menu after talking to the vendor shows the entries.");
                            var isGil = window == "Shop";
                            if (isGil) approval = null;
                            if (paying is not null)
                            {
                                if (isGil) throw new ToolException($"A gil shop opened, not the exchange you chose ({paying.Shop}); nothing was bought.");
                                if (await Game.Run(() => PayingRowProblem(item.RowId, paying)).ConfigureAwait(false) is { } problem)
                                    throw new ToolException($"{problem}; nothing was bought.");
                            }
                            // Spending anything but gil is the player's decision: asked before travelling when the game data knows the price,
                            // else now, with the shop window and its price open.
                            var costLine = isGil || paying is not null ? null : await Game.Run(() => ExchangeCostLine(item.RowId)).ConfigureAwait(false);
                            if (costLine is not null)
                            {
                                steps.Add(costLine);
                                Svc.Log.Information($"[MCP] buy_item {name}: {costLine}");
                            }
                            if (approval is null && paying is null && (!isGil || (config.AskAboveGil > 0 && (long)(offer.GilPrice ?? 0) * quantity > config.AskAboveGil)))
                            {
                                var details = new List<string>
                                {
                                    $"Buy {quantity}x {name} from {offer.Npc} ({Location(offer)})",
                                    isGil ? $"About {(long)(offer.GilPrice ?? 0) * quantity:N0} gil (you have {check.Gil:N0})"
                                          : "This shop is not paid with gil: the price is shown in the shop window that is open now.",
                                };
                                if (costLine is not null) details.Add(costLine);
                                steps.Add("Waiting for approval in game.");
                                await Consent.Require(isGil ? $"Buy {name} for gil?" : $"Buy {name} with a non-gil currency?", details, ConsentTimeout, ct).ConfigureAwait(false);
                                steps.Add("Approved in game.");
                            }

                            var gilBefore = await Game.Run(Gil).ConfigureAwait(false);
                            if (window == "InclusionShop") await ShowInInclusionShop(item.RowId, paying?.ShopIds ?? selling, steps, ct).ConfigureAwait(false);
                            if (window == "GrandCompanyExchange") await ShowInGcExchange(item.RowId, steps, ct).ConfigureAwait(false);
                            var units = isGil ? 1 : (int?)paying?.Units ?? await Game.Run(() => UnitsPerTrade(item.RowId, selling)).ConfigureAwait(false);
                            var bought = await Purchase(item.RowId, quantity, units, check.Before, steps, ct, approval, upTo, paying?.CostIds).ConfigureAwait(false);
                            // The purchase is done either way: a shop kept open for its buyback is reported, not an error.
                            string? shopLeftOpen = null;
                            try { await CloseShop(args.Caller, ct).ConfigureAwait(false); }
                            catch (ToolException e) when (Buyback.Declined(e)) { shopLeftOpen = e.Message; }
                            var after = await Game.Run(() => (Count: Items.CountReceived(item.RowId), Gil: Gil())).ConfigureAwait(false);
                            return new
                            {
                                bought,
                                requested = quantity,
                                item = name,
                                from = offer.Npc,
                                paidWith = isGil ? "gil" : paying is not null ? string.Join(" and ", paying.CostIds.Select(Items.Name)) : "non-gil currency (approved in game)",
                                gilSpent = isGil ? gilBefore - after.Gil : (long?)null,
                                nowInBags = after.Count,
                                shopLeftOpen,
                                steps,
                            };
                        }
                        catch
                        {
                            // A refused purchase, a declined approval or a page that doesn't sell the item: don't leave the shop open
                            // (the character stays busy and can't change gear until it closes).
                            try { await CloseShop(args.Caller, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception closeError) { Svc.Log.Warning(closeError, "Closing the shop after a failed purchase failed"); }
                            throw;
                        }
                    }
                    finally
                    {
                        compat.ResumeClickers();
                    }
                }
                finally
                {
                    Gate.Release();
                }
            },
        };
    }

    /// <summary>Tools for standing approvals (asking once in game for a budget of one currency).</summary>
    public static IEnumerable<McpTool> ApprovalTools(Configuration config)
    {
        yield return new McpTool
        {
            Name = "request_spending_approval",
            Description = "Asks the player once, in game, to approve spending up to an amount of a currency (e.g. 4,000 Orange Crafters' Scrip), " +
                          "optionally only on given items, for a while (default 24 h) — a standing approval for a job that buys repeatedly. Returns " +
                          "within 20 seconds: approved, declined, or still waiting (the question stays up in game for 5 minutes; list_approvals " +
                          "shows the answer later). Pass the id of an approved one as 'approval' to buy_item: purchases then don't ask again but " +
                          "never spend more than approved (each purchase's real cost is counted). The player can revoke it in /xivmcp → Jobs. " +
                          "Requires 'Market & purchases'.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "currency": { "type": "string", "description": "Currency name or item id, e.g. \"Orange Crafters' Scrip\"." },
                    "max_amount": { "type": "integer", "description": "Most that may be spent in total." },
                    "items": { "type": "array", "items": { "type": "string" }, "description": "Only these items may be bought (optional)." },
                    "purpose": { "type": "string", "description": "Shown to the player, e.g. \"Tacos scrip farm: buy materia\"." },
                    "valid_hours": { "type": "integer", "description": "Default 24." }
                  },
                  "required": ["currency", "max_amount"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (!config.AllowMarketPurchases)
                    throw new ToolException("Buying is disabled. Enable \"Market & purchases\" in the XIV MCP settings window (/xivmcp) in game.");
                var max = args.Int("max_amount", 0, 0, int.MaxValue);
                if (max <= 0) throw new ToolException("'max_amount' must be positive.");
                var hours = args.Int("valid_hours", 24, 1, 24 * 14);
                var (currency, items) = await Game.Run(() => (Items.Resolve(args.String("currency") ?? throw new ToolException("'currency' is required.")).RowId,
                                                               args.StringList("items").Select(i => Items.Resolve(i).RowId).ToList())).ConfigureAwait(false);
                var purpose = args.String("purpose") ?? "Purchases by your assistant";
                var details = new List<string>
                {
                    purpose,
                    $"Spend up to {max:N0} {Items.Name(currency)} in total (you have {await Game.Run(() => CurrencyCount(currency)).ConfigureAwait(false):N0})",
                    items.Count == 0 ? "On any item" : "Only on: " + string.Join(", ", items.Select(Items.Name)),
                    $"Valid for {hours} hours; you can revoke it any time in /xivmcp → Jobs.",
                };
                // The question stays up for minutes, longer than a client waits for a tool's answer: ask in the background, wait a
                // little, and return either the answer or the waiting request (list_approvals shows how it was answered).
                var validFor = TimeSpan.FromHours(hours);
                var approval = Approvals.Add(purpose, currency, max, items, validFor, args.Caller?.ApprovalOwner ?? "assistant");
                var request = new Consent.Request($"Approve spending {Items.Name(currency)}?", details) { Deadline = DateTime.UtcNow + ApprovalQuestionTimeout };
                var answered = Task.Run(async () =>
                {
                    var decision = await Consent.Ask(request, ApprovalQuestionTimeout, CancellationToken.None).ConfigureAwait(false);
                    Approvals.SetAnswer(approval.Id, decision != ApprovalDecision.Denied ? ApprovalAnswer.Approved
                        : DateTime.UtcNow >= request.Deadline ? ApprovalAnswer.Unanswered : ApprovalAnswer.Declined, validFor);
                });
                await Task.WhenAny(answered, Task.Delay(TimeSpan.FromSeconds(20), ct)).ConfigureAwait(false);
                var now = Approvals.Find(approval.Id) ?? approval;
                return new
                {
                    approval = Approvals.Describe(now),
                    next = now.Status switch
                    {
                        ApprovalStatus.Waiting => $"The player hasn't answered yet; the question stays up in game for {ApprovalQuestionTimeout.TotalMinutes:0} minutes. " +
                                                  "Check list_approvals before buying with it.",
                        ApprovalStatus.Active => $"Approved: pass approval=\"{now.Id}\" to buy_item.",
                        _ => "Not approved; nothing can be bought with it.",
                    },
                };
            },
        };

        yield return new McpTool
        {
            Name = "list_approvals",
            Description = "Standing spending approvals: currency, approved and spent amount, items, expiry and state (active, used up, expired, revoked).",
            Handler = (_, _) => Task.FromResult<object?>(Approvals.All().Select(Approvals.Describe).ToList()),
        };

        yield return new McpTool
        {
            Name = "revoke_approval",
            Description = "Revokes a standing spending approval right away.",
            InputSchema = """{ "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] }""",
            ReadOnly = false,
            Handler = (args, _) =>
            {
                var id = args.String("id") ?? throw new ToolException("'id' is required.");
                Approvals.Revoke(id);
                return Task.FromResult<object?>(new { revoked = id });
            },
        };
    }

    private static unsafe long CurrencyCount(uint id)
    {
        var im = InventoryManager.Instance();
        return im == null ? 0 : id == 1 ? im->GetGil() : im->GetInventoryItemCount(id);
    }

    /// <summary>
    /// Without a vendor plugin: asks the player to open the shop of a vendor that sells the item (unless one is open already), waits
    /// up to ten minutes for a shop window, and returns that vendor as the offer. The purchase then checks that the shop lists the item.
    /// </summary>
    private static async Task<Offer> AskForShop(Item item, List<string> steps, CancellationToken ct)
    {
        var name = item.Name.ExtractText();
        if (await Game.Run(() => AnyVisible(ShopAddons)).ConfigureAwait(false) is null)
        {
            PlayerGuide.Ask(PlayerGuidance.OpenShop(name));
            steps.Add($"Asked you to open the shop of a vendor that sells {name}.");
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                while (await Game.Run(() => AnyVisible(ShopAddons)).ConfigureAwait(false) is null)
                    await Task.Delay(500, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ToolException($"No shop was opened within 10 minutes, so nothing was bought. Ask the player to open a shop that sells {name}, then try again.");
            }
            finally { PlayerGuide.Done(); }
            steps.Add("You opened a shop.");
        }
        return await Game.Run(() =>
        {
            var window = AnyVisible(ShopAddons);
            var npc = Svc.Targets.Target;
            return new Offer(npc?.BaseId ?? 0, npc?.Name.TextValue is { Length: > 0 } n ? n : "the vendor you opened", Svc.ClientState.TerritoryType, null,
                             window == "Shop" ? (int)item.PriceMid : null, []);
        }).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ vendors (Item Vendor Location)

    /// <summary>Whether Item Vendor Location knows a vendor for the item (null when the plugin is missing). Framework thread.</summary>
    internal static bool? SoldByVendor(uint itemId)
    {
        if (!ItemVendorLocationLoaded) return null;
        try { return Svc.PluginInterface.GetIpcSubscriber<uint, bool, HashSet<(uint, uint, (float, float))>?>("ItemVendorLocation.GetItemVendors").InvokeFunc(itemId, false) is { Count: > 0 }; }
        catch { return null; }
    }

    private static void RequireVendorPlugin()
    {
        if (!ItemVendorLocationLoaded)
            throw new ToolException("Finding vendors needs a vendor-location plugin, which isn't installed or enabled.");
    }

    /// <summary>Vendors of an item from Item Vendor Location, the best first (see <see cref="VendorRanking"/>). Framework thread.</summary>
    private static List<Offer> Offers(uint itemId)
    {
        RequireVendorPlugin();
        HashSet<(uint, uint, (float, float))>? vendors;
        try
        {
            vendors = Svc.PluginInterface.GetIpcSubscriber<uint, bool, HashSet<(uint, uint, (float, float))>?>("ItemVendorLocation.GetItemVendors").InvokeFunc(itemId, false);
        }
        catch (Exception ex)
        {
            throw new ToolException($"Item Vendor Location did not answer ({ex.GetType().Name}). Is it up to date?");
        }
        if (vendors is null) return [];

        var price = (int)(Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.PriceMid ?? 0);
        var here = Svc.ClientState.TerritoryType;
        var offers = vendors.Select(v => v.Item1).Distinct().Select(npc =>
            {
                // GetItemVendors repeats the X coordinate; GetVendorLocation has the correct pair.
                (uint, (float, float))? location = null;
                try { location = Svc.PluginInterface.GetIpcSubscriber<uint, (uint, (float, float))?>("ItemVendorLocation.GetVendorLocation").InvokeFunc(npc); }
                catch { /* unknown location */ }
                var shops = ShopNamesFor(npc, itemId);
                return new Offer(npc, ItemSourceTools.NpcName(npc), location?.Item1 ?? 0, location is { Item1: not 0 } l ? l.Item2 : null,
                                 shops.Gil ? price : null, shops.Names);
            })
            .ToList();
        // Gil vendors in a city first (quick to reach by aetheryte), then the field; the current zone first within each.
        var territories = Svc.Data.GetExcelSheet<TerritoryType>();
        return VendorRanking.Order(offers, o => new VendorSpot(o.Npc, o.GilPrice is not null,
                                                            territories.GetRowOrDefault(o.Territory)?.TerritoryIntendedUse.RowId == 0 && o.Territory != 0,
                                                            o.Territory == here, o.Coords is not null)).ToList();
    }

    private static Offer PickOffer(uint itemId, string? npc, PaymentOption? paying)
    {
        var offers = Offers(itemId);
        if (offers.Count == 0) throw new ToolException("No NPC vendor sells this item (according to Item Vendor Location).");
        if (paying is not null)
        {
            // The way to pay is chosen: only the NPCs that open that exchange, and only its name on their menus.
            offers = offers.Where(o => paying.Npcs.Contains(o.NpcId))
                .Select(o => o with { GilPrice = null, ShopNames = ShopNamesFor(o.NpcId, itemId, paying.ShopIds).Names }).ToList();
            if (offers.Count == 0)
                throw new ToolException($"Item Vendor Location does not know where {string.Join(" or ", paying.Npcs.Select(ItemSourceTools.NpcName).Distinct())} " +
                                        $"stands, who opens {paying.Shop}. Go there and call again with npc set.");
        }
        // A Quartermaster only trades with members of its own Grand Company.
        var gc = (int)Svc.PlayerState.GrandCompany.RowId;
        if (offers.Any(o => GcExchange.GrandCompanyOf(o.NpcId) is not null))
        {
            offers = offers.Where(o => GcExchange.GrandCompanyOf(o.NpcId) is not { } own || own == gc).ToList();
            if (offers.Count == 0) throw new ToolException("Only the Grand Company Quartermasters sell this item, and you aren't in a Grand Company.");
        }
        if (npc is not null)
        {
            offers = offers.Where(o => uint.TryParse(npc, out var id) ? o.NpcId == id : Game.Matches(o.Npc, npc)).ToList();
            if (offers.Count == 0) throw new ToolException($"'{npc}' doesn't sell this item. Use find_vendors.");
        }
        return offers.FirstOrDefault(o => o.Coords is not null) ?? offers[0];
    }

    /// <summary>
    /// Names of the NPC's shops that list the item (the menu entries to pick), and whether one of them is a gil shop. Only used to
    /// choose the right menu entry; which NPC sells what comes from Item Vendor Location. Shops behind a sub-menu (TopicSelect, as
    /// the city merchants have), a greeting (PreHandler) or a talk script's menu (CustomTalk) are followed; the sub-menu's name
    /// comes before the shop's.
    /// </summary>
    private static (List<string> Names, bool Gil) ShopNamesFor(uint npcId, uint itemId, IReadOnlyCollection<uint>? onlyShops = null)
    {
        var names = new List<string>();
        var gil = false;
        if (Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(npcId) is not { } npc) return (names, gil);
        foreach (var data in npc.ENpcData) Visit(data, 0);
        return (names, gil);

        // True when the entry (or something behind it) lists the item.
        bool Visit(Lumina.Excel.RowRef entry, int depth)
        {
            var id = entry.RowId;
            if (id == 0 || depth > 3) return false;
            if (id is >= 262144 and < 327680)
            {
                if (onlyShops is not null) return false;
                if (!Svc.Data.GetSubrowExcelSheet<GilShopItem>().TryGetRow(id, out var rows) || !rows.Any(r => r.Item.RowId == itemId)) return false;
                gil = true;
                if (Svc.Data.GetExcelSheet<GilShop>().GetRowOrDefault(id)?.Name.ExtractText() is { Length: > 0 } n) names.Add(n);
                return true;
            }
            if (id is >= 1769472 and < 1835008 && Svc.Data.GetExcelSheet<SpecialShop>().GetRowOrDefault(id) is { } special)
            {
                if (onlyShops is not null && !onlyShops.Contains(id)) return false;
                if (!special.Item.Any(e => e.ReceiveItems.Any(i => i.Item.RowId == itemId))) return false;
                if (special.Name.ExtractText() is { Length: > 0 } sn) names.Add(sn);
                return true;
            }
            if (entry.Is<PreHandler>() && entry.GetValueOrDefault<PreHandler>() is { } pre) return Visit(pre.Target, depth + 1);
            if (entry.Is<TopicSelect>() && entry.GetValueOrDefault<TopicSelect>() is { } topic)
            {
                var at = names.Count;
                var any = false;
                foreach (var shop in topic.Shop) any |= Visit(shop, depth + 1);
                if (any && topic.Name.ExtractText() is { Length: > 0 } tn) names.Insert(at, tn);
                return any;
            }
            // A talk script whose menu leads to several shops (the Itinerant Moogle's irregular tomestone exchanges).
            if (entry.Is<CustomTalk>() && entry.GetValueOrDefault<CustomTalk>() is { } talk &&
                Svc.Data.GetSubrowExcelSheet<CustomTalkNestHandlers>().TryGetRow(talk.SpecialLinks.RowId, out var nested))
            {
                var any = false;
                foreach (var handler in nested) any |= Visit(handler.NestHandler, depth + 1);
                return any;
            }
            return false;
        }
    }

    private static object Describe(Offer o) => new
    {
        npc = o.Npc,
        npcId = o.NpcId,
        zone = o.Territory == 0 ? null : NavigationTools.TerritoryName(o.Territory),
        map = o.Coords is { } c ? new { x = MathF.Round(c.X, 1), y = MathF.Round(c.Y, 1) } : null,
        sells = o.GilPrice is { } p ? $"{p:N0} gil" : "price not listed (gil shops buy directly; any other currency asks in game first)",
        shops = o.ShopNames.Count > 0 ? o.ShopNames : null,
    };

    private static string Location(Offer o) =>
        o.Territory == 0 ? "location unknown" : o.Coords is { } c ? $"{NavigationTools.TerritoryName(o.Territory)} ({c.X:0.0}, {c.Y:0.0})" : NavigationTools.TerritoryName(o.Territory);

    private static unsafe long Gil()
    {
        var im = InventoryManager.Instance();
        return im == null ? 0 : im->GetGil();
    }

    // ------------------------------------------------------------------ the shop windows

    /// <summary>Talks to the vendor and opens the shop. Returns the shop window that opened ("Shop" = gil shop).</summary>
    private static async Task<string> OpenShop(Offer offer, IReadOnlyList<string> path, List<string> matched, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => AnyVisible(ShopAddons)).ConfigureAwait(false) is { } already)
        {
            matched.AddRange(path); // no menu to go through
            return already;
        }
        var english = await Game.Run(() => MenuEnglish(offer.NpcId)).ConfigureAwait(false);
        // A vendor that won't trade yet says why in the chat log (e.g. a gemstone trader before the zone's contribution is done).
        using var feedback = new GameCommands.Feedback();
        var npc = await Game.RunLoggedIn(() =>
        {
            var o = Svc.Objects.Where(o => o.BaseId == offer.NpcId && o.IsTargetable).OrderBy(o => Game.DistanceToPlayer(o.Position)).FirstOrDefault()
                    ?? throw new ToolException($"{offer.Npc} is not nearby.");
            InteractionTools.Interact(o.Address, lineOfSight: true);
            return (o.Address, o.Position);
        }).ConfigureAwait(false);
        steps.Add($"Talking to {offer.Npc}.");

        // Like interact_with_object: counters and furniture can fail the game's line-of-sight check ("Unable to execute action
        // from this location.") although the vendor is in reach. Then talk again without the check, then from right next to them.
        var attempts = 1;
        var reacted = false;
        var interactedAt = DateTime.UtcNow;
        var used = new List<string>();     // names and entries taken on earlier menu levels
        var selected = new List<string>(); // the entries selected, for the error
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var lastAction = DateTime.UtcNow - TimeSpan.FromMilliseconds(600);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct).ConfigureAwait(false);
            if (DateTime.UtcNow - lastAction < TimeSpan.FromMilliseconds(600)) continue;
            var outcome = await Game.Run(() =>
            {
                if (AnyVisible(ShopAddons) is { } shop) return $"open:{shop}";
                if (RetainerUi.Ready("Talk")) { RetainerUi.ClickTalk(); return "talk"; }
                var entries = MenuEntries(out var addon);
                if (entries is null) return null;
                var inEnglish = english is null ? null : entries.Select(e => english.GetValueOrDefault(e.Trim())).ToList();
                if (ShopMenu.Pick(entries, path, offer.ShopNames, used, inEnglish) is not { } choice)
                {
                    LeaveMenu(addon, entries); // don't leave the menu up for the next try
                    return "menu:" + string.Join(" | ", entries);
                }
                used.Add(choice.Matched ?? entries[choice.Index]);
                if (choice.Matched is { } part) matched.Add(part);
                used.Add(entries[choice.Index]);
                selected.Add(entries[choice.Index]);
                FireMenu(addon, choice.Index);
                return "selected:" + entries[choice.Index];
            }).ConfigureAwait(false);
            if (outcome is null)
            {
                if (!reacted && attempts < 3 && DateTime.UtcNow - interactedAt > TimeSpan.FromSeconds(2.5))
                {
                    attempts++;
                    if (attempts == 2)
                    {
                        await Game.Run(() => InteractionTools.Interact(npc.Address, lineOfSight: false)).ConfigureAwait(false);
                        steps.Add($"No answer; talking to {offer.Npc} again without the line-of-sight check.");
                    }
                    else if (await NavigationTools.StepUpTo(npc.Address, 1.2f, ct).ConfigureAwait(false))
                    {
                        await Game.Run(() => InteractionTools.Interact(npc.Address, lineOfSight: false)).ConfigureAwait(false);
                        steps.Add($"Stepped up to {offer.Npc} and talked again.");
                    }
                    else attempts = 3;
                    interactedAt = DateTime.UtcNow;
                    var extended = DateTime.UtcNow.AddSeconds(8);
                    if (extended > deadline) deadline = extended;
                    continue;
                }
                if (feedback.Messages.Count > 0 && (reacted || attempts >= 3) && DateTime.UtcNow - lastAction > TimeSpan.FromSeconds(2)) break;
                continue;
            }
            reacted = true;
            if (outcome.StartsWith("open:")) { steps.Add($"Shop open ({outcome[5..]})."); await Task.Delay(400, ct).ConfigureAwait(false); return outcome[5..]; }
            if (outcome.StartsWith("menu:"))
                throw new ToolException($"Couldn't tell which menu entry opens the shop{(selected.Count > 0 ? $" (after {string.Join(" > ", selected)})" : "")}. " +
                                        $"Entries: {outcome[5..]}. Retry with menu_option: one entry, or a path through nested menus like \"First entry > Second entry\".");
            if (outcome.StartsWith("selected:")) steps.Add($"Menu: {outcome[9..].TrimEnd('.')}.");
            lastAction = DateTime.UtcNow;
        }
        if (feedback.Messages.Count > 0)
            throw new ToolException($"{offer.Npc} didn't open the shop. The game said: \"{string.Join(" ", feedback.Messages.Distinct())}\" " +
                                    "Get the item elsewhere (another vendor from find_vendors, or the market board with buy_from_market_board).");
        throw new ToolException($"The shop window didn't open after talking to {offer.Npc}. Windows open: {await Game.Run(OpenWindows).ConfigureAwait(false)}.");
    }

    /// <summary>Closes a vendor menu with its Cancel/Nothing/Quit entry (or by closing the window). Framework thread.</summary>
    private static unsafe void LeaveMenu(nint addon, List<string> entries)
    {
        var quit = entries.FindIndex(e => e.StartsWith("Cancel", StringComparison.OrdinalIgnoreCase) || e.StartsWith("Nothing", StringComparison.OrdinalIgnoreCase) ||
                                          e.StartsWith("Quit", StringComparison.OrdinalIgnoreCase));
        if (quit >= 0) FireMenu(addon, quit); else ((AtkUnitBase*)addon)->Close(true);
    }

    /// <summary>
    /// Buys in batches until the bags hold the wanted quantity. Under a standing approval it first buys one, learns the real unit cost
    /// from the approved currency's drop, and then never buys more than the remaining approved amount covers.
    /// </summary>
    private static async Task<int> Purchase(uint itemId, int quantity, int unitsPerTrade, int before, List<string> steps, CancellationToken ct,
                                            Approvals.Approval? approval = null, bool upTo = false, IReadOnlyCollection<uint>? payWith = null)
    {
        var target = before + quantity;
        var failures = 0;
        long? unitCost = null;
        var warned = false;
        var budget = approval?.Remaining ?? 0;
        // Gear doesn't stack: a gil shop takes it one piece per purchase.
        var stackSize = (int)await Game.Run(() => Items.StackSize(itemId)).ConfigureAwait(false);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var have = await Game.Run(() => Items.CountReceived(itemId)).ConfigureAwait(false);
            if (have >= target) return have - before;
            var remainingUnits = (int)Math.Ceiling((target - have) / (double)unitsPerTrade);
            var batch = ShopMenu.BatchSize(remainingUnits, stackSize, MaxBatch);
            if (approval is not null)
            {
                batch = unitCost is { } cost ? (int)Math.Min(batch, budget / Math.Max(1, cost)) : 1;
                if (batch <= 0)
                {
                    steps.Add($"Approval {approval.Id} has {budget:N0} {Items.Name(approval.CurrencyId)} left, not enough for another one.");
                    return have - before;
                }
                // Once the unit cost is known, never ask the shop for more than the currency in hand pays for.
                if (unitCost is { } each)
                {
                    var owned = await Game.Run(() => CurrencyCount(approval.CurrencyId)).ConfigureAwait(false);
                    var affordable = (int)Math.Min(int.MaxValue, owned / Math.Max(1, each));
                    if (affordable <= 0)
                    {
                        var note = $"{owned:N0} {Items.Name(approval.CurrencyId)} left, {each:N0} each: bought {have - before} of {quantity}.";
                        if (upTo) { steps.Add($"Not enough for another one; {note}"); return have - before; }
                        throw new ToolException($"Not enough {Items.Name(approval.CurrencyId)}: {note} (up_to=true buys as many as it covers).");
                    }
                    batch = Math.Min(batch, affordable);
                }
            }
            var currencyBefore = approval is null ? 0 : await Game.Run(() => CurrencyCount(approval.CurrencyId)).ConfigureAwait(false);

            var fired = await Game.Run(() => BuyBatch(itemId, batch, payWith)).ConfigureAwait(false);
            if (fired is not null) throw new ToolException(fired);
            steps.Add($"Buying {batch * unitsPerTrade}.");

            // Confirm dialogs and wait for the items to arrive.
            var deadline = DateTime.UtcNow.AddSeconds(8);
            var arrived = false;
            var handedIn = 0;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                var (warning, now, filled) = await Game.Run(() => (ConfirmDialogs(), Items.CountReceived(itemId), HandInRequest(handedIn))).ConfigureAwait(false);
                if (filled > handedIn) steps.Add($"Put the payment into slot {filled} of the item request window.");
                handedIn = filled;
                if (warning is not null && !warned)
                {
                    warned = true;
                    steps.Add($"The game warned: \"{warning.ReplaceLineEndings(" ")}\" Ticked Proceed and confirmed.");
                }
                if (now > have)
                {
                    arrived = true;
                    if (approval is not null)
                    {
                        await Task.Delay(500, ct).ConfigureAwait(false); // the currency update can trail the item
                        var spent = currencyBefore - await Game.Run(() => CurrencyCount(approval.CurrencyId)).ConfigureAwait(false);
                        if (spent <= 0)
                            throw new ToolException($"That purchase was not paid with {Items.Name(approval.CurrencyId)}, so approval {approval.Id} doesn't cover it; stopped.");
                        Approvals.Spend(approval.Id, spent);
                        budget -= spent;
                        var got = await Game.Run(() => Items.CountReceived(itemId)).ConfigureAwait(false) - have;
                        unitCost = Math.Max(1, spent / Math.Max(1, got));
                        steps.Add($"Paid {spent:N0} {Items.Name(approval.CurrencyId)} ({budget:N0} approved left).");
                    }
                    break;
                }
            }
            if (!arrived) await Game.Run(CancelRequest).ConfigureAwait(false);
            if (!arrived && ++failures >= 2)
                throw new ToolException($"The purchase didn't go through (bought {have - before} of {quantity}). The shop may have refused (stock, rank or currency).");
            await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Fires the buy callback in the open shop window. Returns an error text, or null when sent.</summary>
    private static unsafe string? BuyBatch(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (Addon("Shop") is var shop && shop != null && shop->IsVisible)
        {
            var count = (int)Value(shop, 2);
            for (var i = 0; i < count; i++)
                if (Value(shop, 14 + 427 + i) == itemId)
                {
                    Fire(shop, true, 0, i, quantity, 0);
                    return null;
                }
            return "The item is not in this gil shop's list (wrong vendor or the item isn't unlocked for you yet).";
        }
        if (Addon("GrandCompanyExchange") is var gcx && gcx != null && gcx->IsVisible)
        {
            if (GcExchange.Find(i => Value(gcx, i), itemId) is not { } row) return "The item is not on the seal exchange page that is shown.";
            if (row.CurrencyDialog) return "This seal exchange item opens a separate quantity dialog, which buy_item doesn't drive yet.";
            var rank = Svc.PlayerState.GetGrandCompanyRank(Svc.PlayerState.GrandCompany.Value);
            if (rank < row.RankNeeded) return $"Your Grand Company rank ({rank}) is too low for this item (needs rank {row.RankNeeded}).";
            // As AutoRetainer buys: 0, row, amount, then (zero, can buy, opens the currency dialog, zero, zero, zero).
            var atk = stackalloc AtkValue[9];
            for (var i = 0; i < 9; i++) atk[i] = default;
            atk[0].Type = AtkValueType.Int; atk[0].Int = 0;
            atk[1].Type = AtkValueType.Int; atk[1].Int = row.Index;
            atk[2].Type = AtkValueType.Int; atk[2].Int = row.Stackable ? quantity : 1;
            atk[4].Type = AtkValueType.Bool; atk[4].Byte = 1;
            atk[5].Type = AtkValueType.Bool; atk[5].Byte = 0;
            gcx->FireCallback(9, atk, true);
            return null;
        }
        if (Addon("InclusionShop") is var inclusion && inclusion != null && inclusion->IsVisible)
        {
            var index = InclusionIndex(inclusion, itemId);
            if (index < 0) return "The item is not on the exchange page that is shown.";
            FireMixed(inclusion, 14, (uint)index, (uint)quantity);
            return null;
        }
        foreach (var name in new[] { "ShopExchangeItem", "ShopExchangeCurrency" })
        {
            var addon = Addon(name);
            if (addon == null || !addon->IsVisible) continue;
            if (ExchangeRows.Pick(ExchangeRowsFor(itemId), payWith) is not { } row) return $"The item is not in this exchange ({name}), not paid that way.";
            Fire(addon, true, 0, row.Index, quantity, 0);
            return null;
        }
        return "No shop window is open.";
    }

    /// <summary>
    /// An exchange paid with items can ask for them in the game's item request window ("Item Request") instead of a confirmation: each
    /// requested item is put into its slot, as clicking the slot and then the item does, and then Trade is pressed. Returns how many
    /// slots are filled. Framework thread.
    /// </summary>
    private static unsafe int HandInRequest(int filled)
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || !request->AtkUnitBase.IsReady) return filled;
        var trade = AgentNpcTrade.Instance();
        if (trade == null || !trade->IsAgentActive()) return filled;
        if (request->HandOverButton != null && request->HandOverButton->IsEnabled)
        {
            VentureTools.Click(&request->AtkUnitBase, request->HandOverButton);
            return filled;
        }
        if (trade->SelectedTurnInSlot >= 0 || RetainerUi.Ready("ContextIconMenu")) return filled; // a slot's item list is still up
        if (filled >= UIState.Instance()->NpcTrade.Requests.Count) return filled;
        return RankUpHandIn.Fill(trade, filled) ? filled + 1 : filled;
    }

    /// <summary>Cancels an item request window a purchase left open (the payment was not there). Framework thread.</summary>
    private static unsafe bool CancelRequest()
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || request->CancelButton == null) return false;
        return VentureTools.Click(&request->AtkUnitBase, request->CancelButton);
    }

    // ------------------------------------------------------------------ how to pay (before travelling)

    /// <summary>
    /// The ways to buy the item at an exchange, from the game data: per exchange entry that gives it, what one trade costs (tomestones
    /// and scrips as the items they are), how much of each the player holds, the NPCs that open the exchange and the quest it still
    /// needs. The same name and price at several exchanges is one way. Framework thread.
    /// </summary>
    private static List<PaymentOption> PaymentOptions(uint itemId, ItemUseData.Data data)
    {
        var sheet = Svc.Data.GetExcelSheet<SpecialShop>();
        var options = new List<PaymentOption>();
        foreach (var shopId in data.Index.ShopsSelling(itemId))
        {
            var shop = sheet.GetRow(shopId);
            foreach (var entry in shop.Item)
            {
                var units = entry.ReceiveItems.Where(r => r.Item.RowId == itemId).Select(r => r.ReceiveCount).FirstOrDefault();
                if (units == 0) continue;
                var costs = new List<PaymentCost>();
                foreach (var cost in entry.ItemCosts)
                {
                    if (cost.ItemCost.RowId == 0 || (cost.CurrencyCost == 0 && cost.CollectabilityCost == 0)) continue;
                    var id = ItemUseData.CostItem(cost.CostType, cost.ItemCost.RowId, data);
                    if (id == 0) { costs.Clear(); break; } // a currency the running game can't name: not offered
                    costs.Add(new PaymentCost(id, Math.Max(1u, cost.CurrencyCost), Held(id, XivMcp.ItemUses.ExchangeCosts.IsHq(cost.CostType), cost.CollectabilityCost)));
                }
                if (costs.Count == 0) continue;
                var quest = entry.Quest.RowId != 0 ? entry.Quest.RowId : shop.Quest.RowId;
                options.Add(new PaymentOption(shop.Name.ExtractText().Trim() is { Length: > 0 } n ? n : $"exchange {shopId}", [shopId], units, costs,
                                              data.ShopNpcs.GetValueOrDefault(shopId) ?? [], quest != 0 && !QuestManager.IsQuestComplete(quest) ? quest : 0));
            }
        }
        return PaymentPlan.Group(options);
    }

    /// <summary>How much of a cost the player holds: gil, a currency, or the item in the bags and armoury chest. Framework thread.</summary>
    private static unsafe long Held(uint id, bool hq, ushort minCollectability)
    {
        if (id == 1) return Gil();
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        if (minCollectability > 0) return Items.CountInBags(id, minCollectability);
        if (hq) return im->GetInventoryItemCount(id, true);
        return Items.IsCurrency(id) ? Math.Max(im->GetInventoryItemCount(id), Collectables.CurrencyHeld(id)) : Items.CountReceived(id);
    }

    /// <summary>
    /// Asks the player how to pay, before travelling: one way is approved or declined, several are a choice in the approval window. A
    /// standing approval has already said it (its currency). Returns the way to pay; throws when declined.
    /// </summary>
    private static async Task<PaymentOption> ChoosePayment(string name, int quantity, PaymentDecision decision, Approvals.Approval? approval,
                                                           List<string> steps, CancellationToken ct)
    {
        string Describe(PaymentOption o) => PaymentPlan.Describe(o, quantity, Items.Name);
        if (approval is not null)
        {
            steps.Add($"Paying {Describe(decision.Options[0])}.");
            return decision.Options[0];
        }
        var details = new List<string> { $"Buy {quantity}x {name}." };
        if (decision.Kind == PaymentDecisionKind.One)
        {
            var only = decision.Options[0];
            details.Add($"Pays {Describe(only)}.");
            details.Add("Asked before going to the vendor.");
            steps.Add("Waiting for approval in game.");
            await Consent.Require($"Buy {name} with {string.Join(" and ", only.CostIds.Select(Items.Name))}?", details, ConsentTimeout, ct).ConfigureAwait(false);
            steps.Add($"Approved in game: {Describe(only)}.");
            return only;
        }
        details.Add("Pick how to pay, then approve. Asked before going to the vendor.");
        steps.Add($"Waiting in game for how to pay ({decision.Options.Count} ways).");
        var picked = decision.Options[await Consent.Choose($"How to pay for {name}?", details, decision.Options.Select(Describe).ToList(), ConsentTimeout, ct)
                                         .ConfigureAwait(false)];
        steps.Add($"You chose in game: {Describe(picked)}.");
        return picked;
    }

    /// <summary>
    /// Why the open exchange window can't sell the item the way the player chose to pay (no row paid that way, or another price than
    /// the game data says); null when it can, or for windows whose rows aren't read here (scrip pages, seals). Framework thread.
    /// </summary>
    private static unsafe string? PayingRowProblem(uint itemId, PaymentOption paying)
    {
        if (!new[] { "ShopExchangeItem", "ShopExchangeCurrency" }.Any(n => Addon(n) is var a && a != null && a->IsVisible)) return null;
        var rows = ExchangeRowsFor(itemId);
        if (rows.Count == 0) return $"The exchange that opened does not list {Items.Name(itemId)}";
        string Costs(IEnumerable<(uint Id, uint Amount)> costs) => string.Join(" and ", costs.Select(c => $"{c.Amount:N0} {Items.Name(c.Id)}"));
        if (rows.All(r => r.Costs.Count == 0))
        {
            Svc.Log.Information($"[MCP] buy_item {Items.Name(itemId)}: the shop's costs could not be read; buying as the game data says.");
            return null;
        }
        if (ExchangeRows.Pick(rows, paying.CostIds) is not { } row)
            return $"The exchange that opened does not take {Costs(paying.Costs.Select(c => (c.ItemId, c.Amount)))} for it (it asks " +
                   string.Join(", or ", rows.Select(r => Costs(r.Costs.Select(c => (c.ItemId, c.Amount)))).Where(t => t.Length > 0)) + ")";
        foreach (var cost in paying.Costs)
            if (row.Costs.FirstOrDefault(c => c.ItemId == cost.ItemId) is { } live && live.Amount != cost.Amount)
                return $"The shop asks {live.Amount:N0} {Items.Name(cost.ItemId)} per trade, not {cost.Amount:N0} as the game data says";
        return null;
    }

    /// <summary>
    /// The English text of what an NPC's menus show, keyed by the text in the game's language: its shop and topic names and the lines of
    /// its talk scripts (the same row of a talk's dialogue sheet in English). Lets the English keyword check and an English menu_option
    /// work in every language. Null when the game runs in English. Framework thread.
    /// </summary>
    private static Dictionary<string, string>? MenuEnglish(uint npcId)
    {
        if (Svc.ClientState.ClientLanguage == Dalamud.Game.ClientLanguage.English) return null;
        const Dalamud.Game.ClientLanguage En = Dalamud.Game.ClientLanguage.English;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(npcId) is not { } npc) return map;
        foreach (var data in npc.ENpcData) Visit(data, 0);
        return map;

        void Add(string? local, string? english)
        {
            if (local?.Trim() is { Length: > 0 } l && english?.Trim() is { Length: > 0 } e) map.TryAdd(l, e);
        }

        string? Name<T>(uint id, Func<T, string> text, Dalamud.Game.ClientLanguage? language = null) where T : struct, Lumina.Excel.IExcelRow<T> =>
            Svc.Data.GetExcelSheet<T>(language).GetRowOrDefault(id) is { } row ? text(row) : null;

        void Visit(Lumina.Excel.RowRef entry, int depth)
        {
            var id = entry.RowId;
            if (id == 0 || depth > 4) return;
            if (id is >= 262144 and < 327680) { Add(Name<GilShop>(id, r => r.Name.ExtractText()), Name<GilShop>(id, r => r.Name.ExtractText(), En)); return; }
            if (ItemUseData.IsSpecialShop(id)) { Add(Name<SpecialShop>(id, r => r.Name.ExtractText()), Name<SpecialShop>(id, r => r.Name.ExtractText(), En)); return; }
            if (entry.Is<PreHandler>() && entry.GetValueOrDefault<PreHandler>() is { } pre) { Visit(pre.Target, depth + 1); return; }
            if (entry.Is<TopicSelect>() && entry.GetValueOrDefault<TopicSelect>() is { } topic)
            {
                Add(topic.Name.ExtractText(), Name<TopicSelect>(id, r => r.Name.ExtractText(), En));
                foreach (var shop in topic.Shop) Visit(shop, depth + 1);
                return;
            }
            if (entry.Is<CustomTalk>() && entry.GetValueOrDefault<CustomTalk>() is { } talk)
            {
                // Its lines (menu entries among them): the same row in both languages is the same line.
                var sheetName = $"custom/{(id & 0xFFFF) / 100:D3}/{talk.Name.ExtractText()}";
                try
                {
                    var english = Svc.Data.GetExcelSheet<QuestDialogueText>(En, sheetName);
                    foreach (var line in Svc.Data.GetExcelSheet<QuestDialogueText>(null, sheetName))
                        Add(line.Value.ExtractText(), english.GetRowOrDefault(line.RowId)?.Value.ExtractText());
                }
                catch (Exception ex) { Svc.Log.Debug($"[MCP] No dialogue sheet {sheetName}: {ex.Message}"); }
                if (Svc.Data.GetSubrowExcelSheet<CustomTalkNestHandlers>().TryGetRow(talk.SpecialLinks.RowId, out var nested))
                    foreach (var handler in nested) Visit(handler.NestHandler, depth + 1);
            }
        }
    }

    /// <summary>
    /// The rows of the open exchange window (ShopExchangeItem, ShopExchangeCurrency) that give the item, with what one trade costs and
    /// what the player holds of it (the shop agent keeps three costs per row). Empty for other windows. Framework thread.
    /// </summary>
    private static unsafe List<ExchangeRow> ExchangeRowsFor(uint itemId)
    {
        var result = new List<ExchangeRow>();
        if (!new[] { "ShopExchangeItem", "ShopExchangeCurrency" }.Any(n => Addon(n) is var a && a != null && a->IsVisible)) return result;
        var agent = (AgentShop*)AgentModule.Instance()->GetAgentByInternalId(AgentId.Shop);
        if (agent == null || agent->ItemReceive == null) return result;
        var rows = agent->ItemReceiveSpan;
        var costs = agent->ItemCostSpan;
        var known = costs.Length >= rows.Length * 3;
        var currency = Addon("ShopExchangeCurrency") is var cw && cw != null && cw->IsVisible ? cw : null;
        for (var i = 0; i < rows.Length; i++)
        {
            if (rows[i].ItemId != itemId) continue;
            var list = new List<ExchangeCost>();
            for (var c = i * 3; known && c < i * 3 + 3; c++)
                if (costs[c].ItemId != 0) list.Add(new ExchangeCost(costs[c].ItemId, costs[c].ItemCount, costs[c].OwnedItemCount));
            if (list.Count == 0 && currency != null && CurrencyWindowCost(currency, i, itemId) is { } cost) list.Add(cost);
            result.Add(new ExchangeRow(i, list));
        }
        return result;
    }

    /// <summary>
    /// A tomestone exchange window (ShopExchangeCurrency) is paid in one currency for every row and does not fill the shop agent's
    /// costs: the window has the currency (value 21), how much the player holds (86), each row's name (90 + row) and price (456 + row),
    /// as read 2026-12-03 at Hismena's Poetics exchange. Null unless the row's name is the item's, so another layout is not misread.
    /// </summary>
    private static unsafe ExchangeCost? CurrencyWindowCost(AtkUnitBase* window, int row, uint itemId)
    {
        const int CurrencyIndex = 21, HeldIndex = 86, NameIndex = 90, PriceIndex = 456;
        if (PriceIndex + row >= window->AtkValuesCount) return null;
        var name = window->AtkValues[NameIndex + row] is var v &&
                   v.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8 && v.String.Value != null
            ? MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue : null;
        var currency = Value(window, CurrencyIndex);
        if (currency == 0 || name is null || !name.Equals(Items.Name(itemId), StringComparison.OrdinalIgnoreCase)) return null;
        return new ExchangeCost(currency, Value(window, PriceIndex + row), Value(window, HeldIndex));
    }

    /// <summary>What one trade of the row <see cref="BuyBatch"/> will take costs, for the approval; null when not known. Framework thread.</summary>
    private static string? ExchangeCostLine(uint itemId)
    {
        var rows = ExchangeRowsFor(itemId);
        if (ExchangeRows.Pick(rows) is not { } row) return null;
        if (row.Costs.Count == 0) return $"Exchange row {row.Index} of {rows.Count} giving it; its cost could not be read.";
        var costs = string.Join(" and ", row.Costs.Select(c => $"{c.Amount:N0} {Items.Name(c.ItemId)} (you have {c.Owned:N0})"));
        return row.Affordable ? $"One trade costs {costs}." : $"One trade costs {costs}: not enough.";
    }

    /// <summary>
    /// Confirms the shop's dialogs. A prompt that keeps OK greyed out until its "Proceed" box is ticked gets the box ticked, like the
    /// player's click, when it is one of <see cref="EquipWarnings"/> (returning its text, so the caller can say so); OK follows on a
    /// later call, once the window enabled it. Any other such prompt is answered No and stops the purchase. Framework thread.
    /// </summary>
    private static unsafe string? ConfirmDialogs()
    {
        foreach (var name in ConfirmAddons)
        {
            var dialog = Addon(name);
            if (dialog != null && dialog->IsVisible) { Fire(dialog, true, 0); return null; }
        }
        var yesno = (AddonSelectYesno*)Addon("SelectYesno");
        if (yesno == null || !yesno->AtkUnitBase.IsVisible || yesno->YesButton == null) return null;
        if (yesno->YesButton->IsEnabled) { Fire(&yesno->AtkUnitBase, true, 0); return null; }
        var box = yesno->ConfirmCheckBox;
        if (box == null || box->AtkComponentButton.AtkComponentBase.OwnerNode == null ||
            !box->AtkComponentButton.AtkComponentBase.OwnerNode->AtkResNode.IsVisible() || box->IsChecked) return null;
        if (GameWindows.YesNoPrompt() is not { } prompt) return null;
        if (!EquipWarnings.Any(row => PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(row))))
        {
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The shop asked \"{prompt.ReplaceLineEndings(" ")}\". buy_item only ticks the Proceed box of the warnings " +
                                    "that the item cannot be equipped, so it answered No. Buy it by hand if you want it anyway.");
        }
        // A mouse click ticks the box itself and then tells the window, which enables OK; the window's event alone leaves it unticked.
        box->SetChecked(true);
        if (!VentureTools.Click(&yesno->AtkUnitBase, &box->AtkComponentButton))
        {
            box->SetChecked(false);
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The shop asked \"{prompt.ReplaceLineEndings(" ")}\", and its Proceed box could not be ticked, so it answered No. " +
                                    "Buy it by hand.");
        }
        return prompt;
    }

    /// <summary>
    /// Closes the shop window and leaves the vendor's menu. A merchant's gil shop whose buyback holds what sell_to_vendor sold asks
    /// first (see <see cref="Buyback.ConfirmShopClose"/>) and stays open, throwing, when the player declines.
    /// </summary>
    private static async Task CloseShop(Permissions.Caller? caller, CancellationToken ct)
    {
        await Buyback.ConfirmShopClose(caller, ct).ConfigureAwait(false);
        for (var i = 0; i < 10; i++)
        {
            var open = await Game.Run(() =>
            {
                unsafe
                {
                    if (AnyVisible(ShopAddons) is not { } name) return false;
                    var addon = Addon(name);
                    if (name is "Shop" or "GrandCompanyExchange") Fire(addon, true, -1);
                    else addon->Close(true);
                    return true;
                }
            }).ConfigureAwait(false);
            if (!open) break;
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        // Some vendors return to their menu afterwards; leave it.
        await Task.Delay(300, ct).ConfigureAwait(false);
        await Game.Run(() =>
        {
            unsafe
            {
                if (MenuEntries(out var menu) is { } entries && menu != 0) LeaveMenu(menu, entries);
            }
            return true;
        }).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ multi-page exchanges (scrip exchange: InclusionShop)

    /// <summary>
    /// Names of the shops (SpecialShop) that sell an item, and of the exchange categories that lead to them. The exchange window
    /// names its sub-pages after these shops, so the page is found by name in the window (see <see cref="ExchangePages"/>).
    /// </summary>
    private static (HashSet<string> Shops, HashSet<string> Categories) InclusionShopNames(IReadOnlyList<uint> selling)
    {
        var sheet = Svc.Data.GetExcelSheet<SpecialShop>();
        var shops = selling.Select(id => sheet.GetRow(id).Name.ExtractText().Trim()).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = selling.ToHashSet();
        var series = Svc.Data.GetSubrowExcelSheet<InclusionShopSeries>();
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in Svc.Data.GetExcelSheet<InclusionShopCategory>())
            if (category.InclusionShopSeries.RowId != 0 && series.TryGetRow(category.InclusionShopSeries.RowId, out var subs)
                && subs.Any(s => ids.Contains(s.SpecialShop.RowId)))
                categories.Add(category.Name.ExtractText().Trim());
        return (shops, categories);
    }

    /// <summary>
    /// Refuses before travelling when every exchange that sells the item needs a quest the character hasn't done: the game leaves
    /// those pages out of the exchange window, so the item would just be missing there.
    /// </summary>
    /// <summary>
    /// How many of the item one exchange trade gives: the most any exchange selling it gives (Magicked Prisms come ten to a trade).
    /// Purchases count trades, so the last one overshoots by less than a trade; an exchange that gives fewer just takes another round.
    /// </summary>
    private static int UnitsPerTrade(uint itemId, IReadOnlyList<uint> selling)
    {
        var sheet = Svc.Data.GetExcelSheet<SpecialShop>();
        var most = 1u;
        foreach (var id in selling)
            foreach (var entry in sheet.GetRow(id).Item)
                foreach (var receive in entry.ReceiveItems)
                    if (receive.Item.RowId == itemId) most = Math.Max(most, receive.ReceiveCount);
        return (int)most;
    }

    private static bool RequireUnlocked(uint itemId, IReadOnlyList<uint> selling)
    {
        if (Svc.Data.GetExcelSheet<Item>().TryGetRow(itemId, out var item) &&
            ShopUnlocks.AlreadyLearned(Svc.Unlocks.IsItemUnlockable(item), Svc.Unlocks.IsItemUnlocked(item), item.IsUnique))
            throw new ToolException($"{item.Name.ExtractText()} is already learned, so shops won't sell it again (and it isn't needed).");
        var sheet = Svc.Data.GetExcelSheet<SpecialShop>();
        var quests = selling.Select(id => sheet.GetRow(id).Quest.RowId);
        if (ShopUnlocks.MissingQuest(quests, FishingTools.SoldForGil(itemId), QuestManager.IsQuestComplete) is not { } quest) return true;
        var questName = Svc.Data.GetExcelSheet<Quest>().TryGetRow(quest, out var row) ? row.Name.ExtractText() : $"#{quest}";
        throw new ToolException($"{Items.Name(itemId)} can't be bought yet: the exchanges that sell it need the quest \"{questName}\" " +
                                "completed first (check_quests shows where it starts).");
    }

    private static unsafe string? InclusionText(int index)
    {
        var a = Addon("InclusionShop");
        if (a == null || index >= a->AtkValuesCount) return null;
        var v = a->AtkValues[index];
        if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) return null;
        return MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
    }

    /// <summary>
    /// Selects the page and sub-page of the open exchange that show the item: goes through the window's categories (those leading to
    /// a shop that sells it first) and picks the sub-page named after that shop.
    /// </summary>
    private static async Task ShowInInclusionShop(uint itemId, IReadOnlyList<uint> selling, List<string> steps, CancellationToken ct)
    {
        bool Visible() { unsafe { var a = Addon("InclusionShop"); return a != null && InclusionIndex(a, itemId) >= 0; } }
        if (await Game.Run(Visible).ConfigureAwait(false)) return;
        var (shops, likely) = await Game.Run(() => InclusionShopNames(selling)).ConfigureAwait(false);
        var categories = await Game.Run(() => ExchangePages.Categories(InclusionText)).ConfigureAwait(false);
        var order = Enumerable.Range(0, categories.Count).OrderBy(p => likely.Contains(categories[p].Trim()) ? 0 : 1).ToList();
        foreach (var page in order)
        {
            await Game.Run(() =>
            {
                unsafe
                {
                    var a = Addon("InclusionShop");
                    if (a == null) throw new ToolException("The exchange window closed.");
                    // Keep the page dropdown in step with the selection, like a click on it.
                    for (var i = 0; i < a->UldManager.NodeListCount; i++)
                    {
                        var node = a->UldManager.NodeList[i];
                        if (node != null && (int)node->Type == 1015 && node->NodeId == 7 && node->GetAsAtkComponentNode()->Component != null)
                            ((AtkComponentDropDownList*)node->GetAsAtkComponentNode()->Component)->SelectItem(page);
                    }
                    FireMixed(a, 12, (uint)page);
                }
                return true;
            }).ConfigureAwait(false);
            await Task.Delay(700, ct).ConfigureAwait(false);
            if (await Game.Run(Visible).ConfigureAwait(false))
            {
                steps.Add($"Exchange page \"{categories[page]}\".");
                return;
            }
            var subPages = await Game.Run(() => ExchangePages.SubPages(InclusionText)).ConfigureAwait(false);
            if (ExchangePages.SubPageOf(subPages, shops) is not { } sub) continue;
            await Game.Run(() => { unsafe { FireMixed(Addon("InclusionShop"), 13, (uint)sub); } return true; }).ConfigureAwait(false);
            await Task.Delay(700, ct).ConfigureAwait(false);
            if (await Game.Run(Visible).ConfigureAwait(false))
            {
                steps.Add($"Exchange page \"{categories[page]}\", sub-page \"{subPages[sub]}\".");
                return;
            }
        }
        throw new ToolException($"{Items.Name(itemId)} is not offered on any page of this exchange"
            + (shops.Count > 0 ? $" (it is sold in: {string.Join(", ", shops)})." : "."));
    }

    // ------------------------------------------------------------------ the Grand Company seal exchange (GrandCompanyExchange)

    /// <summary>
    /// Shows the page of the open seal exchange that lists the item: clicks through the rank tabs and category tabs (Materials first)
    /// until the item list has it, as a player would.
    /// </summary>
    private static async Task ShowInGcExchange(uint itemId, List<string> steps, CancellationToken ct)
    {
        bool Visible() { unsafe { var a = Addon("GrandCompanyExchange"); return a != null && a->IsVisible && GcExchange.Find(i => Value(a, i), itemId) is not null; } }
        if (await Game.Run(Visible).ConfigureAwait(false)) return;
        var rankShown = -1;
        foreach (var (rank, category) in GcExchange.Pages())
        {
            if (rank != rankShown)
            {
                if (!await Game.Run(() => ClickGcTab(GcExchange.RankTabNode + rank)).ConfigureAwait(false))
                    throw new ToolException("The seal exchange's rank tabs could not be clicked (the window may have changed).");
                rankShown = rank;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            if (!await Game.Run(() => ClickGcTab(GcExchange.CategoryTabNode + category)).ConfigureAwait(false)) continue;
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (await Game.Run(Visible).ConfigureAwait(false))
            {
                steps.Add($"Seal exchange: rank tab {rank + 1}, category tab {category + 1}.");
                return;
            }
        }
        throw new ToolException($"{Items.Name(itemId)} is not on any page of this seal exchange.");
    }

    /// <summary>Clicks a rank or category tab (a radio button by node id) of the seal exchange. Framework thread.</summary>
    private static unsafe bool ClickGcTab(int nodeId)
    {
        var addon = Addon("GrandCompanyExchange");
        if (addon == null || !addon->IsVisible) throw new ToolException("The seal exchange window closed.");
        var node = addon->GetNodeById((uint)nodeId);
        if (node == null || (int)node->Type < 1000 || !node->IsVisible()) return false;
        var component = ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.RadioButton) return false;
        return VentureTools.Click(addon, (AtkComponentButton*)component);
    }

    /// <summary>Row of an item among the exchange's visible items (AtkValues: count at 298, item ids from 300 in steps of 18).</summary>
    private static unsafe int InclusionIndex(AtkUnitBase* addon, uint itemId)
    {
        if (addon == null) return -1;
        var count = (int)Value(addon, 298);
        for (var i = 0; i < count; i++)
            if (Value(addon, 300 + i * 18) == itemId) return i;
        return -1;
    }

    /// <summary>Fires a callback with an int command followed by uint arguments (the form these exchange windows use).</summary>
    private static unsafe void FireMixed(AtkUnitBase* addon, int command, params uint[] values)
    {
        if (addon == null) throw new ToolException("Window disappeared.");
        var atk = stackalloc AtkValue[values.Length + 1];
        atk[0] = default; atk[0].Type = AtkValueType.Int; atk[0].Int = command;
        for (var i = 0; i < values.Length; i++) { atk[i + 1] = default; atk[i + 1].Type = AtkValueType.UInt; atk[i + 1].UInt = values[i]; }
        addon->FireCallback((uint)values.Length + 1, atk, false);
    }

    // ------------------------------------------------------------------ low-level helpers

    private static unsafe AtkUnitBase* Addon(string name) => Svc.GameGui.GetAddonByName<AtkUnitBase>(name, 1);

    private static unsafe string? AnyVisible(string[] names) => names.FirstOrDefault(n => Addon(n) is var a && a != null && a->IsVisible);

    private static string OpenWindows() => string.Join(", ", new[] { "Talk", "SelectString", "SelectIconString", "SelectYesno", "Shop", "ShopExchangeItem", "ShopExchangeCurrency", "InclusionShop", "GrandCompanyExchange" }
        .Where(RetainerUi.Ready)) is { Length: > 0 } s ? s : "none";

    private static unsafe uint Value(AtkUnitBase* addon, int index)
    {
        if (index >= addon->AtkValuesCount) return 0;
        var v = addon->AtkValues[index];
        return v.Type switch { AtkValueType.UInt => v.UInt, AtkValueType.Int => (uint)v.Int, AtkValueType.Bool => v.Byte != 0 ? 1u : 0u, _ => 0 };
    }

    /// <summary>Entries of an open SelectString or SelectIconString menu.</summary>
    internal static unsafe List<string>? MenuEntries(out nint addon)
    {
        addon = 0;
        foreach (var name in new[] { "SelectIconString", "SelectString" })
        {
            if (!RetainerUi.Ready(name)) continue;
            var a = Addon(name);
            var popup = name == "SelectString" ? &((AddonSelectString*)a)->PopupMenu.PopupMenu : &((AddonSelectIconString*)a)->PopupMenu.PopupMenu;
            var list = new List<string>();
            for (var i = 0; i < popup->EntryCount; i++)
                list.Add(MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue.Trim());
            addon = (nint)a;
            return list;
        }
        return null;
    }

    internal static unsafe void FireMenu(nint addon, int index) => Fire((AtkUnitBase*)addon, true, index);

    private static unsafe void Fire(AtkUnitBase* addon, bool updateState, params int[] values)
    {
        if (addon == null) throw new ToolException("Window disappeared.");
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            atk[i] = default;
            atk[i].Type = AtkValueType.Int;
            atk[i].Int = values[i];
        }
        addon->FireCallback((uint)values.Length, atk, updateState);
    }
}

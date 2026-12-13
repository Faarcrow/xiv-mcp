using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shopping;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Buying from NPC vendors. Which shops sell an item, for what and through which NPCs comes from the game data (<see cref="ShopCatalog"/>);
/// XIV MCP travels there with MappingTheRealm, opens the shop through the NPC's menus and buys like a player would. Spending is the
/// player's decision: asked once, before travelling, for a whole list (gil only above the gil limit, or when the player set Ask).
/// </summary>
internal static partial class ShopTools
{
    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long a standing approval question stays up in game (the call that asks returns long before).</summary>
    private static readonly TimeSpan ApprovalQuestionTimeout = TimeSpan.FromMinutes(5);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private const string BuySchema = """
        {
          "type": "object",
          "properties": {
            "items": {
              "type": "array",
              "minItems": 1,
              "description": "The shopping list, one entry for a single item: names or ids, or objects.",
              "items": {
                "anyOf": [
                  { "type": "string" },
                  {
                    "type": "object",
                    "properties": {
                      "item": { "type": "string", "description": "Item name or id." },
                      "quantity": { "type": "integer", "description": "How many more (default 1)." },
                      "own": { "type": "integer", "description": "Instead of quantity: up to this many owned." },
                      "pay_with": { "type": "string", "description": "The item or currency to pay this one with." }
                    },
                    "required": ["item"]
                  }
                ]
              }
            },
            "npc": { "type": "string", "description": "A list of one item only: the vendor NPC name or id (from find_vendors) to buy from." },
            "menu_option": { "type": "string", "description": "A list of one item only: the NPC menu entry that opens the right shop, if it can't be found automatically, in the game's language or in English. For nested menus give the path, separated by '>', e.g. \"Purchase Disciple of the Hand Tools > Purchase Tools (Lv. 1-9)\". A part that matches no entry, or several, stops the purchase." },
            "pay_with": { "type": "string", "description": "The item or currency to pay with (name or id), e.g. \"Irregular Tomestone of Mendacity\" or \"gil\", for every item without its own; the player still approves in game." },
            "approval": { "type": "string", "description": "Id of a standing approval (request_spending_approval): items it covers that can be paid with its currency are paid that way without asking; it caps what can be spent." },
            "up_to": { "type": "boolean", "description": "Buy as many as the currency in hand (less what the player keeps) pays for, at most the quantity, and finish without an error when it runs out (default false: an item that can't be afforded is left out). For job steps after farming a currency whose yield varies." }
          },
          "required": ["items"]
        }
        """;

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
            Description = "Finds which NPC vendors sell an item and for what: gil shops, tomestone, scrip, seal and item exchanges.\n" +
                          "From the game data, your Grand Company's seal exchange and the FC credit exchanges included. Each way gives the cost " +
                          "of one trade, how much you hold (FC credits only while the Free Company window is open), the NPCs (zone where the " +
                          "game data places them; cannotReach when MappingTheRealm finds no way there), NPCs the story has not put up for " +
                          "you yet with when it does (notThere), and why a way can't be used yet (a quest, achievement, rank or FC right). " +
                          "Needs a logged-in character.",
            InputSchema = """
                { "type": "object", "properties": { "item": { "type": "string", "description": "Item name or id." } }, "required": ["item"] }
                """,
            Handler = async (args, ct) =>
            {
                var item = await Game.Run(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."), ItemMatch.Partial)).ConfigureAwait(false);
                var data = await ItemUseData.Get(ct).ConfigureAwait(false);
                var company = data.Catalog.CreditSales(item.RowId).Count > 0 ? await CompanyStatus.Read(open: false, ct).ConfigureAwait(false) : null;
                var options = await Game.RunLoggedIn(() => ShopOffers.For(item.RowId, data, company)).ConfigureAwait(false);
                var reach = await ShopVisit.Reach(options.SelectMany(o => o.Npcs.Take(6)), ct).ConfigureAwait(false);
                return await Game.Run(() => (object?)new
                {
                    item = new { id = item.RowId, name = item.Name.ExtractText() },
                    ways = options.Select(o => new
                    {
                        shop = o.Shop,
                        kind = o.Kind switch { ShopKind.Gil => "gil shop", ShopKind.GrandCompany => "seal exchange", ShopKind.CompanyCredits => "credit exchange", _ => "exchange" },
                        cost = o.Costs.Select(c => new
                        {
                            id = c.ItemId == PaymentOption.CompanyCredits ? (uint?)null : c.ItemId, name = Items.Name(c.ItemId), amount = c.Amount,
                            // The company's credits show only in the Free Company window, which find_vendors doesn't open.
                            youHave = c.ItemId == PaymentOption.CompanyCredits && company?.Credits is null ? (long?)null : c.Held,
                        }).ToList(),
                        perTrade = o.Units > 1 ? o.Units : (uint?)null,
                        locked = o.Locked,
                        npcs = o.Npcs.Take(6).Select(n => new
                        {
                            npc = Npcs.Name(n),
                            npcId = n,
                            zone = Npcs.Locate(n, "") is { } spot ? NavigationTools.TerritoryName(spot.Territory) : null,
                            cannotReach = reach(n) == false ? true : (bool?)null,
                        }).ToList(),
                        npcsLeftOut = o.Npcs.Count > 6 ? o.Npcs.Count - 6 : (int?)null,
                        notThere = o.Absent is { Count: > 0 } absent ? absent.Select(a => a.Why).ToList() : null,
                    }).ToList(),
                    none = options.Count == 0 ? "No NPC in the game data sells this item." : null,
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "buy_item",
            Description = "Buys a shopping list from NPC vendors and exchanges (gil, tomestones, scrips, seals, FC credits), travelling to them.\n" +
                          "It finds every way to buy each item with what you hold (gil shops first; your Grand Company's seal exchange; FC " +
                          "credit exchanges, credits and rights read from the Free Company window) and the fewest stops for the list. " +
                          "Before travelling it asks the player once in game: each item's cost, and how to pay where there are several ways " +
                          "(pay_with narrows it; a standing approval's currency decides). Gil-only lists ask only above the gil limit, or when " +
                          "the player set buy_item to Ask. Left out, saying why: learned, locked (quest, achievement, rank, FC right, zone or " +
                          "aetheryte not reached, NPC not up in the story), unaffordable, or below what the player keeps in /xivmcp. " +
                          "Nearest stop first, it travels " +
                          "with MappingTheRealm (needs 'Game & navigation'; the FC workshop with Lifestream), opens each shop through the " +
                          "NPC's menus and buys in batches of up to 99. A refused item is reported, the rest goes on; " +
                          "full bags stop the list. Any item not bought in full makes the outcome partial (nothing bought: fails); held " +
                          "('own') or learned items are fine, and with up_to so are items the currency didn't reach. A direct call with " +
                          "more than 6 items or more than one stop is refused before asking: it runs as a job step. An item no NPC sells: " +
                          "the player opens a shop selling it. 'workarounds': where XIV MCP made up for MappingTheRealm. " +
                          "Requires 'Market & purchases' in /xivmcp.",
            InputSchema = BuySchema,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another purchase is running.");
                try { return await Buy(config, compat, args, rehearse: false, ct).ConfigureAwait(false); }
                finally { Gate.Release(); }
            },
        };

        if (!Svc.PluginInterface.IsDev) yield break;

        yield return new McpTool
        {
            Available = () => config.EnableDevTools,
            Name = "rehearse_buy_item",
            Description = "Rehearses buy_item on real NPC shops up to the moment it would buy, buying nothing (development builds only).\n" +
                          "Same arguments. It plans the list, always asks in game (the window says it is a rehearsal), travels, opens each shop " +
                          "through the NPC's menus, checks the item's live row and price, then closes the shop. Teleports cost gil as usual. " +
                          "Same limits: more than 6 items or more than one stop runs as a job step.",
            InputSchema = BuySchema,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("Another purchase is running.");
                try { return await Buy(config, compat, args, rehearse: true, ct).ConfigureAwait(false); }
                finally { Gate.Release(); }
            },
        };
    }

    /// <summary>Tools for standing approvals (asking once in game for a budget of one currency).</summary>
    public static IEnumerable<McpTool> ApprovalTools(Configuration config)
    {
        yield return new McpTool
        {
            Name = "request_spending_approval",
            Description = "Asks the player in game to approve spending up to an amount of a currency, for a job that buys repeatedly.\n" +
                          "E.g. 4,000 Orange Crafters' Scrip, optionally only on given items, for a while (default 24 h). Returns within 20 " +
                          "seconds: approved, declined, or still waiting (the question stays up in game for 5 minutes; list_approvals shows the " +
                          "answer later). An approved id passed as 'approval' to buy_item or buy_from_market_board buys without asking again, " +
                          "never past the approved amount (real costs are counted). The player can revoke it in /xivmcp → Jobs. Requires " +
                          "'Market & purchases'.",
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
                var (currency, items) = await Game.Run(() => (Items.Resolve(args.String("currency") ?? throw new ToolException("'currency' is required."), ItemMatch.Exact).RowId,
                                                               args.StringList("items").Select(i => Items.Resolve(i, ItemMatch.Exact).RowId).ToList())).ConfigureAwait(false);
                var purpose = args.String("purpose") ?? "Purchases by your assistant";
                var held = await Game.Run(() => ShopOffers.Held(currency, false, 0)).ConfigureAwait(false);
                var prompt = new ApprovalPrompt
                {
                    Title = PromptParagraph.Of("Approve spending ", new PromptCell(Items.Name(currency), currency), "?"),
                    Context = purpose,
                    Facts =
                    [
                        new("Up to", (currency == 1 ? PromptText.Gil(max) : $"{PromptText.Number(max)} {Items.Name(currency)}") + " in total"),
                        new("You have", currency == 1 ? PromptText.Gil(held) : PromptText.Number(held)),
                        new("On", items.Count == 0 ? "any item" : string.Join(", ", items.Select(Items.Name))),
                        new("Valid for", $"{hours} hour{(hours == 1 ? "" : "s")}, unless you revoke it in /xivmcp → Jobs"),
                    ],
                    Source = args.Caller?.Name,
                    Timeout = ApprovalQuestionTimeout,
                };
                // The question stays up for minutes, longer than a client waits for a tool's answer: ask in the background, wait a
                // little, and return either the answer or the waiting request (list_approvals shows how it was answered).
                var validFor = TimeSpan.FromHours(hours);
                var approval = Approvals.Add(purpose, currency, max, items, validFor, args.Caller?.ApprovalOwner ?? "assistant");
                var answered = Task.Run(async () =>
                {
                    var answer = await Consent.Ask(prompt, CancellationToken.None).ConfigureAwait(false);
                    Approvals.SetAnswer(approval.Id, answer.How switch
                    {
                        PromptEnd.Approved => ApprovalAnswer.Approved,
                        PromptEnd.Declined => ApprovalAnswer.Declined,
                        _ => ApprovalAnswer.Unanswered,
                    }, validFor);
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
            Description = "Lists standing spending approvals: currency, approved and spent, items, expiry, state.\n" +
                          "Active, used up, expired or revoked.",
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
}

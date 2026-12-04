using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
            Description = "Every way to buy an item from NPCs, from the game data: gil shops, exchanges (tomestones, scrips, seals, items) and your " +
                          "Grand Company's seal exchange, each with what one trade costs, how much of it you hold, the NPCs that sell it that " +
                          "way (with their zone where the game data places them, and cannotReach when MappingTheRealm finds no way there) and why a way can't be used yet (a quest, achievement " +
                          "or rank). Needs a logged-in character.",
            InputSchema = """
                { "type": "object", "properties": { "item": { "type": "string", "description": "Item name or id." } }, "required": ["item"] }
                """,
            Handler = async (args, ct) =>
            {
                var item = await Game.Run(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
                var data = await ItemUseData.Get(ct).ConfigureAwait(false);
                var options = await Game.RunLoggedIn(() => ShopOffers.For(item.RowId, data)).ConfigureAwait(false);
                var reach = await ShopVisit.Reach(options.SelectMany(o => o.Npcs.Take(6)), ct).ConfigureAwait(false);
                return await Game.Run(() => (object?)new
                {
                    item = new { id = item.RowId, name = item.Name.ExtractText() },
                    ways = options.Select(o => new
                    {
                        shop = o.Shop,
                        kind = o.Kind switch { ShopKind.Gil => "gil shop", ShopKind.GrandCompany => "seal exchange", _ => "exchange" },
                        cost = o.Costs.Select(c => new { id = c.ItemId, name = Items.Name(c.ItemId), amount = c.Amount, youHave = c.Held }).ToList(),
                        perTrade = o.Units > 1 ? o.Units : (uint?)null,
                        locked = o.Locked,
                        npcs = o.Npcs.Take(6).Select(n => new
                        {
                            npc = ItemSourceTools.NpcName(n),
                            npcId = n,
                            zone = TriadData.Locate(n, "") is { } spot ? NavigationTools.TerritoryName(spot.Territory) : null,
                            cannotReach = reach(n) == false ? true : (bool?)null,
                        }).ToList(),
                        npcsLeftOut = o.Npcs.Count > 6 ? o.Npcs.Count - 6 : (int?)null,
                    }).ToList(),
                    none = options.Count == 0 ? "No NPC in the game data sells this item." : null,
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "buy_item",
            Description = "Buys items from NPC vendors, given as a shopping list ('items'; one entry for a single item). From the game " +
                          "data it works out every way to buy each item (gil shops first; exchanges paid with tomestones, scrips, seals or items such " +
                          "as irregular tomestones; your Grand Company's seal exchange) with what you hold, and the fewest stops that sell the whole " +
                          "list. Before travelling it asks the player once in game for the whole list: the cost of each item, and how to pay where " +
                          "an item can be bought several ways (pay_with narrows it; a standing approval's currency decides by itself). Gil-only " +
                          "lists ask only above the gil limit, or when the player set buy_item to Ask. Items that are already learned, can't be " +
                          "bought yet (a quest, achievement or rank, or no way to any NPC that sells it: a zone not unlocked, an aetheryte not attuned), can't be afforded, or would spend below the amounts the player keeps " +
                          "in /xivmcp are left out and said why. Then, nearest stop first, it travels with MappingTheRealm (needs 'Game & navigation'), " +
                          "opens each shop once through the NPC's menus (the game's own choice of handler, so every client language works), " +
                          "picks the scrip exchange's pages or the seal exchange's tabs, buys in batches of up to 99 (gear one at a time), confirms " +
                          "like a player (on the warning that an item can't be equipped it ticks Proceed; an exchange that asks for items gets them " +
                          "in its item request window), and closes the shop. An item the shop refuses is reported and the rest goes on; full bags " +
                          "stop the list. When an item of the list is not bought in full (left out, refused or short) the call fails at the end, " +
                          "saying what was bought and what was not, so a job waits; items already held ('own') or learned are fine, and with " +
                          "up_to so are items the currency did not reach. A direct call answers within about a minute, so a list of more than 6 items or more than one stop runs " +
                          "as a job step (start_job with one buy_item step); a direct call refuses it before asking. An item no shop in the game " +
                          "data sells: the player is asked to open a shop that sells it, and it is bought there. 'workarounds' names what XIV MCP did where " +
                          "MappingTheRealm falls short (picking among several vendors), when it did. Requires 'Market & purchases' in /xivmcp.",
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
            Description = "Development builds only: buy_item with the same arguments, up to the moment it would buy. It plans the list, always asks " +
                          "in game (the window says it is a rehearsal), travels, opens each shop through the NPC's menus, shows the item's page or " +
                          "tab and checks the live row and price, then closes the shop: nothing is bought (teleports cost gil as usual). For testing buy_item on real " +
                          "shops without spending. Same limits: more than 6 items or more than one stop runs as a job step.",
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
                    $"Spend up to {max:N0} {Items.Name(currency)} in total (you have {await Game.Run(() => ShopOffers.Held(currency, false, 0)).ConfigureAwait(false):N0})",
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
}

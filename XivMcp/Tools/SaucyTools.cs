using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.TripleTriad;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The Saucy integration: Triple Triad (opponents, cards, decks, playing and farming cards) and the Cactpot lotteries at the Gold
/// Saucer. Reading cards, opponents and decks works with TriadBuddy too; playing needs Saucy, which XIV MCP drives through its /saucy
/// command and its settings (see <see cref="SaucyBridge"/>). XIV MCP walks to the NPC and starts the conversation; Saucy plays.
/// </summary>
internal static class SaucyTools
{
    private const uint MgpItem = 29;
    private const uint MiniCactpotBroker = 1010445;
    private const uint JumboCactpotCashier = 1010451;
    private const int MaxFarmRuns = 200;

    public static IEnumerable<McpTool> Create(Configuration options, Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "list_triad_npcs",
            Description = "Lists Triple Triad NPC opponents: where they stand, rules, MGP fee, the cards they give and which the player has.\n" +
                          "Also whether the player beat them and whether they can be challenged (some need an unlock quest, some come and " +
                          "go with the story (notThere), some play only at certain Eorzea hours). Filter by name, zone, opponents with missing cards, or those available now.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Part of the opponent's name." },
                    "zone": { "type": "string", "description": "Part of the zone's name, e.g. \"Gold Saucer\"." },
                    "missing_cards_only": { "type": "boolean", "description": "Only opponents that give cards the player doesn't have (default false)." },
                    "available_only": { "type": "boolean", "description": "Only opponents that can be challenged right now (default false)." },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 200, "description": "At most this many (default 50)." }
                  }
                }
                """,
            Handler = async (args, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                var name = args.String("name");
                var zone = args.String("zone");
                var npcs = db.Npcs.Where(n => (name is null || n.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) &&
                                              (zone is null || n.Zone.Contains(zone, StringComparison.OrdinalIgnoreCase))).ToList();
                var missingOnly = args.Bool("missing_cards_only", false);
                var availableOnly = args.Bool("available_only", false);
                var limit = args.Int("limit", 50, 1, 200);
                return await Game.Run(() =>
                {
                    var owned = TriadData.Owned(npcs.SelectMany(n => n.RewardCards).Distinct());
                    var bags = TriadData.InBags(npcs.SelectMany(n => n.RewardCards).Distinct().Select(c => db.Cards[c]));
                    var rows = npcs.Where(n => !missingOnly || n.RewardCards.Any(c => !owned.Contains(c) && !bags.Contains(c)))
                                   .Select(n => (Npc: n, Available: TriadData.Availability(n)))
                                   .Where(r => !availableOnly || r.Available is { Unlocked: true, OpenNow: true, NotThere: null }).ToList();
                    return new
                    {
                        count = rows.Count,
                        npcs = rows.Take(limit).Select(r => new
                        {
                            id = r.Npc.TriadId, r.Npc.Name, r.Npc.Zone, x = r.Npc.MapX, y = r.Npc.MapY, r.Npc.Rules, feeMgp = r.Npc.Fee,
                            beaten = TriadData.Beaten(r.Npc.TriadId),
                            unlocked = r.Available.Unlocked,
                            unlockQuests = r.Available.Unlocked ? null : r.Available.MissingQuests,
                            hours = r.Available.Hours,
                            notThere = r.Available.NotThere,
                            availableNow = r.Available is { Unlocked: true, OpenNow: true, NotThere: null },
                            cards = r.Npc.RewardCards.Select(c => CardInfo(db.Cards[c], owned, bags)).ToList(),
                        }).ToList(),
                    };
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "list_triad_cards",
            Description = "Lists Triple Triad cards: stars, type, side numbers, whether the player owns each, and which NPCs drop it.\n" +
                          "A card waiting in the bags to be registered shows as inBags. Filter by owned / missing, name or opponent; " +
                          "source=npc keeps only cards opponents give, with a summary of how many are missing, from how many opponents and where.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "filter": { "type": "string", "enum": ["all", "owned", "missing"], "description": "Which cards (default missing)." },
                    "source": { "type": "string", "enum": ["any", "npc"], "description": "npc: only cards Triple Triad opponents give (default any)." },
                    "name": { "type": "string", "description": "Part of the card's name." },
                    "npc": { "type": "string", "description": "Only cards this opponent gives (name or part of it)." },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "description": "At most this many (default 100)." }
                  }
                }
                """,
            Handler = async (args, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                IEnumerable<TriadData.Card> cards = db.Cards.Values.OrderBy(c => c.Id);
                if (args.String("npc") is { } npcName)
                {
                    var npc = FindNpc(db, npcName);
                    cards = npc.RewardCards.Select(c => db.Cards[c]);
                }
                if (args.String("name") is { } name) cards = cards.Where(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
                var fromNpcs = args.String("source") == "npc";
                if (fromNpcs) cards = cards.Where(c => c.Npcs.Count > 0);
                var list = cards.ToList();
                var filter = args.String("filter") ?? "missing";
                var limit = args.Int("limit", 100, 1, 500);
                var npcNames = db.Npcs.ToDictionary(n => n.TriadId, n => n.Name);
                var npcZones = db.Npcs.ToDictionary(n => n.TriadId, n => n.Zone);
                return await Game.Run(() =>
                {
                    var owned = TriadData.Owned(list.Select(c => c.Id));
                    var bags = TriadData.InBags(list);
                    var rows = list.Where(c => filter switch { "owned" => owned.Contains(c.Id), "missing" => !owned.Contains(c.Id), _ => true }).ToList();
                    // For collecting: what is still to win from opponents (cards waiting in the bags are already won).
                    var toWin = fromNpcs ? rows.Where(c => !owned.Contains(c.Id) && !bags.Contains(c.Id)).ToList() : [];
                    return new
                    {
                        count = rows.Count,
                        summary = fromNpcs ? new
                        {
                            missingFromNpcs = toWin.Count,
                            opponents = toWin.SelectMany(c => c.Npcs).Distinct().Count(),
                            zones = toWin.SelectMany(c => c.Npcs).Distinct().Select(id => npcZones.GetValueOrDefault(id)).Where(z => z is not null)
                                         .GroupBy(z => z).OrderByDescending(g => g.Count()).Select(g => new { zone = g.Key, opponents = g.Count() }).ToList(),
                            waitingInBags = rows.Count(c => bags.Contains(c.Id) && !owned.Contains(c.Id)),
                        } : null,
                        ownedTotal = TriadData.Owned(db.Cards.Keys).Count,
                        cardsTotal = db.Cards.Count,
                        cards = rows.Take(limit).Select(c => new
                        {
                            c.Id, c.Name, c.Stars, c.Type, sides = new { top = c.Top, right = c.Right, bottom = c.Bottom, left = c.Left },
                            owned = owned.Contains(c.Id), inBags = bags.Contains(c.Id),
                            from = c.Npcs.Select(id => npcNames.GetValueOrDefault(id)).Where(n => n is not null).ToList(),
                        }).ToList(),
                    };
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "get_triad_decks",
            Description = "Shows the player's five saved Triple Triad decks: name and cards with stars and sides.\n" +
                          "build_triad_deck saves into deck 5.",
            Handler = async (_, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                return await Game.RunLoggedIn(() => TriadData.Decks().Select((d, i) => new
                {
                    deck = i + 1,
                    name = d.Name,
                    complete = d.Cards.All(c => c != 0),
                    cards = d.Cards.Where(c => c != 0).Select(c => db.Cards.TryGetValue(c, out var card)
                        ? (object)new { card.Id, card.Name, card.Stars, sides = new { top = card.Top, right = card.Right, bottom = card.Bottom, left = card.Left } }
                        : new { Id = (int)c, Name = "?", Stars = 0 }).ToList(),
                }).ToList()).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "set_triad_deck",
            Description = "Saves five Triple Triad cards as one of the player's decks (1-5), replacing it, optionally renamed.\n" +
                          "The game's rules apply: 5 different cards the player has, at most one 5-star card and at most two of 4 stars or more. " +
                          "Cards by name or id.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "deck": { "type": "integer", "minimum": 1, "maximum": 5, "description": "Which deck to replace." },
                    "cards": { "type": "array", "items": { "type": ["string", "integer"] }, "minItems": 5, "maxItems": 5, "description": "Five card names or ids." },
                    "name": { "type": "string", "description": "The deck's name (default: keep the current name)." }
                  },
                  "required": ["deck", "cards"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                var slot = args.Int("deck", 0, 1, 5);
                if (slot == 0) throw new ToolException("'deck' (1-5) is required.");
                var picked = (args.Node("cards")?.AsArray() ?? throw new ToolException("'cards' is required.")).Select(n =>
                {
                    var text = n?.ToString() ?? "";
                    if (int.TryParse(text, out var id))
                        return db.Cards.TryGetValue(id, out var byId) ? byId : throw new ToolException($"There is no card {id}.");
                    try { return NameMatch.Single(db.Cards.Values, text, c => c.Name); }
                    catch (ArgumentException ex) { throw new ToolException(ex.Message); }
                }).ToList();
                var name = args.String("name");
                return await Game.RunLoggedIn(() =>
                {
                    var owned = TriadData.Owned(picked.Select(c => c.Id));
                    if (TriadDeckRules.Problem(picked.Select(c => new TriadDeckCard(c.Id, c.Name, c.Stars, owned.Contains(c.Id))).ToList()) is { } problem)
                        throw new ToolException(problem);
                    TriadData.WriteDeck(slot - 1, picked.Select(c => c.Id).ToList(), name);
                    return new { deck = slot, name = TriadData.Decks()[slot - 1].Name, cards = picked.Select(c => new { c.Name, c.Stars }).ToList() };
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "build_triad_deck",
            Description = "Builds the best Triple Triad deck against an NPC opponent with Saucy's optimizer and saves it as deck 5.\n" +
                          "XIV MCP goes to the opponent and targets them, which starts the optimizer; it simulates matches with the player's " +
                          "cards and the opponent's rules for up to timeout_minutes and names the deck after them. Takes minutes: best as a job step.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "npc": { "type": "string", "description": "The opponent's name (see list_triad_npcs)." },
                    "timeout_minutes": { "type": "integer", "minimum": 1, "maximum": 15, "description": "How long the optimizer may search (default 3). It keeps the best deck found by then." }
                  },
                  "required": ["npc"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                var npc = FindNpc(db, args.String("npc") ?? throw new ToolException("'npc' is required."));
                var minutes = args.Int("timeout_minutes", 3, 1, 15);
                await RequireSaucyIdle().ConfigureAwait(false);
                var steps = new List<string>();
                var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
                await NavigationTools.GoToNpc(npc.Spot, steps, ct, workarounds: workarounds).ConfigureAwait(false);

                using var settings = await Game.Run(() => SaucyBridge.Override(
                    ("UseSimmedDeck", true), ("AlwaysBuildOptimizedDeck", true), ("SkipOptimizedDeckForBeatenOrCompletedNpcs", false),
                    ("DeckOptimizerTimeoutMinutes", minutes))).ConfigureAwait(false);
                // The optimizer starts once per newly targeted opponent: clear the target, then target them.
                await Game.Run(() => { Svc.Targets.Target = null; return true; }).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
                await Game.Run(() => Target(npc.NpcId)).ConfigureAwait(false);
                Progress("build_triad_deck", $"Building a deck against {npc.Name}");

                var started = await WaitFor(() => SaucyBridge.OptimizerBusy, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                await WaitFor(() => !SaucyBridge.OptimizerBusy, TimeSpan.FromMinutes(minutes + 2), ct).ConfigureAwait(false);
                var deck = await Game.Run(() => TriadData.Decks()[4]).ConfigureAwait(false);
                var forThisNpc = deck.Name.Contains(npc.Name, StringComparison.OrdinalIgnoreCase);
                if (!forThisNpc)
                    throw new ToolException(started
                        ? "Saucy's optimizer ran, but deck 5 is not named after this opponent. Check deck 5 with get_triad_decks."
                        : $"Saucy's optimizer did not start for {npc.Name}. It doesn't run while a match window is open or while you are moving; try again.");
                return new
                {
                    npc = npc.Name, deck = 5, name = deck.Name,
                    cards = deck.Cards.Select(c => db.Cards.TryGetValue(c, out var card) ? new { card.Name, card.Stars } : new { Name = "?", Stars = 0 }).ToList(),
                    reused = !started ? "Saucy used a deck it had built before for this opponent." : null,
                    steps,
                    workarounds = MappingTheRealmBridge.Used(workarounds),
                };
            },
        };

        yield return new McpTool
        {
            Name = "play_triple_triad",
            Description = "Plays Triple Triad matches against an NPC with Saucy, for a number of matches or until a card drops.\n" +
                          "XIV MCP goes to the NPC (with MappingTheRealm, or showing the way) and starts the match; Saucy picks the deck, plays " +
                          "and rematches. Stops after 'matches' matches, or 'until' any card drops, the player has 'card', or all the opponent's " +
                          "cards. A card in the bags waiting to be registered counts as had. Fewer matches than asked, or no card for any_card, " +
                          "makes the outcome partial. Long-running: run it as a job step. Match fees cost MGP.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "npc": { "type": "string", "description": "The opponent's name (see list_triad_npcs)." },
                    "triad_id": { "type": "integer", "description": "The opponent's id from list_triad_npcs, if two opponents share a name." },
                    "matches": { "type": "integer", "minimum": 1, "maximum": 500, "description": "With until=matches: how many matches (default 1)." },
                    "until": { "type": "string", "enum": ["matches", "any_card", "card", "all_cards"], "description": "When to stop (default matches)." },
                    "card": { "type": "string", "description": "With until=card: the card's name (it must be one this opponent gives)." },
                    "deck": { "type": ["string", "integer"], "description": "Which deck: 1-5, \"optimized\" (Saucy builds the best one into deck 5 first), or \"recommended\" (the game's pick). Default: Saucy's own setting." }
                  },
                  "required": ["npc"]
                }
                """,
            ReadOnly = false,
            Handler = (args, ct) => Play(args, ct),
        };

        yield return new McpTool
        {
            Name = "farm_triad_cards",
            Description = "Farms missing Triple Triad cards from NPCs with Saucy in a background job: one opponent, or all in turn.\n" +
                          "With 'npc': plays that opponent until the player has 'card', or all their cards. Without: collects every missing card " +
                          "opponents give, opponent to opponent (current zone first, then zone by zone, nearest next), optionally in one 'zone' " +
                          "and for at most 'max_npcs'. Opponents locked behind a quest are left out; with skip_unavailable (default true) also " +
                          "those outside their hours now. Each step plays one opponent until every card still missing from them dropped. " +
                          "Dropped cards land in the bags and join the collection only once used (registered). Watch it with wait_for_job; as a job step it adds its steps after itself.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "npc": { "type": "string", "description": "One opponent's name (see list_triad_npcs). Leave out to collect from all opponents." },
                    "card": { "type": "string", "description": "With npc: the card to get. Leave out for all of the opponent's cards." },
                    "zone": { "type": "string", "description": "Without npc: only opponents in zones whose name contains this." },
                    "max_npcs": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Without npc: at most this many opponents (default 20)." },
                    "skip_unavailable": { "type": "boolean", "description": "Without npc: leave out opponents outside their hours right now (default true)." },
                    "deck": { "type": ["string", "integer"], "description": "As in play_triple_triad: 1-5, \"optimized\" or \"recommended\"." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                if (args.String("npc") is not { } npcName) return await FarmAll(db, args, jobs(), client()).ConfigureAwait(false);
                var npc = FindNpc(db, npcName);
                await RequireUnlocked(npc).ConfigureAwait(false);
                var card = args.String("card");
                var goal = Goal(db, npc, card);
                var missing = await Game.Run(() => goal.Missing(TriadData.Owned(goal.Cards), TriadData.InBags(goal.Cards.Select(c => db.Cards[c])))).ConfigureAwait(false);
                if (missing.Count == 0) throw new ToolException(card is null ? $"You already have every card {npc.Name} gives." : $"You already have {db.Cards[goal.Cards[0]].Name}.");

                var stepArgs = new System.Text.Json.Nodes.JsonObject { ["npc"] = npc.Name, ["triad_id"] = npc.TriadId, ["until"] = card is null ? "all_cards" : "card" };
                if (card is not null) stepArgs["card"] = db.Cards[goal.Cards[0]].Name;
                if (args.Node("deck") is { } deck) stepArgs["deck"] = deck.DeepClone();
                var target = card is null ? $"{missing.Count} card{(missing.Count == 1 ? "" : "s")}" : db.Cards[goal.Cards[0]].Name;
                var launch = jobs().StartOrInsert("farm_triad_cards", $"Triple Triad: {target} from {npc.Name}",
                    [new JobManager.Step { Id = "farm", Tool = "play_triple_triad", Args = stepArgs, Note = $"Plays {npc.Name} until you have {target}" }],
                    client());
                return new
                {
                    started = launch.Started, added = launch.AddedText, npc = npc.Name, npc.Zone,
                    missing = missing.Select(c => db.Cards[c].Name).ToList(), next = launch.Next,
                };
            },
        };

        yield return new McpTool
        {
            Name = "get_saucy_stats",
            Description = "Shows Saucy's Triple Triad stats: matches played, won, lost and drawn, MGP won and cards dropped.\n" +
                          "Also whether Saucy is playing or building a deck now.",
            Handler = async (_, _) =>
            {
                var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
                return await Game.Run(() =>
                {
                    var stats = SaucyBridge.Stats();
                    var won = (Dictionary<int, int>)stats["CardsWon"]!;
                    stats["CardsWon"] = won.Select(kv => new { card = db.Cards.TryGetValue(kv.Key, out var c) ? c.Name : kv.Key.ToString(), count = kv.Value }).ToList();
                    stats["PlayingNow"] = SaucyBridge.TriadRunning;
                    stats["OptimizingDeck"] = SaucyBridge.OptimizerBusy;
                    return stats;
                }).ConfigureAwait(false);
            },
        };

        yield return new McpTool
        {
            Name = "stop_saucy",
            Description = "Stops Saucy playing Triple Triad and the travel it started (\"/saucy stop\").\n" +
                          "Refused while a job step runs: pausing or cancelling the job stops Saucy instead.",
            ReadOnly = false,
            Handler = async (_, _) =>
            {
                await Game.Run(() => { SaucyBridge.Command("stop"); return true; }).ConfigureAwait(false);
                return new { stopped = true };
            },
        };

        yield return new McpTool
        {
            Name = "play_mini_cactpot",
            Description = "Plays today's Mini Cactpot tickets at the Gold Saucer (up to 3 a day, 10 MGP each); Saucy picks the best spots.\n" +
                          "XIV MCP goes to the Mini Cactpot Broker and talks to them once per ticket. Ends when no ticket is left today.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "tickets": { "type": "integer", "minimum": 1, "maximum": 3, "description": "How many tickets to play at most (default 3)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var max = args.Int("tickets", 3, 1, 3);
                await RequireSaucyIdle().ConfigureAwait(false);
                var broker = Npcs.Locate(MiniCactpotBroker, "Mini Cactpot Broker") ?? throw new ToolException("The Mini Cactpot Broker was not found in the game data.");
                var steps = new List<string>();
                var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
                await NavigationTools.GoToNpc(broker, steps, ct, workarounds: workarounds).ConfigureAwait(false);
                var mgpBefore = await Game.Run(Mgp).ConfigureAwait(false);
                using var module = await Game.Run(() => SaucyBridge.EnableModule("MiniCactpot")).ConfigureAwait(false);
                var played = 0;
                for (var i = 0; i < max; i++)
                {
                    await Game.Run(() => Interact(MiniCactpotBroker)).ConfigureAwait(false);
                    // The board opens when a ticket is left; otherwise the broker only talks.
                    if (!await WaitFor(() => RetainerUi.Ready("LotteryDaily"), TimeSpan.FromSeconds(12), ct).ConfigureAwait(false))
                    {
                        await WaitFor(NoDialogue, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        break;
                    }
                    Progress("play_mini_cactpot", $"Ticket {i + 1}");
                    await WaitFor(() => !RetainerUi.Ready("LotteryDaily") && NoDialogue(), TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                    played++;
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                }
                var mgp = await Game.Run(Mgp).ConfigureAwait(false) - mgpBefore;
                return new
                {
                    tickets = played, mgpWon = mgp,
                    note = played < max ? "No more tickets today: the Mini Cactpot resets daily at 15:00 UTC." : null,
                    steps,
                    workarounds = MappingTheRealmBridge.Used(workarounds),
                };
            },
        };

        yield return new McpTool
        {
            Name = "play_jumbo_cactpot",
            Description = "Plays the weekly Jumbo Cactpot at the Gold Saucer with Saucy: collects last week's prizes, buys new tickets.\n" +
                          "XIV MCP goes to the Jumbo Cactpot Cashier and talks to them; Saucy collects the prizes, walks to the Jumbo Cactpot " +
                          "Broker (with vnavmesh) and buys up to 3 tickets a week (100, 150 and 200 MGP) with the 'numbers' (four digits each) or " +
                          "random ones. Without vnavmesh Saucy stops after the cashier and the player talks to the broker. Right before the " +
                          "cashier it uses a Gold Saucer VIP Card (more MGP from prizes) unless its bonus is active, per use_vip_card, else " +
                          "the /xivmcp setting (on by default).",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "numbers": { "type": "array", "items": { "type": "string" }, "maxItems": 3, "description": "Up to three 4-digit numbers, e.g. [\"0427\", \"1999\"]. Leave out for random numbers." },
                    "use_vip_card": { "type": "boolean", "description": "Use a Gold Saucer VIP Card before collecting the prizes (default: the setting in /xivmcp, on unless turned off)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                IReadOnlyList<string> numbers;
                try { numbers = JumboTickets.Parse(args.Node("numbers")?.AsArray().Select(n => n?.ToString() ?? "") ?? []); }
                catch (ArgumentException ex) { throw new ToolException(ex.Message); }
                await RequireSaucyIdle().ConfigureAwait(false);
                var cashier = Npcs.Locate(JumboCactpotCashier, "Jumbo Cactpot Cashier") ?? throw new ToolException("The Jumbo Cactpot Cashier was not found in the game data.");
                var steps = new List<string>();
                var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
                await NavigationTools.GoToNpc(cashier, steps, ct, workarounds: workarounds).ConfigureAwait(false);
                // The cashier pays out last week's prizes: the card's bonus has to be active by then.
                string? vip = null;
                if (args.Node("use_vip_card") is { } v ? v.GetValue<bool>() : options.JumboCactpotVipCard)
                    vip = await FashionTools.UseVipCard(ct).ConfigureAwait(false);
                var mgpBefore = await Game.Run(Mgp).ConfigureAwait(false);
                var settings = new List<(string, object?)> { ("JumboCactpot.NumberMode", numbers.Count > 0 ? 1 : 0) };
                for (var i = 0; i < 3; i++) settings.Add(($"JumboCactpot.Ticket{i + 1}Number", i < numbers.Count ? numbers[i] : ""));
                using var config = await Game.Run(() => SaucyBridge.Override([.. settings])).ConfigureAwait(false);
                using var module = await Game.Run(() => SaucyBridge.EnableModule("JumboCactpot")).ConfigureAwait(false);

                // Saucy does the rest: prizes at the cashier, the walk to the broker, the tickets. It is done once nothing of it
                // (dialogue, prize list, number pad, the walk) has been going for a while.
                await Game.Run(() => Interact(JumboCactpotCashier)).ConfigureAwait(false);
                steps.Add("Talking to the Jumbo Cactpot Cashier; Saucy takes over.");
                var padSeen = 0;
                long? mgpAtPad = null; // MGP when the number pad first opened: after the prizes, before the tickets
                var padOpen = false;
                var quietSince = DateTime.UtcNow;
                var deadline = DateTime.UtcNow.AddMinutes(5);
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    var (pad, busy, mgp) = await Game.Run(() =>
                    {
                        var input = RetainerUi.Ready("LotteryWeeklyInput");
                        return (input, input || !NoDialogue() || RetainerUi.Ready("LotteryWeeklyRewardList") || SaucyBridge.JumboWalking, Mgp());
                    }).ConfigureAwait(false);
                    if (pad && !padOpen)
                    {
                        mgpAtPad ??= mgp;
                        Progress("play_jumbo_cactpot", $"Ticket {++padSeen}");
                    }
                    padOpen = pad;
                    if (busy) quietSince = DateTime.UtcNow;
                    else if (DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(8)) break;
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
                var mgpEnd = await Game.Run(Mgp).ConfigureAwait(false);
                // Ticket prices rise during the week (100, 150, 200), so the MGP spent tells how many were bought.
                var spent = mgpAtPad is { } atPad ? atPad - mgpEnd : 0;
                var tickets = JumboTickets.CountFromSpent(spent);
                var prizes = (mgpAtPad ?? mgpEnd) - mgpBefore;
                return new
                {
                    tickets, mgpSpent = spent, prizesMgp = prizes > 0 ? prizes : 0, numbers = numbers.Count > 0 ? numbers : null, vipCard = vip,
                    note = tickets == 0
                        ? "No ticket was bought: this week's tickets may be used up, or Saucy did not get to the broker (it walks there with vnavmesh). " +
                          "Prizes, if any, were collected at the cashier."
                        : null,
                    steps,
                    workarounds = MappingTheRealmBridge.Used(workarounds),
                };
            },
        };
    }

    // ---------------------------------------------------------------- playing

    private static async Task<object?> Play(ToolArgs args, CancellationToken ct)
    {
        var db = await Task.Run(TriadData.Get).ConfigureAwait(false);
        var triadId = args.UInt("triad_id");
        var npc = triadId is { } id && db.Npcs.FirstOrDefault(n => n.TriadId == id) is { } exact
            ? exact
            : FindNpc(db, args.String("npc") ?? throw new ToolException("'npc' is required."));
        await RequireUnlocked(npc).ConfigureAwait(false);
        var until = args.String("until") ?? "matches";
        var matches = args.Int("matches", 1, 1, 500);
        TriadFarmGoal? goal = until switch
        {
            "card" => Goal(db, npc, args.String("card") ?? throw new ToolException("until=card needs 'card'.")),
            "all_cards" => Goal(db, npc, null),
            "matches" or "any_card" => null,
            _ => throw new ToolException("'until' must be matches, any_card, card or all_cards."),
        };
        (int[] Owned, int[] Bags) Have() => goal is null ? ([], []) :
            (TriadData.Owned(goal.Cards).ToArray(), TriadData.InBags(goal.Cards.Select(c => db.Cards[c])).ToArray());
        if (goal is not null)
        {
            var (owned, bags) = await Game.Run(Have).ConfigureAwait(false);
            if (goal.IsMet(owned, bags)) return new { npc = npc.Name, played = 0, note = "You already have the card(s) this was after." };
        }

        await RequireSaucyIdle().ConfigureAwait(false);
        var steps = new List<string>();
        var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
        await NavigationTools.GoToNpc(npc.Spot, steps, ct, workarounds: workarounds).ConfigureAwait(false);
        using var deck = await Game.Run(() => DeckSettings(args.Node("deck")?.ToString())).ConfigureAwait(false);
        // Saucy's "Farm all NPC cards once" mode, limited to the cards the player is missing, is the all-cards goal itself.
        using var missingOnly = await Game.Run(() => until == "all_cards" ? SaucyBridge.Override(("OnlyUnobtainedCards", true)) : SaucyBridge.Override()).ConfigureAwait(false);
        var before = await Game.Run(SaucyBridge.Stats).ConfigureAwait(false);

        var runs = 0;
        var totalMatches = 0;
        try
        {
            while (true)
            {
                runs++;
                // One Saucy run: a fixed number of matches, rematches until every missing card of the opponent dropped (all-cards
                // goal), or until any card drops (any card, or one card, which XIV MCP checks itself after each drop, counting
                // cards in the bags). The all-cards goal is checked after the run too, in case Saucy stopped early.
                var command = until switch
                {
                    "matches" => $"tt play {matches}",
                    "all_cards" => "tt cards all",
                    _ => "tt cards any",
                };
                await Game.Run(() =>
                {
                    // Saucy farms the cards of the opponent the player targets (when standing near), else of the last one it played:
                    // a finished last opponent ends the new run at once, and Saucy clicks the challenge away as it stops.
                    Target(npc.NpcId);
                    SaucyBridge.Command(command);
                    SaucyBridge.Command("tt go");
                    Interact(npc.NpcId);
                    return true;
                }).ConfigureAwait(false);
                steps.Add(runs == 1 ? $"Started playing {npc.Name}." : $"Playing {npc.Name} again (run {runs}).");

                var played = await WaitForRun(npc.Name, totalMatches, ct).ConfigureAwait(false);
                totalMatches += played;
                if (played == 0) throw new ToolException($"Saucy stopped before a match began. Is {npc.Name} close enough to talk to, and is the match available (some opponents need a quest or a time of day)?");
                if (goal is null) break;
                var (owned, bags) = await Game.Run(Have).ConfigureAwait(false);
                XivMcp.Jobs.CallStatus.Milestone($"{totalMatches} matches; {goal.Missing(owned, bags).Count} card(s) still missing");
                if (goal.IsMet(owned, bags)) break;
                if (runs >= MaxFarmRuns) throw new ToolException($"Still missing cards after {runs} runs; stopping so the job can be checked.");
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await Game.Run(() => { SaucyBridge.Command("stop"); return true; }).ConfigureAwait(false);
            throw;
        }

        var after = await Game.Run(SaucyBridge.Stats).ConfigureAwait(false);
        int Diff(string key) => Convert.ToInt32(after[key]) - Convert.ToInt32(before[key]);
        var wonBefore = (Dictionary<int, int>)before["CardsWon"]!;
        var cards = ((Dictionary<int, int>)after["CardsWon"]!).Where(kv => kv.Value > wonBefore.GetValueOrDefault(kv.Key))
            .Select(kv => db.Cards.TryGetValue(kv.Key, out var c) ? c.Name : kv.Key.ToString()).ToList();
        var bagsNow = await Game.Run(() => TriadData.InBags(npc.RewardCards.Select(c => db.Cards[c]))).ConfigureAwait(false);
        // Saucy's one run ended short of what was asked: fewer matches, or no card for until=any_card (the card goals loop or fail).
        var playedNow = Diff("GamesPlayedWithSaucy");
        var left = new List<LeftOut>();
        if (until == "matches" && playedNow < matches)
            left.Add(new LeftOut($"{matches - playedNow} of {matches} matches", "Saucy's run ended before them", LeftOutCodes.NotTried, matches - playedNow));
        if (until == "any_card" && cards.Count == 0)
            left.Add(new LeftOut($"a card from {npc.Name}", $"none dropped in {playedNow} matches", LeftOutCodes.Missing));
        return ToolOutcome.Of(new
        {
            npc = npc.Name,
            played = Diff("GamesPlayedWithSaucy"), won = Diff("GamesWonWithSaucy"), lost = Diff("GamesLostWithSaucy"), drawn = Diff("GamesDrawnWithSaucy"),
            mgpWon = Diff("MGPWon"), cardsDropped = cards,
            toRegister = bagsNow.Select(c => db.Cards[c].Name).ToList(),
            note = bagsNow.Count > 0 ? "Cards in your bags join the collection once you use (register) them." : null,
            steps,
            workarounds = MappingTheRealmBridge.Used(workarounds),
        }, left, () => $"Played {playedNow} matches against {npc.Name}; not done: {ToolOutcome.List(left)}.");
    }

    /// <summary>Waits until Saucy's run ends; returns the matches it finished. Progress counts from 'earlier' (matches of earlier runs).</summary>
    private static async Task<int> WaitForRun(string npc, int earlier, CancellationToken ct)
    {
        var before = await Game.Run(() => SaucyBridge.GamesPlayed).ConfigureAwait(false);
        var started = await WaitFor(() => SaucyBridge.TriadRunning, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (!started) throw new ToolException("Saucy did not start playing.");
        var lastReported = -1;
        var deadline = DateTime.UtcNow.AddHours(6);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var (running, games) = await Game.Run(() => (SaucyBridge.TriadRunning, SaucyBridge.GamesPlayed)).ConfigureAwait(false);
            var done = earlier + games - before;
            if (done != lastReported)
            {
                XivMcp.Jobs.CallStatus.Set($"Playing Triple Triad against {npc}", done, null, done == 1 ? "match" : "matches", XivMcp.Jobs.Activities.Think);
                lastReported = done;
            }
            if (!running) return await Game.Run(() => SaucyBridge.GamesPlayed - before).ConfigureAwait(false);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        throw new ToolException("Saucy has been playing for 6 hours without finishing; stopping here.");
    }

    /// <summary>Saucy settings for the chosen deck, put back after the call.</summary>
    private static IDisposable DeckSettings(string? deck) => deck?.Trim().ToLowerInvariant() switch
    {
        null or "" => SaucyBridge.Override(),
        "optimized" or "optimised" => SaucyBridge.Override(("UseSimmedDeck", true), ("AlwaysBuildOptimizedDeck", true), ("SkipOptimizedDeckForBeatenOrCompletedNpcs", false)),
        "recommended" => SaucyBridge.Override(("UseSimmedDeck", false), ("SelectedDeckIndex", -2)),
        var n when int.TryParse(n, out var slot) && slot is >= 1 and <= 5 => SaucyBridge.Override(("UseSimmedDeck", false), ("SelectedDeckIndex", slot - 1)),
        _ => throw new ToolException("'deck' must be 1-5, \"optimized\" or \"recommended\"."),
    };

    /// <summary>
    /// farm_triad_cards without an npc: one job through every opponent that still gives missing cards, in a route that keeps travel
    /// short. Locked opponents (quest) are left out, and with skip_unavailable those outside their hours.
    /// </summary>
    private static async Task<object> FarmAll(TriadData.Db db, ToolArgs args, JobManager jobs, string? client)
    {
        var zone = args.String("zone");
        var maxNpcs = args.Int("max_npcs", 20, 1, 100);
        var skipUnavailable = args.Bool("skip_unavailable", true);
        var candidates = db.Npcs.Where(n => n.RewardCards.Count > 0 && (zone is null || n.Zone.Contains(zone, StringComparison.OrdinalIgnoreCase))).ToList();
        if (candidates.Count == 0) throw new ToolException(zone is null ? "No Triple Triad opponent gives cards." : $"No Triple Triad opponent with cards in a zone matching '{zone}'.");

        var (stops, skipped, territory, position) = await Game.RunLoggedIn(() =>
        {
            var allCards = candidates.SelectMany(n => n.RewardCards).Distinct().ToList();
            var owned = TriadData.Owned(allCards);
            var bags = TriadData.InBags(allCards.Select(c => db.Cards[c]));
            var stops = new List<TriadStop>();
            var skipped = new List<object>();
            foreach (var n in candidates)
            {
                var missing = n.RewardCards.Where(c => !owned.Contains(c) && !bags.Contains(c)).ToList();
                if (missing.Count == 0) continue;
                var a = TriadData.Availability(n);
                if (!a.Unlocked) skipped.Add(new { npc = n.Name, n.Zone, reason = $"Needs a quest first: {string.Join(" or ", a.MissingQuests)}." });
                else if (a.NotThere is { } notThere) skipped.Add(new { npc = n.Name, n.Zone, reason = $"{notThere}." });
                else if (skipUnavailable && !a.OpenNow) skipped.Add(new { npc = n.Name, n.Zone, reason = $"Only plays {a.Hours}." });
                else stops.Add(new TriadStop(n.TriadId, n.Name, n.Spot.Territory, n.Zone, n.Spot.Position, missing));
            }
            return (stops, skipped, (uint)Svc.ClientState.TerritoryType, Svc.Objects.LocalPlayer?.Position ?? default);
        }).ConfigureAwait(false);

        var route = TriadFarmPlan.Order(stops, territory, position, maxNpcs);
        if (route.Count == 0)
            throw new ToolException(skipped.Count > 0
                ? $"Every opponent with missing cards is unavailable right now ({skipped.Count}); see list_triad_npcs for their quests and hours."
                : "You have every card Triple Triad opponents give" + (zone is null ? "." : $" in zones matching '{zone}'."));
        var left = TriadFarmPlan.Order(stops, territory, position).Sum(s => s.Missing.Count) - route.Sum(s => s.Missing.Count);

        var deck = args.Node("deck");
        var steps = route.Select((s, i) =>
        {
            var stepArgs = new System.Text.Json.Nodes.JsonObject { ["npc"] = s.Name, ["triad_id"] = s.Id, ["until"] = "all_cards" };
            if (deck is not null) stepArgs["deck"] = deck.DeepClone();
            return new JobManager.Step
            {
                Id = $"npc{i + 1}", Tool = "play_triple_triad", Args = stepArgs,
                Note = $"{s.Name} ({s.Zone}): {string.Join(", ", s.Missing.Select(c => db.Cards[c].Name))}",
            };
        }).ToList();
        var cards = route.Sum(s => s.Missing.Count);
        var launch = jobs.StartOrInsert("farm_triad_cards", $"Triple Triad: {cards} card{(cards == 1 ? "" : "s")} from {route.Count} opponent{(route.Count == 1 ? "" : "s")}", steps, client);
        return new
        {
            started = launch.Started,
            added = launch.AddedText,
            route = route.Select(s => new { npc = s.Name, s.Zone, cards = s.Missing.Select(c => db.Cards[c].Name).ToList() }).ToList(),
            skipped = skipped.Count > 0 ? skipped : null,
            notInThisJob = left > 0 ? $"{left} more missing card(s) from opponents beyond max_npcs; start another job once this one is done." : null,
            next = launch.Next,
        };
    }

    /// <summary>Refuses an opponent that needs an unlock quest first, or that the story has not put up, naming the quest.</summary>
    private static async Task RequireUnlocked(TriadData.Npc npc)
    {
        var (unlocked, quests, notThere) = await Game.Run(() =>
        {
            var a = TriadData.Availability(npc);
            return (a.Unlocked, a.MissingQuests, a.NotThere);
        }).ConfigureAwait(false);
        if (!unlocked) throw new ToolException($"{npc.Name} can't be challenged yet: finish {string.Join(" or ", quests)} first.");
        if (notThere is not null) throw new ToolException($"{notThere}, so they can't be challenged now.");
    }

    // ---------------------------------------------------------------- helpers

    private static TriadData.Npc FindNpc(TriadData.Db db, string name)
    {
        try { return NameMatch.Single(db.Npcs, name, n => n.Name); }
        catch (ArgumentException ex) { throw new ToolException($"{ex.Message} (Triple Triad opponents: see list_triad_npcs.)"); }
    }

    private static TriadFarmGoal Goal(TriadData.Db db, TriadData.Npc npc, string? card)
    {
        try
        {
            if (card is null) return TriadFarmGoal.AllCards(npc.RewardCards);
            var match = NameMatch.Single(npc.RewardCards.Select(c => db.Cards[c]), card, c => c.Name);
            return TriadFarmGoal.ForCard(match.Id, npc.RewardCards);
        }
        catch (ArgumentException ex)
        {
            var gives = string.Join(", ", npc.RewardCards.Select(c => db.Cards[c].Name));
            throw new ToolException($"{ex.Message} {npc.Name} gives: {(gives.Length > 0 ? gives : "no cards")}.");
        }
    }

    private static object CardInfo(TriadData.Card c, HashSet<int> owned, HashSet<int> bags) =>
        new { c.Name, c.Stars, owned = owned.Contains(c.Id), inBags = bags.Contains(c.Id) };

    private static async Task RequireSaucyIdle()
    {
        var (loaded, running) = await Game.Run(() => SaucyBridge.Loaded ? (true, SaucyBridge.TriadRunning) : (false, false)).ConfigureAwait(false);
        if (!loaded) throw new ToolException("This needs Saucy. Install it from https://love.puni.sh/ment.json (add it under Dalamud settings → Experimental → Custom Plugin Repositories).");
        if (running) throw new ToolException("Saucy is already playing Triple Triad. Wait for it to finish, or use stop_saucy.");
    }

    private static long Mgp()
    {
        unsafe
        {
            var im = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
            return im == null ? 0 : im->GetInventoryItemCount(MgpItem);
        }
    }

    private static bool NoDialogue() =>
        !RetainerUi.Ready("Talk") && !RetainerUi.Ready("SelectString") && !RetainerUi.Ready("SelectYesno") && !RetainerUi.Ready("SelectIconString");

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject NearbyNpc(uint npcId) =>
        Game.NearestTargetable(o => o.BaseId == npcId) ?? throw new ToolException("The NPC is not nearby any more, or cannot be targeted.");

    private static bool Target(uint npcId)
    {
        Svc.Targets.Target = NearbyNpc(npcId);
        return true;
    }

    private static bool Interact(uint npcId)
    {
        var obj = NearbyNpc(npcId);
        unsafe
        {
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->SetHardTarget(native, false, false, 0);
            FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->InteractWithObject(native, InteractionTools.NoLineOfSightCheck);
        }
        return true;
    }

    /// <summary>Polls a condition on the framework thread until it holds (true) or the time is up (false).</summary>
    private static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Game.Run(condition).ConfigureAwait(false)) return true;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static void Progress(string tool, string text) => XivMcp.Jobs.CallStatus.Set(text, activity: XivMcp.Jobs.Activities.Think);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Deliveries;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Turning in collectables at a Collectable Appraiser for scrips: select the job tab and the item in the collectables window and trade
/// them one at a time. When a trade would go over the scrip cap the game asks first — that is answered "No" and the turn-in stops, so
/// nothing is lost. The window callbacks are the ones the window uses itself (the same values GatherBuddy Reborn uses).
/// </summary>
internal static class CollectableTools
{
    private const string Window = "CollectablesShop";

    // Scrips the appraisers pay (crafters' and gatherers' scrips).
    private static readonly uint[] Scrips = [33913, 33914, 41784, 41785];

    public static IEnumerable<McpTool> Create(Configuration config, PluginCompat compat, Func<JobManager> jobs)
    {
        yield return new McpTool
        {
            Name = "turn_in_collectables",
            Description = "Turns in collectables from the bags to a Collectable Appraiser for scrips, going to one if none is near.\n" +
                          "Without 'items', every collectable the appraiser accepts. Getting there needs 'Game & navigation': a " +
                          "MappingTheRealm route, else the player is shown the way or asked to go. When the scrips would pass their cap, " +
                          "a window in game asks first what to do with the scrips past it: spend them on an item of a scrip exchange (it " +
                          "ranks those that sell fast on the home world and those the player keeps; bought with buy_item after the " +
                          "collectables that fit, then the rest is turned in), turn the collectables in and lose them, or leave them out. " +
                          "Kept for every time, the answer isn't asked again (/xivmcp → Jobs lists it). Stops at a trade that doesn't go " +
                          "through (collectability too low). Reports scrips before, spent and after, and what is left. Collectables skipped, " +
                          "or left by the cap or a stop, make the outcome partial. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "items": { "type": "array", "items": { "type": "string" }, "description": "Only these collectables (names or ids)." },
                    "max": { "type": "integer", "description": "Turn in at most this many (default all)." },
                    "npc": { "type": "string", "description": "Appraiser NPC id, if a specific one should be used." }
                  }
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                if (!config.AllowItemsRetainers)
                    throw new ToolException("Turning in collectables is disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
                return await TurnIn(config, compat, args, jobs, ct).ConfigureAwait(false);
            },
        };
    }

    /// <summary>How the collectables go, in the overflow question's words.</summary>
    private const string Verb = "turn";

    /// <summary>A scrip the collectables pay: how many the player has, its cap, what they would bring, and what would pass the cap.</summary>
    private sealed record Scrip(uint Currency, long Have, long Max, long Gains)
    {
        public long Past => CurrencyOverflow.PastCap(Have, Gains, Max);
    }

    private static async Task<object?> TurnIn(Configuration config, PluginCompat compat, ToolArgs args, Func<JobManager> jobs, CancellationToken ct)
    {
        var max = args.Int("max", int.MaxValue, 1, int.MaxValue);
        var steps = new List<string>();
        var uses = await ItemUseData.Get(ct).ConfigureAwait(false);

        var plan = await Game.RunLoggedIn(() =>
        {
            InventoryActionTools.EnsureNotBusy();
            var only = args.StringList("items").Select(i => Items.Resolve(i, ItemMatch.Exact).RowId).ToHashSet();
            var bags = CollectablesInBags().Where(c => only.Count == 0 || only.Contains(c.ItemId)).ToList();
            if (bags.Count == 0) throw new ToolException(only.Count == 0 ? "No collectables in your bags that an appraiser accepts." : "None of those collectables are in your bags.");
            var all = AppraisersFor(uses.Catalog, bags.Select(b => b.ItemId));
            if (all.Count == 0) throw new ToolException("No NPC accepts these collectables.");
            // Only appraisers the story has put up for the player can be talked to.
            var npcs = all.Where(n => Npcs.Live(n, Npcs.Quests)).ToHashSet();
            if (npcs.Count == 0)
                throw new ToolException($"{Npcs.NotThere(all.First(), Npcs.Quests)}" +
                                        (all.Count == 1 ? ", and no other NPC accepts these collectables." : $"; the {all.Count - 1} other NPCs that accept them are not there for you yet either."));
            var batches = CollectableTurnIn.Batches(bags.Select(Pays), max);
            var scrips = batches.SelectMany(b => b.Copies).Where(c => c.Currency != 0).GroupBy(c => c.Currency).Select(g =>
            {
                var (have, cap, _) = Collectables.CurrencyRoom(g.Key);
                return new Scrip(g.Key, have, cap, g.Sum(c => (long)c.Scrips));
            }).ToList();
            return (Batches: batches, Npcs: npcs, Scrips: scrips, Before: ScripCounts());
        }).ConfigureAwait(false);

        var choices = await Approve(plan.Batches, plan.Scrips, uses, args, steps, ct).ConfigureAwait(false);

        var workarounds = await Game.Run(MappingTheRealmBridge.NewLog).ConfigureAwait(false);
        var npc = await GoToAppraiser(config, args, plan.Npcs, workarounds, steps, ct).ConfigureAwait(false);
        var traded = new Dictionary<uint, int>();
        var why = new Dictionary<uint, (string Why, string Code)>();
        var capped = new Dictionary<uint, string>();
        var spent = new Dictionary<uint, OverflowShop.Spend>();
        string? stopped;
        compat.PauseClickers();
        try
        {
            stopped = await Trades(npc, plan.Batches, choices, capped, traded, why, steps, ct).ConfigureAwait(false);
        }
        finally
        {
            await Game.Run(() => { CloseWindow(); return true; }).ConfigureAwait(false);
            compat.ResumeClickers();
        }

        // The player picked an item for the scrips past the cap: bought now, then the collectables left by the cap go.
        var buying = stopped is null ? capped.Keys.Where(c => choices.GetValueOrDefault(c) is { Way: OverflowWay.Buy }).ToList() : [];
        foreach (var currency in buying)
        {
            var item = choices[currency]!.ItemId;
            var rest = Rest(plan.Batches, traded).Where(b => b.Copies[0].Currency == currency).ToList();
            try
            {
                var (price, have, cap) = await Game.RunLoggedIn(() => (OverflowShop.Sells(currency, uses).GetValueOrDefault(item), Collectables.CurrencyHeld(currency),
                                                                       Collectables.CurrencyRoom(currency).Max)).ConfigureAwait(false);
                if (price == 0) throw new ToolException($"{Items.Name(item)} isn't sold to you for {Items.Name(currency)} now");
                var count = CurrencyOverflow.ToBuy(CurrencyOverflow.PastCap(have, rest.SelectMany(b => b.Copies).Sum(c => (long)c.Scrips), cap), price);
                spent[currency] = await OverflowShop.Buy(item, count, price, currency, () => Collectables.CurrencyHeld(currency), args, jobs, steps, ct).ConfigureAwait(false);
            }
            catch (ToolException e)
            {
                foreach (var b in rest) why[b.ItemId] = ($"the scrips would pass the cap, and buying {Items.Name(item)} with them first failed: {e.Message.TrimEnd('.')}", LeftOutCodes.PastCap);
                continue;
            }
            capped.Remove(currency);
            npc = await GoToAppraiser(config, args, plan.Npcs, workarounds, steps, ct).ConfigureAwait(false);
            compat.PauseClickers();
            try
            {
                stopped = await Trades(npc, rest, choices, capped, traded, why, steps, ct, afterBuying: true).ConfigureAwait(false);
            }
            finally
            {
                await Game.Run(() => { CloseWindow(); return true; }).ConfigureAwait(false);
                compat.ResumeClickers();
            }
            if (stopped is not null) break;
        }

        var after = await Game.Run(() => (Scrips: ScripCounts(), Left: CollectablesInBags())).ConfigureAwait(false);
        var left = Rest(plan.Batches, traded).Select(b => why.TryGetValue(b.ItemId, out var w)
                ? new LeftOut(Items.Name(b.ItemId), w.Why, w.Code, b.Copies.Count)
                : new LeftOut(Items.Name(b.ItemId), "not tried: the turn-in stopped at an earlier item", LeftOutCodes.NotTried, b.Copies.Count)).ToList();
        var result = new
        {
            turnedIn = traded.Select(t => new { item = Items.Name(t.Key), count = t.Value }).ToList(),
            scrips = Scrips.Where(s => plan.Before[s] != after.Scrips[s] || after.Scrips[s] > 0)
                .Select(s => new
                {
                    currency = Items.Name(s),
                    before = plan.Before[s],
                    spent = spent.TryGetValue(s, out var x) && x.Spent > 0 ? new { on = $"{x.Quantity}x {x.Item}", scrips = x.Spent } : null,
                    after = after.Scrips[s],
                }).ToList(),
            stopped,
            left = after.Left.GroupBy(c => c.ItemId).Select(g => new { item = Items.Name(g.Key), count = g.Count() }).ToList(),
            steps,
            workarounds = MappingTheRealmBridge.Used(workarounds),
        };
        return ToolOutcome.Of(result, left, () => $"Turned in {traded.Values.Sum()}; not turned in: {ToolOutcome.List(left)}.");
    }

    /// <summary>
    /// The scrips a turn-in later in a job would bring (S79), per scrip: now, the cap, and the gains from the collectables in the bags
    /// (each copy's tier) and those <paramref name="crafted"/> adds (item, copies, the collectability each is certain to reach).
    /// <paramref name="only"/>: the turn-in's 'items' (null: every collectable an appraiser takes). Framework thread.
    /// </summary>
    internal static Dictionary<uint, (long Now, long Max, long Gains)> PlannedScrips(IEnumerable<(uint ItemId, int Copies, int Collectability)> crafted,
                                                                                   IReadOnlySet<uint>? only)
    {
        var copies = CollectablesInBags().Concat(crafted.Where(c => c.Collectability > 0)
                .SelectMany(c => Enumerable.Repeat(new Collectable(c.ItemId, c.Collectability), Math.Max(0, c.Copies))))
            .Where(c => only is null || only.Contains(c.ItemId));
        return copies.Select(Pays).Where(p => p.Currency != 0 && p.Scrips > 0).GroupBy(p => p.Currency).ToDictionary(g => g.Key, g =>
        {
            var (have, max, _) = Collectables.CurrencyRoom(g.Key);
            return (have, max, g.Sum(p => (long)p.Scrips));
        });
    }

    /// <summary>What each copy pays: the scrip and the reward of the tier its collectability reaches. Framework thread.</summary>
    private static CollectablePay Pays(Collectable c) => Collectables.RewardFor(c.ItemId) is { } r
        ? new CollectablePay(c.ItemId, c.Collectability, r.CurrencyItemId,
                             CollectableTurnIn.Scrips(c.Collectability, r.LowCollectability, r.MidCollectability, r.HighCollectability, r.LowReward, r.MidReward, r.HighReward))
        : new CollectablePay(c.ItemId, c.Collectability, 0, 0);

    /// <summary>What is left of the turn-ins after these trades: each item's copies not traded yet.</summary>
    private static List<(uint ItemId, List<CollectablePay> Copies)> Rest(IEnumerable<(uint ItemId, List<CollectablePay> Copies)> batches, Dictionary<uint, int> traded) =>
        batches.Select(b => (b.ItemId, Copies: b.Copies.Skip(traded.GetValueOrDefault(b.ItemId)).ToList())).Where(b => b.Copies.Count > 0).ToList();

    /// <summary>
    /// Settles what to do with each scrip past its cap: the player's saved answer when it can be followed now, else a question in a
    /// window in game, which also lists the turn-ins. The window shows only for a question, or when the player set the tool to Ask.
    /// The answer per scrip (none for one that stays under its cap).
    /// </summary>
    private static async Task<Dictionary<uint, OverflowChoice?>> Approve(List<(uint ItemId, List<CollectablePay> Copies)> batches, List<Scrip> scrips, ItemUseData.Data data,
                                                                        ToolArgs args, List<string> steps, CancellationToken ct)
    {
        var choices = new Dictionary<uint, OverflowChoice?>();
        var asked = new List<(Scrip Scrip, List<OverflowBuy> Options, string World)>();
        var notes = new List<string>();
        var savedText = new Dictionary<uint, string>();
        foreach (var s in scrips.Where(s => s.Past > 0))
        {
            var name = await Game.Run(() => Items.Name(s.Currency)).ConfigureAwait(false);
            if (OverflowShop.Saved(s.Currency) is { } saved)
            {
                var (whyNot, text) = await Game.RunLoggedIn(() => (OverflowShop.WhyNot(saved, s.Currency, s.Past, data),
                    OverflowShop.Describe(saved, Verb, s.Past, OverflowShop.Sells(s.Currency, data).GetValueOrDefault(saved.ItemId)))).ConfigureAwait(false);
                if (whyNot is null)
                {
                    choices[s.Currency] = saved;
                    savedText[s.Currency] = text;
                    continue;
                }
                notes.Add($"For {name} past the cap you chose every time to {await Game.Run(() => OverflowShop.Describe(saved, Verb)).ConfigureAwait(false)}, but {whyNot}: pick for this time.");
            }
            XivMcp.Jobs.CallStatus.Set($"Pricing what {name} buys", null, null, null, XivMcp.Jobs.Activities.Deliver);
            var (options, world, noPrices) = await OverflowShop.Options(s.Currency, s.Past, data, ct).ConfigureAwait(false);
            if (noPrices is not null) notes.Add($"Market prices couldn't be read ({noPrices.TrimEnd('.')}), so only items you keep are offered for {name}.");
            asked.Add((s, options, world));
        }
        if (!args.MustAsk && asked.Count == 0)
        {
            foreach (var (currency, text) in savedText) steps.Add($"{await Game.Run(() => Items.Name(currency)).ConfigureAwait(false)} past the cap: {text} (your saved choice).");
            return choices;
        }

        var count = batches.Sum(b => b.Copies.Count);
        var (table, facts, questions) = await Game.Run(() =>
        {
            var table = new PromptTable([new("Item"), new("Pays"), new("Scrips", PromptAlign.Right)],
                batches.Select(b => (IReadOnlyList<PromptCell>)
                [
                    new PromptCell(Items.Name(b.ItemId), b.ItemId, Count: b.Copies.Count),
                    b.Copies[0].Currency == 0 ? "nothing known" : new PromptCell(Items.Name(b.Copies[0].Currency), b.Copies[0].Currency),
                    PromptText.Number(b.Copies.Sum(c => (long)c.Scrips)),
                ]).ToList(), "To turn in");
            var facts = scrips.Select(s => new PromptFact(Items.Name(s.Currency),
                $"{PromptText.Number(s.Have)} of {PromptText.Number(s.Max)}, {PromptText.Number(s.Have + s.Gains)} after" +
                (s.Past > 0 ? $": {PromptText.Number(s.Past)} past the cap" + (savedText.TryGetValue(s.Currency, out var t) ? $", {t} (your saved choice)" : "") : ""))).ToList();
            var questions = asked.SelectMany(a => OverflowShop.Questions(a.Scrip.Currency, a.Scrip.Past, a.Options, a.World, Verb)).ToList();
            return (table, facts, questions);
        }).ConfigureAwait(false);
        var buys = asked.Count > 0 || choices.Values.Any(c => c?.Way == OverflowWay.Buy);
        var prompt = new ApprovalPrompt
        {
            Title = $"Turn in {count} collectable{(count == 1 ? "" : "s")}?",
            Context = notes.Count > 0 ? string.Join(" ", notes) : null,
            Facts = facts,
            Sections = [table],
            Choices = questions,
            IfApproved = buys ? "Anything bought with scrips is bought after the collectables that fit are turned in, then the rest follow." : null,
            Source = args.Caller?.Name,
            Timeout = ConsentTimeout,
        };
        steps.Add("Waiting for approval in game.");
        var answer = (await Consent.Ask(prompt, ct).ConfigureAwait(false)).OrThrow();
        steps.Add("Approved in game.");
        for (var i = 0; i < asked.Count; i++)
        {
            var (s, options, _) = asked[i];
            var choice = OverflowShop.Picked(answer.Picks[2 * i], options);
            var keep = answer.Picks[2 * i + 1] == 1;
            choices[s.Currency] = choice;
            steps.Add(await Game.Run(() =>
            {
                if (keep) OverflowShop.Keep(s.Currency, choice, Verb);
                var price = options.FirstOrDefault(o => o.ItemId == choice.ItemId)?.Price ?? 0;
                return $"{Items.Name(s.Currency)} past the cap: {OverflowShop.Describe(choice, Verb, s.Past, price)}{(keep ? " (kept for every time)" : "")}.";
            }).ConfigureAwait(false));
        }
        foreach (var (currency, text) in savedText) steps.Add($"{await Game.Run(() => Items.Name(currency)).ConfigureAwait(false)} past the cap: {text} (your saved choice).");
        return choices;
    }

    private static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Goes to an appraiser unless one is near (a route, else the player is shown the way or asked to go); the one in reach.</summary>
    private static async Task<(uint NpcId, ulong ObjectId)> GoToAppraiser(Configuration config, ToolArgs args, HashSet<uint> npcs, Integrations.WorkaroundLog workarounds,
                                                                           List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => NearbyAppraiser(npcs)).ConfigureAwait(false) is { } near) return near;
        if (!config.AllowGameNavigation) throw new ToolException("No Collectable Appraiser nearby and 'Game & navigation' is off; go to one first.");
        var spot = await AppraiserSpot(args.UInt("npc"), npcs, workarounds, ct).ConfigureAwait(false);
        if (spot is not null) await NavigationTools.GoToNpc(spot, steps, ct, workarounds: workarounds).ConfigureAwait(false);
        else await AskForAppraiser(npcs, steps, ct).ConfigureAwait(false);
        return await Game.Run(() => NearbyAppraiser(npcs)).ConfigureAwait(false) ?? throw new ToolException("Arrived, but no appraiser is in reach.");
    }

    /// <summary>
    /// Opens the appraiser's window and trades each batch's copies. A scrip whose cap the game warns about is left for the rest of the
    /// call (<paramref name="capped"/>, with why): its question is answered No, unless the player chose to lose the scrips past the cap and the
    /// question names that scrip. Why each item is left goes to <paramref name="why"/>. Why it all stopped (a trade that didn't go
    /// through), or null.
    /// </summary>
    private static async Task<string?> Trades((uint NpcId, ulong ObjectId) npc, IReadOnlyList<(uint ItemId, List<CollectablePay> Copies)> batches,
                                              Dictionary<uint, OverflowChoice?> choices, Dictionary<uint, string> capped, Dictionary<uint, int> traded,
                                              Dictionary<uint, (string Why, string Code)> why, List<string> steps, CancellationToken ct, bool afterBuying = false)
    {
        await OpenWindow(npc, batches.Select(b => b.ItemId), steps, ct).ConfigureAwait(false);
        var total = batches.Sum(b => b.Copies.Count);
        var done = 0;
        foreach (var (itemId, copies) in batches)
        {
            var itemName = Items.Name(itemId);
            var currency = copies[0].Currency;
            if (capped.TryGetValue(currency, out var capWhy))
            {
                why[itemId] = (capWhy, LeftOutCodes.PastCap);
                continue;
            }
            XivMcp.Jobs.CallStatus.Set($"Turning in {itemName}", done, total > 1 ? total : null, total > 1 ? "collectables" : null, XivMcp.Jobs.Activities.Deliver);
            var job = JobTab(itemId);
            if (job is null)
            {
                steps.Add($"{itemName}: no crafting/gathering job known; skipped.");
                why[itemId] = ("no crafting or gathering job known for it", LeftOutCodes.Refused);
                continue;
            }
            await Act(() => { Fire(14, (uint)job.Value); return $"Job tab {job}."; }, ct).ConfigureAwait(false);
            await Task.Delay(600, ct).ConfigureAwait(false);
            var index = await Game.Run(() => ItemIndex(itemName)).ConfigureAwait(false);
            if (index < 0)
            {
                steps.Add($"{itemName}: not in this appraiser's list; skipped.");
                why[itemId] = ("not in this appraiser's list", LeftOutCodes.Refused);
                continue;
            }
            await Act(() => { Fire(12, (uint)index); return $"Selected {itemName}."; }, ct).ConfigureAwait(false);
            await Task.Delay(600, ct).ConfigureAwait(false);

            var choice = choices.GetValueOrDefault(currency);
            for (var did = 0; did < copies.Count; did++)
            {
                ct.ThrowIfCancellationRequested();
                var before = await Game.Run(() => CountCollectable(itemId)).ConfigureAwait(false);
                if (before == 0) break;
                await Game.Run(() => { Fire(15, 0u, updateState: true); return true; }).ConfigureAwait(false);
                var (outcome, question) = await WaitForTrade(itemId, before, choice?.Way == OverflowWay.Lose ? currency : null, ct).ConfigureAwait(false);
                if (outcome == TradeOutcome.Overcap)
                {
                    steps.Add($"The game asked: \"{question}\"; answered No.");
                    capped[currency] = afterBuying ? "the scrips would still pass the cap after buying"
                        : choice?.Way == OverflowWay.Lose ? $"the game asked \"{question}\", which XIV MCP doesn't know as the scrip cap question: answered No"
                        : choice?.Way == OverflowWay.Leave ? "the scrips would pass the cap (you chose to leave it out)"
                        : "the scrips would pass the cap";
                    why[itemId] = (capped[currency], LeftOutCodes.PastCap);
                    break;
                }
                if (outcome == TradeOutcome.NoChange)
                {
                    why[itemId] = ("the trade didn't go through (collectability too low for this appraiser?)", LeftOutCodes.Failed);
                    return $"The trade of {itemName} didn't go through (collectability too low for this appraiser?).";
                }
                traded[itemId] = traded.GetValueOrDefault(itemId) + 1;
                done++;
                await Task.Delay(Random.Shared.Next(500, 800), ct).ConfigureAwait(false);
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ inventory and data

    private sealed record Collectable(uint ItemId, int Collectability);

    private static readonly Lazy<HashSet<uint>> AcceptedItems = new(() =>
        Svc.Data.GetSubrowExcelSheet<CollectablesShopItem>().SelectMany(s => s).Select(r => r.Item.RowId).Where(i => i != 0).ToHashSet());

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private static unsafe List<Collectable> CollectablesInBags()
    {
        var im = InventoryManager.Instance();
        var list = new List<Collectable>();
        foreach (var bag in Bags)
        {
            var c = im->GetInventoryContainer(bag);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s == null || s->ItemId == 0 || !s->Flags.HasFlag(InventoryItem.ItemFlags.Collectable) || !AcceptedItems.Value.Contains(s->ItemId)) continue;
                list.Add(new Collectable(s->ItemId, s->SpiritbondOrCollectability));
            }
        }
        return list;
    }

    private static int CountCollectable(uint itemId) => CollectablesInBags().Count(c => c.ItemId == itemId);

    private static unsafe Dictionary<uint, long> ScripCounts()
    {
        var im = InventoryManager.Instance();
        return Scrips.ToDictionary(s => s, s => (long)im->GetInventoryItemCount(s));
    }

    /// <summary>The window's job tab for an item: its recipe's craft type (0-7 = CRP..CUL), or 8/9/10 for MIN/BTN/FSH items.</summary>
    private static int? JobTab(uint itemId)
    {
        var recipe = Svc.Data.GetExcelSheet<Recipe>().FirstOrDefault(r => r.ItemResult.RowId == itemId);
        if (recipe.RowId != 0) return (int)recipe.CraftType.RowId;
        if (Svc.Data.GetExcelSheet<FishParameter>().Any(f => f.Item.RowId == itemId)) return 10;
        var gathering = Svc.Data.GetExcelSheet<GatheringItem>().FirstOrDefault(g => g.Item.RowId == itemId);
        if (gathering.RowId == 0) return null;
        foreach (var point in Svc.Data.GetExcelSheet<GatheringPointBase>())
            if (point.Item.Any(i => i.RowId == gathering.RowId))
                // The tabs follow the ClassJob rows: Miner (16) is tab 8, Botanist 9, Fisher 10.
                return XivMcp.Crafting.GatheringJobs.Of(point.GatheringType.RowId) is var job and not 0 ? (int)job - 8 : null;
        return null;
    }

    // ------------------------------------------------------------------ the appraiser

    /// <summary>Items each collectables shop accepts (its ShopItems groups).</summary>
    private static readonly Lazy<Dictionary<uint, HashSet<uint>>> ShopItems = new(() =>
    {
        var groups = Svc.Data.GetSubrowExcelSheet<CollectablesShopItem>();
        return Svc.Data.GetExcelSheet<CollectablesShop>().ToDictionary(s => s.RowId, s => s.ShopItems
            .Where(g => g.RowId != 0 && groups.HasRow(g.RowId))
            .SelectMany(g => groups.GetRow(g.RowId)).Select(r => r.Item.RowId).Where(i => i != 0).ToHashSet());
    });

    /// <summary>NPCs with a collectables shop that accepts any of the items (the shop catalog follows their menus and talk scripts).</summary>
    private static HashSet<uint> AppraisersFor(Shopping.ShopCatalog catalog, IEnumerable<uint> items)
    {
        var wanted = items.ToHashSet();
        return ShopItems.Value.Where(s => s.Value.Overlaps(wanted)).SelectMany(s => catalog.NpcsOf(s.Key)).ToHashSet();
    }

    private static (uint NpcId, ulong ObjectId)? NearbyAppraiser(HashSet<uint> npcs)
    {
        var obj = Game.NearestTargetable(o => npcs.Contains(o.BaseId), 40);
        return obj is null ? null : (obj.BaseId, obj.GameObjectId);
    }

    /// <summary>
    /// Without knowing where an appraiser stands: asks the player to go to one and waits (up to ten minutes) until one is in reach.
    /// </summary>
    private static async Task AskForAppraiser(HashSet<uint> npcs, List<string> steps, CancellationToken ct)
    {
        XivMcp.Util.PlayerGuide.Ask(XivMcp.Maps.PlayerGuidance.FindAppraiser, "Waiting for you to go to a Collectable Appraiser");
        steps.Add("Asked you to go to a Collectable Appraiser.");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            while (await Game.Run(() => NearbyAppraiser(npcs)).ConfigureAwait(false) is null)
                await Task.Delay(500, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ToolException("No Collectable Appraiser was in reach within 10 minutes. Ask the player to go to one, then try again.");
        }
        finally { XivMcp.Util.PlayerGuide.Done(); }
        steps.Add("You are at a Collectable Appraiser.");
    }

    /// <summary>
    /// Where to find an appraiser: the requested one, else the nearest (<see cref="XivMcp.Shopping.ShopVisit.Rank"/>), as a spot
    /// MappingTheRealm finds by id; without MappingTheRealm, one the game data places (shown the way). Null when neither works.
    /// </summary>
    private static async Task<NavigationTools.NpcSpot?> AppraiserSpot(uint? wanted, HashSet<uint> npcs, Integrations.WorkaroundLog workarounds, CancellationToken ct)
    {
        var order = wanted is { } w ? [w] : await XivMcp.Shopping.ShopVisit.Rank(npcs, ct, workarounds).ConfigureAwait(false);
        if (order.Count == 0) return null;
        if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
            return new NavigationTools.NpcSpot(order[0], Npcs.Name(order[0]), 0, 0, default, false);
        return order.Select(id => Npcs.Locate(id, Npcs.Name(id))).FirstOrDefault(s => s is not null);
    }

    // ------------------------------------------------------------------ the window

    private static async Task OpenWindow((uint NpcId, ulong ObjectId) npc, IEnumerable<uint> items, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => RetainerUi.Ready(Window)).ConfigureAwait(false)) return;
        await Game.Run(() =>
        {
            var obj = Svc.Objects.FirstOrDefault(o => o.GameObjectId == npc.ObjectId) ?? throw new ToolException("The appraiser is gone.");
            unsafe
            {
                var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
                FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->SetHardTarget(native, false, false, 0);
                FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->InteractWithObject(native, InteractionTools.NoLineOfSightCheck);
            }
            return true;
        }).ConfigureAwait(false);
        steps.Add($"Talking to {Npcs.Name(npc.NpcId)}.");
        // A menu's collectables entry, in any client language: the name of a collectables shop that takes these items, else an entry
        // whose English text (the NPC's shop names and talk lines) says collectables or trade.
        var wanted = items.ToHashSet();
        var (shopNames, english) = await Game.Run(() =>
        {
            var sheet = Svc.Data.GetExcelSheet<CollectablesShop>();
            var names = ShopItems.Value.Where(s => s.Value.Overlaps(wanted)).Select(s => sheet.GetRowOrDefault(s.Key)?.Name.ExtractText().Trim())
                .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (names, XivMcp.Shopping.ShopVisit.MenuEnglish(npc.NpcId));
        }).ConfigureAwait(false);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        var lastAction = DateTime.MinValue;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var state = await Game.Run(() =>
            {
                if (RetainerUi.Ready(Window)) return "open";
                if (DateTime.UtcNow - lastAction < TimeSpan.FromMilliseconds(800)) return null;
                if (RetainerUi.Ready("Talk")) { RetainerUi.ClickTalk(); return "talk"; }
                // Some appraisers show a menu first: pick the collectables entry.
                if (Shopping.ShopUi.MenuEntries(out var menu) is { } entries)
                {
                    var i = entries.FindIndex(e => shopNames.Contains(e.Trim()));
                    if (i < 0)
                        i = entries.FindIndex(e => (english?.GetValueOrDefault(e.Trim()) ?? e) is var en &&
                                                   (en.Contains("ollectable", StringComparison.OrdinalIgnoreCase) || en.Contains("Trade", StringComparison.OrdinalIgnoreCase)));
                    if (i < 0) throw new ToolException($"Unexpected menu: {string.Join(" | ", entries)}");
                    Shopping.ShopUi.FireMenu(menu, i);
                    return "menu";
                }
                return null;
            }).ConfigureAwait(false);
            if (state == "open") { steps.Add("Collectables window open."); await Task.Delay(500, ct).ConfigureAwait(false); return; }
            if (state is not null) lastAction = DateTime.UtcNow;
        }
        throw new ToolException("The collectables window didn't open.");
    }

    /// <summary>Position of an item among the window's entries (group headers skipped), by its label; -1 if missing.</summary>
    private static unsafe int ItemIndex(string itemName)
    {
        var addon = Addon();
        if (addon == null) return -1;
        AtkComponentTreeList* list = null;
        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node != null && (int)node->Type == 1028 && node->NodeId == 28 && node->GetAsAtkComponentNode()->Component != null)
                list = (AtkComponentTreeList*)node->GetAsAtkComponentNode()->Component;
        }
        if (list == null) return -1;
        var index = 0;
        for (var i = 0; i < list->Items.Count; i++)
        {
            var item = list->Items[i].Value;
            if (item == null) continue;
            var type = item->UIntValues.Count > 0 ? item->UIntValues[0] & 0xF : 0;
            if (type is 2 or 4) continue; // group headers
            var label = item->StringValues.Count > 0 ? SeString.Parse(item->StringValues[0].Value).TextValue : "";
            if (label.Contains(itemName, StringComparison.OrdinalIgnoreCase)) return index;
            index++;
        }
        return -1;
    }

    private enum TradeOutcome { Traded, Overcap, NoChange }

    /// <summary>
    /// After Trade: the collectable leaves the bags, or the game asks first because the scrips would pass the cap. That question is
    /// answered Yes only when the player chose to lose the scrips past the cap and it names that scrip (<paramref name="lose"/>);
    /// otherwise No, nothing lost. The question's text comes back with Overcap.
    /// </summary>
    private static async Task<(TradeOutcome Outcome, string? Question)> WaitForTrade(uint itemId, int before, uint? lose, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
            var result = await Game.Run(() =>
            {
                if (GameWindows.YesNoPrompt() is { } question)
                {
                    var yes = lose is { } scrip && question.Contains(Items.Name(scrip), StringComparison.OrdinalIgnoreCase);
                    unsafe { Fire(Svc.GameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1), yes ? 0 : 1); }
                    return yes ? ((TradeOutcome, string?)?)null : (TradeOutcome.Overcap, question);
                }
                return CountCollectable(itemId) < before ? (TradeOutcome.Traded, null) : null;
            }).ConfigureAwait(false);
            if (result is { } r) return r;
        }
        return (TradeOutcome.NoChange, null);
    }

    private static async Task Act(Func<string> action, CancellationToken ct)
    {
        await Game.Run(() =>
        {
            if (!RetainerUi.Ready(Window)) throw new ToolException("The collectables window closed.");
            return action();
        }).ConfigureAwait(false);
        await Task.Delay(200, ct).ConfigureAwait(false);
    }

    private static unsafe AtkUnitBase* Addon() => Svc.GameGui.GetAddonByName<AtkUnitBase>(Window, 1);

    private static unsafe void CloseWindow()
    {
        var addon = Addon();
        if (addon == null || !addon->IsVisible) return;
        Fire(addon, -1);
        addon->Close(true);
    }

    /// <summary>Fires the collectables window callback (an int command and a uint argument), like its own buttons do.</summary>
    private static unsafe void Fire(int command, uint value, bool updateState = false)
    {
        var addon = Addon();
        if (addon == null) throw new ToolException("The collectables window closed.");
        var atk = stackalloc AtkValue[2];
        atk[0] = default; atk[0].Type = AtkValueType.Int; atk[0].Int = command;
        atk[1] = default; atk[1].Type = AtkValueType.UInt; atk[1].UInt = value;
        addon->FireCallback(2, atk, updateState);
    }

    private static unsafe void Fire(AtkUnitBase* addon, int value)
    {
        var atk = stackalloc AtkValue[1];
        atk[0] = default; atk[0].Type = AtkValueType.Int; atk[0].Int = value;
        addon->FireCallback(1, atk, true);
    }
}

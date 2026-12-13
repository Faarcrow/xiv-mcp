using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Tools;
using XivMcp.Util;
using static XivMcp.Shopping.ShopUi;
using static XivMcp.Util.GameWindows;

namespace XivMcp.Shopping;

/// <summary>One stop of a purchase: getting to the NPC, opening the right shop window, buying, closing.</summary>
internal static class ShopVisit
{
    private const int MaxBatch = 99;

    // ------------------------------------------------------------------ where to go

    /// <summary>
    /// The NPCs nearest first: those loaded around the character (by distance), then MappingTheRealm's closest by travel cost of those
    /// the game data places (the Level sheet), the rest of those in the player's zone, then area, then the others; NPCs the game data
    /// does not place (many city vendors) come last. A pick MappingTheRealm made among several is the nearest_vendor workaround (it
    /// cannot rank NPCs by id itself).
    /// </summary>
    public static async Task<List<uint>> Rank(IReadOnlyCollection<uint> npcs, CancellationToken ct, Integrations.WorkaroundLog? workarounds = null)
    {
        var (loaded, here, area) = await Game.Run(() => (npcs
            .Select(n => (Npc: n, Distance: Game.NearestTargetable(o => o.BaseId == n) is { } near ? Game.DistanceToPlayer(near.Position) : null))
            .Where(x => x.Distance is not null).OrderBy(x => x.Distance).Select(x => x.Npc).ToList(),
            (uint)Svc.ClientState.TerritoryType, AreaOf(Svc.ClientState.TerritoryType))).ConfigureAwait(false);
        var pool = await Task.Run(() => npcs.Except(loaded).Select(n => (Npc: n, Spot: Npcs.Locate(n, ""))).Where(x => x.Spot is not null)
            .OrderBy(x => x.Spot!.Territory == here ? 0 : area != 0 && AreaOf(x.Spot.Territory) == area ? 1 : 2).ThenBy(x => x.Npc).ToList(), ct).ConfigureAwait(false);
        var order = new List<uint>(loaded);
        for (var i = 0; i < 4 && pool.Count > 1; i++)
        {
            var at = await MappingTheRealmBridge.Closest(pool.Select(p => (p.Spot!.Territory, p.Spot.Position)).ToArray(), ct).ConfigureAwait(false);
            if (at < 0) break;
            if (i == 0) workarounds?.Used(Integrations.MappingTheRealmWorkarounds.NearestVendor);
            order.Add(pool[at].Npc);
            pool.RemoveAt(at);
        }
        order.AddRange(pool.Select(p => p.Npc));
        order.AddRange(npcs.Except(order).OrderBy(n => n));
        return order;
    }

    /// <summary>
    /// Whether MappingTheRealm has a way to each of these NPCs, asked once per zone the game data places them in (its transport graph:
    /// unlocked zones, attuned aetherytes; the player's own zone is taken as reachable): false for no way, null when not known (an NPC
    /// the game data does not place, more than <see cref="ReachZones"/> zones, or no MappingTheRealm).
    /// </summary>
    public static async Task<Func<uint, bool?>> Reach(IEnumerable<uint> npcs, CancellationToken ct)
    {
        var here = await Game.Run(() => (uint)Svc.ClientState.TerritoryType).ConfigureAwait(false);
        var places = await Task.Run(() => npcs.Distinct().Select(n => (Npc: n, Spot: Npcs.Locate(n, ""))).Where(x => x.Spot is not null)
            .ToDictionary(x => x.Npc, x => (x.Spot!.Territory, x.Spot.Position)), ct).ConfigureAwait(false);
        var zones = new Dictionary<uint, bool?> { [here] = true };
        foreach (var (territory, position) in places.Values.GroupBy(p => p.Territory).Select(g => g.First()).Where(p => p.Territory != here).Take(ReachZones))
            zones[territory] = await MappingTheRealmBridge.CanReach(territory, position, ct).ConfigureAwait(false);
        return npc => places.TryGetValue(npc, out var p) && zones.TryGetValue(p.Territory, out var reach) ? reach : null;
    }

    /// <summary>The area a zone belongs to (PlaceNameZone: La Noscea for Limsa's districts), 0 when unknown.</summary>
    private static uint AreaOf(uint territory) => Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceNameZone.RowId ?? 0;

    /// <summary>At most this many zones are asked about per purchase (Grade 8 Dark Matter alone sells in dozens).</summary>
    private const int ReachZones = 40;

    /// <summary>
    /// Travels into reach of the NPC: MappingTheRealm finds it by id; without it, a spot the game data has is shown the way. The
    /// workshop's mammet is reached through the free company's house instead. <paramref name="workarounds"/> counts MappingTheRealm's.
    /// </summary>
    public static async Task GoTo(uint npc, bool navigation, List<string> steps, CancellationToken ct, Integrations.WorkaroundLog? workarounds = null)
    {
        if (await Game.Run(() => ShopWindows.Open() is not null ||
                                 Game.NearestTargetable(o => o.BaseId == npc, 4) is not null).ConfigureAwait(false)) return;
        var name = Npcs.Name(npc);
        if (!navigation) throw new ToolException($"{name} is not nearby and 'Game & navigation' is off; go there first.");
        if (npc == CreditShop.WorkshopMammet)
            await NavigationTools.GoToWorkshopNpc(npc, name, steps, ct).ConfigureAwait(false);
        else if (await Game.Run(() => MappingTheRealmBridge.Available).ConfigureAwait(false))
            await NavigationTools.GoToNpc(new NavigationTools.NpcSpot(npc, name, 0, 0, default, false), steps, ct, workarounds: workarounds).ConfigureAwait(false);
        else if (Npcs.Locate(npc, name) is { } spot)
            await NavigationTools.GoToNpc(spot, steps, ct, workarounds: workarounds).ConfigureAwait(false);
        else
            throw new ToolException($"Travelling to {name} needs MappingTheRealm (the game data does not say where {name} stands). Go there, then call again.");
    }

    // ------------------------------------------------------------------ opening the shop

    /// <summary>
    /// Talks to the NPC and opens the shop window behind <paramref name="access"/>. The NPC's first menu is answered by the game's own
    /// handler choice (its selector, by handler id: no menu text, so every client language works); menus after it (a topic menu, a
    /// talk script's menu) by the names the game data gives the shop and its topics, with the English text of a talk line deciding
    /// where nothing else does. <paramref name="menuPath"/> (menu_option) comes first; the parts it matched are added to <paramref name="matched"/>.
    /// </summary>
    public static async Task<IShopWindow> Open(ShopAccess access, string npcName, IReadOnlyList<string> menuPath, List<string> matched,
                                               List<string> steps, CancellationToken ct)
    {
        using var opening = XivMcp.Jobs.CallStatus.Push($"Opening {npcName}'s shop", XivMcp.Jobs.Activities.Talk);
        if (await Game.Run(ShopWindows.Open).ConfigureAwait(false) is { } already)
        {
            matched.AddRange(menuPath); // no menu to go through
            return already;
        }
        var (names, english) = await Game.Run(() => (PathNames(access), MenuEnglish(access.Npc))).ConfigureAwait(false);
        // A vendor that won't trade yet says why in the chat log (e.g. a gemstone trader before the zone's contribution is done).
        using var feedback = new GameCommands.Feedback();
        var npc = await Game.RunLoggedIn(() =>
        {
            var o = Game.NearestTargetable(o => o.BaseId == access.Npc) ?? throw new ToolException($"{npcName} is not nearby.");
            InteractionTools.Interact(o.Address);
            return o.Address;
        }).ConfigureAwait(false);
        steps.Add($"Talking to {npcName}.");

        // Like interact_with_object: when the vendor does not answer, talk again, then from right next to them.
        var attempts = 1;
        var reacted = false;
        var entryPicked = false;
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
                if (ShopWindows.Open() is { } shop) return $"open:{shop.Name}";
                if (GameWindows.Ready("Talk")) { RetainerUi.ClickTalk(); return "talk"; }
                var entries = MenuEntries(out var addon);
                if (entries is null) return null;
                var inEnglish = english is null ? null : entries.Select(e => english.GetValueOrDefault(e.Trim())).ToList();
                // menu_option comes first: a part of it that names an entry of this menu is taken, then the game's handler choice.
                var byPath = menuPath.Count > 0 && ShopMenu.Pick(entries, menuPath, [], used, inEnglish) is { Matched: { } pathPart } && menuPath.Contains(pathPart);
                if (!entryPicked && !byPath && SelectorIndex(access.Entry, npc) is var option and >= 0)
                {
                    entryPicked = true;
                    var label = option < entries.Count ? entries[option] : $"option {option + 1}";
                    used.Add(label);
                    selected.Add(label);
                    unsafe { EventFramework.Instance()->InteractWithHandlerFromSelector(option); }
                    Svc.Log.Information($"[MCP] Shop: answered {npcName}'s first menu by handler 0x{access.Entry:X} (option {option + 1}, \"{label}\").");
                    return "selected:" + label;
                }
                entryPicked = true;
                if (ShopMenu.Pick(entries, menuPath, names, used, inEnglish) is not { } choice)
                {
                    LeaveMenu(addon, entries, english); // don't leave the menu up for the next try
                    return "menu:" + string.Join(" | ", entries);
                }
                used.Add(choice.Matched ?? entries[choice.Index]);
                if (choice.Matched is { } part && menuPath.Contains(part)) matched.Add(part);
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
                        await Game.Run(() => InteractionTools.Interact(npc)).ConfigureAwait(false);
                        steps.Add($"No answer; talking to {npcName} again.");
                    }
                    else if (await NavigationTools.StepUpTo(npc, 1.2f, ct).ConfigureAwait(false))
                    {
                        await Game.Run(() => InteractionTools.Interact(npc)).ConfigureAwait(false);
                        steps.Add($"Stepped up to {npcName} and talked again.");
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
            if (outcome.StartsWith("open:"))
            {
                steps.Add($"Shop open ({outcome[5..]}).");
                await Task.Delay(400, ct).ConfigureAwait(false);
                return await Game.Run(ShopWindows.Open).ConfigureAwait(false) ?? throw new ToolException("The shop window closed again.");
            }
            if (outcome.StartsWith("menu:"))
                throw new ToolException($"Couldn't tell which menu entry opens the shop{(selected.Count > 0 ? $" (after {string.Join(" > ", selected)})" : "")}. " +
                                        $"Entries: {outcome[5..]}. Retry with menu_option: one entry, or a path through nested menus like \"First entry > Second entry\".");
            if (outcome.StartsWith("selected:")) steps.Add($"Menu: {outcome[9..].TrimEnd('.')}.");
            lastAction = DateTime.UtcNow;
        }
        if (feedback.Messages.Count > 0)
            throw new ToolException($"{npcName} didn't open the shop. The game said: \"{string.Join(" ", feedback.Messages.Distinct())}\"");
        throw new ToolException($"The shop window didn't open after talking to {npcName}. Windows open: {await Game.Run(OpenWindows).ConfigureAwait(false)}.");
    }

    /// <summary>Which of the NPC's handlers the game offers to choose from now (its selector) is <paramref name="handler"/>; -1 when none.</summary>
    private static unsafe int SelectorIndex(uint handler, nint npc)
    {
        if (handler == 0) return -1;
        var selector = EventHandlerSelector.Instance();
        // The selector answers for the NPC just talked to, not one an earlier talk left behind.
        if (selector == null || selector->Target == null || (nint)selector->Target != npc) return -1;
        var options = selector->Options;
        for (var i = 0; i < selector->OptionsCount && i < options.Length; i++)
            if (options[i].Handler is var h && h != null && h->Info.EventId.Id == handler) return i;
        return -1;
    }

    /// <summary>
    /// The names the game data gives the shop and the topics on the way to it, as its menus show them (the shop first). A talk script
    /// on the way to a credit exchange names it in its line keyed ..._FCC_SHOP (the OIC Quartermasters' "Spend company credits (items).").
    /// </summary>
    private static List<string> PathNames(ShopAccess access)
    {
        var names = new List<string>();
        var toCredits = access.Path.Any(p => ShopCatalog.KindOf(p) == ShopCatalog.CreditExchangeKind);
        foreach (var id in access.Path.Reverse())
        {
            var name = ShopCatalog.KindOf(id) switch
            {
                ShopCatalog.GilShopKind => Svc.Data.GetExcelSheet<GilShop>().GetRowOrDefault(id)?.Name.ExtractText(),
                ShopCatalog.ExchangeKind => Svc.Data.GetExcelSheet<SpecialShop>().GetRowOrDefault(id)?.Name.ExtractText(),
                ShopCatalog.CreditExchangeKind => Svc.Data.GetExcelSheet<FccShop>().GetRowOrDefault(id)?.Name.ExtractText(),
                0x32 => Svc.Data.GetExcelSheet<TopicSelect>().GetRowOrDefault(id)?.Name.ExtractText(),
                0xB when toCredits => TalkLine(id, "_FCC_SHOP"),
                _ => null,
            };
            if (name?.Trim() is { Length: > 0 } n) names.Add(n);
        }
        return names;
    }

    /// <summary>The line of a talk script whose key ends with <paramref name="suffix"/>, in the client's language; null when there is none.</summary>
    private static string? TalkLine(uint talkId, string suffix) =>
        Svc.Data.GetExcelSheet<CustomTalk>().GetRowOrDefault(talkId) is { } talk
            ? Excel.DialogueLine($"custom/{(talkId & 0xFFFF) / 100:D3}/{talk.Name.ExtractText()}", suffix)
            : null;

    /// <summary>
    /// The English text of what an NPC's menus show, keyed by the text in the game's language: its shop and topic names and the lines of
    /// its talk scripts (the same row of a talk's dialogue sheet in English). Lets an English keyword check and an English menu_option
    /// work in every language. Null when the game runs in English.
    /// </summary>
    internal static Dictionary<string, string>? MenuEnglish(uint npcId)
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
            if (ShopCatalog.KindOf(id) == ShopCatalog.GilShopKind) { Add(Name<GilShop>(id, r => r.Name.ExtractText()), Name<GilShop>(id, r => r.Name.ExtractText(), En)); return; }
            if (ShopCatalog.KindOf(id) == ShopCatalog.ExchangeKind) { Add(Name<SpecialShop>(id, r => r.Name.ExtractText()), Name<SpecialShop>(id, r => r.Name.ExtractText(), En)); return; }
            if (ShopCatalog.KindOf(id) == ShopCatalog.CollectablesKind) { Add(Name<CollectablesShop>(id, r => r.Name.ExtractText()), Name<CollectablesShop>(id, r => r.Name.ExtractText(), En)); return; }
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

    // ------------------------------------------------------------------ buying

    /// <summary>
    /// Why the open exchange window can't sell the item the way the player chose to pay (no row paid that way, or another price than
    /// the game data says); null when it can, or for windows whose rows aren't read (scrip pages, seals, gil). Framework thread.
    /// </summary>
    public static string? RowProblem(IShopWindow window, uint itemId, PaymentOption paying)
    {
        var rows = window.Rows(itemId);
        if (window is not (ExchangeWindow or CreditShopWindow)) return null;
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

    /// <summary>What one trade of the row the window will buy from costs; null when not known. Framework thread.</summary>
    public static string? CostLine(IShopWindow window, uint itemId)
    {
        var rows = window.Rows(itemId);
        if (ExchangeRows.Pick(rows) is not { } row) return null;
        if (row.Costs.Count == 0) return $"Exchange row {row.Index} of {rows.Count} giving it; its cost could not be read.";
        var costs = string.Join(" and ", row.Costs.Select(c => $"{c.Amount:N0} {Items.Name(c.ItemId)} (you have {c.Owned:N0})"));
        return row.Affordable ? $"One trade costs {costs}." : $"One trade costs {costs}: not enough.";
    }

    /// <summary>
    /// Buys in batches until the bags hold <paramref name="quantity"/> more than <paramref name="before"/>. Under a standing approval it
    /// first buys one, learns the real unit cost from the approved currency's drop, and then never buys more than the remaining approved
    /// amount covers. With <paramref name="costs"/> (what one trade costs) each batch is first cut to what the player holds above
    /// <paramref name="keep"/> (the reserves), and a batch that was paid for but never counted stops the purchase instead of being
    /// bought again. Returns how many arrived.
    /// </summary>
    public static async Task<int> Buy(IShopWindow window, uint itemId, int quantity, int unitsPerTrade, int before, List<string> steps, CancellationToken ct,
                                      Approvals.Approval? approval = null, bool upTo = false, IReadOnlyCollection<uint>? payWith = null,
                                      IReadOnlyList<PaymentCost>? costs = null, Func<uint, long>? keep = null)
    {
        var target = before + quantity;
        var failures = 0;
        long? unitCost = null;
        using var buying = XivMcp.Jobs.CallStatus.Push($"Buying {Items.Name(itemId)}", XivMcp.Jobs.Activities.Shop, 0, quantity);
        var warned = false;
        var budget = approval?.Remaining ?? 0;
        // Gear doesn't stack: a gil shop takes it one piece per purchase.
        var stackSize = (int)await Game.Run(() => Items.StackSize(itemId)).ConfigureAwait(false);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var have = await Game.Run(() => Items.CountReceived(itemId)).ConfigureAwait(false);
            if (have >= target) return have - before;
            buying.Set($"Buying {Items.Name(itemId)}", have - before, quantity, activity: XivMcp.Jobs.Activities.Shop);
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
                    var owned = await Game.Run(() => ShopOffers.Held(approval.CurrencyId, false, 0)).ConfigureAwait(false);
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
            var currencyBefore = approval is null ? 0 : await Game.Run(() => ShopOffers.Held(approval.CurrencyId, false, 0)).ConfigureAwait(false);
            var paymentBefore = costs is null ? [] : await Game.Run(() => costs.Select(c => ShopOffers.Held(c.ItemId, false, 0)).ToArray()).ConfigureAwait(false);
            if (costs is not null)
            {
                // What the player holds above the reserves pays for this many trades now (the plan was made before travelling).
                var affordable = ShoppingPlan.TradesAbove(costs, paymentBefore, id => keep?.Invoke(id) ?? 0);
                if (affordable <= 0)
                {
                    var limits = string.Join(" and ", costs.Select((c, i) => $"{paymentBefore[i]:N0} {Items.Name(c.ItemId)} held, {keep?.Invoke(c.ItemId) ?? 0:N0} kept, {c.Amount:N0} per trade"));
                    var note = $"bought {have - before} of {quantity} ({limits}).";
                    if (upTo) { steps.Add($"Not enough for another one; {note}"); return have - before; }
                    throw new ToolException($"Not enough left above what you keep: {note}");
                }
                batch = (int)Math.Min(batch, affordable);
            }

            var fired = await Game.Run(() => window.Buy(itemId, batch, payWith)).ConfigureAwait(false);
            if (fired is not null) throw new ToolException(fired);
            steps.Add($"Buying {batch * unitsPerTrade} {Items.Name(itemId)}.");

            // Confirm dialogs and wait for the items to arrive.
            var deadline = DateTime.UtcNow.AddSeconds(8);
            var arrived = false;
            var handedIn = 0;
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    var (warning, now, slot) = await Game.Run(() => (PurchaseDialogs.Confirm(), Items.CountReceived(itemId), PurchaseDialogs.NextSlot(handedIn))).ConfigureAwait(false);
                    if (slot >= 0)
                    {
                        if (await RankUpHandIn.FillSlot(slot, ct).ConfigureAwait(false) is { } problem)
                        {
                            await Game.Run(PurchaseDialogs.CancelRequest).ConfigureAwait(false);
                            throw new ToolException($"The item request window {problem}, so the trade was cancelled (bought {have - before} of {quantity}).");
                        }
                        handedIn = slot + 1;
                        steps.Add($"Put the payment into slot {handedIn} of the item request window.");
                    }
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
                            var spent = currencyBefore - await Game.Run(() => ShopOffers.Held(approval.CurrencyId, false, 0)).ConfigureAwait(false);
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
            }
            catch
            {
                // A question answered No (a payment with materia, in a gear set, high quality), a slot that can't be filled: don't
                // leave the item request window open, or the character stays in the trade.
                await Game.Run(PurchaseDialogs.CancelRequest).ConfigureAwait(false);
                throw;
            }
            if (!arrived) await Game.Run(PurchaseDialogs.CancelRequest).ConfigureAwait(false);
            if (!arrived && costs is not null)
            {
                await Task.Delay(500, ct).ConfigureAwait(false); // the currency update can trail the purchase
                var after = await Game.Run(() => costs.Select(c => ShopOffers.Held(c.ItemId, false, 0)).ToArray()).ConfigureAwait(false);
                if (costs.Select((c, i) => paymentBefore[i] - after[i]).Any(spent => spent > 0))
                    throw new ToolException($"{Items.Name(itemId)} was paid for ({string.Join(" and ", costs.Select((c, i) => $"{paymentBefore[i] - after[i]:N0} {Items.Name(c.ItemId)}"))}) " +
                                            $"but was not counted as arrived, so it was not bought again (bought {have - before} of {quantity}).");
            }
            if (!arrived && ++failures >= 2)
                throw new ToolException($"The purchase of {Items.Name(itemId)} didn't go through (bought {have - before} of {quantity}). The shop may have refused (stock, rank or currency).");
            await Task.Delay(Random.Shared.Next(400, 700), ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ closing

    /// <summary>
    /// Closes the shop window and leaves the vendor's menu. A merchant's gil shop whose buyback holds what sell_to_vendor sold asks
    /// first (see <see cref="Buyback.ConfirmShopClose"/>) and stays open, throwing, when the player declines.
    /// </summary>
    public static async Task Close(Permissions.Caller? caller, CancellationToken ct)
    {
        using var closing = XivMcp.Jobs.CallStatus.Push("Closing the shop", XivMcp.Jobs.Activities.Talk);
        await Buyback.ConfirmShopClose(caller, ct).ConfigureAwait(false);
        for (var i = 0; i < 10; i++)
        {
            var open = await Game.Run(() =>
            {
                if (ShopWindows.Open() is not { } window) return false;
                window.Close();
                return true;
            }).ConfigureAwait(false);
            if (!open) break;
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        // Some vendors return to their menu afterwards; leave it.
        await Task.Delay(300, ct).ConfigureAwait(false);
        await Game.Run(() =>
        {
            if (MenuEntries(out var menu) is { } entries && menu != 0) LeaveMenu(menu, entries);
            return true;
        }).ConfigureAwait(false);
    }
}

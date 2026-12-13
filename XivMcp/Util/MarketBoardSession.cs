using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Tools;

namespace XivMcp.Util;

/// <summary>One listing as the live market board shows it.</summary>
internal sealed record BoardListing(ulong ListingId, uint UnitPrice, uint Quantity, uint Tax, bool Hq, ulong RetainerId, string Retainer)
{
    public long Cost => (long)UnitPrice * Quantity + Tax;
}

/// <summary>One recent sale from the board's sale history.</summary>
internal sealed record BoardSale(uint UnitPrice, uint Quantity, bool Hq, string Buyer, DateTime When);

/// <summary>An item read on the live board: its listings (up to the 100 the board shows) and recent sales.</summary>
internal sealed record BoardRead(uint ItemId, IReadOnlyList<BoardListing> Listings, IReadOnlyList<BoardSale> Sales, bool HistoryReceived, DateTime ReadUtc);

/// <summary>
/// The market board as the tools use it: reached once (MappingTheRealm), then items read one after another the way the result window
/// asks for them (InfoProxyItemSearch.RequestData), listings bought with the game's purchase request, closed at the end. Whatever the
/// game receives here also goes to Universalis through Dalamud's own uploader when the player has it on (Dalamud settings), which
/// uploads an item once its listings and its sale history have arrived.
/// </summary>
internal static class MarketBoardSession
{
    /// <summary>The map icon of a market board (MapSymbol "Market Board").</summary>
    private const uint MarketBoardIcon = 60570;

    /// <summary>"Please wait and try your search again." (Addon rows 1997 and 1998), as the game says it in the client's language.</summary>
    internal static readonly Lazy<IReadOnlySet<string>> Throttled = new(() => GameWindows.Texts(1997, 1998));

    /// <summary>The server refuses searches that come too fast: at least this long between two, longer after a refusal.</summary>
    public static readonly TimeSpan SearchSpacing = TimeSpan.FromSeconds(2.5);

    private static DateTime lastSearch = DateTime.MinValue;

    /// <summary>Notes that a search was just sent (when sending it took a while after <see cref="Pace"/>).</summary>
    public static void Searched() => lastSearch = DateTime.UtcNow;
    private static readonly SemaphoreSlim SearchGate = new(1, 1);

    /// <summary>Waits until a market board search may be sent (shared by every search: the board's own and "Compare prices").</summary>
    public static async Task Pace(TimeSpan spacing, CancellationToken ct)
    {
        var wait = spacing - (DateTime.UtcNow - lastSearch);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
        lastSearch = DateTime.UtcNow;
    }

    private static readonly Lazy<HashSet<uint>> MarketBoardIds = new(() =>
        Svc.Data.GetExcelSheet<EObjName>(Dalamud.Game.ClientLanguage.English)
           .Where(n => n.Singular.ExtractText().Equals("market board", StringComparison.OrdinalIgnoreCase)).Select(n => n.RowId).ToHashSet());

    /// <summary>Whether the board's search window is open.</summary>
    public static bool IsOpen() => RetainerUi.Ready("ItemSearch");

    /// <summary>
    /// Walks to a market board (in this zone, else the nearest town with one) and opens it; nothing when it is open already.
    /// <paramref name="workarounds"/> counts MappingTheRealm's.
    /// </summary>
    public static async Task Open(List<string> steps, CancellationToken ct, Integrations.WorkaroundLog? workarounds = null)
    {
        if (await Game.Run(IsOpen).ConfigureAwait(false)) return;
        using var opening = XivMcp.Jobs.CallStatus.Push("Going to the market board", XivMcp.Jobs.Activities.Shop);
        var ids = await Task.Run(() => MarketBoardIds.Value, ct).ConfigureAwait(false);
        if (await NavigationTools.WalkTo("Market Board", o => ids.Contains(o.BaseId), steps, ct, workarounds: workarounds).ConfigureAwait(false) is null)
            await WalkToFarBoard(ids, steps, ct, workarounds).ConfigureAwait(false);
        var board = await Game.Run(() =>
        {
            var obj = Game.NearestTargetable(o => ids.Contains(o.BaseId)) ?? throw new ToolException("No market board can be targeted nearby.");
            InteractionTools.Interact(obj.Address);
            return obj.Address;
        }).ConfigureAwait(false);
        // No answer within a few seconds: once more.
        bool Answered() => Svc.Condition[ConditionFlag.OccupiedInEvent] || IsOpen();
        var answered = false;
        for (var i = 0; i < 12 && !answered; i++)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            answered = await Game.Run(Answered).ConfigureAwait(false);
        }
        if (!answered) await Game.Run(() => InteractionTools.Interact(board)).ConfigureAwait(false);
        // A busy server takes more than 10 seconds to open it.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            if (await Game.Run(IsOpen).ConfigureAwait(false)) { steps.Add("Opened the market board."); return; }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new ToolException("The market board did not open.");
    }

    /// <summary>The nearest market board this map shows, if any. Framework thread.</summary>
    private static System.Numerics.Vector3? NearestBoardOnMap(uint mapId)
    {
        var self = Svc.Objects.LocalPlayer!.Position;
        return NavigationTools.MarkerPositions(mapId, MarketBoardIcon)
            .OrderBy(p => System.Numerics.Vector2.Distance(new(p.X, p.Z), new(self.X, self.Z)))
            .Select(p => (System.Numerics.Vector3?)p).FirstOrDefault();
    }

    /// <summary>
    /// No market board is loaded nearby (it is too far away in a large city, or this zone has none): MappingTheRealm goes to the
    /// nearest one by route cost, in this zone or a town. Without it, the player is shown this zone's nearest board on the map.
    /// </summary>
    private static async Task WalkToFarBoard(HashSet<uint> ids, List<string> steps, CancellationToken ct, Integrations.WorkaroundLog? workarounds)
    {
        if (!await NavigationTools.TravelToNearest(ids.ToArray(), "the nearest market board", steps, ct).ConfigureAwait(false))
        {
            var (territory, board) = await Game.Run(() => (Svc.ClientState.TerritoryType, NearestBoardOnMap(Svc.ClientState.MapId))).ConfigureAwait(false);
            if (board is not { } at) throw new ToolException("No market board in this zone: go to a town with one first.");
            await NavigationTools.GuideWalk(territory, at, "the market board", 10f, () => Svc.Objects.Any(o => ids.Contains(o.BaseId) && o.IsTargetable &&
                Game.DistanceToPlayer(o.Position) <= 6), steps, ct).ConfigureAwait(false);
        }
        if (await NavigationTools.WalkTo("Market Board", o => ids.Contains(o.BaseId), steps, ct, workarounds: workarounds).ConfigureAwait(false) is null)
            throw new ToolException("Arrived where a market board should be, but there is none in reach.");
    }

    /// <summary>
    /// Asks the server for an item's listings and sale history, as the result window does, and collects them from Dalamud's market
    /// board events as they come in (listings in batches of ten). Done once the history is in and no batch has come for a moment
    /// (an item nobody sells sends no listings at all). A search the server refuses (too fast) or leaves unanswered is sent again
    /// after a longer pause, a few times. One search at a time, so the answers can't mix.
    /// </summary>
    public static async Task<BoardRead> Read(uint itemId, CancellationToken ct)
    {
        using var reading = XivMcp.Jobs.CallStatus.Push($"Reading the market board for {Items.Name(itemId)}", XivMcp.Jobs.Activities.Shop);
        await SearchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                await Pace(SearchSpacing * attempt, ct).ConfigureAwait(false);
                var read = await ReadOnce(itemId, ct).ConfigureAwait(false);
                if (read is not null) return read;
                if (attempt >= 3)
                    throw new ToolException($"The market board did not answer the search for {Items.Name(itemId)} (the server may be busy or throttling searches); try again in a moment.");
                Svc.Log.Information($"[MCP] Market board: no answer for {Items.Name(itemId)} (try {attempt}); searching again after a longer pause.");
            }
        }
        finally { SearchGate.Release(); }
    }

    private static async Task<BoardRead?> ReadOnce(uint itemId, CancellationToken ct)
    {
        var listings = new Dictionary<ulong, BoardListing>();
        var sales = new List<BoardSale>();
        var batches = 0;
        var lastBatch = DateTime.MinValue;
        DateTime? historyAt = null;
        var sync = new object();
        void OnOfferings(IMarketBoardCurrentOfferings offerings)
        {
            lock (sync)
            {
                var mine = offerings.ItemListings.Where(l => l.ItemId == itemId).ToList();
                if (mine.Count == 0 && offerings.ItemListings.Count > 0) return; // another item's listings
                foreach (var l in mine) listings[l.ListingId] = new BoardListing(l.ListingId, l.PricePerUnit, l.ItemQuantity, l.TotalTax, l.IsHq, l.RetainerId, l.RetainerName);
                batches++;
                lastBatch = DateTime.UtcNow;
            }
        }
        void OnHistory(IMarketBoardHistory history)
        {
            if (history.ItemId != itemId) return;
            lock (sync)
            {
                sales.Clear();
                sales.AddRange(history.HistoryListings.Select(s => new BoardSale(s.SalePrice, s.Quantity, s.IsHq, s.BuyerName, s.PurchaseTime)));
                historyAt = DateTime.UtcNow;
            }
        }
        Svc.MarketBoard.OfferingsReceived += OnOfferings;
        Svc.MarketBoard.HistoryReceived += OnHistory;
        using var feedback = new GameCommands.Feedback();
        try
        {
            await Game.Run(() =>
            {
                unsafe
                {
                    var proxy = InfoProxyItemSearch.Instance();
                    if (proxy == null) throw new ToolException("The market board's listings are not available.");
                    proxy->SearchItemId = itemId;
                    proxy->VirtualTable->RequestData(proxy);
                }
                return true;
            }).ConfigureAwait(false);
            var sent = DateTime.UtcNow;
            while (DateTime.UtcNow - sent < TimeSpan.FromSeconds(12))
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                if (feedback.Messages.Any(Throttled.Value.Contains)) return null;
                lock (sync)
                {
                    var now = DateTime.UtcNow;
                    // The history comes with every answer; listings only when someone sells the item.
                    if (historyAt is { } h && (batches > 0 ? now - lastBatch > TimeSpan.FromSeconds(1) : now - h > TimeSpan.FromSeconds(2)))
                        return new BoardRead(itemId, listings.Values.ToList(), sales.ToList(), true, now);
                    // Listings but never a history: keep them (the purchase only needs them), say so.
                    if (historyAt is null && batches > 0 && now - lastBatch > TimeSpan.FromSeconds(4))
                    {
                        Svc.Log.Information($"[MCP] Market board: {Items.Name(itemId)} came without its sale history.");
                        return new BoardRead(itemId, listings.Values.ToList(), [], false, now);
                    }
                }
            }
            return null;
        }
        finally
        {
            Svc.MarketBoard.OfferingsReceived -= OnOfferings;
            Svc.MarketBoard.HistoryReceived -= OnHistory;
        }
    }

    /// <summary>
    /// Buys one listing of the item searched last: it must still be on the board (the list can change under us); done when Dalamud
    /// reports the purchase. A purchase the server confirms late is still caught: then the items arrive in the bags or armoury. False
    /// when it was gone or refused.
    /// </summary>
    public static async Task<bool> Buy(uint itemId, ulong listingId, uint quantity, CancellationToken ct)
    {
        var before = await Game.Run(() => Items.CountReceived(itemId)).ConfigureAwait(false);
        var purchased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPurchased(IMarketBoardPurchase p)
        {
            if (p.CatalogId == itemId && p.ItemQuantity == quantity) purchased.TrySetResult(true);
        }
        Svc.MarketBoard.ItemPurchased += OnPurchased;
        try
        {
            var sent = await Game.Run(() =>
            {
                unsafe
                {
                    var proxy = InfoProxyItemSearch.Instance();
                    if (proxy == null || proxy->SearchItemId != itemId) return false;
                    for (var i = 0; i < proxy->ListingCount && i < proxy->Listings.Length; i++)
                    {
                        var entry = (MarketBoardListing*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref proxy->Listings[i]);
                        if (entry->ListingId == listingId) return proxy->SetLastPurchasedItem(entry) && proxy->SendPurchaseRequestPacket();
                    }
                    return false;
                }
            }).ConfigureAwait(false);
            if (!sent) return false;
            var done = await Task.WhenAny(purchased.Task, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false);
            if (done == purchased.Task) return true;
            // No word from the server: if the purchase went through after all, the items arrive.
            for (var i = 0; i < 20; i++)
            {
                if (await Game.Run(() => Items.CountReceived(itemId)).ConfigureAwait(false) >= before + quantity) return true;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            return purchased.Task.IsCompleted;
        }
        finally { Svc.MarketBoard.ItemPurchased -= OnPurchased; }
    }

    /// <summary>Closes the board's windows. Framework thread.</summary>
    public static unsafe bool Close()
    {
        foreach (var window in new[] { "ItemSearchResult", "ItemSearch" })
        {
            var ptr = RetainerUi.Ptr(window);
            if (!ptr.IsNull && ptr.IsVisible) RetainerUi.Fire((AtkUnitBase*)ptr.Address, true, -1);
        }
        return true;
    }

    /// <summary>The item, by name (any client language) or id, if the market board sells it at all.</summary>
    public static Item ResolveTradable(string query)
    {
        var q = query.Trim();
        var sheet = Svc.Data.GetExcelSheet<Item>();
        var item = uint.TryParse(q, out var id) ? sheet.GetRowOrDefault(id)
                 : sheet.FirstOrDefault(i => i.Name.ExtractText().Equals(q, StringComparison.OrdinalIgnoreCase)) is { RowId: > 0 } byName ? byName
                 : Svc.Data.GetExcelSheet<Item>(Dalamud.Game.ClientLanguage.English).FirstOrDefault(i => i.Name.ExtractText().Equals(q, StringComparison.OrdinalIgnoreCase)) is { RowId: > 0 } english
                    ? sheet.GetRow(english.RowId) : (Item?)null;
        if (item is not { } found) throw new ToolException($"There is no item called '{query}'.");
        if (found.IsUntradable || found.ItemSearchCategory.RowId == 0) throw new ToolException($"{found.Name.ExtractText()} can't be sold on the market board.");
        return found;
    }
}

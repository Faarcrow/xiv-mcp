using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// Market prices from universalis.app (the crowd-sourced market board data Price Insight and others use): current listings, recent
/// sales, averages and sale velocity per world, data center or region. Rate-limited politely (one request at a time, max 100 items each).
/// </summary>
internal static class Universalis
{
    private const string Api = "https://universalis.app/api/v2";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public sealed record Listing(long PricePerUnit, int Quantity, bool Hq, string? Retainer, string? World, DateTime? Reviewed);

    public sealed record Sale(long PricePerUnit, int Quantity, bool Hq, string? Buyer, string? World, DateTime When);

    public sealed record ItemMarket(uint ItemId, string Scope, List<Listing> Listings, List<Sale> RecentSales, double? AveragePrice,
                                    double? AveragePriceNq, double? AveragePriceHq, double? SalesPerDay, DateTime? LastUpload, int ListingCount);

    /// <summary>Market data for items in a world, data center or region name.</summary>
    public static async Task<Dictionary<uint, ItemMarket>> Get(IReadOnlyCollection<uint> itemIds, string scope, int listings, int entries, CancellationToken ct)
    {
        var result = new Dictionary<uint, ItemMarket>();
        foreach (var chunk in itemIds.Distinct().Chunk(100))
        {
            var url = $"{Api}/{Uri.EscapeDataString(scope)}/{string.Join(',', chunk)}?listings={listings}&entries={entries}";
            var json = await Fetch(url, ct).ConfigureAwait(false);
            if (json is null) continue; // untradeable / unknown items
            // One item → the item object itself; several → { items: { id: {...} } }.
            var items = chunk.Length == 1 ? [json] : (json?["items"] as JsonObject)?.Select(kv => kv.Value).ToList() ?? [];
            foreach (var item in items.OfType<JsonObject>())
            {
                var id = (uint)(item["itemID"]?.GetValue<long>() ?? 0);
                if (id == 0) continue;
                result[id] = new ItemMarket(
                    id, scope,
                    (item["listings"] as JsonArray ?? []).OfType<JsonObject>().Select(l => new Listing(
                        l["pricePerUnit"]?.GetValue<long>() ?? 0, l["quantity"]?.GetValue<int>() ?? 0, l["hq"]?.GetValue<bool>() ?? false,
                        l["retainerName"]?.ToString(), l["worldName"]?.ToString() ?? item["worldName"]?.ToString(),
                        l["lastReviewTime"] is { } t ? DateTimeOffset.FromUnixTimeSeconds(t.GetValue<long>()).UtcDateTime : null)).ToList(),
                    (item["recentHistory"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new Sale(
                        s["pricePerUnit"]?.GetValue<long>() ?? 0, s["quantity"]?.GetValue<int>() ?? 0, s["hq"]?.GetValue<bool>() ?? false,
                        s["buyerName"]?.ToString(), s["worldName"]?.ToString() ?? item["worldName"]?.ToString(),
                        DateTimeOffset.FromUnixTimeSeconds(s["timestamp"]?.GetValue<long>() ?? 0).UtcDateTime)).ToList(),
                    Num(item["averagePrice"]), Num(item["averagePriceNQ"]), Num(item["averagePriceHQ"]), Num(item["regularSaleVelocity"]),
                    item["lastUploadTime"] is { } up ? DateTimeOffset.FromUnixTimeMilliseconds(up.GetValue<long>()).UtcDateTime : null,
                    item["listingsCount"]?.GetValue<int>() ?? 0);
            }
        }
        return result;
    }

    /// <summary>
    /// Per item, its average sale price and how many sold a day over the past week in a world, data center or region (Universalis
    /// counts both from the sales it returns, so all of the week's are asked for, and only the two numbers come back).
    /// </summary>
    public static async Task<Dictionary<uint, (double AveragePrice, double SoldADay)>> WeekOfSales(IReadOnlyCollection<uint> itemIds, string scope, CancellationToken ct)
    {
        var result = new Dictionary<uint, (double, double)>();
        foreach (var chunk in itemIds.Distinct().Chunk(100))
        {
            var prefix = chunk.Length == 1 ? "" : "items.";
            var json = await Fetch($"{Api}/{Uri.EscapeDataString(scope)}/{string.Join(',', chunk)}?listings=0&entries=999&entriesWithin=604800" +
                                   $"&fields={prefix}itemID,{prefix}averagePrice,{prefix}regularSaleVelocity", ct).ConfigureAwait(false);
            if (json is null) continue;
            var items = chunk.Length == 1 ? [json] : (json["items"] as JsonObject)?.Select(kv => kv.Value).ToList() ?? [];
            foreach (var item in items.OfType<JsonObject>())
            {
                var id = (uint)(item["itemID"]?.GetValue<long>() ?? 0);
                if (id != 0) result[id] = (Num(item["averagePrice"]) ?? 0, Num(item["regularSaleVelocity"]) ?? 0);
            }
        }
        return result;
    }

    /// <summary>A listing for planning a purchase: its world, id, price, quantity, the buyer's tax, and HQ.</summary>
    public sealed record TradeListing(uint ItemId, uint WorldId, ulong ListingId, uint UnitPrice, uint Quantity, uint Tax, bool Hq, ulong RetainerId);

    /// <summary>Every listing of the items in a world, data center or region, and when each world's listings were last uploaded.</summary>
    public sealed record Offers(List<TradeListing> Listings, Dictionary<uint, Dictionary<uint, DateTime>> Uploaded);

    /// <summary>
    /// Every current listing of the items (only the fields a purchase plan needs, so a region's worth of crystals stays small), with the
    /// time each world's listings were last uploaded per item.
    /// </summary>
    public static async Task<Offers> AllListings(IReadOnlyCollection<uint> itemIds, string scope, CancellationToken ct)
    {
        var listings = new List<TradeListing>();
        var uploaded = new Dictionary<uint, Dictionary<uint, DateTime>>();
        const string Fields = "itemID,worldUploadTimes,listings.pricePerUnit,listings.quantity,listings.tax,listings.hq,listings.worldID,listings.listingID,listings.retainerID";
        foreach (var chunk in itemIds.Distinct().Chunk(100))
        {
            var fields = string.Join(',', Fields.Split(',').Select(f => chunk.Length == 1 ? f : "items." + f));
            var json = await Fetch($"{Api}/{Uri.EscapeDataString(scope)}/{string.Join(',', chunk)}?entries=0&fields={fields}", ct).ConfigureAwait(false);
            if (json is null) continue;
            var items = chunk.Length == 1 ? [json] : (json["items"] as JsonObject)?.Select(kv => kv.Value).ToList() ?? [];
            foreach (var item in items.OfType<JsonObject>())
            {
                var id = (uint)(item["itemID"]?.GetValue<long>() ?? 0);
                if (id == 0) continue;
                uploaded[id] = (item["worldUploadTimes"] as JsonObject ?? []).Where(kv => uint.TryParse(kv.Key, out _) && kv.Value is not null)
                    .ToDictionary(kv => uint.Parse(kv.Key), kv => DateTimeOffset.FromUnixTimeMilliseconds(kv.Value!.GetValue<long>()).UtcDateTime);
                foreach (var l in (item["listings"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (l["worldID"] is not { } world || !ulong.TryParse(l["listingID"]?.ToString(), out var listingId)) continue;
                    listings.Add(new TradeListing(id, (uint)world.GetValue<long>(), listingId, (uint)(l["pricePerUnit"]?.GetValue<long>() ?? 0),
                                                  (uint)(l["quantity"]?.GetValue<long>() ?? 0), (uint)(l["tax"]?.GetValue<long>() ?? 0), l["hq"]?.GetValue<bool>() ?? false,
                                                  ulong.TryParse(l["retainerID"]?.ToString(), out var retainer) ? retainer : 0));
                }
            }
        }
        return new Offers(listings, uploaded);
    }

    /// <summary>
    /// One request, politely one at a time; null for unknown or untradeable items (404). No answer, a timeout or a server error is
    /// sent again after a pause (<see cref="XivMcp.Shops.UniversalisRetry"/>): Universalis answers 502 now and then for a moment.
    /// </summary>
    private static async Task<JsonNode?> Fetch(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            int? status = null;
            string error;
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            // The shared client waits minutes (for Teamcraft's big download); Universalis answers in seconds or is down.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var response = await Teamcraft.Http.GetAsync(url, timeout.Token).ConfigureAwait(false);
                if ((int)response.StatusCode == 404) return null;
                if (response.IsSuccessStatusCode) return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                status = (int)response.StatusCode;
                error = $"Universalis did not answer: HTTP {status} ({response.ReasonPhrase})";
            }
            // A page in place of the data (a proxy's error page during an outage): as good as no answer.
            catch (System.Text.Json.JsonException)
            {
                error = "Universalis did not answer: what came back isn't its data";
            }
            catch (HttpRequestException ex)
            {
                status = ex.StatusCode is { } code ? (int)code : null;
                error = $"Universalis did not answer: {ex.Message}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                error = $"Universalis did not answer within {RequestTimeout.TotalSeconds:0} seconds";
            }
            finally
            {
                Gate.Release();
            }
            if (!XivMcp.Shops.UniversalisRetry.Again(status, attempt, out var pause))
                throw new ToolException(error + (attempt > 0 ? $" (asked {attempt + 1} times)." : "."));
            await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && d > 0 ? Math.Round(d, 1) : null;

    /// <summary>The player's home world name and its data center / region (Universalis scopes). Framework thread.</summary>
    public static (string World, string DataCenter, string Region) HomeScopes()
    {
        var world = Svc.PlayerState.HomeWorld.ValueNullable ?? throw new ToolException("Home world unknown; log in first.");
        var dc = Worlds.DataCenter(world);
        var region = dc?.Region.RowId switch { 1 => "Japan", 2 => "North-America", 3 => "Europe", 4 => "Oceania", 5 => "China", 6 => "Korea", _ => "Europe" };
        return (world.Name.ExtractText(), dc?.Name.ExtractText() ?? world.Name.ExtractText(), region);
    }
}

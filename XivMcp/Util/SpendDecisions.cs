using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Shops;

namespace XivMcp.Util;

/// <summary>
/// The player's saved answers about what a job may use (<see cref="SpendChoice"/>): spending a currency, taking from the company chest;
/// and the job's spending approvals per currency as obtain_items carries them from one pass to the next.
/// </summary>
internal static class SpendDecisions
{
    /// <summary>The saved decision's key for taking from the free company chest (shared with the company).</summary>
    public const string FcChest = "fcchest";

    public static IReadOnlyList<string> Options => SpendChoice.Options;

    public static (bool Yes, bool Always) Read(int pick) => SpendChoice.Read(pick);

    /// <summary>The player said every time to spending it.</summary>
    public static bool Always(uint currency) => Always(SpendChoice.Key(currency));

    public static bool Always(string key) => Decisions.Get(key)?.Answer == SpendChoice.Saved(true);

    public static bool Never(string key) => Decisions.Get(key)?.Answer == SpendChoice.Saved(false);

    /// <summary>The currencies the player said never to spend.</summary>
    public static HashSet<uint> Never() =>
        Decisions.All().Where(d => d.Answer == SpendChoice.Saved(false) && d.Key.StartsWith("spend:", System.StringComparison.Ordinal) && uint.TryParse(d.Key[6..], out _))
            .Select(d => uint.Parse(d.Key[6..])).ToHashSet();

    /// <summary>Keeps the answer for every time (listed in /xivmcp → Jobs). Framework thread.</summary>
    public static void Keep(uint currency, bool yes) => Keep(SpendChoice.Key(currency), yes, $"Spending {Items.Name(currency)} on what a job needs");

    public static void Keep(string key, bool yes, string what) => Decisions.Keep(key, SpendChoice.Saved(yes), $"{what}: {(yes ? "yes, every time" : "never")}");

    /// <summary>The approvals an earlier pass made, those still active: [{ "currency": id, "id": approval }].</summary>
    public static Dictionary<uint, string> Kept(JsonArray? node)
    {
        var kept = new Dictionary<uint, string>();
        foreach (var o in (node ?? []).OfType<JsonObject>())
            if (Number(o["currency"]) is { } currency && o["id"]?.ToString() is { } id && Approvals.Find(id) is { Active: true })
                kept[currency] = id;
        return kept;
    }

    /// <summary>A currency id as written (a uint, a long or parsed JSON alike), or null.</summary>
    public static uint? Number(JsonNode? n) =>
        n is not null && uint.TryParse(n.ToJsonString().Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) && v != 0 ? v : null;

    public static JsonArray Json(Dictionary<uint, string> approvals) =>
        new(approvals.Select(kv => (JsonNode)new JsonObject { ["currency"] = kv.Key, ["id"] = kv.Value }).ToArray());
}

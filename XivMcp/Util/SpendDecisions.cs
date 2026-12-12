using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Shops;

namespace XivMcp.Util;

/// <summary>
/// The player's saved answers about letting jobs spend a currency (<see cref="SpendChoice"/>), and the job's spending approvals per
/// currency as obtain_items carries them from one pass to the next.
/// </summary>
internal static class SpendDecisions
{
    /// <summary>The answers for a currency, by its plural. Framework thread.</summary>
    public static IReadOnlyList<string> Options(uint currency) => SpendChoice.Options(Items.NameFor(currency, 2));

    public static (bool Yes, bool Always) Read(int pick) => SpendChoice.Read(pick);

    /// <summary>The player lets jobs spend it without asking.</summary>
    public static bool Always(uint currency) => Decisions.Get(SpendChoice.Key(currency))?.Answer == SpendChoice.Saved(true);

    /// <summary>The currencies the player said jobs never spend.</summary>
    public static HashSet<uint> Never() =>
        Decisions.All().Where(d => d.Answer == SpendChoice.Saved(false) && d.Key.StartsWith("spend:", System.StringComparison.Ordinal) && uint.TryParse(d.Key[6..], out _))
            .Select(d => uint.Parse(d.Key[6..])).ToHashSet();

    /// <summary>Keeps the answer (listed in /xivmcp → Jobs). Framework thread.</summary>
    public static void Keep(uint currency, bool yes) =>
        Decisions.Keep(SpendChoice.Key(currency), SpendChoice.Saved(yes),
                       yes ? $"Jobs may spend {Items.NameFor(currency, 2)} without asking" : $"Jobs never spend {Items.NameFor(currency, 2)}");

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

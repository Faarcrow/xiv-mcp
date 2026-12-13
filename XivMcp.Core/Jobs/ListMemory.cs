using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XivMcp.Jobs;

/// <summary>
/// Which entries of a list a tool finished in earlier runs of the same job step (kept in the step's memory), so running the step again
/// after it fell short goes on with the rest instead of doing the done ones again: moving a stack twice would move another one, and
/// withdrawing it again would find nothing. Bound to the list it was made for: a step with another list starts over.
/// </summary>
public sealed record ListMemory(string List, IReadOnlyList<int> Done)
{
    /// <summary>A short fingerprint of the list as given (its JSON).</summary>
    public static string Fingerprint(JsonNode? list)
    {
        var json = list?.ToJsonString() ?? "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];
    }

    /// <summary>The entries an earlier run finished, when <paramref name="memory"/> was made for this very list; otherwise none.</summary>
    public static IReadOnlySet<int> DoneBefore(JsonObject? memory, JsonNode? list)
    {
        if (memory?["list"]?.GetValue<string>() is not { } fingerprint || fingerprint != Fingerprint(list) || memory["done"] is not JsonArray done)
            return new HashSet<int>();
        return done.Select(n => XivMcp.Mcp.JsonNumber.Int(n) ?? -1).Where(i => i >= 0).ToHashSet();
    }

    /// <summary>The memory to keep after finishing <paramref name="done"/> entries of <paramref name="list"/>.</summary>
    public static JsonObject For(JsonNode? list, IEnumerable<int> done) => new()
    {
        ["list"] = Fingerprint(list),
        ["done"] = new JsonArray(done.Distinct().Order().Select(i => (JsonNode)i).ToArray()),
    };
}

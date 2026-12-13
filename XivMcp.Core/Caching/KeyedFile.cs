using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Caching;

/// <summary>
/// A JSON array file of entries keyed by one property (a character's content id) that every game client on one PC shares: a client
/// writes the entries it changed, as it holds them, and keeps every other entry as the file has it, untouched (another client may have
/// written it since this one read the file).
/// </summary>
public static class KeyedFile
{
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <param name="Text">The whole file to write.</param>
    /// <param name="Others">The entries kept from the file, by key, as written (compact JSON), in file order.</param>
    public sealed record Composed(string Text, IReadOnlyList<(string Key, string Json)> Others);

    /// <summary>
    /// The file with <paramref name="mine"/> (the changed entries, serialized, by key) and every other entry of <paramref name="onDisk"/>:
    /// the file's entries in their order, each changed one replaced where it stood, then the changed ones the file didn't have. An entry
    /// without the key property is kept as it is. A file that can't be read counts as empty.
    /// </summary>
    public static Composed Compose(IReadOnlyList<(string Key, string Json)> mine, string? onDisk, string keyProperty)
    {
        var changed = mine.ToDictionary(m => m.Key, m => m.Json, StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<string>();
        var others = new List<(string, string)>();
        foreach (var entry in Entries(onDisk))
        {
            if (entry is not JsonObject o) continue;
            var key = Key(o[keyProperty]);
            if (key is not null && changed.TryGetValue(key, out var json))
            {
                if (written.Add(key)) entries.Add(json);
                continue;
            }
            var text = o.ToJsonString();
            entries.Add(text);
            if (key is not null) others.Add((key, text));
        }
        entries.AddRange(mine.Where(m => written.Add(m.Key)).Select(m => m.Json));
        return new Composed(new StringBuilder("[").AppendJoin(',', entries).Append(']').ToString(), others);
    }

    private static IEnumerable<JsonNode?> Entries(string? onDisk)
    {
        if (string.IsNullOrWhiteSpace(onDisk)) return [];
        try { return JsonNode.Parse(onDisk, documentOptions: Lenient) as JsonArray ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>The key as text: a number's digits or a string's value.</summary>
    private static string? Key(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch { JsonValueKind.Number => v.ToJsonString(), JsonValueKind.String => v.GetValue<string>(), _ => null }
        : null;
}

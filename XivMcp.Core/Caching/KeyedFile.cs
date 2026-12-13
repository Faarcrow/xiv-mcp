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
    /// The file with <paramref name="mine"/> (the changed entries, serialized, by key) and every other entry of <paramref name="onDisk"/>
    /// but the <paramref name="removed"/> ones: the file's entries in their order, each changed one replaced where it stood, then the
    /// changed ones the file didn't have. An entry without the key property is kept as it is. A file that can't be read counts as empty
    /// (see <see cref="Readable"/>: a caller that would lose entries then writes them all). A key given twice in <paramref name="mine"/>
    /// is written once, the last.
    /// </summary>
    public static Composed Compose(IReadOnlyList<(string Key, string Json)> mine, string? onDisk, string keyProperty,
                                   IReadOnlyCollection<string>? removed = null)
    {
        var gone = removed is null ? [] : new HashSet<string>(removed, StringComparer.Ordinal);
        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (key, json) in mine)
        {
            if (!changed.ContainsKey(key)) order.Add(key);
            changed[key] = json;
        }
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
            if (key is not null && gone.Contains(key)) continue;
            var text = o.ToJsonString();
            entries.Add(text);
            if (key is not null) others.Add((key, text));
        }
        entries.AddRange(order.Where(written.Add).Select(k => changed[k]));
        return new Composed(new StringBuilder("[").AppendJoin(',', entries).Append(']').ToString(), others);
    }

    /// <summary>Whether the file's text is a JSON array (or empty): one that isn't would be written over as if empty.</summary>
    public static bool Readable(string? onDisk)
    {
        if (string.IsNullOrWhiteSpace(onDisk)) return true;
        try { return JsonNode.Parse(onDisk, documentOptions: Lenient) is JsonArray; }
        catch (JsonException) { return false; }
    }

    private static IEnumerable<JsonNode?> Entries(string? onDisk)
    {
        if (string.IsNullOrWhiteSpace(onDisk)) return [];
        try { return JsonNode.Parse(onDisk, documentOptions: Lenient) as JsonArray ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>An entry's key: its <paramref name="keyProperty"/> as text (a number's digits or a string's value), or null.</summary>
    public static string? KeyOf(JsonNode? entry, string keyProperty) => entry is JsonObject o ? Key(o[keyProperty]) : null;

    private static string? Key(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch { JsonValueKind.Number => v.ToJsonString(), JsonValueKind.String => v.GetValue<string>(), _ => null }
        : null;
}

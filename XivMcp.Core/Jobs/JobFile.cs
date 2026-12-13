using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Jobs;

/// <summary>
/// jobs.json, which every game client on one PC shares: a JSON array of jobs, each with its "id" and "owner" (the game account whose
/// client runs it; none: any client). A client writes its own jobs, as it holds them, and keeps the other clients' entries as the file
/// has them, untouched (it never parses them into its own types to write them back).
/// </summary>
public static class JobFile
{
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <param name="Text">The whole file to write.</param>
    /// <param name="Others">The other clients' entries as written (compact JSON), in file order.</param>
    public sealed record Composed(string Text, IReadOnlyList<string> Others);

    /// <summary>
    /// The file with <paramref name="mine"/> (this client's jobs, serialized) and the other clients' entries from
    /// <paramref name="onDisk"/>: the others first, as the file had them, then this client's. An entry counts as this client's when
    /// <paramref name="isMine"/> says so of its owner, or when this client holds a job with its id; this client's entries the file still
    /// has but it no longer holds (deleted) go. A file that can't be read counts as empty.
    /// </summary>
    public static Composed Compose(IReadOnlyList<(string Id, string Json)> mine, string? onDisk, Func<string?, bool> isMine)
    {
        var ids = mine.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var others = new List<string>();
        foreach (var entry in Entries(onDisk))
        {
            if (entry is not JsonObject o) continue;
            var id = Text(o["id"]);
            if (isMine(Text(o["owner"])) || id is not null && ids.Contains(id)) continue;
            others.Add(o.ToJsonString());
        }
        var text = new StringBuilder("[");
        foreach (var json in others.Concat(mine.Select(m => m.Json)))
        {
            if (text.Length > 1) text.Append(',');
            text.Append(json);
        }
        return new Composed(text.Append(']').ToString(), others);
    }

    private static IEnumerable<JsonNode?> Entries(string? onDisk)
    {
        if (string.IsNullOrWhiteSpace(onDisk)) return [];
        try { return JsonNode.Parse(onDisk, documentOptions: Lenient) as JsonArray ?? []; }
        catch (JsonException) { return []; }
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}

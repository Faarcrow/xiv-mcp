using System.Text.Json.Nodes;

namespace XivMcp.Jobs;

/// <summary>
/// A step's result as the job file keeps it: whole up to <see cref="Limit"/> characters. A bigger one first loses the lines a tool
/// writes about what it did one by one ("steps", "replans"), so its data stays JSON for the assistant, later steps' placeholders and
/// plugins reading their jobs (a purchase's items and gil); only one still too big becomes cut text.
/// </summary>
public static class StepResult
{
    public const int Limit = 20000;

    private static readonly string[] Narrative = ["steps", "replans"];

    public static JsonNode? Compact(JsonNode? node, int limit = Limit)
    {
        if (node is null) return null;
        var text = node.ToJsonString();
        if (text.Length <= limit) return node;
        if (node is JsonObject whole)
        {
            var shorter = (JsonObject)whole.DeepClone();
            var cut = false;
            foreach (var key in Narrative)
                if (shorter[key] is JsonArray lines)
                {
                    shorter[key] = $"{lines.Count} line{(lines.Count == 1 ? "" : "s")} left out: the result was too big for the job file.";
                    cut = true;
                }
            if (cut && shorter.ToJsonString().Length <= limit) return shorter;
        }
        return JsonValue.Create(text[..limit] + "…");
    }
}

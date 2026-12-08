using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Permissions;

/// <summary>
/// A made-up approval window for preview_approval (development builds): every part XIV MCP's own tools can set, with no limits, so a
/// window can be tried out before a tool shows it. Sections come in the order given. Broken shapes are refused, saying why.
/// </summary>
public static class DeveloperApproval
{
    public const int TimeoutMin = 5, TimeoutMax = 600;

    private static readonly string[] Keys =
    [
        "title", "context", "facts", "sections", "choices", "irreversible", "warning", "risk", "ifApproved", "ifDeclined", "ifApprovedItems", "ifDeclinedItems",
        "approveLabel", "declineLabel", "offerSession", "offerAlways", "source", "timeoutSeconds",
    ];

    private static readonly string[] SectionTypes = ["list", "table", "facts", "picks"];

    /// <summary>Reads the window; throws <see cref="ToolException"/> saying what is wrong.</summary>
    public static ApprovalPrompt Parse(string json) => Read(PromptJson.Object(json, "{ title, ... }"));

    public static ApprovalPrompt Read(JsonObject window)
    {
        var none = PromptLimits.None;
        if (window.Select(p => p.Key).FirstOrDefault(k => !Keys.Contains(k)) is { } unknown)
            throw new ToolException($"Unknown key '{unknown}'. A window has: {string.Join(", ", Keys)}.");
        var choices = (window["choices"] as JsonArray ?? (window["choices"] is null ? [] : throw new ToolException("'choices' is a list of { label, options }.")))
            .Select((node, i) =>
            {
                var o = node as JsonObject ?? throw new ToolException($"choices[{i}] is {{ label, options }} or {{ label, columns, rows }}.");
                var label = PromptJson.Text(o, "label", null) ?? throw new ToolException($"choices[{i}] has no 'label'.");
                // As a table: one row per option; the options' plain names default to their rows' cells.
                var table = o["columns"] is null ? null : PromptJson.Table(o, none, $"choices[{i}]");
                var options = o["options"] is JsonArray given ? given.Select(x => PromptJson.Clean(x, "option", null, false)).ToList()
                            : table?.Rows.Select(r => string.Join(", ", r.Select(c => c.Text).Where(c => c.Length > 0))).ToList()
                            ?? throw new ToolException($"choices[{i}] needs 'options', a list of strings, or 'columns' and 'rows'.");
                var hints = o["hints"] is JsonArray h ? h.Select(x => x is null ? null : PromptJson.Clean(x, "hint", null, true) is { Length: > 0 } s ? s : null).ToList() : null;
                return new PromptChoice(label, options) { Columns = table?.Columns, Rows = table?.Rows, Hints = hints };
            }).ToList();
        var sections = (window["sections"] as JsonArray ?? (window["sections"] is null ? [] : throw new ToolException("'sections' is a list.")))
            .Select((node, i) =>
            {
                var o = node as JsonObject ?? throw new ToolException($"sections[{i}] is an object with a 'type' ({string.Join(", ", SectionTypes)}).");
                var what = $"sections[{i}]";
                return PromptJson.Text(o, "type", 20) switch
                {
                    "list" => (PromptSection)PromptJson.List(o, none, what),
                    "table" => PromptJson.Table(o, none, what),
                    "facts" => new PromptFacts(PromptJson.Facts(o["facts"] ?? throw new ToolException($"{what} needs 'facts'."), none, $"{what}.facts"),
                                               PromptJson.Text(o, "heading", null)),
                    "picks" => Picks(o, what, choices),
                    var t => throw new ToolException($"{what}'s 'type' is {string.Join(", ", SectionTypes)}, not \"{t}\"."),
                };
            }).ToList();
        var risk = PromptJson.Text(window, "risk", 20) switch
        {
            null or "medium" => RiskLevel.Medium,
            "low" => RiskLevel.Low,
            "high" => RiskLevel.High,
            "critical" => RiskLevel.Critical,
            var r => throw new ToolException($"'risk' is low, medium, high or critical, not \"{r}\"."),
        };
        var timeout = window["timeoutSeconds"] switch
        {
            null => ApprovalPrompt.DefaultTimeout,
            JsonValue v when v.TryGetValue<int>(out var s) && s is >= TimeoutMin and <= TimeoutMax => TimeSpan.FromSeconds(s),
            _ => throw new ToolException($"'timeoutSeconds' is a whole number from {TimeoutMin} to {TimeoutMax}."),
        };
        var prompt = new ApprovalPrompt
        {
            // A string, or runs like the context's: strings and { text, item, count }.
            Title = window["title"] is JsonArray titleRuns
                ? new PromptParagraph(titleRuns.Select(r => PromptJson.Cell(r, null, "title run", true, trim: false)).ToList())
                : PromptJson.Text(window, "title", null) ?? throw new ToolException("A window needs a 'title'."),
            // A string, or runs: strings and { text, item, count } with the item's icon, as one wrapped paragraph.
            Context = window["context"] is JsonArray runs
                ? new PromptParagraph(runs.Select(r => PromptJson.Cell(r, null, "context run", true, trim: false)).ToList())
                : PromptJson.Context(window, none),
            Facts = window["facts"] is { } facts ? PromptJson.Facts(facts, none, "'facts'") : [],
            Sections = sections,
            Choices = choices,
            Irreversible = PromptJson.Bool(window, "irreversible"),
            Warning = PromptJson.Text(window, "warning", null),
            Risk = risk,
            IfApproved = PromptJson.Text(window, "ifApproved", null),
            IfDeclined = PromptJson.Text(window, "ifDeclined", null),
            IfApprovedItems = Strings(window, "ifApprovedItems"),
            IfDeclinedItems = Strings(window, "ifDeclinedItems"),
            ApproveLabel = PromptJson.Text(window, "approveLabel", null),
            DeclineLabel = PromptJson.Text(window, "declineLabel", null),
            OfferSession = PromptJson.Bool(window, "offerSession"),
            OfferAlways = PromptJson.Bool(window, "offerAlways"),
            Source = PromptJson.Text(window, "source", null),
            Timeout = timeout,
        };
        try { prompt.Check(); }
        catch (ArgumentException e) { throw new ToolException(e.Message); }
        return prompt;
    }

    /// <summary>
    /// A pick table: { heading?, columns, items: [{ lead: [cells], ways: [[cells]...], question?, hints? }], total?, note? }. An item
    /// with several ways adds its question to the window's choices (its options the ways' cells).
    /// </summary>
    private static PromptPicks Picks(JsonObject o, string what, List<PromptChoice> choices)
    {
        var none = PromptLimits.None;
        var columns = PromptJson.Columns(o, none, what);
        var items = (o["items"] as JsonArray ?? throw new ToolException($"{what} needs 'items': [{{ lead, ways }}].")).Select((node, i) =>
        {
            var item = node as JsonObject ?? throw new ToolException($"{what}.items[{i}] is {{ lead, ways, question?, hints? }}.");
            var lead = PromptJson.Cells(item["lead"] ?? new JsonArray(), null, none, $"{what}.items[{i}].lead");
            var ways = (item["ways"] as JsonArray ?? throw new ToolException($"{what}.items[{i}] needs 'ways'."))
                .Select(w => (IReadOnlyList<PromptCell>)PromptJson.Cells(w, columns.Count - lead.Count, none, $"A way of {what}.items[{i}]")).ToList();
            var hints = item["hints"] is JsonArray h ? h.Select(x => x is null ? null : PromptJson.Clean(x, "hint", null, true) is { Length: > 0 } t ? t : null).ToList() : null;
            int? choice = null;
            if (ways.Count > 1)
            {
                choice = choices.Count;
                choices.Add(new PromptChoice(PromptJson.Text(item, "question", null) ?? "Which?",
                                             ways.Select(w => string.Join(", ", w.Select(c => c.Plain).Where(c => c.Length > 0))).ToList()));
            }
            return new PromptPickItem(lead, ways, choice, hints);
        }).ToList();
        return new PromptPicks(columns, items, PromptJson.Text(o, "heading", null),
                               o["total"] is { } total ? PromptJson.Cells(total, columns.Count, none, $"{what}.total") : null, PromptJson.Text(o, "note", null))
        {
            PickAt = o["pickAt"] is JsonValue at && at.TryGetValue<int>(out var n) ? n : 0,
        };
    }

    private static PromptCell[] Strings(JsonObject o, string key) => o[key] switch
    {
        null => [],
        JsonArray a => a.Select(x => PromptJson.Cell(x, null, $"item of '{key}'", false)).ToArray(),
        _ => throw new ToolException($"'{key}' is a list of strings or {{ text, item }}."),
    };
}

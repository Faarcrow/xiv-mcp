using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Permissions;

/// <summary>
/// A third-party plugin's question during its call (API 3's RequestApproval): the capability it asks for and what the window shows.
/// The same parts as XIV MCP's own questions, without the button labels and choices: those stay XIV MCP's. Text is cleaned of control
/// characters; a request over a limit is refused with the limit named, so nothing the plugin sent is silently left out.
/// </summary>
public static class PluginApproval
{
    public const int TitleMax = 120, ContextMax = 600, ContextLinesMax = 5, FactsMax = 8, FactLabelMax = 40, FactValueMax = 200, ItemsMax = 30, ItemMax = 200,
                     ColumnsMax = 6, RowsMax = 30, CellMax = 80, OutcomeMax = 300, HeadingMax = 60;

    private static readonly string[] Keys = ["capability", "title", "context", "facts", "list", "table", "ifApproved", "ifDeclined"];

    /// <summary>Reads the request; throws <see cref="ToolException"/> saying what is wrong.</summary>
    public static (string Capability, ApprovalPrompt Prompt) Parse(string json)
    {
        JsonObject request;
        try { request = JsonNode.Parse(json) as JsonObject ?? throw new ToolException("The request must be a JSON object { capability, title, ... }."); }
        catch (JsonException e) { throw new ToolException($"The request is not valid JSON: {e.Message}"); }
        if (request.Select(p => p.Key).FirstOrDefault(k => !Keys.Contains(k)) is { } unknown)
            throw new ToolException(unknown is "summary"
                ? "'summary' is API 2: API 3 asks with 'title' (the question) and optional context, facts, list, table, ifApproved and ifDeclined."
                : $"Unknown key '{unknown}'. A request has: {string.Join(", ", Keys)}.");
        var capability = Text(request, "capability", 64) ?? throw new ToolException("The request needs 'capability'.");
        var title = Text(request, "title", TitleMax) ?? throw new ToolException("The request needs a 'title' the player can decide on, e.g. \"Buy 3 Hi-Potions for 1,200 gil?\".");

        var facts = new List<PromptFact>();
        if (request["facts"] is { } factsNode)
        {
            var array = factsNode as JsonArray ?? throw new ToolException("'facts' is a list of { label, value }.");
            if (array.Count > FactsMax) throw new ToolException($"'facts' has {array.Count} entries; at most {FactsMax}.");
            foreach (var f in array)
            {
                var o = f as JsonObject ?? throw new ToolException("Each fact is { label, value }.");
                facts.Add(new PromptFact(Text(o, "label", FactLabelMax) ?? throw new ToolException("A fact has no 'label'."),
                                         Text(o, "value", FactValueMax) ?? throw new ToolException("A fact has no 'value'.")));
            }
        }

        var sections = new List<PromptSection>();
        if (request["list"] is { } listNode)
        {
            var o = listNode as JsonObject ?? throw new ToolException("'list' is { heading?, items }.");
            var items = o["items"] as JsonArray ?? throw new ToolException("'list' needs 'items', a list of strings.");
            if (items.Count == 0 || items.Count > ItemsMax) throw new ToolException($"'list' has {items.Count} items; 1 to {ItemsMax}.");
            sections.Add(new PromptList(items.Select(i => Clean(i, "list item", ItemMax, false)).ToList(), Text(o, "heading", HeadingMax)));
        }
        if (request["table"] is { } tableNode)
        {
            var o = tableNode as JsonObject ?? throw new ToolException("'table' is { heading?, columns, rows, total? }.");
            var columns = (o["columns"] as JsonArray ?? throw new ToolException("'table' needs 'columns': [{ name, align? }].")).Select(c =>
            {
                var col = c as JsonObject ?? throw new ToolException("Each column is { name, align? } (align: \"left\" or \"right\").");
                var align = Text(col, "align", 20) switch
                {
                    null or "left" => PromptAlign.Left,
                    "right" => PromptAlign.Right,
                    var a => throw new ToolException($"A column's 'align' is \"left\" or \"right\", not \"{a}\"."),
                };
                return new PromptColumn(Text(col, "name", CellMax) ?? throw new ToolException("A column has no 'name'."), align);
            }).ToList();
            if (columns.Count == 0 || columns.Count > ColumnsMax) throw new ToolException($"'table' has {columns.Count} columns; 1 to {ColumnsMax}.");
            IReadOnlyList<string> Row(JsonNode? r, string what)
            {
                var cells = r as JsonArray ?? throw new ToolException($"A {what} is a list of strings, one per column.");
                if (cells.Count != columns.Count) throw new ToolException($"A {what} has {cells.Count} cells for {columns.Count} columns.");
                return cells.Select(c => Clean(c, "cell", CellMax, true)).ToList();
            }
            var rows = (o["rows"] as JsonArray ?? throw new ToolException("'table' needs 'rows'.")).Select(r => Row(r, "row")).ToList();
            if (rows.Count == 0 || rows.Count > RowsMax) throw new ToolException($"'table' has {rows.Count} rows; 1 to {RowsMax}.");
            sections.Add(new PromptTable(columns, rows, Text(o, "heading", HeadingMax), o["total"] is { } total ? Row(total, "total") : null));
        }

        // Line breaks are kept, blank lines between them dropped, and the lines counted: a context can't push XIV MCP's own lines
        // and the buttons off the screen.
        var context = Text(request, "context", ContextMax, keepLines: true) is { } text
            ? string.Join("\n", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            : null;
        if (context?.Split('\n').Length is > ContextLinesMax and var lines)
            throw new ToolException($"'context' has {lines} lines; at most {ContextLinesMax}.");

        return (capability, new ApprovalPrompt
        {
            Title = title,
            Context = context,
            Facts = facts,
            Sections = sections,
            IfApproved = Text(request, "ifApproved", OutcomeMax),
            IfDeclined = Text(request, "ifDeclined", OutcomeMax),
        });
    }

    /// <summary>An optional text: null when missing or blank.</summary>
    private static string? Text(JsonObject o, string key, int max, bool keepLines = false) =>
        o[key] is { } node && Clean(node, $"'{key}'", max, true, keepLines) is { Length: > 0 } s ? s : null;

    /// <summary>A string, its control characters made spaces (line breaks kept where asked), trimmed and at most <paramref name="max"/> long.</summary>
    private static string Clean(JsonNode? node, string what, int max, bool emptyOk, bool keepLines = false)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw)) throw new ToolException($"{what} must be a string.");
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw) sb.Append(c == '\n' && keepLines ? c : char.IsControl(c) ? ' ' : c);
        var s = sb.ToString().Trim();
        if (s.Length > max) throw new ToolException($"{what} is {s.Length} characters long; at most {max}.");
        if (s.Length == 0 && !emptyOk) throw new ToolException($"A {what} is empty.");
        return s;
    }
}

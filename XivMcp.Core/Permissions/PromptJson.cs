using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Permissions;

/// <summary>What a window read from JSON may hold; null: no limit.</summary>
internal sealed record PromptLimits(int? Title = null, int? Context = null, int? ContextLines = null, int? Facts = null, int? FactLabel = null,
                                    int? FactValue = null, int? Items = null, int? Item = null, int? Columns = null, int? Rows = null, int? Cell = null,
                                    int? Outcome = null, int? Heading = null)
{
    /// <summary>
    /// Whether cells may show a plugin's icon or a color swatch: XIV MCP's own windows only, so a third-party plugin can't put another
    /// plugin's (or XIV MCP's) icon beside its text.
    /// </summary>
    public bool OwnCells { get; init; } = true;

    public static readonly PromptLimits None = new();
}

/// <summary>
/// Reads the parts of an <see cref="ApprovalPrompt"/> from JSON, for <see cref="PluginApproval"/> (with its limits) and
/// <see cref="DeveloperApproval"/> (without): one reader, so the two can't drift apart. Text is cleaned of control characters
/// (line breaks kept in the context, blank lines dropped); anything wrong is refused with a <see cref="ToolException"/> saying what.
/// </summary>
internal static class PromptJson
{
    public static JsonObject Object(string json, string shape)
    {
        try { return JsonNode.Parse(json) as JsonObject ?? throw new ToolException($"The request must be a JSON object {shape}."); }
        catch (JsonException e) { throw new ToolException($"The request is not valid JSON: {e.Message}"); }
    }

    /// <summary>An optional text: null when missing or blank.</summary>
    public static string? Text(JsonObject o, string key, int? max, bool keepLines = false) =>
        o[key] is { } node && Clean(node, $"'{key}'", max, true, keepLines) is { Length: > 0 } s ? s : null;

    /// <summary>
    /// A string, its control characters made spaces (line breaks kept where asked), trimmed (unless <paramref name="trim"/> is off: a
    /// run of a paragraph keeps the spaces between it and the next) and at most <paramref name="max"/> long.
    /// </summary>
    public static string Clean(JsonNode? node, string what, int? max, bool emptyOk, bool keepLines = false, bool trim = true)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw)) throw new ToolException($"{what} must be a string.");
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw) sb.Append(c == '\n' && keepLines ? c : char.IsControl(c) ? ' ' : c);
        var s = trim ? sb.ToString().Trim() : sb.ToString();
        if (s.Length > max) throw new ToolException($"{what} is {s.Length} characters long; at most {max}.");
        if (s.Length == 0 && !emptyOk) throw new ToolException($"A {what} is empty.");
        return s;
    }

    public static bool Bool(JsonObject o, string key) => o[key] switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw new ToolException($"'{key}' must be true or false."),
    };

    /// <summary>The context: its lines kept, blank ones dropped, and counted, so it can't push the rest of the window off the screen.</summary>
    public static string? Context(JsonObject o, PromptLimits limits)
    {
        var context = Text(o, "context", limits.Context, keepLines: true) is { } text
            ? string.Join("\n", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            : null;
        if (limits.ContextLines is { } most && context?.Split('\n').Length is { } lines && lines > most)
            throw new ToolException($"'context' has {lines} lines; at most {most}.");
        return context;
    }

    public static List<PromptFact> Facts(JsonNode node, PromptLimits limits, string what)
    {
        var array = node as JsonArray ?? throw new ToolException($"{what} is a list of {{ label, value }}.");
        if (array.Count > limits.Facts) throw new ToolException($"{what} has {array.Count} entries; at most {limits.Facts}.");
        return array.Select(f =>
        {
            var o = f as JsonObject ?? throw new ToolException("Each fact is { label, value }.");
            return new PromptFact(Text(o, "label", limits.FactLabel) ?? throw new ToolException("A fact has no 'label'."),
                                  Text(o, "value", limits.FactValue) ?? throw new ToolException("A fact has no 'value'."));
        }).ToList();
    }

    public static PromptList List(JsonNode node, PromptLimits limits, string what)
    {
        var o = node as JsonObject ?? throw new ToolException($"{what} is {{ heading?, items }}.");
        var items = o["items"] as JsonArray ?? throw new ToolException($"{what} needs 'items', a list of strings.");
        Count(items.Count, limits.Items, what, "items");
        return new PromptList(items.Select(i => Cell(i, limits.Item, "list item", false, own: limits.OwnCells)).ToList(), Text(o, "heading", limits.Heading));
    }

    public static PromptTable Table(JsonNode node, PromptLimits limits, string what)
    {
        var o = node as JsonObject ?? throw new ToolException($"{what} is {{ heading?, columns, rows, total?, note? }}.");
        var columns = Columns(o, limits, what);
        IReadOnlyList<PromptCell> Row(JsonNode? r, string kind)
        {
            var cells = r as JsonArray ?? throw new ToolException($"A {kind} is a list of cells, one per column.");
            if (cells.Count != columns.Count) throw new ToolException($"A {kind} has {cells.Count} cells for {columns.Count} columns.");
            return cells.Select(c => Cell(c, limits.Cell, "cell", true, own: limits.OwnCells)).ToList();
        }
        var rows = (o["rows"] as JsonArray ?? throw new ToolException($"{what} needs 'rows'.")).Select(r => Row(r, "row")).ToList();
        Count(rows.Count, limits.Rows, what, "rows");
        return new PromptTable(columns, rows, Text(o, "heading", limits.Heading), o["total"] is { } total ? Row(total, "total") : null,
                               Text(o, "note", limits.Outcome));
    }

    /// <summary>A table's 'columns': [{ name, align? }], align "left" (the default) or "right".</summary>
    public static List<PromptColumn> Columns(JsonObject o, PromptLimits limits, string what)
    {
        var columns = (o["columns"] as JsonArray ?? throw new ToolException($"{what} needs 'columns': [{{ name, align? }}].")).Select(c =>
        {
            var col = c as JsonObject ?? throw new ToolException("Each column is { name, align? } (align: \"left\" or \"right\").");
            var align = Text(col, "align", 20) switch
            {
                null or "left" => PromptAlign.Left,
                "right" => PromptAlign.Right,
                var a => throw new ToolException($"A column's 'align' is \"left\" or \"right\", not \"{a}\"."),
            };
            return new PromptColumn(Text(col, "name", limits.Cell) ?? throw new ToolException("A column has no 'name'."), align);
        }).ToList();
        Count(columns.Count, limits.Columns, what, "columns");
        return columns;
    }

    /// <summary>A list of cells, as many as <paramref name="cells"/> (when given).</summary>
    public static List<PromptCell> Cells(JsonNode? node, int? cells, PromptLimits limits, string what)
    {
        var array = node as JsonArray ?? throw new ToolException($"{what} is a list of cells.");
        if (cells is { } n && array.Count != n) throw new ToolException($"{what} has {array.Count} cells for {n} columns.");
        return array.Select(c => Cell(c, limits.Cell, "cell", true, own: limits.OwnCells)).ToList();
    }

    /// <summary>
    /// A table cell or list item: its text, or { text, item?, hq?, count? } with the item whose game icon goes before the text, and how
    /// many; with <paramref name="own"/> (XIV MCP's windows) also plugin? (a plugin's icon) and swatch? (a color).
    /// </summary>
    public static PromptCell Cell(JsonNode? node, int? max, string what, bool emptyOk, bool trim = true, bool own = true)
    {
        if (node is not JsonObject cell) return new PromptCell(Clean(node, what, max, emptyOk, keepLines: !trim, trim: trim));
        if (!own && (cell["plugin"] is not null || cell["swatch"] is not null))
            throw new ToolException($"A {what} can't have 'plugin' or 'swatch' here: only 'text', 'item', 'hq' and 'count'.");
        var item = cell["item"] switch
        {
            null => (uint?)null,
            JsonValue v when v.TryGetValue<uint>(out var id) && id > 0 => id,
            _ => throw new ToolException($"A {what}'s 'item' is an item id (a positive whole number)."),
        };
        var count = cell["count"] switch
        {
            null => (long?)null,
            JsonValue v when v.TryGetValue<long>(out var n) && n >= 0 => n,
            _ => throw new ToolException($"A {what}'s 'count' is a whole number."),
        };
        return new PromptCell(cell["text"] is { } text ? Clean(text, what, max, emptyOk, keepLines: !trim, trim: trim) : "", item, Bool(cell, "hq"), count)
        {
            Plugin = Text(cell, "plugin", 64),
            Swatch = cell["swatch"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var hex) && hex.TrimStart('#') is { Length: 6 } digits
                                 && uint.TryParse(digits, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var rgb) => rgb,
                _ => throw new ToolException($"A {what}'s 'swatch' is a color written \"#RRGGBB\"."),
            },
        };
    }

    /// <summary>At least one, and at most <paramref name="max"/> when there is a limit.</summary>
    private static void Count(int n, int? max, string what, string unit)
    {
        if (n > 0 && !(n > max)) return;
        throw new ToolException(max is null ? $"{what} has no {unit}." : $"{what} has {n} {unit}; 1 to {max}.");
    }
}

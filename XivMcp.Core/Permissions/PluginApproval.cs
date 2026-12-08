using System.Collections.Generic;
using System.Linq;
using XivMcp.Mcp;

namespace XivMcp.Permissions;

/// <summary>
/// A third-party plugin's question during its call (API 3's RequestApproval): the capability it asks for and what the window shows.
/// The same parts as XIV MCP's own questions, without the button labels, choices, risk or preview: those stay XIV MCP's. A request
/// over a limit is refused with the limit named, so nothing the plugin sent is silently left out.
/// </summary>
public static class PluginApproval
{
    public const int TitleMax = 120, ContextMax = 600, ContextLinesMax = 5, FactsMax = 8, FactLabelMax = 40, FactValueMax = 200, ItemsMax = 30, ItemMax = 200,
                     ColumnsMax = 6, RowsMax = 30, CellMax = 80, OutcomeMax = 300, HeadingMax = 60;

    private static readonly PromptLimits Limits = new(TitleMax, ContextMax, ContextLinesMax, FactsMax, FactLabelMax, FactValueMax, ItemsMax, ItemMax,
                                                      ColumnsMax, RowsMax, CellMax, OutcomeMax, HeadingMax) { OwnCells = false };

    private static readonly string[] Keys = ["capability", "title", "context", "facts", "list", "table", "ifApproved", "ifDeclined"];

    /// <summary>Reads the request; throws <see cref="ToolException"/> saying what is wrong.</summary>
    public static (string Capability, ApprovalPrompt Prompt) Parse(string json)
    {
        var request = PromptJson.Object(json, "{ capability, title, ... }");
        if (request.Select(p => p.Key).FirstOrDefault(k => !Keys.Contains(k)) is { } unknown)
            throw new ToolException(unknown is "summary"
                ? "'summary' is API 2: API 3 asks with 'title' (the question) and optional context, facts, list, table, ifApproved and ifDeclined."
                : $"Unknown key '{unknown}'. A request has: {string.Join(", ", Keys)}.");
        var capability = PromptJson.Text(request, "capability", 64) ?? throw new ToolException("The request needs 'capability'.");
        var title = PromptJson.Text(request, "title", TitleMax)
                    ?? throw new ToolException("The request needs a 'title' the player can decide on, e.g. \"Buy 3 Hi-Potions for 1,200 gil?\".");
        var sections = new List<PromptSection>();
        if (request["list"] is { } list) sections.Add(PromptJson.List(list, Limits, "'list'"));
        if (request["table"] is { } table) sections.Add(PromptJson.Table(table, Limits, "'table'"));
        return (capability, new ApprovalPrompt
        {
            Title = title,
            Context = PromptJson.Context(request, Limits),
            Facts = request["facts"] is { } facts ? PromptJson.Facts(facts, Limits, "'facts'") : [],
            Sections = sections,
            IfApproved = PromptJson.Text(request, "ifApproved", OutcomeMax),
            IfDeclined = PromptJson.Text(request, "ifDeclined", OutcomeMax),
        });
    }
}

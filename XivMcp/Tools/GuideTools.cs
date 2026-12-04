using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using XivMcp.Guide;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Tools;

/// <summary>get_guide: the assistant's guide (XivMcp.Core/Guide), with what this session can't use right now.</summary>
internal static class GuideTools
{
    public static McpTool Create(Func<ToolRegistry> registry, Func<ToolGate> gate) => new()
    {
        Name = "get_guide",
        // The topic list sits in the parameter's description: search ranks on tool descriptions, and a list of every kind of task
        // there made this tool match almost any request, ahead of the tools it explains.
        Description = "How to do a kind of task with XIV MCP: which tools, in which order, what to check first, what to do when it fails.\n" +
                      "Without a topic it lists the topics. A topic's text also says which of its tools can't be used right now and why.",
        InputSchema = $$"""
            { "type": "object", "properties": { "topic": { "type": "string", "description": "Topic id: {{string.Join(", ", AssistantGuide.Topics.Select(t => t.Id))}}. Leave out to list them with what each is for." } } }
            """,
        Handler = (args, _) =>
        {
            if (args.String("topic") is not { } id)
                return Task.FromResult<object?>(new { topics = AssistantGuide.Topics.Select(t => new { id = t.Id, t.Title, when = t.When }).ToList() });
            var topic = AssistantGuide.Find(id)
                        ?? throw new ToolException($"No guide topic '{id}'. Topics: {string.Join(", ", AssistantGuide.Topics.Select(t => t.Id))}.");
            return Task.FromResult<object?>(new
            {
                topic = topic.Id,
                topic.Title,
                text = topic.Body,
                unavailable = Unavailable(AssistantGuide.MentionedTools(topic.Body).Concat(topic.Tools).Distinct(), registry(), gate()),
            });
        },
    };

    /// <summary>The tools a topic names that this session can't call, each with why (missing plugin, setting off).</summary>
    private static List<object> Unavailable(IEnumerable<string> names, ToolRegistry registry, ToolGate gate)
    {
        var result = new List<object>();
        foreach (var name in names)
        {
            if (!registry.TryGet(name, out var tool))
            {
                result.Add(new { tool = name, why = "Not part of this version of XIV MCP." });
                continue;
            }
            if (!tool.IsAvailable)
            {
                var needs = ToolRequirements.For(name).Where(r => r.Need == Need.Needed).Select(r => r.Names(p => p)).ToList();
                result.Add(new { tool = name, why = needs.Count > 0 ? $"Needs {string.Join(" and ", needs)}, which is not installed or not loaded." : "Not available right now." });
            }
            else if (!gate.IsListed(tool) && PermissionCatalog.GroupOf(tool) is { } group)
                result.Add(new { tool = name, why = $"'{group.Title}' is off in /xivmcp; the player can turn it on." });
        }
        return result;
    }
}

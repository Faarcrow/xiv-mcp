using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace XivMcp.Guide;

/// <summary>
/// One topic of the assistant's guide: which tools to use for a kind of task, in which order, and what to check. Written for the
/// assistant, not the player (the docs pages are the player's).
/// </summary>
/// <param name="Id">Short id the assistant asks for (get_guide topic=...).</param>
/// <param name="When">One line: the requests this topic is for, in the player's words.</param>
/// <param name="Tools">The tools to start with, in order; the server instructions route to them.</param>
public sealed record GuideTopic(string Id, string Title, string When, IReadOnlyList<string> Tools, string Body);

/// <summary>
/// The guide: one source for the server instructions, get_guide and the skill files. Topics are markdown files under Guide/Topics
/// (embedded), with a front matter of id, title, when and tools.
/// </summary>
public static partial class AssistantGuide
{
    /// <summary>The order topics are listed in: what players ask for most first. Declared before Topics, which reads it.</summary>
    private static readonly List<string> Order =
    [
        "items", "jobs", "quests", "travel", "buying", "market", "retainers", "crafting", "fishing", "deliveries", "duties", "gear",
        "fashion", "gold-saucer", "trading", "plugins", "game",
    ];

    public static IReadOnlyList<GuideTopic> Topics { get; } = Load();

    /// <summary>The text the server instructions are built from (Guide/instructions.md).</summary>
    public static string InstructionsTemplate { get; } = Read("guide/instructions.md");

    public static GuideTopic? Find(string id) =>
        Topics.FirstOrDefault(t => t.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Tool names written in backticks in a text (`get_job`), in order of first mention.</summary>
    public static IReadOnlyList<string> MentionedTools(string text) =>
        ToolMention().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();

    [GeneratedRegex(@"`([a-z][a-z0-9]*(?:_[a-z0-9]+)+)`")]
    private static partial Regex ToolMention();

    internal static GuideTopic Parse(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) throw new FormatException("A guide topic starts with a front matter (---).");
        var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (end < 0) throw new FormatException("A guide topic's front matter has no closing ---.");
        var fields = text[4..end].Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        string Field(string key) => fields.TryGetValue(key, out var v) && v.Length > 0 ? v : throw new FormatException($"A guide topic needs '{key}'.");
        return new GuideTopic(
            Field("id"), Field("title"), Field("when"),
            Field("tools").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            text[(end + 5)..].Trim());
    }

    private static List<GuideTopic> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("guide/topics/", StringComparison.Ordinal))
            .Select(n => Parse(Read(n)))
            .OrderBy(t => Order.IndexOf(t.Id) is var i && i < 0 ? int.MaxValue : i)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static string Read(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Guide resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace XivMcp.Guide;

/// <summary>
/// The guide as an Agent Skill (a folder with SKILL.md and references/), for the AI apps that read skills from a folder: Claude Code
/// (~\.claude\skills), and Codex, Copilot, Cursor, Grok and opencode (~\.agents\skills). Front matter only uses what every app accepts
/// (name equal to the folder name, a description under 1,024 characters, metadata as strings). The metadata marks the folder as XIV
/// MCP's, with a hash of the content, so an outdated copy is rewritten and a folder someone else made is never touched.
/// </summary>
public static partial class SkillFiles
{
    public const string Name = "xiv-mcp";

    /// <summary>Kept under the 1,024 characters VS Code and the skills standard allow.</summary>
    public const int DescriptionLimit = 1024;

    public const string Description =
        "Use when the player asks about their Final Fantasy XIV character or game, or wants something done in the game with the XIV MCP " +
        "tools (the ffxiv server), such as bags and retainers, what an item is for or where to get it, quests and allied society dailies, travel, " +
        "buying from vendors, the market board, crafting, gathering, fishing, custom deliveries, duties, gear and glamour, the Fashion " +
        "Report, Triple Triad, or background jobs (is it done, why did it stop). Says which tools to start with, in which order, and how " +
        "to watch long jobs without polling.";

    /// <summary>
    /// The full skill: SKILL.md (start, rules, routing) and one reference file per guide topic. Paths use '/'. Without a version (as
    /// served over MCP) the bytes only change with the guide, so apps that approve a skill by its digests don't ask again per release.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Full(string? version)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in AssistantGuide.Topics)
            files[$"references/{t.Id}.md"] = $"# {t.Title}\n\nFor: {t.When}\n\n{t.Body}\n";
        var routing = AssistantGuide.Topics.Select(t =>
            $"- **{t.Title}** ({t.When}): start with {string.Join(", ", t.Tools.Select(n => $"`{n}`"))}. Details: [references/{t.Id}.md](references/{t.Id}.md)");
        var body = $"""
            # XIV MCP: doing things in Final Fantasy XIV

            XIV MCP is an MCP server inside the player's game. Its tools read the character and the game, and act in it.

            ## Start

            - Call `get_game_status` first: whether a character is logged in, where, and whether it is busy.
            - Read the reference for the task below before the first acting call. `get_guide` with the topic id gives the same text,
              plus which of its tools can't be used right now and why.

            ## Rules

            {Rules()}

            ## Tasks

            {string.Join("\n", routing)}
            """;
        files["SKILL.md"] = Sign(Header(Description, version) + body.Replace("\r\n", "\n") + "\n", files);
        return files;
    }

    /// <summary>
    /// The skill for Claude Desktop's chat, uploaded once by the player (XIV MCP can't refresh it there): when to use XIV MCP and to read
    /// the guide through get_guide, which stays current with the plugin.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Thin(string version)
    {
        var topics = string.Join("\n", AssistantGuide.Topics.Select(t => $"- `{t.Id}`: {t.When}"));
        var body = $"""
            # XIV MCP: doing things in Final Fantasy XIV

            XIV MCP is an MCP server inside the player's game. Its tools read the character and the game, and act in it.

            1. Call `get_game_status` first: whether a character is logged in, where, and whether it is busy.
            2. Before the first acting call of a task, call `get_guide` with the task's topic. It says which tools to use, in which
               order, what to check first, and which tools can't be used right now and why.
            3. Long or many-step work goes into a background job (`start_job`); `wait_for_job` waits for it to stop. Never call
               `get_job` in a loop.
            4. Spending, story choices and how to pay are asked of the player in a window in the game: call the tool and let the game ask.

            Topics:
            {topics}
            """;
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        files["SKILL.md"] = Sign(Header(Description, version) + body.Replace("\r\n", "\n") + "\n", files);
        return files;
    }

    /// <summary>Whether a SKILL.md is one XIV MCP wrote (its metadata has XIV MCP's hash).</summary>
    public static bool IsOurs(string skillMd) => HashOf(skillMd) is not null;

    /// <summary>The content hash in a SKILL.md XIV MCP wrote, or null.</summary>
    public static string? HashOf(string skillMd) => HashLine().Match(skillMd) is { Success: true } m ? m.Groups[1].Value : null;

    private static string Rules()
    {
        // The instructions' rules, without the app-specific waiting advice: a skill folder is shared by several apps.
        var rules = AssistantGuide.InstructionsTemplate.Replace("\r\n", "\n").Split('\n')
            .SkipWhile(l => l != "Rules:").Skip(1).TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal))
            .Select(l => l.Replace(" {waiting}", " Watch it with `wait_for_job`: wait right away if your app keeps the conversation free " +
                                                 "while a tool runs, otherwise only while the player waits for the result too. Never call `get_job` in a loop."));
        return string.Join("\n", rules);
    }

    private static string Header(string description, string? version) =>
        $"---\nname: {Name}\ndescription: {description}\nmetadata:\n" + (version is null ? "" : $"  xivmcp-version: \"{version}\"\n") +
        "  xivmcp-hash: \"{hash}\"\n---\n\n";

    /// <summary>Puts the hash of every file (SKILL.md with the hash left out) into SKILL.md's metadata.</summary>
    private static string Sign(string skillMd, IReadOnlyDictionary<string, string> others)
    {
        var all = new StringBuilder(skillMd);
        foreach (var (path, text) in others) all.Append('\0').Append(path).Append('\0').Append(text);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))[..16].ToLowerInvariant();
        return skillMd.Replace("{hash}", hash);
    }

    [GeneratedRegex("""^  xivmcp-hash: "([0-9a-f]{16})"$""", RegexOptions.Multiline)]
    private static partial Regex HashLine();
}

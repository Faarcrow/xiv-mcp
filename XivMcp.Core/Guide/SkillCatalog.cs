using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XivMcp.Guide;

/// <summary>
/// The how-to skill served over MCP (the skills extension of 2026-07-28): skills/list and skills/get describe it, resources/read
/// serves its files. One skill, xiv-mcp, at skill://xiv-mcp/SKILL.md with its references beside it; every file is listed with a
/// SHA-256 digest and size, as apps check both and tie their approval to them.
/// </summary>
public sealed class SkillCatalog
{
    public const string Scheme = "skill://";

    private readonly IReadOnlyDictionary<string, string> files;
    private readonly string skillMd;

    public SkillCatalog(IReadOnlyDictionary<string, string> files)
    {
        this.files = files;
        skillMd = files["SKILL.md"];
    }

    /// <summary>The skill as served: no version in its files, so its digests only change with the guide.</summary>
    public static SkillCatalog Current { get; } = new(SkillFiles.Full(null));

    public static string Uri(string path) => $"{Scheme}{SkillFiles.Name}/{path}";

    public string SkillUri => Uri("SKILL.md");

    /// <summary>The file at a skill:// URI, or null.</summary>
    public string? Read(string uri) =>
        uri.StartsWith(Scheme + SkillFiles.Name + "/", StringComparison.Ordinal) && files.TryGetValue(uri[(Scheme.Length + SkillFiles.Name.Length + 1)..], out var text)
            ? text : null;

    /// <summary>The Skill object of skills/list and skills/get.</summary>
    public JsonObject Skill() => new()
    {
        ["uri"] = SkillUri,
        ["frontmatter"] = Frontmatter(),
        ["resources"] = new JsonArray([.. files.OrderBy(f => f.Key == "SKILL.md" ? 0 : 1).ThenBy(f => f.Key, StringComparer.Ordinal).Select(f => (JsonNode)new JsonObject
        {
            ["uri"] = Uri(f.Key),
            ["digest"] = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.Value))).ToLowerInvariant(),
            ["size"] = Encoding.UTF8.GetByteCount(f.Value),
        })]),
    };

    /// <summary>SKILL.md's front matter as an object, every field as written.</summary>
    public JsonObject Frontmatter()
    {
        var block = skillMd.Split("\n---\n", 2)[0]["---\n".Length..];
        var result = new JsonObject();
        JsonObject? map = null;
        foreach (var line in block.Split('\n'))
        {
            if (line.StartsWith("  ", StringComparison.Ordinal) && map is not null)
            {
                var (k, v) = Pair(line.Trim());
                map[k] = v;
                continue;
            }
            var (key, value) = Pair(line);
            if (value.Length == 0) { map = new JsonObject(); result[key] = map; }
            else { map = null; result[key] = value; }
        }
        return result;

        static (string, string) Pair(string l)
        {
            var i = l.IndexOf(':');
            return (l[..i].Trim(), l[(i + 1)..].Trim().Trim('"'));
        }
    }

    /// <summary>resources/read's entry for a skill file: SKILL.md comes with the skill's name and description.</summary>
    public JsonObject? Resource(string uri)
    {
        if (Read(uri) is not { } text) return null;
        var entry = new JsonObject { ["uri"] = uri, ["mimeType"] = "text/markdown", ["text"] = text };
        if (uri == SkillUri)
        {
            entry["name"] = SkillFiles.Name;
            entry["description"] = SkillFiles.Description;
        }
        return entry;
    }
}

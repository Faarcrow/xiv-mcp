using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Connect;

/// <summary>
/// One setup XIV MCP made on the Connect tab: an app on a host, for one project or all projects. Paths are native to the host.
/// Saved with the plugin's settings, so the tab can list, update and remove it, and refresh its skill when the guide changes.
/// </summary>
public sealed class AppSetupRecord
{
    public string App { get; set; } = "";

    /// <summary><see cref="AppHost.Id"/>: "windows", "wsl:&lt;distro&gt;" or "wine".</summary>
    public string Host { get; set; } = "";

    public bool Global { get; set; }

    /// <summary>The project folder; null for all projects.</summary>
    public string? Folder { get; set; }

    public string ConfigFile { get; set; } = "";

    /// <summary>The skill folder XIV MCP wrote for this setup, or null.</summary>
    public string? SkillFolder { get; set; }

    /// <summary>Files and folders XIV MCP created for this setup (config file, .cursor, .agents/skills ...): removed again once empty.</summary>
    public List<string> Created { get; set; } = [];

    public AppScope ToScope() => Global ? AppScope.Global : AppScope.Project;

    public bool SameAs(AppSetupRecord other) =>
        App == other.App && Host == other.Host && Global == other.Global && string.Equals(Folder, other.Folder, StringComparison.Ordinal);

    /// <summary>Whether another setup in <paramref name="all"/> still uses this one's skill folder (several apps read .agents/skills).</summary>
    public bool SkillShared(IEnumerable<AppSetupRecord> all) =>
        SkillFolder is not null && all.Any(o => !ReferenceEquals(o, this) && o.Host == Host && string.Equals(o.SkillFolder, SkillFolder, StringComparison.Ordinal));

    /// <summary>Whether another setup in <paramref name="all"/> uses this one's config file (Claude Code and Copilot CLI share .mcp.json).</summary>
    public bool FileShared(IEnumerable<AppSetupRecord> all) =>
        all.Any(o => !ReferenceEquals(o, this) && o.Host == Host && string.Equals(o.ConfigFile, ConfigFile, StringComparison.Ordinal));
}

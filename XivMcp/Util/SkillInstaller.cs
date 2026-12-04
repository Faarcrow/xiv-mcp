using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using XivMcp.Guide;

namespace XivMcp.Util;

/// <summary>
/// Puts the guide where AI apps read skills (<see cref="SkillFiles"/>): ~\.claude\skills\xiv-mcp for Claude Code, ~\.agents\skills\xiv-mcp
/// for Codex, GitHub Copilot, Cursor, Grok and opencode. Only folders XIV MCP wrote itself are ever changed or deleted; they are brought
/// up to date when the plugin starts, and removed when the last app using one is taken out on the Connect tab.
/// </summary>
internal static class SkillInstaller
{
    public enum State { None, Current, Outdated, NotOurs }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Version => typeof(SkillInstaller).Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>The skills folder an app reads, or null for apps without one (Claude Desktop's chat, LM Studio, other apps).</summary>
    public static string? Root(string appId) => appId switch
    {
        "claude" => Path.Combine(Home, ".claude", "skills"),
        "codex" or "copilot" or "cursor" or "grok" or "opencode" or "vscode" => Path.Combine(Home, ".agents", "skills"),
        _ => null,
    };

    private static string Folder(string root) => Path.Combine(root, SkillFiles.Name);

    private static IEnumerable<string> Roots => new[] { "claude", "codex" }.Select(a => Root(a)!);

    public static State StateOf(string appId) => Root(appId) is { } root ? StateAt(Folder(root)) : State.None;

    private static State StateAt(string folder)
    {
        var skill = Path.Combine(folder, "SKILL.md");
        if (!Directory.Exists(folder)) return State.None;
        try
        {
            if (!File.Exists(skill)) return State.NotOurs;
            var text = File.ReadAllText(skill);
            if (SkillFiles.HashOf(text) is not { } hash) return State.NotOurs;
            return hash == SkillFiles.HashOf(SkillFiles.Full(Version)["SKILL.md"]) ? State.Current : State.Outdated;
        }
        catch { return State.NotOurs; }
    }

    /// <summary>Writes (or rewrites) the skill for an app and remembers that the app uses it.</summary>
    public static ClientInstaller.Result Install(string appId, Configuration config)
    {
        if (Root(appId) is not { } root) return new(false, "This app does not read skills from a folder.");
        if (config.SkillAppsOverMcp.Contains(appId)) return new(true, "It reads the how-to skill from XIV MCP itself, so no folder is needed.");
        var folder = Folder(root);
        if (StateAt(folder) == State.NotOurs)
            return new(false, $"{folder} exists and was not made by XIV MCP, so it was left alone.");
        try
        {
            Write(folder, SkillFiles.Full(Version));
            if (config.SkillApps.Add(appId)) config.Save();
            return new(true, $"Added the how-to skill in {folder}.");
        }
        catch (Exception ex) { return new(false, $"Could not write the skill: {ex.Message}"); }
    }

    /// <summary>Forgets that an app uses the skill, and deletes the folder when no other app XIV MCP set up still reads it.</summary>
    public static ClientInstaller.Result Remove(string appId, Configuration config)
    {
        if (Root(appId) is not { } root) return new(true, "");
        if (config.SkillApps.Remove(appId)) config.Save();
        var folder = Folder(root);
        if (config.SkillApps.Any(a => Root(a) == root)) return new(true, "The how-to skill stays: another app you set up reads the same folder.");
        if (StateAt(folder) is State.None) return new(true, "");
        if (StateAt(folder) is State.NotOurs) return new(true, $"{folder} was not made by XIV MCP, so it was left alone.");
        try
        {
            Directory.Delete(folder, true);
            return new(true, "Removed the how-to skill.");
        }
        catch (Exception ex) { return new(false, $"Could not remove the skill: {ex.Message}"); }
    }

    /// <summary>
    /// An app read the skill from XIV MCP itself (skills over MCP): remember it, and remove the copy XIV MCP wrote in its own skills
    /// folder, so the app doesn't list the skill twice. Only for folders no other app set up here reads.
    /// </summary>
    public static void ServedOverMcp(string appId, Configuration config)
    {
        if (Root(appId) is not { } root || !config.SkillAppsOverMcp.Add(appId)) return;
        config.SkillApps.Remove(appId);
        config.Save();
        Svc.Log.Information($"[MCP] {appId} reads the how-to skill over MCP.");
        if (config.SkillApps.Any(a => Root(a) == root)) return;
        var folder = Folder(root);
        if (StateAt(folder) is not (State.Current or State.Outdated)) return;
        try
        {
            Directory.Delete(folder, true);
            Svc.Log.Information($"[MCP] Removed the how-to skill's copy in {folder}: the app gets it from XIV MCP.");
        }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not remove {folder}: {ex.Message}"); }
    }

    /// <summary>At plugin start: brings every skill folder XIV MCP wrote up to date with this version's guide.</summary>
    public static void RefreshAll()
    {
        foreach (var root in Roots.Distinct())
        {
            var folder = Folder(root);
            if (StateAt(folder) != State.Outdated) continue;
            try
            {
                Write(folder, SkillFiles.Full(Version));
                Svc.Log.Information($"[MCP] Updated the how-to skill in {folder}.");
            }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not update the how-to skill in {folder}: {ex.Message}"); }
        }
    }

    /// <summary>Saves the skill folder for an app XIV MCP can't reach (another app, or one inside WSL) and shows it in Explorer.</summary>
    public static ClientInstaller.Result SaveFolder()
    {
        var folder = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "skill", SkillFiles.Name);
        try
        {
            Write(folder, SkillFiles.Full(Version));
            Process.Start("explorer.exe", $"\"{folder}\"");
            return new(true, $"Saved to {folder}. Copy the xiv-mcp folder into your app's skills folder.");
        }
        catch (Exception ex) { return new(false, $"Could not save the skill: {ex.Message}"); }
    }

    /// <summary>Saves the short skill as a ZIP for Claude Desktop's chat (uploaded by the player) and shows it in Explorer.</summary>
    public static ClientInstaller.Result SaveDesktopZip()
    {
        var zip = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "xiv-mcp-skill.zip");
        try
        {
            File.Delete(zip);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (var (path, text) in SkillFiles.Thin(Version))
                {
                    using var writer = new StreamWriter(archive.CreateEntry($"{SkillFiles.Name}/{path}").Open());
                    writer.Write(text);
                }
            Process.Start("explorer.exe", $"/select,\"{zip}\"");
            return new(true, $"Saved {zip}.");
        }
        catch (Exception ex) { return new(false, $"Could not save the skill: {ex.Message}"); }
    }

    /// <summary>Writes the files and deletes files XIV MCP wrote earlier that this version no longer has.</summary>
    private static void Write(string folder, IReadOnlyDictionary<string, string> files)
    {
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, old).Replace('\\', '/');
            if (!files.ContainsKey(relative)) File.Delete(old);
        }
        // SKILL.md last: until it carries the new hash, a half-written folder still reads as outdated and is written again.
        foreach (var (path, text) in files.OrderBy(f => f.Key == "SKILL.md"))
        {
            var target = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, text);
        }
    }
}

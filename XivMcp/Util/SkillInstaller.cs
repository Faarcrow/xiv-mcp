using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using XivMcp.Connect;
using XivMcp.Guide;

namespace XivMcp.Util;

/// <summary>
/// Writes the guide as an Agent Skill (<see cref="SkillFiles"/>) where an app set up on the Connect tab reads skills, in the project or
/// for all projects (<see cref="AppSetups.SkillFolder"/>). Only folders XIV MCP wrote itself are ever changed or deleted: their
/// SKILL.md carries XIV MCP's hash. They are brought up to date when the plugin starts.
/// </summary>
internal static class SkillInstaller
{
    public enum State { None, Current, Outdated, NotOurs }

    private static string Version => typeof(SkillInstaller).Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>The skill folders older XIV MCP versions wrote for all projects (before setups were remembered), kept current too.</summary>
    private static IEnumerable<string> LegacyFolders
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, ".claude", "skills", SkillFiles.Name);
            yield return Path.Combine(home, ".agents", "skills", SkillFiles.Name);
        }
    }

    public static State StateAt(string folder)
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

    /// <summary>Writes (or rewrites) the skill in <paramref name="folder"/> (native to the host); <paramref name="created"/> lists the folders made for it.</summary>
    public static ClientInstaller.Result Write(AppHost host, string folder, string? project, out List<string> created)
    {
        created = [];
        var access = host.Access(folder);
        if (StateAt(access) == State.NotOurs) return new(false, $"{host.Display(folder)} exists and was not made by XIV MCP, so the skill was left alone.");
        try
        {
            created = AppInstaller.CreateFolders(host, folder, project);
            WriteFiles(access, SkillFiles.Full(Version));
            return new(true, $"Added the how-to skill in {host.Display(folder)}.");
        }
        catch (Exception ex) { return new(false, $"Could not write the skill: {ex.Message}"); }
    }

    /// <summary>Deletes a skill folder XIV MCP wrote; one it did not write is left alone.</summary>
    public static ClientInstaller.Result Delete(AppHost host, string folder)
    {
        var access = host.Access(folder);
        switch (StateAt(access))
        {
            case State.None: return new(true, "");
            case State.NotOurs: return new(true, $"{host.Display(folder)} was not made by XIV MCP, so it was left alone.");
        }
        try
        {
            Directory.Delete(access, true);
            return new(true, "Removed the how-to skill.");
        }
        catch (Exception ex) { return new(false, $"Could not remove the skill: {ex.Message}"); }
    }

    /// <summary>
    /// Claude Code read the skill from XIV MCP itself (skills over MCP): remember it, and delete the copies XIV MCP wrote for Claude Code,
    /// so it does not list the skill twice. Copies other apps read too (none for Claude Code's .claude/skills) stay, and so do copies in
    /// a WSL distro that isn't running (deleting them would start it). The settings change on the framework thread, where the Connect
    /// tab reads them; the folders are deleted off it.
    /// </summary>
    public static async Task ServedOverMcp(string appId, Configuration config)
    {
        var setups = await Svc.Framework.RunOnFrameworkThread(() => config.SkillAppsOverMcp.Add(appId) ? config.Setups.ToList() : null).ConfigureAwait(false);
        if (setups is null) return;
        Svc.Log.Information($"[MCP] {appId} reads the how-to skill over MCP.");
        await WslState.Check().ConfigureAwait(false);
        var deleted = new List<AppSetupRecord>();
        foreach (var setup in setups.Where(s => s.App == appId && s.SkillFolder is not null))
        {
            if (AppInstaller.HostById(setup.Host)?.Host is not { } host || setup.SkillShared(setups)) continue;
            if (Delete(host, setup.SkillFolder!).Ok) deleted.Add(setup);
        }
        if (appId == "claude" && !setups.Any(s => s.App != "claude" && s.SkillFolder == LegacyFolders.First()))
        {
            var legacy = LegacyFolders.First();
            if (StateAt(legacy) is State.Current or State.Outdated)
                try { Directory.Delete(legacy, true); } catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not remove {legacy}: {ex.Message}"); }
        }
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            foreach (var setup in deleted) setup.SkillFolder = null;
            config.Save();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// At plugin start: brings every skill folder XIV MCP wrote up to date with this version's guide. Folders in WSL only when the
    /// distro was already looked into, since reading it starts its VM.
    /// </summary>
    public static void RefreshAll(Configuration config)
    {
        var setups = Svc.Framework.RunOnFrameworkThread(() => config.Setups.ToList()).GetAwaiter().GetResult();
        var folders = setups.Where(s => s.SkillFolder is not null)
            .Select(s => (Choice: AppInstaller.HostById(s.Host), s.SkillFolder))
            .Where(x => x.Choice?.Host is not null && !x.Choice.IsWsl)
            .Select(x => x.Choice!.Host!.Access(x.SkillFolder!))
            .Concat(LegacyFolders)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (StateAt(folder) != State.Outdated) continue;
            try
            {
                WriteFiles(folder, SkillFiles.Full(Version));
                Svc.Log.Information($"[MCP] Updated the how-to skill in {folder}.");
            }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not update the how-to skill in {folder}: {ex.Message}"); }
        }
    }

    /// <summary>Saves the skill folder for an app XIV MCP does not set up itself and shows it in Explorer.</summary>
    public static ClientInstaller.Result SaveFolder()
    {
        var folder = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "skill", SkillFiles.Name);
        try
        {
            WriteFiles(folder, SkillFiles.Full(Version));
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
    private static void WriteFiles(string folder, IReadOnlyDictionary<string, string> files)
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

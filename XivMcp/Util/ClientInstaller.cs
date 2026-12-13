using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using XivMcp.Connect;

namespace XivMcp.Util;

/// <summary>
/// The apps XIV MCP sets up their own way (the Claude Desktop extension, LM Studio), install links, and whether each app seems
/// installed on this PC (for the Connect tab's hint). Apps set up through a config file: <see cref="AppInstaller"/>.
/// </summary>
internal static class ClientInstaller
{
    /// <summary>The outcome of an action, shown under its button.</summary>
    public sealed record Result(bool Ok, string Message);

    // ---------------------------------------------------------------- detection

    /// <summary>Whether Windows knows how to open the file type or link scheme (an app registered it), e.g. ".mcpb" or "vscode".</summary>
    public static bool IsRegistered(string extensionOrScheme)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(extensionOrScheme);
            return key is not null;
        }
        catch { return false; }
    }

    public static string CodexConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

    public static bool CodexInstalled => Directory.Exists(Path.GetDirectoryName(CodexConfigPath));

    // ---------------------------------------------------------------- actions

    public static string McpbPath => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "xiv-mcp.mcpb");

    /// <summary>Claude Desktop is installed: it registered .mcpb files, or (the Microsoft Store build) only its claude: links.</summary>
    public static bool ClaudeDesktopInstalled => IsRegistered(".mcpb") || IsRegistered("claude") || File.Exists(ClaudeAlias);

    /// <summary>
    /// The command-line alias of the Microsoft Store build of Claude Desktop. That build doesn't register .mcpb files, but passing the
    /// file to the alias opens Claude's install screen all the same.
    /// </summary>
    private static string ClaudeAlias => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "claude-desktop.exe");

    /// <summary>Whether the button can open Claude Desktop's install screen directly (.mcpb registered, or the Store build's alias).</summary>
    public static bool OpensInstallScreen => IsRegistered(".mcpb") || File.Exists(ClaudeAlias);

    /// <summary>
    /// Writes the extension with the current address and token and hands it to Claude Desktop, which shows its install screen: by
    /// opening the file where .mcpb is registered, else through the Store build's alias. Failing both, Claude Desktop and an Explorer
    /// window with the file selected, to drag in.
    /// </summary>
    public static Result InstallClaudeDesktop(string endpoint, string? token, string iconPath)
    {
        try
        {
            WriteMcpb(endpoint, token, iconPath);
            const string done = "Claude Desktop is showing the extension: switch to it and click Install.";
            if (IsRegistered(".mcpb"))
            {
                Open(McpbPath);
                return new Result(true, done);
            }
            if (File.Exists(ClaudeAlias))
            {
                Process.Start(new ProcessStartInfo(ClaudeAlias, $"\"{McpbPath}\"") { UseShellExecute = true });
                return new Result(true, done);
            }
            Process.Start("explorer.exe", $"/select,\"{McpbPath}\"");
            if (IsRegistered("claude")) Open("claude://");
            return new Result(true, "Drag xiv-mcp.mcpb from the Explorer window into Claude Desktop, then click Install.");
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[MCP] Could not open the Claude Desktop extension.");
            return new Result(false, $"Could not open the extension: {ex.Message}. Use Show file and drag it into Claude Desktop.");
        }
    }

    /// <summary>Opens Explorer with the extension file selected (writing it first if needed).</summary>
    public static Result ShowMcpb(string endpoint, string? token, string iconPath)
    {
        try
        {
            WriteMcpb(endpoint, token, iconPath); // always current: the address or token may have changed since
            Process.Start("explorer.exe", $"/select,\"{McpbPath}\"");
            return new Result(true, $"Saved {McpbPath}.");
        }
        catch (Exception ex) { return new Result(false, $"Could not save the extension: {ex.Message}"); }
    }

    private static void WriteMcpb(string endpoint, string? token, string iconPath)
    {
        var version = typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var icon = File.Exists(iconPath) ? File.ReadAllBytes(iconPath) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(McpbPath)!);
        using var file = File.Create(McpbPath);
        ClientSetup.WriteMcpb(file, version, endpoint, token, icon);
    }

    /// <summary>Opens an install link (vscode:, cursor:, lmstudio:); the app asks the player to confirm.</summary>
    public static Result OpenLink(string link, string app)
    {
        try
        {
            Open(link);
            return new Result(true, $"{app} should now ask you to install the server. Confirm it there.");
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[MCP] Could not open the {app} install link.");
            return new Result(false, $"Could not open {app}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- LM Studio

    /// <summary>LM Studio's MCP config. Its desktop app is now called Bionic and keeps its data in the same folder.</summary>
    public static string LmStudioConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "mcp.json");

    /// <summary>LM Studio or its successor Bionic: a registered link scheme, or its data folder.</summary>
    public static bool LmStudioInstalled => IsRegistered("lmstudio") || IsBionic || Directory.Exists(Path.GetDirectoryName(LmStudioConfigPath));

    /// <summary>The current LM Studio desktop app, Bionic. It keeps its MCP servers in <see cref="BionicConfigPath"/>, not in mcp.json.</summary>
    public static bool IsBionic => IsRegistered("bionic") || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Bionic", "Bionic.exe"));

    /// <summary>Bionic's MCP servers (the ones added under Settings → Integrations → MCP). Bionic picks up changes while it runs.</summary>
    public static string BionicConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "apps", "bionic", ".internal", "ng-mcp.json");

    /// <summary>The file the LM Studio panel writes: Bionic's own, or the old app's mcp.json.</summary>
    public static string LmStudioTargetPath => IsBionic ? BionicConfigPath : LmStudioConfigPath;

    /// <summary>Adds (or updates) XIV MCP in LM Studio: Bionic's server list, or the old app's mcp.json. Keeps a backup of the previous file.</summary>
    public static Result AddToLmStudio(string endpoint, string? token) => IsBionic
        ? EditConfig(BionicConfigPath, existing => ClientSetup.MergeBionicConfig(existing, endpoint, token, Guid.NewGuid().ToString()), SetupStatus.BionicHasServer,
            "Added to LM Studio. It connects within a few seconds; ffxiv is listed under Settings → Integrations → MCP.", "Already set up with this address and token.")
        : EditJsonConfig(LmStudioConfigPath, "mcpServers", existing => ClientSetup.MergeJsonServer(existing, "mcpServers", endpoint, token),
            "Added to LM Studio. If it does not show up under Integrations → MCP, restart LM Studio.", "Already set up with this address and token.");

    public static Result RemoveFromLmStudio() => IsBionic
        ? EditConfig(BionicConfigPath, ClientSetup.RemoveBionicServer, SetupStatus.BionicHasServer, "Removed from LM Studio.", "Not set up: XIV MCP is not in LM Studio's servers.")
        : EditJsonConfig(LmStudioConfigPath, "mcpServers", existing => ClientSetup.RemoveJsonServer(existing, "mcpServers"),
            "Removed from LM Studio.", "Not set up: XIV MCP is not in LM Studio's mcp.json.");

    private static Result EditJsonConfig(string path, string key, Func<string, string> edit, string done, string unchanged) =>
        EditConfig(path, edit, json => SetupStatus.HasServer(json, key), done, unchanged);

    /// <summary>Edits a JSON config file in place (backup first). <paramref name="has"/> says whether XIV MCP is in it, to tell "nothing to do" from a real change.</summary>
    private static Result EditConfig(string path, Func<string, string> edit, Func<string, bool> has, string done, string unchanged)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var edited = edit(existing);
            if (has(existing) == has(edited) && Normalize(existing) == Normalize(edited)) return new Result(true, unchanged);
            if (existing.Length > 0) File.Copy(path, path + ".xivmcp-backup", overwrite: true);
            File.WriteAllText(path, edited);
            return new Result(true, existing.Length > 0 ? $"{done} (Previous file saved as {Path.GetFileName(path)}.xivmcp-backup.)" : done);
        }
        catch (FormatException ex) { return new Result(false, $"{Path.GetFileName(path)} could not be read, so it was left alone: {ex.Message}"); }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[MCP] Could not update {path}.");
            return new Result(false, $"Could not update {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static string Normalize(string json)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(json)?.ToJsonString() ?? ""; }
        catch { return json; }
    }

    // ---------------------------------------------------------------- GitHub Copilot and Grok Build

    /// <summary>GitHub Copilot's MCP config, read by the Copilot CLI and (by its docs) the GitHub Copilot app.</summary>
    public static string CopilotConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "mcp-config.json");

    public static bool CopilotInstalled => InstalledApp("GitHub Copilot") is not null || OnPath("copilot") || File.Exists(CopilotConfigPath);

    /// <summary>Grok Build's user config. (grok.com only reaches servers on the internet; Grok Build runs on this PC.)</summary>
    public static string GrokConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "config.toml");

    public static bool GrokInstalled => OnPath("grok") || Directory.Exists(Path.GetDirectoryName(GrokConfigPath));

    private static bool OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => { try { return File.Exists(Path.Combine(d.Trim('"'), name + ".exe")) || File.Exists(Path.Combine(d.Trim('"'), name + ".cmd")); } catch { return false; } });

    /// <summary>
    /// An app in Windows' list of installed programs whose name contains <paramref name="name"/>: its icon file (the program, usually),
    /// or null if it isn't installed.
    /// </summary>
    public static string? InstalledApp(string name)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var uninstall = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;
            foreach (var sub in uninstall.GetSubKeyNames())
            {
                using var key = uninstall.OpenSubKey(sub);
                if (key?.GetValue("DisplayName") is not string display || !display.Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
                var icon = (key.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                return icon is not null && File.Exists(icon) ? icon : "";
            }
        }
        return null;
    }

    /// <summary>Whether the app seems installed on Windows: null when that cannot be told (other apps).</summary>
    public static bool? Found(string appId) => appId switch
    {
        "claude" => FindClaudeCli() is not null,
        "claude-desktop" => ClaudeDesktopInstalled,
        "codex" => CodexInstalled || AppIcons.StorePackage("OpenAI.Codex_") is not null || AppIcons.StorePackage("OpenAI.ChatGPT") is not null,
        "copilot" => CopilotInstalled,
        "cursor" => IsRegistered("cursor"),
        "grok" => GrokInstalled,
        "lmstudio" => LmStudioInstalled,
        "opencode" => OpencodeInstalled,
        "vscode" => IsRegistered("vscode"),
        _ => null,
    };

    // ---------------------------------------------------------------- set up?

    /// <summary>
    /// Whether XIV MCP is set up in the app (its own configuration lists it), so the app connects whenever it runs. Read from each app's
    /// config files; anything unreadable counts as not set up.
    /// </summary>
    public static bool IsConnected(string appId, string endpoint)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        try
        {
            return appId switch
            {
                "claude-desktop" => ClaudeDesktopRoots().Any(ClaudeExtensionEnabled),
                // Bionic keeps its servers in its own settings; only the old LM Studio app reads mcp.json.
                "lmstudio" => IsBionic ? Read(BionicConfigPath) is { } b && SetupStatus.BionicHasServer(b) : Read(LmStudioConfigPath) is { } l && SetupStatus.HasServer(l, "mcpServers"),
                _ => false,
            };
        }
        catch { return false; }
    }

    /// <summary>Claude Desktop's data folders: the regular install's, and the Microsoft Store build's (kept inside its package data).</summary>
    private static System.Collections.Generic.IEnumerable<string> ClaudeDesktopRoots()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (Directory.Exists(packages))
            foreach (var dir in Directory.EnumerateDirectories(packages, "Claude_*"))
                yield return Path.Combine(dir, "LocalCache", "Roaming", "Claude");
    }

    private static bool ClaudeExtensionEnabled(string root)
    {
        var extensions = Path.Combine(root, "Claude Extensions");
        if (!Directory.Exists(extensions)) return false;
        var folders = Directory.EnumerateDirectories(extensions).ToList();
        var mine = folders.FirstOrDefault(f => Path.GetFileName(f).EndsWith(SetupStatus.ExtensionSuffix, StringComparison.OrdinalIgnoreCase));
        var settings = mine is null ? null : Read(Path.Combine(root, "Claude Extensions Settings", Path.GetFileName(mine) + ".json"));
        return SetupStatus.ClaudeExtensionEnabled(folders, settings);
    }

    /// <summary>Reads a config file, or null. Files that haven't changed since the last read come from memory (~/.claude.json can be large).</summary>
    private static string? Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        lock (ReadCache)
        {
            if (ReadCache.TryGetValue(path, out var hit) && hit.Written == info.LastWriteTimeUtc && hit.Length == info.Length) return hit.Text;
            var text = File.ReadAllText(path);
            ReadCache[path] = (info.LastWriteTimeUtc, info.Length, text);
            return text;
        }
    }

    private static readonly System.Collections.Generic.Dictionary<string, (DateTime Written, long Length, string Text)> ReadCache = new();

    // ---------------------------------------------------------------- OpenCode

    /// <summary>The opencode command: on PATH, or in npm's global folder (the game may have started before it was installed).</summary>
    public static string? FindOpencodeCli() => FindCli("opencode", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));

    /// <summary>The command, the desktop app, or the settings folder.</summary>
    public static bool OpencodeInstalled => FindOpencodeCli() is not null || InstalledApp("OpenCode") is not null ||
        Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "opencode"));

    // ---------------------------------------------------------------- Claude Code

    /// <summary>
    /// The claude CLI: on PATH, where the native installer puts it (~/.local/bin), or npm's global folder. The game may have been
    /// started before Claude Code was installed, so PATH alone isn't enough.
    /// </summary>
    public static string? FindClaudeCli() => FindCli("claude",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));

    /// <summary>A command (name.exe or name.cmd) on PATH or in one of <paramref name="moreDirs"/>, or null.</summary>
    private static string? FindCli(string command, params string[] moreDirs)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(moreDirs);
        foreach (var dir in dirs)
            foreach (var name in new[] { command + ".exe", command + ".cmd" })
            {
                try
                {
                    var path = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(path)) return path;
                }
                catch { /* a malformed PATH entry */ }
            }
        return null;
    }

    internal static async System.Threading.Tasks.Task<(int Code, string Output)> Run(string cli, string[] args, string? folder = null)
    {
        // claude.cmd (npm) runs through cmd; claude.exe directly.
        var isCmd = cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(isCmd ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (isCmd) { start.ArgumentList.Add("/c"); start.ArgumentList.Add(cli); }
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        var output = ((await stdout) + "\n" + (await stderr)).Trim();
        return (process.ExitCode, output.Length > 300 ? output[..297] + "..." : output);
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}

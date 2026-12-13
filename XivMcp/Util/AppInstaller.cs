using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;
using XivMcp.Connect;

namespace XivMcp.Util;

/// <summary>
/// A place an AI app can run, as offered on the Connect tab: Windows, a WSL distro, or the Linux or macOS host of a game under Wine.
/// A WSL distro is looked into only while it runs (<see cref="WslState"/>): touching its files would start it.
/// </summary>
internal sealed class HostChoice
{
    private AppHost? known;

    public required string Id { get; init; }
    public required string Label { get; init; }

    /// <summary>
    /// The host, when its files can be touched now: Windows and a Wine host once found; a WSL distro once looked into, and only while
    /// it runs. Null otherwise, so nothing reads a stopped distro (which would start it).
    /// </summary>
    public AppHost? Host
    {
        get => Running ? known : null;
        set => known = value;
    }

    /// <summary>The host as last looked into, whether or not it runs now.</summary>
    public AppHost? Known => known;

    /// <summary>Windows and a Wine host always; a WSL distro while it runs (as of the last <see cref="WslState.Check"/>).</summary>
    public bool Running => !IsWsl || WslState.IsRunning(Distro);

    /// <summary>The WSL distro's name; empty for other hosts.</summary>
    public string Distro => IsWsl ? Id[AppHost.WslPrefix.Length..] : "";

    /// <summary>Why the host cannot be used, if it cannot.</summary>
    public string? Problem { get; set; }

    /// <summary>Something to know before setting up there.</summary>
    public string? Warning { get; init; }

    /// <summary>WSL: the user id the distro starts as (registry DefaultUid).</summary>
    public int Uid { get; init; } = 1000;

    /// <summary>WSL 1 shares Windows' network; WSL 2 does too with mirrored networking. Then apps reach the address directly.</summary>
    public bool DirectNetwork { get; set; }

    /// <summary>WSL: where Windows drives are mounted (/mnt/ unless wsl.conf says otherwise).</summary>
    public string MountRoot { get; set; } = "/mnt/";

    public Task? Reading { get; set; }

    public bool IsWsl => Id.StartsWith(AppHost.WslPrefix, StringComparison.Ordinal);

    /// <summary>Why a stopped WSL distro is left alone, for a button that needs it.</summary>
    public string NotRunning => $"{Distro} is not running, and XIV MCP never starts it. Open a terminal in {Distro}, then try again.";
}

/// <summary>
/// Sets AI apps up on the Connect tab from <see cref="AppSetups"/>: writes the entry into the app's config file (in a project or for
/// all projects, on Windows, in WSL or on a Wine host), adds the how-to skill, remembers the setup, and takes it out again. Entries
/// XIV MCP did not write are never changed.
/// </summary>
internal static class AppInstaller
{
    private static readonly Lazy<List<HostChoice>> FoundHosts = new(FindHosts);

    /// <summary>Where apps can run on this PC: Windows and its WSL distros, or the host the game's Wine runs on. Found once, on any thread.</summary>
    public static IReadOnlyList<HostChoice> Hosts => FoundHosts.Value;

    public static HostChoice? HostById(string id) => Hosts.FirstOrDefault(h => h.Id == id);

    private static readonly string[] FolderVariables = ["CLAUDE_CONFIG_DIR", "CODEX_HOME", "COPILOT_HOME", "GROK_HOME", "OPENCODE_CONFIG_DIR"];

    private static List<HostChoice> FindHosts()
    {
        var list = new List<HostChoice>();
        if (Dalamud.Utility.Util.IsWine())
        {
            var os = Dalamud.Utility.Util.GetHostPlatform() == OSPlatform.OSX ? HostOs.MacOs : HostOs.Linux;
            var choice = new HostChoice
            {
                Id = AppHost.WineId, Label = os == HostOs.MacOs ? "macOS" : "Linux",
                // Wine's HTTP server (http.sys) lacks parts .NET's HttpListener uses (2026-12; see the S44 plan notes).
                Warning = "XIV MCP's server is not known to work under Wine yet: the setup is written, but the app may not connect.",
            };
            var home = WineHome();
            if (home is null) choice.Problem = "XIV MCP could not find your home folder through the game's Wine, so it cannot reach your apps' settings.";
            else if (!Directory.Exists(@"Z:\")) choice.Problem = "The game's Wine has no Z: drive, so XIV MCP cannot reach your apps' settings.";
            else
            {
                var env = FolderVariables.Select(v => (v, Environment.GetEnvironmentVariable(v))).Where(x => x.Item2 is { Length: > 0 })
                    .ToDictionary(x => x.v, x => x.Item2!);
                // Wine 10.19+ passes XDG_* on as WINE_HOST_XDG_*. Inside the XIVLauncher Flatpak it points into the sandbox, not where apps look.
                var xdg = Environment.GetEnvironmentVariable("WINE_HOST_XDG_CONFIG_HOME") ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (Environment.GetEnvironmentVariable("FLATPAK_ID") is null && xdg is { Length: > 0 }) env["XDG_CONFIG_HOME"] = xdg;
                choice.Host = AppHost.Wine(os, home, env);
            }
            list.Add(choice);
            return list;
        }

        var winEnv = FolderVariables.Append("XDG_CONFIG_HOME").Append("APPDATA")
            .Select(v => (v, Environment.GetEnvironmentVariable(v))).Where(x => x.Item2 is { Length: > 0 }).ToDictionary(x => x.v, x => x.Item2!);
        list.Add(new HostChoice
        {
            Id = AppHost.WindowsId, Label = "Windows",
            Host = AppHost.Windows(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), winEnv),
        });
        list.AddRange(WslDistros());
        return list;
    }

    private static string? WineHome() => AppHost.WineHome(
        Environment.GetEnvironmentVariable("WINE_HOST_HOME"), Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("WINEHOMEDIR"));

    /// <summary>The WSL distros in the registry, the default first; tool distros (Docker, Rancher) left out. Nothing is started.</summary>
    private static IEnumerable<HostChoice> WslDistros()
    {
        var found = new List<(HostChoice Choice, bool Default)>();
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            if (lxss is null) return [];
            var defaultId = lxss.GetValue("DefaultDistribution") as string;
            var mirrored = WslMirrored();
            foreach (var sub in lxss.GetSubKeyNames())
            {
                using var key = lxss.OpenSubKey(sub);
                if (key?.GetValue("DistributionName") is not string name) continue;
                if (name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase) || name.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase)) continue;
                var version = key.GetValue("Version") is int v ? v : 2;
                found.Add((new HostChoice
                {
                    Id = AppHost.WslPrefix + name, Label = AppHost.WslLabel(name),
                    Uid = key.GetValue("DefaultUid") is int uid ? uid : 1000,
                    DirectNetwork = version == 1 || mirrored,
                }, string.Equals(sub, defaultId, StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch (Exception ex) { Svc.Log.Debug(ex, "[MCP] Could not list WSL distros."); }
        return found.OrderByDescending(f => f.Default).Select(f => f.Choice);
    }

    /// <summary>WSL 2 with networkingMode=mirrored in %USERPROFILE%\.wslconfig (Windows 11): WSL apps reach Windows' localhost.</summary>
    private static bool WslMirrored()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
            if (!File.Exists(path)) return false;
            var section = "";
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Split('#')[0].Trim();
                if (line.StartsWith('[')) { section = line.Trim('[', ']').Trim().ToLowerInvariant(); continue; }
                var eq = line.IndexOf('=');
                if (section == "wsl2" && eq > 0 && line[..eq].Trim().Equals("networkingMode", StringComparison.OrdinalIgnoreCase))
                    return line[(eq + 1)..].Trim().Equals("mirrored", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { /* unreadable: assume NAT */ }
        return false;
    }

    /// <summary>
    /// Looks into a WSL distro, only while it runs: the user's home from /etc/passwd and the drive mounts from /etc/wsl.conf. A stopped
    /// distro is left alone (reading it would start it) and looked into once it runs. After a failure it is tried again only when
    /// <paramref name="retry"/> (a button the player pressed). In the background.
    /// </summary>
    public static Task Read(HostChoice choice, bool retry = false)
    {
        if (!choice.IsWsl || choice.Known is not null) return Task.CompletedTask;
        lock (choice)
        {
            if (choice.Reading is { IsCompleted: false } reading) return reading;
            if (choice.Problem is not null && !retry) return Task.CompletedTask;
            return choice.Reading = Task.Run(() => ReadDistro(choice));
        }
    }

    private static async Task ReadDistro(HostChoice choice)
    {
        var distro = choice.Distro;
        await WslState.Check().ConfigureAwait(false);
        if (!choice.Running) return;
        foreach (var share in new[] { @"\\wsl.localhost", @"\\wsl$" })
        {
            try
            {
                var passwd = Path.Combine(share, distro, "etc", "passwd");
                var read = Task.Run(() => File.ReadAllText(passwd));
                if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false) != read)
                {
                    choice.Problem = $"{distro} did not answer. Open a terminal in it, then try again.";
                    return;
                }
                if (AppHost.PasswdEntry(await read.ConfigureAwait(false), choice.Uid) is not { } user) { choice.Problem = $"Could not find your user in {distro}."; return; }
                var conf = Path.Combine(share, distro, "etc", "wsl.conf");
                choice.MountRoot = AppHost.WslMountRoot(File.Exists(conf) ? File.ReadAllText(conf) : null);
                choice.Host = AppHost.Wsl(distro, user.Home, share);
                choice.Problem = null;
                return;
            }
            catch (Exception ex) { choice.Problem = $"Could not read {distro}: {ex.Message}"; }
        }
    }

    /// <summary>
    /// Before a button touches a host's files: a WSL distro must run (asked again now) and be looked into. The host, or null with the
    /// reason. Off the framework thread.
    /// </summary>
    private static async Task<(AppHost? Host, string? Problem)> Ready(HostChoice choice)
    {
        if (choice.IsWsl)
        {
            await WslState.Check().ConfigureAwait(false);
            if (!choice.Running) return (null, choice.NotRunning);
            await Read(choice, retry: true).ConfigureAwait(false);
        }
        return choice.Host is { } host ? (host, null) : (null, choice.Problem ?? $"{choice.Label} is not ready yet.");
    }

    // ---------------------------------------------------------------- the entry

    /// <summary>The bridge apps in WSL start: a copy of bridge.js at a fixed place in XIV MCP's settings folder.</summary>
    public static string BridgePath => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "bridge", "bridge.js");

    /// <summary>Keeps the bridge copy current (Node reads it only at start, so a running bridge holds no lock on it).</summary>
    public static void WriteBridge()
    {
        try
        {
            var path = BridgePath;
            if (File.Exists(path) && File.ReadAllText(path) == ClientSetup.Bridge) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, ClientSetup.Bridge);
        }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not write the bridge: {ex.Message}"); }
    }

    /// <summary>Node.js on Windows, which WSL apps start the bridge with; null when it is not installed.</summary>
    public static string? FindWindowsNode()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(programFiles, "nodejs"))
            .Append(Environment.GetEnvironmentVariable("NVM_SYMLINK") ?? @"C:\nvm4w\nodejs")
            .Append(Path.Combine(local, "Volta", "bin"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "nodejs", "current"));
        foreach (var dir in dirs)
        {
            try
            {
                var path = Path.Combine(dir.Trim('"'), "node.exe");
                if (File.Exists(path) && Regex.IsMatch(path, @"^[A-Za-z]:\\")) return path;
            }
            catch { /* a malformed PATH entry */ }
        }
        return null;
    }

    /// <summary>
    /// How an app on <paramref name="choice"/> reaches the server: the address with the token, or, from WSL without direct network, the
    /// bridge started with Windows' Node (<paramref name="node"/>, from <see cref="FindWindowsNode"/>), which reads the token from the
    /// plugin's settings. Null with a reason when that cannot work.
    /// </summary>
    public static ServerEntry? EntryFor(HostChoice choice, string endpoint, string? token, string? node, out string? problem)
    {
        problem = null;
        if (!choice.IsWsl || choice.DirectNetwork) return new HttpEntry(endpoint, token);
        if (node is null)
        {
            problem = "Apps in WSL reach the game through a small bridge that runs on Windows with Node.js. Install Node.js on Windows (not in WSL), then try again.";
            return null;
        }
        return new CommandEntry(AppHost.WslPathOf(node, choice.MountRoot),
            [BridgePath, "--url", endpoint, "--settings", Svc.PluginInterface.ConfigFile.FullName]);
    }

    // ---------------------------------------------------------------- setting up

    /// <param name="InGitRepo">The setup's project folder is in a git repository and its file holds the access token.</param>
    public sealed record Outcome(bool Ok, string Message, AppSetupRecord? Setup = null, string? Note = null, bool InGitRepo = false);

    /// <summary>
    /// Sets the app up: writes its entry (in place, the previous file saved in XIV MCP's backups folder), adds the skill if asked, and
    /// remembers the setup. Refuses to touch an entry named ffxiv that XIV MCP did not write.
    /// </summary>
    public static async Task<Outcome> SetUp(string appId, HostChoice choice, AppScope scope, string? projectInput, bool skill, ServerEntry entry, Configuration config)
    {
        var (ready, notReady) = await Ready(choice).ConfigureAwait(false);
        if (ready is not { } host) return new(false, notReady!);
        var app = AppSetups.App(appId);
        string? project = null;
        if (scope == AppScope.Project)
        {
            if (string.IsNullOrWhiteSpace(projectInput)) return new(false, "Choose a project folder first, or create a new one.");
            project = host.Expand(projectInput);
            if (!host.IsAbsolute(project)) return new(false, $"\"{projectInput}\" is not a full path. Start it with {(host.Os == HostOs.Windows ? "a drive like C:\\" : "/ or ~/")}.");
            if (!Directory.Exists(host.Access(project))) return new(false, $"{project} does not exist. Use New folder to create it.");
        }
        if (appId == "opencode" && host.Id == AppHost.WindowsId && await OpencodeOne() is { } old)
            return new(false, $"The opencode command on this PC is OpenCode {old}. XIV MCP sets up OpenCode 2, and OpenCode 1 reads the same settings but " +
                              "would stop starting over the new entry. Install OpenCode 2 and remove OpenCode 1, then try again.");

        // The settings are changed on the framework thread, where the Connect tab reads them.
        var (setups, skillOverMcp) = await Svc.Framework.RunOnFrameworkThread(() => (config.Setups.ToList(), config.SkillAppsOverMcp.Contains(appId)));
        var file = AppSetups.ConfigFile(appId, scope, host, project, Exists(host));
        var access = host.Access(file);
        var record = new AppSetupRecord { App = appId, Host = host.Id, Global = scope == AppScope.Global, Folder = project, ConfigFile = file };
        var earlier = setups.FirstOrDefault(s => s.SameAs(record));
        if (earlier is not null) record.Created.AddRange(earlier.Created);
        try
        {
            var existing = File.Exists(access) ? File.ReadAllText(access) : null;
            if (existing is not null && AppSetups.StateOf(appId, existing, entry, file) == EntryState.ByHand)
                return new(false, $"{host.Display(file)} already has an ffxiv entry that XIV MCP did not write, so it was left alone. Remove or rename it first.");
            var merged = AppSetups.Merge(appId, scope, existing ?? "", entry, file);
            if (merged != existing)
            {
                if (existing is null) record.Created.AddRange(CreateFolders(host, host.Parent(file)!, project).Append(file));
                Write(access, merged, existing);
            }
        }
        catch (FormatException ex) { return new(false, $"{host.Display(file)} could not be read, so it was left alone: {ex.Message}"); }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[MCP] Could not update {access}.");
            return new(false, $"Could not update {host.Display(file)}: {ex.Message}");
        }

        var message = $"Added to {host.Display(file)}.";
        if (skill && app.Skill && !skillOverMcp)
        {
            var skillFolder = AppSetups.SkillFolder(appId, scope, host, project)!;
            var written = SkillInstaller.Write(host, skillFolder, project, out var created);
            if (written.Ok)
            {
                record.SkillFolder = skillFolder;
                record.Created.AddRange(created);
                message = $"Added to {host.Display(file)} and {host.Display(skillFolder)}.";
            }
            else message += $" {written.Message}";
        }
        else if (earlier?.SkillFolder is not null) record.SkillFolder = earlier.SkillFolder;

        record.Created = record.Created.Distinct().ToList();
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            config.Setups.RemoveAll(s => s.SameAs(record));
            config.Setups.Add(record);
            config.Save();
        });
        var note = scope == AppScope.Project ? app.TrustNote : null;
        if (appId is "claude" or "copilot" && scope == AppScope.Project)
            note = (note is null ? "" : note + " ") + "Claude Code and GitHub Copilot CLI share a project's .mcp.json: taking XIV MCP out of one takes it out of both.";
        return new(true, message, record, note, project is not null && entry is HttpEntry { Token: not null } && InGitRepo(host, project));
    }

    /// <summary>
    /// The form's New folder button: creates the project folder the player typed (~/ffxiv when empty). The folder as the form shows it,
    /// or null with the reason in the outcome. Off the framework thread.
    /// </summary>
    public static async Task<(Outcome Outcome, string? Folder)> NewFolder(HostChoice choice, string typed)
    {
        var (ready, notReady) = await Ready(choice).ConfigureAwait(false);
        if (ready is not { } host) return (new(false, notReady!), null);
        var native = string.IsNullOrWhiteSpace(typed) ? host.Join(host.Home, "ffxiv") : host.Expand(typed);
        if (!host.IsAbsolute(native)) return (new(false, $"\"{typed}\" is not a full path."), null);
        try
        {
            var exists = Directory.Exists(host.Access(native));
            Directory.CreateDirectory(host.Access(native));
            return (new(true, exists ? $"{host.Display(native)} is already there." : $"Created {host.Display(native)}."), host.Display(native));
        }
        catch (Exception ex) { return (new(false, $"Could not create it: {ex.Message}"), null); }
    }

    /// <summary>Whether a path native to the host is there, file or folder (for <see cref="AppSetups.ConfigFile"/>).</summary>
    public static Func<string, bool> Exists(AppHost host) => path =>
    {
        var access = host.Access(path);
        return File.Exists(access) || Directory.Exists(access);
    };

    /// <summary>The folders from <paramref name="folder"/> up to the project (or the host's home) that do not exist yet, created now.</summary>
    internal static List<string> CreateFolders(AppHost host, string folder, string? project)
    {
        var missing = new List<string>();
        var stop = project ?? host.Home;
        for (var f = folder; f is not null && f.Length > stop.Length && !Directory.Exists(host.Access(f)); f = host.Parent(f)) missing.Add(f);
        Directory.CreateDirectory(host.Access(folder));
        missing.Reverse();
        return missing;
    }

    /// <summary>Writes the file whole through a temporary file, so an app reading it meanwhile sees the old or the new one; the old one goes to the backups.</summary>
    private static void Write(string access, string text, string? previous)
    {
        if (previous is not null)
        {
            var backups = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "backups", "apps");
            Directory.CreateDirectory(backups);
            File.WriteAllText(Path.Combine(backups, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Path.GetFileName(access)}"), previous);
            foreach (var old in new DirectoryInfo(backups).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(50)) old.Delete();
        }
        var temp = access + ".xivmcp-tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, access, overwrite: true);
    }

    /// <summary>
    /// Takes a setup out: its entry (only if XIV MCP's), the skill unless another setup reads it, and what XIV MCP created once empty.
    /// A setup on a place that is gone from this PC (an uninstalled WSL distro) is only forgotten. Off the framework thread.
    /// </summary>
    public static async Task<Outcome> Remove(AppSetupRecord setup, Configuration config)
    {
        var choice = HostById(setup.Host);
        if (choice is null)
        {
            await Forget(setup, config).ConfigureAwait(false);
            return new(true, $"Forgotten: {setup.Host} is not on this PC any more.");
        }
        var (ready, notReady) = await Ready(choice).ConfigureAwait(false);
        if (ready is not { } host) return new(false, notReady!);
        var access = host.Access(setup.ConfigFile);
        var messages = new List<string>();
        var others = await Svc.Framework.RunOnFrameworkThread(() => config.Setups.Where(s => !ReferenceEquals(s, setup) && !s.SameAs(setup)).ToList());
        try
        {
            if (File.Exists(access))
            {
                var text = File.ReadAllText(access);
                var found = AppSetups.Read(setup.App, text, out var unreadable, setup.ConfigFile);
                if (unreadable || (found is not null && !AppSetups.IsOurs(found)))
                    return new(false, $"The ffxiv entry in {host.Display(setup.ConfigFile)} was changed by hand, so it was left alone.");
                var removed = AppSetups.Remove(setup.App, setup.ToScope(), text, setup.ConfigFile);
                if (setup.Created.Contains(setup.ConfigFile) && AppSetups.IsEmptyConfig(setup.App, removed, setup.ConfigFile) && !setup.FileShared(others)) File.Delete(access);
                else if (removed != text) Write(access, removed, text);
            }
            messages.Add($"Removed from {host.Display(setup.ConfigFile)}.");
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            return new(false, $"Could not update {host.Display(setup.ConfigFile)}: {ex.Message}");
        }

        if (setup.SkillFolder is not null && !setup.SkillShared(others))
        {
            var r = SkillInstaller.Delete(host, setup.SkillFolder);
            if (r.Message.Length > 0) messages.Add(r.Message);
        }
        // Created folders, deepest first, if nothing else is in them now.
        foreach (var path in setup.Created.OrderByDescending(p => p.Length))
        {
            var a = host.Access(path);
            try { if (Directory.Exists(a) && !Directory.EnumerateFileSystemEntries(a).Any()) Directory.Delete(a); }
            catch { /* in use: left */ }
        }
        await Forget(setup, config).ConfigureAwait(false);
        return new(true, string.Join(" ", messages));
    }

    /// <summary>Drops the setup from the settings, on the framework thread where the Connect tab reads them.</summary>
    private static Task Forget(AppSetupRecord setup, Configuration config) => Svc.Framework.RunOnFrameworkThread(() =>
    {
        config.Setups.RemoveAll(s => ReferenceEquals(s, setup) || s.SameAs(setup));
        config.Save();
    });

    /// <summary>Appends the setup's config file to the project's .gitignore (it holds the access token). Off the framework thread.</summary>
    public static async Task<Outcome> IgnoreInGit(AppSetupRecord setup)
    {
        if (setup.Folder is null || HostById(setup.Host) is not { } choice) return new(false, "Only for a project.");
        var (ready, notReady) = await Ready(choice).ConfigureAwait(false);
        if (ready is not { } host) return new(false, notReady!);
        try
        {
            var relative = setup.ConfigFile[(setup.Folder.Length + 1)..].Replace('\\', '/');
            var ignore = host.Access(host.Join(setup.Folder, ".gitignore"));
            var text = File.Exists(ignore) ? File.ReadAllText(ignore) : "";
            if (text.Replace("\r\n", "\n").Split('\n').Any(l => l.Trim() == relative || l.Trim() == "/" + relative)) return new(true, $"{relative} is already in .gitignore.");
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            File.WriteAllText(ignore, text + (text.Length == 0 || text.EndsWith('\n') ? "" : newline) + relative + newline);
            return new(true, $"Added {relative} to .gitignore.");
        }
        catch (Exception ex) { return new(false, $"Could not update .gitignore: {ex.Message}"); }
    }

    /// <summary>Whether the folder is inside a git repository (a .git folder or file here or above).</summary>
    public static bool InGitRepo(AppHost host, string folder)
    {
        for (var f = folder; f is not null; f = host.Parent(f))
        {
            var git = host.Access(host.Join(f, ".git"));
            if (Directory.Exists(git) || File.Exists(git)) return true;
            if (f == "/" || f.Length <= 3) break;
        }
        return false;
    }

    /// <summary>
    /// A setup's state now: its entry compared with what XIV MCP would write for it. Null when its host can't be read now (a WSL distro
    /// that is stopped or not looked into yet). Off the framework thread.
    /// </summary>
    public static EntryState? StateOf(AppSetupRecord setup, ServerEntry expected)
    {
        if (HostById(setup.Host)?.Host is not { } host) return null;
        try
        {
            var access = host.Access(setup.ConfigFile);
            return File.Exists(access) ? AppSetups.StateOf(setup.App, File.ReadAllText(access), expected, setup.ConfigFile) : EntryState.None;
        }
        catch { return EntryState.ByHand; }
    }

    /// <summary>
    /// Setups made before the Connect tab remembered them, or by an older XIV MCP: XIV MCP's entries in the apps' all-projects files on
    /// this PC (Windows or the Wine host), beside the remembered <paramref name="setups"/>. Off the framework thread.
    /// </summary>
    public static List<AppSetupRecord> Discover(IReadOnlyList<AppSetupRecord> setups)
    {
        var list = new List<AppSetupRecord>();
        var choice = Hosts[0];
        if (choice.Host is not { } host || choice.IsWsl) return list;
        foreach (var app in AppSetups.Apps.Where(a => a.Kind == AppKind.ConfigFile && a.Global && a.RunsOn(host)))
        {
            try
            {
                if (setups.Any(s => s.App == app.Id && s.Host == host.Id && s.Global)) continue;
                var file = AppSetups.ConfigFile(app.Id, AppScope.Global, host, null, Exists(host));
                var access = host.Access(file);
                if (!File.Exists(access)) continue;
                var found = AppSetups.Read(app.Id, File.ReadAllText(access), out _, file);
                if (found is null || !AppSetups.IsOurs(found)) continue;
                var skill = AppSetups.SkillFolder(app.Id, AppScope.Global, host, null);
                list.Add(new AppSetupRecord
                {
                    App = app.Id, Host = host.Id, Global = true, ConfigFile = file,
                    SkillFolder = skill is not null && SkillInstaller.StateAt(host.Access(skill)) is SkillInstaller.State.Current or SkillInstaller.State.Outdated ? skill : null,
                });
            }
            catch { /* unreadable: not shown */ }
        }
        return list;
    }

    // ---------------------------------------------------------------- OpenCode 1

    /// <summary>The version of the opencode command when it is OpenCode 1, else null (OpenCode 2, or no command).</summary>
    private static async Task<string?> OpencodeOne()
    {
        if (ClientInstaller.FindOpencodeCli() is not { } cli) return null;
        try
        {
            var (_, output) = await ClientInstaller.Run(cli, ["--version"]);
            return AppSetups.OpencodeMajorVersion(output) is < 2 ? output.Trim() : null;
        }
        catch { return null; }
    }
}

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace XivMcp.Connect;

public enum HostOs { Windows, Linux, MacOs }

/// <summary>
/// Where an AI app runs: Windows, a WSL distro, or the Linux or macOS host of a game that runs under Wine (XIVLauncher.Core, XIV on
/// Mac). Paths are written the app's way ("native"); <see cref="Access"/> turns one into a path the plugin can open, since the plugin
/// itself always runs on Windows or under Wine.
/// </summary>
/// <param name="Env">The variables that move app folders (CLAUDE_CONFIG_DIR, CODEX_HOME, ...), as far as the plugin can know them.</param>
/// <param name="Share">For WSL: the network share Windows shows the distro under (\\wsl.localhost, or \\wsl$ on older Windows 10).</param>
public sealed record AppHost(string Id, string Label, HostOs Os, string Home, IReadOnlyDictionary<string, string>? Env = null, string Share = @"\\wsl.localhost")
{
    public const string WindowsId = "windows";
    public const string WineId = "wine";
    public const string WslPrefix = "wsl:";

    public static AppHost Windows(string home, IReadOnlyDictionary<string, string>? env = null) => new(WindowsId, "Windows", HostOs.Windows, home, env);

    public static AppHost Wsl(string distro, string home, string share = @"\\wsl.localhost") => new(WslPrefix + distro, WslLabel(distro), HostOs.Linux, home, null, share);

    public static string WslLabel(string distro) => $"WSL · {distro}";

    public static AppHost Wine(HostOs os, string home, IReadOnlyDictionary<string, string>? env = null) =>
        new(WineId, os == HostOs.MacOs ? "macOS" : "Linux", os, home, env);

    public bool IsWsl => Id.StartsWith(WslPrefix, StringComparison.Ordinal);

    public bool IsWine => Id == WineId;

    public string? Distro => IsWsl ? Id[WslPrefix.Length..] : null;

    private char Separator => Os == HostOs.Windows ? '\\' : '/';

    /// <summary>A path below <paramref name="root"/>; parts may use either slash.</summary>
    public string Join(string root, params string[] parts)
    {
        var other = Separator == '/' ? '\\' : '/';
        var path = root.Length > 1 ? root.TrimEnd('/', '\\') : root;
        foreach (var part in parts)
        {
            var p = part.Replace(other, Separator).Trim(Separator);
            if (p.Length > 0) path = path.EndsWith(Separator) ? path + p : path + Separator + p;
        }
        return path;
    }

    /// <summary>The folder a path is in, or null at the top.</summary>
    public string? Parent(string path)
    {
        var trimmed = path.TrimEnd(Separator);
        var i = trimmed.LastIndexOf(Separator);
        if (i < 0) return null;
        if (i == 0) return Separator.ToString();
        return Os == HostOs.Windows && i == 2 && trimmed[1] == ':' ? trimmed[..3] : trimmed[..i];
    }

    /// <summary>A folder as the player typed it: quotes go, and "~" or "~/..." start at the home folder.</summary>
    public string Expand(string path)
    {
        path = path.Trim().Trim('"').Trim();
        if (path == "~") return Home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)) return Join(Home, path[2..]);
        return path.Length > 1 ? path.TrimEnd('/', '\\') : path;
    }

    public bool IsAbsolute(string path) =>
        Os == HostOs.Windows ? Regex.IsMatch(path, @"^([A-Za-z]:[\\/]|\\\\)") : path.StartsWith('/');

    /// <summary>The path as the plugin opens it: the same on Windows, through \\wsl.localhost for WSL, through Wine's Z: drive.</summary>
    public string Access(string native) => Id switch
    {
        WindowsId => native,
        WineId => "Z:" + native.Replace('/', '\\'),
        _ => Share + "\\" + Distro + native.Replace('/', '\\'),
    };

    /// <summary>The reverse of <see cref="Access"/>, for a folder picked in the file dialog; null when it is not on this host.</summary>
    public string? FromAccess(string access)
    {
        if (Id == WindowsId) return access;
        var prefix = Id == WineId ? "Z:" : Share + "\\" + Distro;
        if (!access.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = access[prefix.Length..].Replace('\\', '/');
        if (rest.Length == 0) return "/";
        if (!rest.StartsWith('/')) return null;
        rest = rest.TrimEnd('/');
        return rest.Length == 0 ? "/" : rest;
    }

    /// <summary>Shorter for display: the home folder as "~".</summary>
    public string Display(string native)
    {
        if (native == Home) return "~";
        var home = Home.TrimEnd(Separator) + Separator;
        return native.StartsWith(home, Os == HostOs.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? "~" + Separator + native[home.Length..]
            : native;
    }

    /// <summary>A variable that names a folder: its value when set to an absolute path on this host, else null.</summary>
    public string? EnvPath(string name) =>
        Env is not null && Env.TryGetValue(name, out var value) && value.Trim() is { Length: > 0 } v && IsAbsolute(v) ? v : null;

    /// <summary>Where apps that follow XDG keep their settings: XDG_CONFIG_HOME, else ~/.config (OpenCode uses it on Windows too).</summary>
    public string XdgConfig => EnvPath("XDG_CONFIG_HOME") ?? Join(Home, ".config");

    /// <summary>
    /// A Windows path as WSL sees it under its drive mounts (C:\Program Files → /mnt/c/Program Files), for the command an app in WSL
    /// starts. <paramref name="mountRoot"/> is [automount] root in the distro's /etc/wsl.conf.
    /// </summary>
    public static string WslPathOf(string windowsPath, string mountRoot = "/mnt/")
    {
        if (!Regex.IsMatch(windowsPath, @"^[A-Za-z]:[\\/]")) throw new ArgumentException($"Not a drive path: {windowsPath}", nameof(windowsPath));
        return mountRoot.TrimEnd('/') + "/" + char.ToLowerInvariant(windowsPath[0]) + windowsPath[2..].Replace('\\', '/');
    }

    /// <summary>The [automount] root from /etc/wsl.conf, "/mnt/" when it sets none.</summary>
    public static string WslMountRoot(string? wslConf)
    {
        if (wslConf is null) return "/mnt/";
        var section = "";
        foreach (var raw in wslConf.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim().ToLowerInvariant(); continue; }
            var eq = line.IndexOf('=');
            if (section == "automount" && eq > 0 && line[..eq].Trim().Equals("root", StringComparison.OrdinalIgnoreCase))
            {
                var root = line[(eq + 1)..].Trim().Trim('"');
                if (root.StartsWith('/')) return root.EndsWith('/') ? root : root + "/";
            }
        }
        return "/mnt/";
    }

    /// <summary>
    /// The Unix home folder seen from a Wine process: WINE_HOST_HOME (Wine 10.19+), HOME (dropped by Wine up to 10.18), else
    /// WINEHOMEDIR, which Wine always sets, as an NT path (\\??\\Z:\\home\\you). Null when none of them says.
    /// </summary>
    public static string? WineHome(string? wineHostHome, string? home, string? wineHomeDir)
    {
        foreach (var h in new[] { wineHostHome, home })
            if (h is not null && h.StartsWith('/')) return h.Length > 1 ? h.TrimEnd('/') : h;
        if (wineHomeDir is not null && wineHomeDir.StartsWith(@"\??\Z:", StringComparison.OrdinalIgnoreCase))
        {
            var unix = wineHomeDir[6..].Replace('\\', '/');
            if (unix.StartsWith('/')) return unix.Length > 1 ? unix.TrimEnd('/') : unix;
        }
        return null;
    }

    /// <summary>A user's home folder from /etc/passwd ("name:x:uid:gid:info:home:shell"), by user id.</summary>
    public static (string User, string Home)? PasswdEntry(string passwd, int uid)
    {
        foreach (var line in passwd.Replace("\r\n", "\n").Split('\n'))
        {
            var f = line.Split(':');
            if (f.Length >= 6 && int.TryParse(f[2], out var id) && id == uid && f[5].StartsWith('/')) return (f[0], f[5]);
        }
        return null;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XivMcp.Connect;

/// <summary>
/// Where a connected app runs, as far as the server can tell: the bridge started by an app in WSL says its distro and folder
/// (headers <see cref="HostHeader"/> and <see cref="FolderHeader"/>). Shown on the Connect tab, never used for permissions.
/// </summary>
/// <param name="Host">An <see cref="AppHost.Id"/> ("wsl:&lt;distro&gt;").</param>
/// <param name="Folder">The folder the app started the bridge in (its project), native to the host; null when not said.</param>
public sealed record ClientPlace(string Host, string? Folder)
{
    public const string HostHeader = "X-XivMcp-Host";
    public const string FolderHeader = "X-XivMcp-Folder";

    private static readonly Regex WslHost = new(@"^wsl:[A-Za-z0-9._ -]{1,64}$");

    /// <summary>The place from the bridge's headers (percent-encoded), or null when there are none or they make no sense.</summary>
    public static ClientPlace? FromHeaders(string? host, string? folder)
    {
        if (string.IsNullOrEmpty(host)) return null;
        try
        {
            host = Uri.UnescapeDataString(host).Trim();
            if (!WslHost.IsMatch(host)) return null;
            string? path = null;
            if (!string.IsNullOrEmpty(folder))
            {
                var decoded = Uri.UnescapeDataString(folder);
                if (decoded.StartsWith('/') && decoded.Length <= 1024 && !decoded.Any(char.IsControl)) path = decoded.Length > 1 ? decoded.TrimEnd('/') : decoded;
            }
            return new ClientPlace(host, path);
        }
        catch (UriFormatException) { return null; }
    }

    /// <summary>
    /// The setups a connected app belongs to. <paramref name="localHost"/> is where apps that connect directly run (Windows, or the
    /// Wine host). With the folder known: the deepest project setup it runs in, else that app's all-projects setup there. Without
    /// it: the all-projects setup, else every project setup of that app there (any of them could be it). Empty: set up elsewhere.
    /// </summary>
    public static IReadOnlyList<AppSetupRecord> SetupsOf(string appId, ClientPlace? place, IEnumerable<AppSetupRecord> setups, string localHost)
    {
        var host = place?.Host ?? localHost;
        var candidates = setups.Where(s => s.App == appId && s.Host == host).ToList();
        var global = candidates.Where(s => s.Global).Take(1).ToList();
        if (place?.Folder is { } folder)
        {
            var project = candidates.Where(s => !s.Global && s.Folder is not null && Inside(folder, s.Folder))
                .OrderByDescending(s => s.Folder!.Length).Take(1).ToList();
            return project.Count > 0 ? project : global;
        }
        return global.Count > 0 ? global : candidates;
    }

    private static bool Inside(string folder, string project) =>
        folder == project || folder.StartsWith(project.TrimEnd('/') + "/", StringComparison.Ordinal);
}

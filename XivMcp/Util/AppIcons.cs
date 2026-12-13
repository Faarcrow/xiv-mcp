using System;
using System.IO;
using System.Linq;
using Dalamud.Interface.Textures.TextureWraps;
using Microsoft.Win32;

namespace XivMcp.Util;

/// <summary>
/// The AI apps' logos for the Connect tab: shipped with XIV MCP (images/apps, from branding/apps), the same on every PC and under Wine.
/// Also finds Microsoft Store apps, to tell whether one is installed.
/// </summary>
internal static class AppIcons
{
    /// <summary>The logo for an app id, or null. Logo files go through Dalamud's texture cache, which owns them. Drawn every frame.</summary>
    public static IDalamudTextureWrap? Get(string appId) =>
        Paths.GetOrAdd(appId, id =>
        {
            var file = id == "claude-desktop" ? "claude" : id;
            var path = Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName ?? "", "images", "apps", $"{file}.png");
            return File.Exists(path) ? path : null;
        }) is { } found ? Svc.Textures.GetFromFile(found).GetWrapOrDefault() : null;

    /// <summary>Each app's logo file, looked for once (the plugin's own files don't change while it runs).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Paths = new();

    private const string PackagesKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>The folder of the installed Store package whose full name starts with <paramref name="prefix"/> (e.g. "Claude_").</summary>
    public static string? StorePackage(string prefix)
    {
        try
        {
            using var packages = Registry.CurrentUser.OpenSubKey(PackagesKey);
            if (packages is null) return null;
            foreach (var name in packages.GetSubKeyNames().Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).OrderDescending())
            {
                using var key = packages.OpenSubKey(name);
                if (key?.GetValue("PackageRootFolder") is string root && Directory.Exists(root)) return root;
            }
        }
        catch { /* no registry access (Wine): not installed */ }
        return null;
    }
}

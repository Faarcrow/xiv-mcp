using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface;
using XivMcp.Api;
using XivMcp.Integrations;
using static XivMcp.Windows.ConfigWindow;

namespace XivMcp.Windows;

/// <summary>The buttons that get a plugin: install, enable or update it, or add its repository first. Shared by the plugin windows.</summary>
internal static class PluginInstall
{
    /// <param name="repos">The custom repositories added in Dalamud's settings, or null when they can't be read.</param>
    /// <param name="showReason">Write what the plugin is for above the buttons.</param>
    public static void Draw(PluginToInstall plugin, float left, float inner, Func<IReadOnlyList<(string Url, bool Enabled)>?> repos, bool showReason = true)
    {
        using var id = ImRaii.PushId($"inst-{plugin.InternalName}");
        if (showReason)
        {
            ImGui.PushTextWrapPos(left + inner);
            ImGui.TextColored(plugin.Needed ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] : Muted, $"{plugin.Name}: {plugin.Reason}");
            ImGui.PopTextWrapPos();
        }

        var name = plugin.Name;
        if (plugin.Outdated)
        {
            if (ImGui.SmallButton($"Update {name}")) Svc.PluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.UpdateablePlugins, name);
            Tooltip($"Opens the plugin installer's updates, at {name}. It needs {plugin.MinVersion} or newer.");
            return;
        }
        if (plugin.Installed)
        {
            if (ImGui.SmallButton($"Enable {name}")) Svc.PluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.InstalledPlugins, name);
            Tooltip($"{name} is installed but turned off. Opens your installed plugins at {name}.");
            return;
        }

        var official = plugin.Repo == PluginCatalog.Official;
        var repoAdded = official || repos()?.Any(r => r.Enabled && SameUrl(r.Url, plugin.Repo)) == true;
        if (!repoAdded)
        {
            ImGui.PushTextWrapPos(left + inner);
            ImGui.TextColored(Muted, $"{name} is not in Dalamud's main repository. Add its repository first: Dalamud settings → Experimental → " +
                                     "Custom Plugin Repositories, paste the URL, tick Enabled and save. Only add repositories you trust.");
            ImGui.PopTextWrapPos();
            using (Ui.MonoFont()) ImGui.TextColored(Muted, plugin.Repo);
            if (ImGui.SmallButton("Copy repository URL")) ImGui.SetClipboardText(plugin.Repo);
            ImGui.SameLine();
            if (ImGui.SmallButton("Open Dalamud settings")) Svc.PluginInterface.OpenDalamudSettingsTo(SettingsOpenKind.Experimental, "");
            Tooltip("Opens the Experimental tab, where custom plugin repositories are added.");
            ImGui.SameLine();
        }
        if (ImGui.SmallButton($"Install {name}")) Svc.PluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.AllPlugins, name);
        Tooltip(repoAdded ? $"Opens the plugin installer at {name}." : $"Opens the plugin installer at {name}, once its repository is added.");
    }

    private static bool SameUrl(string a, string b) => string.Equals(a.Trim().TrimEnd('/'), b.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

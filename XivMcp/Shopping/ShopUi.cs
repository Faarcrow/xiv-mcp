using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Shopping;

/// <summary>Low-level helpers for the game windows a purchase goes through: finding them, reading their values, firing callbacks. Framework thread.</summary>
internal static class ShopUi
{
    /// <summary>Entries of an open SelectString or SelectIconString menu.</summary>
    public static unsafe List<string>? MenuEntries(out nint addon)
    {
        addon = 0;
        foreach (var name in new[] { "SelectIconString", "SelectString" })
        {
            if (!GameWindows.Ready(name)) continue;
            var a = GameWindows.Addon(name);
            var popup = name == "SelectString" ? &((AddonSelectString*)a)->PopupMenu.PopupMenu : &((AddonSelectIconString*)a)->PopupMenu.PopupMenu;
            var list = new List<string>();
            for (var i = 0; i < popup->EntryCount; i++)
                list.Add(MemoryHelper.ReadSeStringNullTerminated((nint)popup->EntryNames[i].Value).TextValue.Trim());
            addon = (nint)a;
            return list;
        }
        return null;
    }

    public static unsafe void FireMenu(nint addon, int index) => GameWindows.Fire((AtkUnitBase*)addon, true, index);

    /// <summary>
    /// The game's own words for leaving a menu in the client's language: Addon rows Cancel, Quit and "Nothing." (not 622 "Nothing",
    /// which German writes "Leer", empty, and Japanese leaves untranslated).
    /// </summary>
    private static readonly Lazy<IReadOnlySet<string>> LeaveTexts = new(() => GameWindows.Texts(2, 5, 6350));

    /// <summary>
    /// Closes an NPC's menu with its leaving entry, else by closing the window. The entry is found in any client language: one of the
    /// game's own words for it, or a line whose English text (<paramref name="english"/>, else the targeted NPC's talk lines, see
    /// <see cref="ShopVisit.MenuEnglish"/>) is Cancel, Nothing or Quit; an NPC's menu often words it its own way ("Nichts" for
    /// "Nothing." in German, where the generic word is "Schließen"). Framework thread.
    /// </summary>
    public static unsafe void LeaveMenu(nint addon, List<string> entries, IReadOnlyDictionary<string, string>? english = null)
    {
        if (english is null && Svc.ClientState.ClientLanguage != Dalamud.Game.ClientLanguage.English &&
            Svc.Targets.Target is { ObjectKind: Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc } npc)
            english = ShopVisit.MenuEnglish(npc.BaseId);
        bool Leaves(string entry)
        {
            var text = entry.Trim();
            var inEnglish = english?.GetValueOrDefault(text) ?? (Svc.ClientState.ClientLanguage == Dalamud.Game.ClientLanguage.English ? text : null);
            return LeaveTexts.Value.Contains(text) ||
                   inEnglish is not null && (inEnglish.StartsWith("Cancel", StringComparison.OrdinalIgnoreCase) || inEnglish.StartsWith("Nothing", StringComparison.OrdinalIgnoreCase) ||
                                             inEnglish.StartsWith("Quit", StringComparison.OrdinalIgnoreCase));
        }
        var quit = entries.FindIndex(Leaves);
        if (quit >= 0) FireMenu(addon, quit); else ((AtkUnitBase*)addon)->Close(true);
    }

    /// <summary>The talk, menu and shop windows open now, for an error message.</summary>
    public static string OpenWindows() =>
        string.Join(", ", new[] { "Talk", "SelectString", "SelectIconString", "SelectYesno", "Request" }.Concat(ShopWindows.All.Select(w => w.Name))
            .Where(GameWindows.Ready)) is { Length: > 0 } s ? s : "none";
}

using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// An item's context menu, as a right-click opens it: on a slot, owned by the window that shows the item (its entries depend on the
/// owner), and an entry picked by its text in the client's language. Framework thread.
/// </summary>
internal static class ItemMenu
{
    /// <summary>The id of the first of <paramref name="windows"/> that is shown, or 0 (no owner, as when the item's window is closed).</summary>
    public static unsafe uint Owner(IEnumerable<string> windows)
    {
        foreach (var name in windows)
            if (GameWindows.Addon(name) is var a && a != null && a->IsVisible) return a->Id;
        return 0;
    }

    /// <summary>Opens the menu on the slot, owned by the first of <paramref name="windows"/> that is shown.</summary>
    public static void Open(InventoryType container, int slot, IEnumerable<string> windows) => Open(container, slot, Owner(windows));

    /// <summary>Opens the menu on the slot, owned by the window with this id (0: none).</summary>
    public static unsafe void Open(InventoryType container, int slot, uint owner) =>
        AgentInventoryContext.Instance()->OpenForItemSlot(container, slot, 0, owner);

    /// <summary>
    /// Picks the open menu's entry whose text is one of <paramref name="texts"/> and returns null; when there is none, closes the menu
    /// and returns the entries it had. Throws when no menu is open.
    /// </summary>
    public static unsafe List<string>? Pick(IReadOnlySet<string> texts)
    {
        var menu = GameWindows.Addon("ContextMenu");
        if (menu == null || !menu->IsVisible) throw new ToolException("The context menu closed unexpectedly.");
        var entries = new List<string>();
        // ContextMenu values: [0] = entry count, entry texts from [8] on (as ECommons' tested ContextMenu reads them). Only values that
        // are text are read: reading another value as a text pointer crashes the game.
        var count = (int)menu->AtkValues[0].UInt;
        for (var i = 0; i < count && 8 + i < menu->AtkValuesCount; i++)
        {
            var v = menu->AtkValues[8 + i];
            if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) continue;
            var text = Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue.Trim();
            if (texts.Contains(text))
            {
                GameWindows.Fire(menu, true, 0, i, 0u);
                return null;
            }
            entries.Add(text);
        }
        GameWindows.Fire(menu, true, -1);
        return entries;
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using XivMcp.Permissions;
using XivMcp.Util;

namespace XivMcp.Windows;

/// <summary>
/// UI scale and fonts for XIV MCP's windows, through the plugin's own UiBuilder (Dalamud's recommended font handles) rather than
/// Dalamud's static helpers, which depend on Dalamud internals (<see cref="ScaleSource"/> can be replaced, e.g. for tests). Also game
/// items as any window shows them: "5x", the item's icon, its name (<see cref="Item"/>).
/// </summary>
internal static class Ui
{
    public static Func<float> ScaleSource { get; set; } = () => ImGuiHelpers.GlobalScale;

    public static float Scale => ScaleSource();

    public static IDisposable IconFont() => Svc.PluginInterface.UiBuilder.IconFontHandle.Push();

    public static IDisposable MonoFont() => Svc.PluginInterface.UiBuilder.MonoFontHandle.Push();

    /// <summary>Undoes a push when disposed (e.g. <c>ImGui.PopTextWrapPos</c>), for <c>using</c> blocks.</summary>
    public sealed class Popper(Action pop) : IDisposable
    {
        public void Dispose() => pop();
    }

    /// <summary>Game icon ids by item id, read once from the Item sheet (0: the item has none).</summary>
    private static readonly Dictionary<uint, uint> ItemIcons = new();

    /// <summary>An item's game icon (the HQ one with <paramref name="hq"/>), or null while it loads or when it has none. Framework thread.</summary>
    public static IDalamudTextureWrap? ItemIconTexture(uint item, bool hq = false)
    {
        if (!ItemIcons.TryGetValue(item, out var icon))
            ItemIcons[item] = icon = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(item)?.Icon ?? 0u;
        return icon == 0 ? null : Svc.Textures.GetFromGameIcon(new GameIconLookup(icon, hq)).GetWrapOrDefault();
    }

    /// <summary>Draws an item's icon, <paramref name="size"/> square (a line of text tall by default); its space stays while it loads.</summary>
    public static void ItemIcon(uint item, bool hq = false, float? size = null)
    {
        var side = size ?? ImGui.GetTextLineHeight();
        if (ItemIconTexture(item, hq) is { } icon) ImGui.Image(icon.Handle, new Vector2(side));
        else ImGui.Dummy(new Vector2(side));
    }

    /// <summary>"5x" for a count.</summary>
    public static string Count(long count) => $"{PromptText.Number(count)}x";

    /// <summary>
    /// Draws an item on the line: the count if given ("5x"), the item's icon, then <paramref name="text"/> (its name when left out).
    /// The text wraps at <paramref name="wrapPos"/> like <c>ImGui.PushTextWrapPos</c> (0: the region's edge, -1: never). Without an
    /// item, only the count and the text. Framework thread.
    /// </summary>
    public static void Item(uint? item, string? text = null, bool hq = false, long? count = null, float? size = null, Vector4? color = null, float wrapPos = 0)
    {
        var gap = ImGui.GetStyle().ItemInnerSpacing.X;
        if (count is { } n)
        {
            Text(Count(n), color);
            ImGui.SameLine(0, gap);
        }
        if (item is { } id)
        {
            ItemIcon(id, hq, size);
            ImGui.SameLine(0, gap);
        }
        ImGui.PushTextWrapPos(wrapPos);
        Text(text ?? (item is { } named ? Items.Name(named) : ""), color);
        ImGui.PopTextWrapPos();
    }

    /// <summary>How wide <see cref="Item"/> draws on one line.</summary>
    public static float ItemWidth(uint? item, string? text = null, long? count = null, float? size = null)
    {
        var gap = ImGui.GetStyle().ItemInnerSpacing.X;
        return ImGui.CalcTextSize(text ?? (item is { } named ? Items.Name(named) : "")).X +
               (item is null ? 0 : (size ?? ImGui.GetTextLineHeight()) + gap) +
               (count is { } n ? ImGui.CalcTextSize(Count(n)).X + gap : 0);
    }

    private static void Text(string text, Vector4? color)
    {
        if (color is { } c) ImGui.TextColored(c, text);
        else ImGui.TextUnformatted(text);
    }
}

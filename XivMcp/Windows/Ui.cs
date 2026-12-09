using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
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

    /// <summary>The text, shortened with an ellipsis to fit <paramref name="room"/> pixels in the current font.</summary>
    public static string Shorten(string text, float room)
    {
        if (room <= 0 || ImGui.CalcTextSize(text).X <= room) return text;
        var cut = text.Length;
        while (cut > 1 && ImGui.CalcTextSize(text[..cut] + "…").X > room) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>Width of a FontAwesome icon in the icon font at the current size.</summary>
    public static float IconWidth(FontAwesomeIcon icon)
    {
        using (IconFont()) return ImGui.CalcTextSize(icon.ToIconString()).X;
    }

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

    /// <summary>Draws a plugin's icon (see <see cref="DalamudInternals.PluginIcon"/>), like <see cref="ItemIcon"/>.</summary>
    public static void PluginIcon(string internalName, float? size = null)
    {
        var side = size ?? ImGui.GetTextLineHeight();
        if (DalamudInternals.PluginIcon(internalName) is { } icon) ImGui.Image(icon.Handle, new Vector2(side));
        else ImGui.Dummy(new Vector2(side));
    }

    /// <summary>Draws a color swatch (0xRRGGBB) a little smaller than <paramref name="size"/>, outlined so dark colors show on a dark window.</summary>
    public static void Swatch(uint rgb, float? size = null)
    {
        var side = size ?? ImGui.GetTextLineHeight();
        var inset = MathF.Round(side * 0.12f);
        var at = ImGui.GetCursorScreenPos() + new Vector2(inset);
        var end = at + new Vector2(side - inset * 2);
        // ImGui packs colors as ABGR.
        var color = 0xFF000000 | (rgb & 0xFF) << 16 | (rgb & 0xFF00) | (rgb >> 16 & 0xFF);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(at, end, color, 2 * Scale);
        draw.AddRect(at, end, ImGui.GetColorU32(ImGuiCol.TextDisabled), 2 * Scale);
        ImGui.Dummy(new Vector2(side));
    }

    /// <summary>"5x" for a count.</summary>
    public static string Count(long count) => $"{PromptText.Number(count)}x";

    /// <summary>
    /// Draws an item on the line: the count if given ("5x"), the item's icon, then <paramref name="text"/> (its name when left out).
    /// The text wraps at <paramref name="wrapPos"/> like <c>ImGui.PushTextWrapPos</c> (0: the region's edge, -1: never). Without an
    /// item, only the count and the text. Framework thread.
    /// </summary>
    public static void Item(uint? item, string? text = null, bool hq = false, long? count = null, float? size = null, Vector4? color = null, float wrapPos = 0) =>
        Iconed(count, item is { } id ? side => ItemIcon(id, hq, side) : null, text ?? (item is { } named ? Items.Name(named) : ""), size, color, wrapPos);

    /// <summary>How wide <see cref="Item"/> draws on one line.</summary>
    public static float ItemWidth(uint? item, string? text = null, long? count = null, float? size = null) =>
        IconedWidth(count, item is not null, text ?? (item is { } named ? Items.Name(named) : ""), size);

    /// <summary>
    /// Draws a window's cell (<see cref="PromptCell"/>) like <see cref="Item"/>: its count, its icon (a plugin's or an item's), then
    /// <paramref name="text"/> (the cell's text when left out).
    /// </summary>
    public static void Cell(PromptCell cell, string? text = null, Vector4? color = null, float wrapPos = 0)
    {
        if (cell.Plugin is { } plugin) Iconed(cell.Count, side => PluginIcon(plugin, side), text ?? cell.Text, null, color, wrapPos);
        else if (cell.Swatch is { } rgb) Iconed(cell.Count, side => Swatch(rgb, side), text ?? cell.Text, null, color, wrapPos);
        else Item(cell.Item, text ?? cell.Text, cell.Hq, cell.Count, color: color, wrapPos: wrapPos);
    }

    /// <summary>How wide <see cref="Cell"/> draws on one line.</summary>
    public static float CellWidth(PromptCell cell, string? text = null) =>
        IconedWidth(cell.Count, cell.Item is not null || cell.Plugin is not null || cell.Swatch is not null, text ?? cell.Text, null);

    /// <summary>The count ("5x"), the icon, then the text wrapped at <paramref name="wrapPos"/>.</summary>
    private static void Iconed(long? count, Action<float>? icon, string text, float? size, Vector4? color, float wrapPos)
    {
        var gap = ImGui.GetStyle().ItemInnerSpacing.X;
        if (count is { } n)
        {
            Text(Count(n), color);
            ImGui.SameLine(0, gap);
        }
        if (icon is not null)
        {
            icon(size ?? ImGui.GetTextLineHeight());
            ImGui.SameLine(0, gap);
        }
        ImGui.PushTextWrapPos(wrapPos);
        Text(text, color);
        ImGui.PopTextWrapPos();
    }

    private static float IconedWidth(long? count, bool icon, string text, float? size)
    {
        var gap = ImGui.GetStyle().ItemInnerSpacing.X;
        return ImGui.CalcTextSize(text).X + (icon ? (size ?? ImGui.GetTextLineHeight()) + gap : 0) +
               (count is { } n ? ImGui.CalcTextSize(Count(n)).X + gap : 0);
    }

    /// <summary>
    /// Draws a paragraph of runs (text, and items as their count, icon and name) word by word, wrapping at <paramref name="wrapAt"/>
    /// (a window x, as for <c>ImGui.PushTextWrapPos</c>) like one paragraph; a line break in a run starts a new line. An item's count
    /// and icon stay on the line with the first word of its name.
    /// </summary>
    public static void Paragraph(IReadOnlyList<PromptCell> runs, float wrapAt, Vector4? color = null)
    {
        var lineUsed = false;
        void Put(float width, Action draw)
        {
            if (lineUsed)
            {
                ImGui.SameLine(0, 0);
                if (ImGui.GetCursorPosX() + width > wrapAt) ImGui.NewLine();
            }
            draw();
            lineUsed = true;
        }
        foreach (var run in runs)
        {
            var lines = run.Text.Split('\n');
            for (var l = 0; l < lines.Length; l++)
            {
                // After a line break, the next word starts a new line.
                if (l > 0) lineUsed = false;
                var words = System.Text.RegularExpressions.Regex.Matches(lines[l], @"\S+\s*|\s+").Select(m => m.Value).ToList();
                if (l == 0 && (run.Item is not null || run.Plugin is not null || run.Swatch is not null || run.Count is not null))
                {
                    var first = words.Count > 0 ? words[0] : "";
                    Put(CellWidth(run, first), () => Cell(run, first, color, wrapPos: -1));
                    words = words.Skip(1).ToList();
                }
                foreach (var word in words) Put(ImGui.CalcTextSize(word).X, () => Text(word, color));
            }
        }
    }

    private static void Text(string text, Vector4? color)
    {
        if (color is { } c) ImGui.TextColored(c, text);
        else ImGui.TextUnformatted(text);
    }
}

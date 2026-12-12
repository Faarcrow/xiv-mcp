using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using XivMcp.Permissions;
using XivMcp.Util;

namespace XivMcp.Windows;

/// <summary>
/// The in-game approval popup for <see cref="Consent"/> requests. Opens itself when a request arrives. Every question is drawn the
/// same way, part by part (see <see cref="ApprovalPrompt"/>): title, context, facts, lists and tables, choices, what can't be undone,
/// what each answer does, who asks, the buttons.
/// </summary>
internal sealed class ConsentWindow : Window
{
    /// <summary>How long after a request appears its approve buttons start working.</summary>
    private static readonly TimeSpan ArmDelay = TimeSpan.FromSeconds(1.2);

    private static readonly Vector4 Accent = ConfigWindow.Accent;
    private static readonly Vector4 Muted = new(0.62f, 0.64f, 0.70f, 1);
    private static readonly Vector4 Amber = new(0.91f, 0.70f, 0.29f, 1);
    private static readonly Vector4 Red = new(0.88f, 0.42f, 0.42f, 1);
    private static readonly Vector4 Rule = new(0.62f, 0.64f, 0.70f, 0.45f);
    private static readonly Vector4 Stripe = new(1, 1, 1, 0.035f);
    private static readonly Vector4 ChoiceBg = new(1, 1, 1, 0.06f);

    /// <summary>Content width: wider when a table needs the room, up to <see cref="WideWidth"/> or 60 % of the game's window.</summary>
    private const float NarrowWidth = 460, WideWidth = 800;

    public ConsentWindow() : base("XIV MCP — approval needed###XivMcpConsent", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
        RespectCloseHotkey = false;
        Consent.Asked += () => IsOpen = true;
    }

    public override void OnClose() => Consent.DeclineAll(PromptEnd.Closed);

    public override void Draw()
    {
        var open = Consent.Open;
        if (open.Count == 0)
        {
            IsOpen = false;
            return;
        }

        foreach (var request in open)
        {
            using var id = ImRaii.PushId(request.Id.ToString());
            DrawRequest(request);
            ImGui.Separator();
        }
    }

    private static void DrawRequest(Consent.Request request)
    {
        var p = request.Prompt;
        var high = p.Risk >= RiskLevel.High;
        var color = high ? Red : Accent;
        // Text wraps at the narrow width, unless a table needs more room (up to the wide width).
        // Every kind of table counts: plain tables, pick tables, and questions whose options are table rows.
        var inPicks = p.Sections.OfType<PromptPicks>().SelectMany(t => t.Items).Select(i => i.Choice).OfType<int>().ToHashSet();
        var tableWidth = p.Sections.OfType<PromptTable>().Select(NaturalWidth)
            .Concat(p.Sections.OfType<PromptPicks>().Select(PicksWidth))
            .Concat(p.Choices.Where((c, q) => !inPicks.Contains(q) && c is { Columns: not null, Rows: not null })
                             .Select(c => ImGui.GetStyle().CellPadding.X * 2 + ImGui.GetFrameHeight() + Gap + NaturalWidth(new PromptTable(c.Columns!, c.Rows!))))
            .DefaultIfEmpty(0).Max();
        var widest = Math.Max(NarrowWidth * Ui.Scale, Math.Min(WideWidth * Ui.Scale, ImGui.GetMainViewport().Size.X * 0.6f));
        var wrap = Math.Clamp(ImGui.GetCursorPosX() + tableWidth, NarrowWidth * Ui.Scale, widest);
        // The button row decides the width when it is wider: the rest of the window follows it, not the other way round.
        wrap = Math.Max(wrap, ImGui.GetCursorPosX() + ButtonWidths(p, 0).Sum() + ImGui.GetStyle().ItemSpacing.X * (ButtonLabels(p).Count - 1));
        using (Ui.IconFont())
            ImGui.TextColored(color, (high ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.QuestionCircle).ToIconString());
        ImGui.SameLine();
        // Popped however the drawing ends: a wrap position left pushed would wrap every window drawn after this one.
        using (new Ui.Popper(ImGui.PopTextWrapPos))
        {
            ImGui.PushTextWrapPos(wrap);
            Ui.Paragraph(p.Title.Runs, wrap, color);

            if (p.Context is { } context && !string.IsNullOrWhiteSpace(context.Plain)) Ui.Paragraph(context.Runs, wrap);
            if (p.Facts.Count > 0)
            {
                ImGui.Spacing();
                Pairs("##facts", p.Facts.Select(f => (f.Label, f.Value)).ToList(), wrap);
            }
            for (var s = 0; s < p.Sections.Count; s++)
            {
                ImGui.Spacing();
                using var sid = ImRaii.PushId($"section{s}");
                if (p.Sections[s].Heading is { Length: > 0 } heading) ImGui.TextColored(Accent, heading);
                switch (p.Sections[s])
                {
                    case PromptFacts facts: Pairs("##facts", facts.Facts.Select(f => (f.Label, f.Value)).ToList(), wrap); break;
                    case PromptList list: List(list, wrap); break;
                    case PromptTable table:
                        Table(table, wrap);
                        if (table.Note is { Length: > 0 } note) ImGui.TextColored(Muted, note);
                        break;
                    case PromptPicks picks:
                        Picks(request, picks, wrap);
                        if (picks.Items.Any(i => i.Choice is { } c && request.Chosen[c] < 0)) ImGui.TextColored(Muted, "Choose one for each highlighted item to approve.");
                        if (picks.Note is { Length: > 0 } pickNote) ImGui.TextColored(Muted, pickNote);
                        break;
                }
            }
            // The choices a pick table answers are not asked again below it.
            for (var q = 0; q < p.Choices.Count; q++)
            {
                if (inPicks.Contains(q)) continue;
                ImGui.Spacing();
                Choice(request, q, wrap);
            }
            if (!string.IsNullOrWhiteSpace(p.Warning) || p.Irreversible) ImGui.Spacing();
            if (p.Irreversible) ImGui.TextColored(Red, ApprovalPrompt.CantBeUndone);
            if (!string.IsNullOrWhiteSpace(p.Warning)) ImGui.TextColored(high ? Red : Amber, p.Warning);

            // What each answer does, when it says more than the title and the buttons do (declining that does nothing goes unsaid). A
            // button with its own label leads its line by that label.
            if (!string.IsNullOrWhiteSpace(p.IfApproved) || !string.IsNullOrWhiteSpace(p.IfDeclined)) ImGui.Spacing();
            if (!string.IsNullOrWhiteSpace(p.IfApproved))
                using (ImRaii.PushId("approved")) Outcome(p.ApprovedLead, p.IfApproved, p.IfApprovedItems, wrap);
            if (!string.IsNullOrWhiteSpace(p.IfDeclined))
                using (ImRaii.PushId("declined")) Outcome(p.DeclinedLead, p.IfDeclined, p.IfDeclinedItems, wrap);

            ImGui.Spacing();
            var left = Math.Max(0, (request.Deadline - DateTime.UtcNow).TotalSeconds);
            ImGui.TextColored(Muted, p.Preview ? $"Preview for {p.Asker}: nothing happens whatever you answer. Closes in {left:0} s."
                : string.IsNullOrWhiteSpace(p.DeclineLabel) ? $"Requested by {p.Asker}. Declines automatically in {left:0} s."
                : $"Requested by {p.Asker}. Without an answer in {left:0} s: \"{p.DeclineText}\".");
        }
        ImGui.Spacing();
        Buttons(request, wrap);
    }

    /// <summary>
    /// A question as a box of its own (a faint background behind the question and its options), so it reads as something to answer,
    /// not as a heading or a sentence. Until an option is picked, a muted hint says approving needs one. The option's text wraps
    /// beside its button (a radio button's own label never wraps), and a click on it picks the option too.
    /// </summary>
    private static void Choice(Consent.Request request, int q, float wrap)
    {
        var choice = request.Prompt.Choices[q];
        using var table = ImRaii.Table($"##choice{q}", 1, ImGuiTableFlags.PadOuterX, new Vector2(wrap - ImGui.GetCursorPosX(), 0));
        if (!table) return;
        // Stretched: in an auto-sizing window a table's column otherwise fits what it drew last frame, and wrapped text keeps it narrow.
        ImGui.TableSetupColumn("##question", ImGuiTableColumnFlags.WidthStretch);
        void Row()
        {
            ImGui.TableNextRow();
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(ChoiceBg));
            ImGui.TableNextColumn();
        }
        Row();
        // A long question wraps, and the hint goes on its own line when it doesn't fit beside it (squeezed, it broke after every word).
        using (ImRaii.PushColor(ImGuiCol.Text, Accent))
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(choice.Label);
            ImGui.PopTextWrapPos();
        }
        if (request.Chosen[q] < 0)
        {
            const string PickHint = "pick one to approve";
            ImGui.SameLine();
            if (ImGui.GetContentRegionAvail().X < ImGui.CalcTextSize(PickHint).X) ImGui.NewLine();
            ImGui.TextColored(Muted, PickHint);
        }
        if (choice is { Columns: { } columns, Rows: { } rows })
        {
            Row();
            ChoiceTable(request, q, new PromptTable(columns, rows));
            return;
        }
        for (var i = 0; i < choice.Options.Count; i++)
        {
            Row();
            if (ImGui.RadioButton($"##choice{q}_{i}", request.Chosen[q] == i)) request.Chosen[q] = i;
            ImGui.SameLine();
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(choice.Options[i]);
            ImGui.PopTextWrapPos();
            if (ImGui.IsItemClicked()) request.Chosen[q] = i;
            if (choice.Hints?[i] is { } hint && ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        }
    }

    /// <summary>
    /// A question's options as table rows, in the box: a radio button, then the option's cells, laid out like <see cref="Table"/>
    /// (headers muted with a line under them, numbers right-aligned, the room left shared by the columns). A click on the radio
    /// button or on any of the row's text picks it, and the picked row is lightly highlighted.
    /// </summary>
    private static void ChoiceTable(Consent.Request request, int q, PromptTable t)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var padding = ImGui.GetStyle().CellPadding;
        var radio = ImGui.GetFrameHeight();
        var fit = Fit(t, width - radio - t.Columns.Count * Gap);
        var (flags, height) = Scrolling(t.Rows.Count, false, fit.TooWide, radio + padding.Y * 2);
        var x = ImGui.GetCursorScreenPos().X;
        using var table = ImRaii.Table("##options", t.Columns.Count + 1, flags, new Vector2(width, height));
        if (!table) return;
        ImGui.TableSetupColumn("##pick", ImGuiTableColumnFlags.WidthFixed, radio);
        for (var c = 0; c < t.Columns.Count; c++) ImGui.TableSetupColumn(t.Columns[c].Name, ImGuiTableColumnFlags.WidthFixed, fit.Widths[c]);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var headerBottom = 0f;
        for (var c = 0; c < t.Columns.Count; c++)
        {
            ImGui.TableNextColumn();
            Cell(t.Columns[c].Name, t.Columns[c].Align, Muted, wrap: false);
            headerBottom = Math.Max(headerBottom, ImGui.GetItemRectMax().Y);
        }
        Line(x, width, headerBottom + padding.Y);
        for (var r = 0; r < t.Rows.Count; r++)
        {
            ImGui.TableNextRow();
            if (request.Chosen[q] == r) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(Accent with { W = 0.12f }));
            ImGui.TableNextColumn();
            var hint = request.Prompt.Choices[q].Hints is { } hints ? hints[r] : null;
            if (ImGui.RadioButton($"##choice{q}_{r}", request.Chosen[q] == r)) request.Chosen[q] = r;
            if (hint is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
            for (var c = 0; c < t.Columns.Count; c++)
            {
                ImGui.TableNextColumn();
                Cell(t.Rows[r][c], t.Columns[c].Align, null);
                if (ImGui.IsItemClicked()) request.Chosen[q] = r;
                if (hint is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
            }
        }
    }

    /// <summary>An outcome line, and its items as bullets under it, indented.</summary>
    private static void Outcome(string lead, string text, IReadOnlyList<PromptCell> items, float wrap)
    {
        Lead(lead, text, wrap);
        if (items.Count == 0) return;
        ImGui.Indent();
        List(new PromptList(items), wrap);
        ImGui.Unindent();
    }

    /// <summary>
    /// A sentence with a muted lead ("If you approve:"): the text goes on after the lead and wraps back to the left edge, like a
    /// paragraph (ImGui would wrap it under its own start, as a hanging block).
    /// </summary>
    private static void Lead(string lead, string text, float wrap)
    {
        ImGui.TextColored(Muted, lead);
        ImGui.SameLine(0, ImGui.CalcTextSize(" ").X);
        var room = wrap - ImGui.GetCursorPosX();
        var words = text.Split(' ');
        var line = "";
        var n = 0;
        for (; n < words.Length; n++)
        {
            var longer = n == 0 ? words[0] : line + " " + words[n];
            if (ImGui.CalcTextSize(longer).X > room) break;
            line = longer;
        }
        if (n == 0) ImGui.NewLine();
        else ImGui.TextUnformatted(line);
        if (n < words.Length) ImGui.TextWrapped(string.Join(" ", words[n..]));
    }

    /// <summary>Label and value pairs in two columns: labels muted and never wrapped, values wrapped beside them.</summary>
    private static void Pairs(string id, IReadOnlyList<(string Label, string Value)> pairs, float wrap)
    {
        using var table = ImRaii.Table(id, 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX, new Vector2(wrap - ImGui.GetCursorPosX(), 0));
        if (!table) return;
        // A fixed column fits what it drew last frame: give it the labels' width up front, so it never starts narrow.
        ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthFixed, pairs.Max(p => ImGui.CalcTextSize(p.Label).X));
        ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);
        foreach (var (label, value) in pairs)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, label);
            ImGui.TableNextColumn();
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(value);
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>A bullet per item, wrapped; a long list scrolls, so the buttons stay on screen.</summary>
    private static void List(PromptList list, float wrap)
    {
        static void Items(PromptList list)
        {
            // BulletText never wraps: a bullet, an item's icon, then the text wrapped beside them (at the window's wrap, or a
            // scrolling child's edge).
            foreach (var item in list.Items)
            {
                ImGui.Bullet();
                ImGui.SameLine();
                Ui.Cell(item);
            }
        }
        if (list.Items.Count <= PromptTable.VisibleRows)
        {
            Items(list);
            return;
        }
        using var child = ImRaii.Child("##list", new Vector2(wrap - ImGui.GetCursorPosX(), PromptTable.VisibleRows * ImGui.GetTextLineHeightWithSpacing()), false);
        Items(list);
    }

    private static bool Scrolls(PromptTable t) => t.Rows.Count + (t.Total is null ? 0 : 1) > PromptTable.VisibleRows;

    /// <summary>Each column's widest cell: its header, its cells, its total (an item's icon included).</summary>
    private static float[] ColumnWidths(PromptTable t) => t.Columns.Select((column, c) =>
        t.Rows.Select(r => r[c]).Append(column.Name).Concat(t.Total is { } total ? new[] { total[c] } : Array.Empty<PromptCell>())
         .Max(CellWidth)).ToArray();

    private static float CellWidth(PromptCell cell) => Ui.CellWidth(cell);

    /// <summary>The narrowest a cell can wrap to: its count and icon, then its longest word.</summary>
    private static float MinCellWidth(PromptCell cell) =>
        Ui.CellWidth(cell, "") + cell.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => ImGui.CalcTextSize(w).X).DefaultIfEmpty(0).Max();

    /// <summary>What separates two columns: the cell padding on both sides and the line between them.</summary>
    private static float Gap => ImGui.GetStyle().CellPadding.X * 2 + 1;

    /// <summary>
    /// The columns' widths in <paramref name="room"/> (the width for their text, gaps left out), see <see cref="PromptLayout.Columns"/>:
    /// numbers keep their width, text columns can wrap down to their longest word, headers never wrap. <paramref name="dropdown"/> is
    /// a column holding dropdowns, which shows the picked way on one line: it gets the arrow's room and doesn't shrink.
    /// </summary>
    private static PromptLayout.Fit Fit(PromptTable t, float room, int dropdown = -1)
    {
        var natural = ColumnWidths(t);
        var minimum = t.Columns.Select((column, c) => column.Align == PromptAlign.Right ? natural[c]
            : t.Rows.Select(r => r[c]).Concat(t.Total is { } total ? new[] { total[c] } : Array.Empty<PromptCell>())
               .Select(MinCellWidth).Append(CellWidth(column.Name)).Max()).ToArray();
        if (dropdown >= 0 && dropdown < natural.Length) minimum[dropdown] = natural[dropdown] += DropdownExtra();
        return PromptLayout.Columns(natural, minimum, room);
    }

    /// <summary>
    /// A table's flags and height: rows past <see cref="PromptTable.VisibleRows"/> scroll under the headers; a table too wide even
    /// wrapped scrolls sideways too (a scrolling table needs its height given: the visible rows, the headers and the scrollbar).
    /// </summary>
    private static (ImGuiTableFlags Flags, float Height) Scrolling(int rows, bool scroll, bool tooWide, float rowHeight)
    {
        var flags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX;
        if (!scroll && !tooWide) return (flags, 0);
        flags |= ImGuiTableFlags.ScrollY | (tooWide ? ImGuiTableFlags.ScrollX : 0);
        return (flags, rowHeight * (Math.Min(rows, PromptTable.VisibleRows) + 1) + (tooWide ? ImGui.GetStyle().ScrollbarSize : 0));
    }

    /// <summary>How wide the table is with nothing wrapped: its columns, the gaps between them, and the scrollbar when it scrolls.</summary>
    private static float NaturalWidth(PromptTable t) =>
        ColumnWidths(t).Sum() + (t.Columns.Count - 1) * Gap + (Scrolls(t) ? ImGui.GetStyle().ScrollbarSize : 0);

    /// <summary>
    /// The game-list style: muted headers with one line under them, no borders, numbers right-aligned, faint stripes on long tables,
    /// the total set apart by a line. More rows than <see cref="PromptTable.VisibleRows"/> scroll under the headers. The table fills
    /// the window's width (see <see cref="Fit"/>): each column gets its widest text plus an equal share of the room left; when the
    /// text is wider than the window, the widest text columns wrap, never below their longest word; wider still, it scrolls sideways.
    /// </summary>
    private static void Table(PromptTable t, float wrap)
    {
        var scroll = Scrolls(t);
        var width = wrap - ImGui.GetCursorPosX();
        var padding = ImGui.GetStyle().CellPadding;
        var fit = Fit(t, width - (t.Columns.Count - 1) * Gap - (scroll ? ImGui.GetStyle().ScrollbarSize : 0));
        var rowHeight = ImGui.GetTextLineHeight() + padding.Y * 2;
        var (flags, height) = Scrolling(t.Rows.Count + (t.Total is null ? 0 : 1), scroll, fit.TooWide, rowHeight);
        var x = ImGui.GetCursorScreenPos().X;
        using var table = ImRaii.Table("##table", t.Columns.Count, flags, new Vector2(width, height));
        if (!table) return;
        // Columns get their width up front: a fixed column only fits what it drew last frame.
        for (var c = 0; c < t.Columns.Count; c++) ImGui.TableSetupColumn(t.Columns[c].Name, ImGuiTableColumnFlags.WidthFixed, fit.Widths[c]);
        if (scroll || fit.TooWide) ImGui.TableSetupScrollFreeze(0, 1);

        ImGui.TableNextRow();
        var headerBottom = 0f;
        for (var c = 0; c < t.Columns.Count; c++)
        {
            ImGui.TableNextColumn();
            Cell(t.Columns[c].Name, t.Columns[c].Align, Muted, wrap: false);
            headerBottom = Math.Max(headerBottom, ImGui.GetItemRectMax().Y);
        }
        Line(x, width, headerBottom + padding.Y);
        for (var r = 0; r < t.Rows.Count; r++)
        {
            ImGui.TableNextRow();
            if (t.Rows.Count >= PromptTable.StripedFrom && r % 2 == 1) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(Stripe));
            for (var c = 0; c < t.Columns.Count; c++)
            {
                ImGui.TableNextColumn();
                Cell(t.Rows[r][c], t.Columns[c].Align, null);
            }
        }
        if (t.Total is { } total)
        {
            ImGui.TableNextRow();
            for (var c = 0; c < t.Columns.Count; c++)
            {
                ImGui.TableNextColumn();
                if (c == 0) Line(x, width, ImGui.GetCursorScreenPos().Y - padding.Y);
                Cell(total[c], t.Columns[c].Align, null);
            }
        }
    }

    /// <summary>A pick table's every way as a row, as a plain table for the columns' widths (a picked way can be any of them).</summary>
    private static PromptTable Flatten(PromptPicks t) => new(t.Columns,
        t.Items.SelectMany(i => i.Ways.Select(w => (IReadOnlyList<PromptCell>)i.Lead.Concat(w).ToList())).ToList(), Total: t.Total);

    /// <summary>What a dropdown adds to its column: the arrow and the frame's padding.</summary>
    private static float DropdownExtra() => ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2;

    /// <summary>How wide a pick table is with nothing wrapped.</summary>
    private static float PicksWidth(PromptPicks t) => NaturalWidth(Flatten(t)) + (t.Items.Any(i => i.Ways.Count > 1) ? DropdownExtra() : 0);

    /// <summary>
    /// A pick table (<see cref="PromptPicks"/>), laid out like <see cref="Table"/>: one row per item. An item with several ways has a
    /// dropdown in its first way column, on the question box's background until picked: closed, it shows the picked way (its icon and
    /// name) or "Choose…"; open, it lists every way with all its cells, a way's hint showing on hover. Once picked, the row shows that
    /// way's cells. The other cells of a dropdown's row sit on its middle line.
    /// </summary>
    private static void Picks(Consent.Request request, PromptPicks t, float wrap)
    {
        var lead = t.Items.Count > 0 ? t.Items[0].Lead.Count : 0;
        var at = lead + t.PickAt;
        var padding = ImGui.GetStyle().CellPadding;
        var width = wrap - ImGui.GetCursorPosX();
        var rows = t.Items.Count + (t.Total is null ? 0 : 1);
        var scroll = rows > PromptTable.VisibleRows;
        var fit = Fit(Flatten(t), width - (t.Columns.Count - 1) * Gap - (scroll ? ImGui.GetStyle().ScrollbarSize : 0),
                      t.Items.Any(i => i.Ways.Count > 1) ? at : -1);
        var rowHeight = ImGui.GetFrameHeight() + padding.Y * 2;
        var (flags, height) = Scrolling(rows, scroll, fit.TooWide, rowHeight);
        var x = ImGui.GetCursorScreenPos().X;
        using var table = ImRaii.Table("##picks", t.Columns.Count, flags, new Vector2(width, height));
        if (!table) return;
        for (var c = 0; c < t.Columns.Count; c++) ImGui.TableSetupColumn(t.Columns[c].Name, ImGuiTableColumnFlags.WidthFixed, fit.Widths[c]);
        if (scroll || fit.TooWide) ImGui.TableSetupScrollFreeze(0, 1);

        ImGui.TableNextRow();
        var headerBottom = 0f;
        for (var c = 0; c < t.Columns.Count; c++)
        {
            ImGui.TableNextColumn();
            Cell(t.Columns[c].Name, t.Columns[c].Align, Muted, wrap: false);
            headerBottom = Math.Max(headerBottom, ImGui.GetItemRectMax().Y);
        }
        Line(x, width, headerBottom + padding.Y);
        foreach (var item in t.Items)
        {
            ImGui.TableNextRow();
            var q = item.Choice;
            var picked = q is { } chosen ? request.Chosen[chosen] : 0;
            if (q is not null && picked < 0) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(ChoiceBg));
            var way = picked >= 0 ? item.Ways[picked] : null;
            // A dropdown is a frame tall: the row's text goes down by its padding, onto the same middle line.
            void Down() { if (q is not null) ImGui.SetCursorPosY(ImGui.GetCursorPosY() + ImGui.GetStyle().FramePadding.Y); }
            for (var c = 0; c < t.Columns.Count; c++)
            {
                ImGui.TableNextColumn();
                if (c < lead)
                {
                    Down();
                    Cell(item.Lead[c], t.Columns[c].Align, null);
                }
                else if (c == at && q is { } pick) Dropdown(request, pick, item, t.Columns.Skip(lead).ToList(), t.PickAt);
                else if (way is not null)
                {
                    Down();
                    Cell(way[c - lead], t.Columns[c].Align, null);
                }
            }
        }
        if (t.Total is { } total)
        {
            ImGui.TableNextRow();
            for (var c = 0; c < t.Columns.Count; c++)
            {
                ImGui.TableNextColumn();
                if (c == 0) Line(x, width, ImGui.GetCursorScreenPos().Y - padding.Y);
                Cell(total[c], t.Columns[c].Align, null);
            }
        }
    }

    /// <summary>
    /// An item's dropdown in a pick table: closed, the picked way's cell <paramref name="shown"/> (icon and name) or "Choose…"; open, every way as a row
    /// of all its cells under the ways' column names, the picked one selected, a way's hint on hover.
    /// </summary>
    private static void Dropdown(Consent.Request request, int q, PromptPickItem item, IReadOnlyList<PromptColumn> columns, int shown)
    {
        var picked = request.Chosen[q];
        // The list opens as wide as its ways need (not as narrow as the dropdown), each column its widest text, nothing wrapped.
        var list = new PromptTable(columns, item.Ways);
        var widths = ColumnWidths(list);
        ImGui.SetNextWindowSizeConstraints(new Vector2(NaturalWidth(list) + ImGui.GetStyle().WindowPadding.X * 2 + ImGui.GetStyle().ScrollbarSize, 0),
                                           new Vector2(float.MaxValue, float.MaxValue));
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo($"##pick{q}", "", (ImGuiComboFlags)ImGuiComboFlagsPrivate.CustomPreview | ImGuiComboFlags.HeightLarge))
        {
            using (var ways = ImRaii.Table($"##ways{q}", columns.Count, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX))
            {
                if (ways)
                {
                    for (var c = 0; c < columns.Count; c++) ImGui.TableSetupColumn(columns[c].Name, ImGuiTableColumnFlags.WidthFixed, widths[c]);
                    ImGui.TableNextRow();
                    foreach (var column in columns)
                    {
                        ImGui.TableNextColumn();
                        Cell(column.Name, column.Align, Muted, wrap: false);
                    }
                    for (var w = 0; w < item.Ways.Count; w++)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        // The whole row picks the way; its cells are drawn over it.
                        if (ImGui.Selectable($"##way{q}_{w}", picked == w, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap))
                        {
                            request.Chosen[q] = w;
                            ImGui.CloseCurrentPopup();
                        }
                        if (item.Hints?[w] is { } hint && ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
                        ImGui.SameLine(0, 0);
                        Cell(item.Ways[w][0], columns[0].Align, null, wrap: false);
                        for (var c = 1; c < columns.Count; c++)
                        {
                            ImGui.TableNextColumn();
                            Cell(item.Ways[w][c], columns[c].Align, null, wrap: false);
                        }
                    }
                }
            }
            ImGui.EndCombo();
        }
        if (ImGuiP.BeginComboPreview())
        {
            if (picked >= 0) Ui.Cell(item.Ways[picked][shown], wrapPos: -1);
            else ImGui.TextColored(Muted, "Choose…");
            ImGuiP.EndComboPreview();
        }
    }

    /// <summary>A table cell (see <see cref="Ui.Item"/>): numbers on one line, right-aligned; text wrapped at the column's edge.</summary>
    private static void Cell(PromptCell cell, PromptAlign align, Vector4? color, bool wrap = true)
    {
        var right = align == PromptAlign.Right;
        if (right)
        {
            var room = ImGui.GetContentRegionAvail().X - CellWidth(cell);
            if (room > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + room);
        }
        Ui.Cell(cell, color: color, wrapPos: right || !wrap ? -1 : 0);
    }

    /// <summary>A thin rule across the table at <paramref name="y"/>, drawn past the column's clipping (inside the table's own area).</summary>
    private static void Line(float x, float width, float y)
    {
        var pos = ImGui.GetWindowPos();
        ImGui.PushClipRect(pos, pos + ImGui.GetWindowSize(), false);
        ImGui.GetWindowDrawList().AddLine(new Vector2(x, y), new Vector2(x + width, y), ImGui.GetColorU32(Rule));
        ImGui.PopClipRect();
    }

    private const string SessionLabel = "Approve for this session", AlwaysLabel = "Always allow";

    /// <summary>The buttons' labels in their order: approve, the session and always buttons when offered, decline last.</summary>
    private static List<string> ButtonLabels(ApprovalPrompt p)
    {
        var labels = new List<string> { p.ApproveText };
        if (p.OfferSession) labels.Add(SessionLabel);
        if (p.OfferAlways) labels.Add(AlwaysLabel);
        labels.Add(p.DeclineText);
        return labels;
    }

    /// <summary>
    /// The buttons' widths for a row <paramref name="row"/> wide: equal shares when every label fits its share, else each label with
    /// room on both sides plus an equal share of what is left. With a row of 0, the narrowest the row can be.
    /// </summary>
    private static float[] ButtonWidths(ApprovalPrompt p, float row)
    {
        var labels = ButtonLabels(p);
        var least = labels.Select(l => ImGui.CalcTextSize(l).X + ImGui.GetStyle().FramePadding.X * 6).ToArray();
        var room = row - ImGui.GetStyle().ItemSpacing.X * (labels.Count - 1);
        var equal = room / labels.Count;
        if (least.Max() <= equal) return labels.Select(_ => equal).ToArray();
        var extra = Math.Max(0, room - least.Sum()) / labels.Count;
        return least.Select(w => w + extra).ToArray();
    }

    /// <summary>The buttons, filling the window's width (see <see cref="ButtonWidths"/>).</summary>
    private static void Buttons(Consent.Request request, float wrap)
    {
        var p = request.Prompt;
        var widths = ButtonWidths(p, wrap - ImGui.GetCursorPosX());
        var at = 0;
        Vector2 Size() => new(widths[at++], 0);
        // The approve buttons wake up a moment after the request appears (a click meant for the game can't approve it); Decline
        // always works. With choices, approving needs every one answered.
        var armed = DateTime.UtcNow - request.AskedUtc >= ArmDelay && request.AllChosen;
        using (ImRaii.Disabled(!armed))
        {
            if (ImGui.Button($"{p.ApproveText}##approve", Size()) && armed) Consent.Answer(request, ApprovalDecision.ApprovedOnce);
            if (p.OfferSession)
            {
                ImGui.SameLine();
                if (ImGui.Button(SessionLabel, Size()) && armed) Consent.Answer(request, ApprovalDecision.ApprovedForSession);
            }
            if (p.OfferAlways)
            {
                ImGui.SameLine();
                if (ImGui.Button(AlwaysLabel, Size()) && armed) Consent.Answer(request, ApprovalDecision.AlwaysAllow);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sets these capabilities to Allow for this plugin (change it in /xivmcp → Third-party plugins). Destroying items is never always allowed.");
            }
        }
        // Decline stays last, whatever its label says.
        ImGui.SameLine();
        if (ImGui.Button($"{p.DeclineText}##decline", Size())) Consent.Answer(request, ApprovalDecision.Denied);
    }
}

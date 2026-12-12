using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Mcp;

namespace XivMcp.Permissions;

/// <summary>
/// What the in-game approval window asks, part by part. The window always draws the parts in the same order and skips the empty
/// ones: the question (<see cref="Title"/>), why it is asked now (<see cref="Context"/>), the numbers (<see cref="Facts"/>), what is
/// involved (<see cref="Sections"/>), the player's picks (<see cref="Choices"/>), what can't be undone, what each answer does
/// (<see cref="IfApproved"/>, <see cref="IfDeclined"/>), then who asks and the buttons. Who asks is said only there, never in the parts.
/// </summary>
public sealed record ApprovalPrompt
{
    public const string Assistant = "your AI assistant";
    public const string CantBeUndone = "This can't be undone.";
    public const string NothingWasDone = "nothing was done";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The question, starting with what would be done: "Buy 3 items?". It can name an item with its icon ("Buy 5x [icon] Hi-Cordial?").</summary>
    public required PromptParagraph Title { get; init; }

    /// <summary>A short paragraph: why the question comes now, what changed. It can name items with their icons.</summary>
    public PromptParagraph? Context { get; init; }

    /// <summary>Label and value pairs, drawn in two aligned columns: "Cost" / "1,200 gil".</summary>
    public IReadOnlyList<PromptFact> Facts { get; init; } = [];

    /// <summary>What is involved: bullet lists, tables and further facts, in this order.</summary>
    public IReadOnlyList<PromptSection> Sections { get; init; } = [];

    /// <summary>Questions answered before approving, one option each; approving needs every one answered.</summary>
    public IReadOnlyList<PromptChoice> Choices { get; init; } = [];

    /// <summary>Adds <see cref="CantBeUndone"/>, in red.</summary>
    public bool Irreversible { get; init; }

    /// <summary>Anything else the player must not miss, highlighted.</summary>
    public string? Warning { get; init; }

    /// <summary>
    /// What else approving does, that the title, facts and buttons don't say: a side effect, something lost that isn't obvious.
    /// Never the title again in other words; leave it out when there is nothing more.
    /// </summary>
    public string? IfApproved { get; init; }

    /// <summary>What declining (or not answering) leaves behind, when it is more than nothing happening: the window leaves the line out otherwise.</summary>
    public string? IfDeclined { get; init; }

    /// <summary>Things listed under the <see cref="IfApproved"/> line, one per bullet (what it buys, say), instead of a run-on sentence.</summary>
    public IReadOnlyList<PromptCell> IfApprovedItems { get; init; } = [];

    /// <summary>Things listed under the <see cref="IfDeclined"/> line, one per bullet (what won't be bought, say).</summary>
    public IReadOnlyList<PromptCell> IfDeclinedItems { get; init; } = [];

    /// <summary>The approve button's label instead of the default (<see cref="ApproveText"/>). XIV MCP's own tools only.</summary>
    public string? ApproveLabel { get; init; }

    /// <summary>The decline button's label instead of "Decline". It stays the decline button: same place, and what no answer does.</summary>
    public string? DeclineLabel { get; init; }

    public RiskLevel Risk { get; init; } = RiskLevel.Medium;

    /// <summary>Offer "Approve for this session" (never for critical capabilities).</summary>
    public bool OfferSession { get; init; }

    /// <summary>Offer "Always allow" (sets the capabilities to Allow for that plugin; critical ones excluded).</summary>
    public bool OfferAlways { get; init; }

    /// <summary>Who asks, as the player reads it: "your AI assistant (Claude)", a plugin's name. The assistant when not set.</summary>
    public string? Source { get; init; }

    /// <summary>How long the question waits; no answer by then counts as declined.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>
    /// A made-up window shown for review (preview_approval, development builds): drawn the same, its footer says nothing happens, and
    /// the answer only goes back to the one who asked. Never set from a plugin's request.
    /// </summary>
    public bool Preview { get; init; }

    public string Asker => string.IsNullOrWhiteSpace(Source) ? Assistant : Source;

    /// <summary>
    /// The approve button's label: its own, else "Approve once" beside "Approve for this session" or "Always allow", and "Approve"
    /// without them ("once" against nothing, beside a question answered "every time", read wrong).
    /// </summary>
    public string ApproveText => !string.IsNullOrWhiteSpace(ApproveLabel) ? ApproveLabel : OfferSession || OfferAlways ? "Approve once" : "Approve";

    public string DeclineText => string.IsNullOrWhiteSpace(DeclineLabel) ? "Decline" : DeclineLabel;

    /// <summary>What leads the <see cref="IfApproved"/> line: the approve button's own label when it has one.</summary>
    public string ApprovedLead => string.IsNullOrWhiteSpace(ApproveLabel) ? "If you approve:" : $"{ApproveLabel}:";

    /// <summary>What leads the <see cref="IfDeclined"/> line: the decline button's own label when it has one.</summary>
    public string DeclinedLead => string.IsNullOrWhiteSpace(DeclineLabel) ? "If you decline:" : $"{DeclineLabel}:";

    /// <summary>
    /// Throws <see cref="ArgumentException"/> for a prompt that can't be drawn as meant: no title, a table row or total with another
    /// number of cells than columns, a choice without options, a button label with ImGui's "##".
    /// </summary>
    public void Check()
    {
        if (string.IsNullOrWhiteSpace(Title?.Plain)) throw new ArgumentException("An approval needs a title.");
        if (IfApprovedItems.Count > 0 && string.IsNullOrWhiteSpace(IfApproved) || IfDeclinedItems.Count > 0 && string.IsNullOrWhiteSpace(IfDeclined))
            throw new ArgumentException("Items under an outcome need its line (ifApproved or ifDeclined) to lead them.");
        var picked = new HashSet<int>();
        foreach (var p in Sections.OfType<PromptPicks>())
        {
            if (p.Items.Any(i => i.Ways.Count > 1 && i.Ways.Any(w => p.PickAt < 0 || p.PickAt >= w.Count)))
                throw new ArgumentException($"The table '{p.Heading}' picks in way cell {p.PickAt}, which its ways don't have.");
            if (p.Total is { } total && total.Count != p.Columns.Count)
                throw new ArgumentException($"The total of the table '{p.Heading}' has {total.Count} cells for {p.Columns.Count} columns.");
            // The window lays every row out by the first item's lead cells.
            if (p.Items.Select(i => i.Lead.Count).Distinct().Count() > 1)
                throw new ArgumentException($"The items of the table '{p.Heading}' have different numbers of lead cells.");
            foreach (var item in p.Items)
            {
                if (item.Ways.Count == 0) throw new ArgumentException($"An item of the table '{p.Heading}' has no way.");
                if (item.Ways.FirstOrDefault(w => item.Lead.Count + w.Count != p.Columns.Count) is { } way)
                    throw new ArgumentException($"A row of the table '{p.Heading}' has {item.Lead.Count + way.Count} cells for {p.Columns.Count} columns.");
                if (item.Ways.Count == 1) continue;
                if (item.Choice is not { } c || c < 0 || c >= Choices.Count)
                    throw new ArgumentException($"An item of the table '{p.Heading}' with several ways needs one of the window's choices.");
                if (Choices[c].Options.Count != item.Ways.Count) throw new ArgumentException($"The choice '{Choices[c].Label}' has {Choices[c].Options.Count} options for {item.Ways.Count} ways.");
                if (!picked.Add(c)) throw new ArgumentException($"The choice '{Choices[c].Label}' is picked in two places.");
                if (item.Hints is { } h && h.Count != item.Ways.Count) throw new ArgumentException($"An item of the table '{p.Heading}' has {h.Count} hints for {item.Ways.Count} ways.");
            }
        }
        foreach (var section in Sections)
            if (section is PromptFacts { Facts.Count: 0 }) throw new ArgumentException($"The facts '{section.Heading}' have none.");
            else if (section is PromptTable t)
            {
                if (t.Columns.Count == 0) throw new ArgumentException($"The table '{t.Heading}' has no columns.");
                if (t.Rows.FirstOrDefault(r => r.Count != t.Columns.Count) is { } row)
                    throw new ArgumentException($"A row of the table '{t.Heading}' has {row.Count} cells for {t.Columns.Count} columns.");
                if (t.Total is { } total && total.Count != t.Columns.Count)
                    throw new ArgumentException($"The total of the table '{t.Heading}' has {total.Count} cells for {t.Columns.Count} columns.");
            }
        if (Choices.FirstOrDefault(c => c.Options.Count == 0) is { } empty) throw new ArgumentException($"The choice '{empty.Label}' has no options.");
        if (Choices.FirstOrDefault(c => c.Default is { } d && (d < 0 || d >= c.Options.Count)) is { } off)
            throw new ArgumentException($"The choice '{off.Label}' picks option {off.Default} by default of {off.Options.Count}.");
        if (Choices.FirstOrDefault(c => c.Hints is { } h && h.Count != c.Options.Count) is { } hinted)
            throw new ArgumentException($"The choice '{hinted.Label}' has {hinted.Hints!.Count} hints for {hinted.Options.Count} options.");
        foreach (var c in Choices.Where(c => c.Columns is not null || c.Rows is not null))
        {
            if (c.Columns is not { Count: > 0 } columns || c.Rows is not { } rows) throw new ArgumentException($"The choice '{c.Label}' needs both columns and rows.");
            if (rows.Count != c.Options.Count) throw new ArgumentException($"The choice '{c.Label}' has {rows.Count} rows for {c.Options.Count} options.");
            if (rows.FirstOrDefault(r => r.Count != columns.Count) is { } row)
                throw new ArgumentException($"A row of the choice '{c.Label}' has {row.Count} cells for {columns.Count} columns.");
        }
        if ((ApproveLabel ?? "").Contains("##") || (DeclineLabel ?? "").Contains("##")) throw new ArgumentException("Button labels can't contain '##'.");
    }

    /// <summary>
    /// What the tool says when the question ended without an approval, saying how (<see cref="PromptEnd"/>): "The player clicked
    /// Decline in game; <paramref name="otherwise"/>.", the window closed, no answer within the timeout, XIV MCP stopping.
    /// <paramref name="otherwise"/> says what was left undone, without a final period.
    /// </summary>
    public string Refusal(PromptEnd how, string otherwise = NothingWasDone) => how switch
    {
        PromptEnd.TimedOut => $"No answer in game within {Timeout.TotalSeconds:0} s; {otherwise}. Ask the player to watch for the XIV MCP approval window.",
        PromptEnd.Closed => $"The player closed the approval window without answering; {otherwise}.",
        PromptEnd.Stopped => $"XIV MCP stopped (reloaded or closed) before the player answered; {otherwise}. Ask again.",
        _ => $"The player clicked {DeclineText} in game; {otherwise}.",
    };

    /// <summary>The whole question as plain text, for the log or for telling the assistant what the player saw: the gil symbol as "gil".</summary>
    public string Describe()
    {
        var parts = new List<string> { Title.Plain };
        if (Context is { } context && !string.IsNullOrWhiteSpace(context.Plain)) parts.Add(context.Plain);
        parts.AddRange(Facts.Select(f => $"{f.Label}: {f.Value}."));
        foreach (var section in Sections)
            parts.Add(section switch
            {
                PromptList l => (l.Heading is null ? "" : l.Heading + ": ") + string.Join("; ", l.Items.Select(i => i.Plain)) + ".",
                PromptFacts f => (f.Heading is null ? "" : f.Heading + ": ") + string.Join("; ", f.Facts.Select(x => $"{x.Label}: {x.Value}")) + ".",
                PromptPicks p => (p.Heading is null ? "" : p.Heading + ": ") + string.Join("; ", p.Items.Select(i =>
                    string.Join(", ", i.Lead.Select(c => c.Plain).Where(c => c.Length > 0)) +
                    (i.Ways.Count == 1 ? ", " + string.Join(", ", i.Ways[0].Select(c => c.Plain).Where(c => c.Length > 0))
                                       : $" ({i.Ways.Count} ways to pick from)"))) + ".",
                PromptTable t => (t.Heading is null ? "" : t.Heading + ": ") +
                                 string.Join("; ", (t.Total is null ? t.Rows : t.Rows.Append(t.Total)).Select(r => string.Join(", ", r.Select(c => c.Plain).Where(c => c.Length > 0)))) + "." +
                                 (t.Note is null ? "" : " " + t.Note),
                _ => "",
            });
        if (Irreversible) parts.Add(CantBeUndone);
        if (!string.IsNullOrWhiteSpace(Warning)) parts.Add(Warning);
        if (!string.IsNullOrWhiteSpace(IfApproved)) parts.Add($"{ApprovedLead} {IfApproved}" + Items(IfApprovedItems));
        if (!string.IsNullOrWhiteSpace(IfDeclined)) parts.Add($"{DeclinedLead} {IfDeclined}" + Items(IfDeclinedItems));
        return PlainText.Of(string.Join(" ", parts.Where(p => p.Length > 0)));
        static string Items(IReadOnlyList<PromptCell> items) => items.Count == 0 ? "" : " " + string.Join("; ", items.Select(i => i.Plain)) + ".";
    }
}

/// <summary>
/// A paragraph with items in it: its runs drawn in order and wrapped as one paragraph, an item run as its count, icon and name
/// ("The Odin listing of 5x [icon] Lignum Vitae Log is gone."); a line break in a run starts a new line. Plain text converts to a
/// paragraph by itself.
/// </summary>
public sealed record PromptParagraph(IReadOnlyList<PromptCell> Runs)
{
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static implicit operator PromptParagraph?(string? text) => text is null ? null : new PromptParagraph([new PromptCell(text)]);

    /// <summary>A paragraph of these runs: <c>PromptParagraph.Of("Buy ", new PromptCell("Hi-Cordial", 12669, Count: 5), "?")</c>.</summary>
    public static PromptParagraph Of(params PromptCell[] runs) => new(runs);

    /// <summary>The paragraph as plain text, for logs and the assistant: the gil symbol as "gil" (<see cref="PlainText"/>).</summary>
    public string Plain => string.Concat(Runs.Select(r => r.Plain));

    public override string ToString() => Plain;
}

/// <summary>One line of <see cref="ApprovalPrompt.Facts"/>.</summary>
public sealed record PromptFact(string Label, string Value);

/// <summary>A part of <see cref="ApprovalPrompt.Sections"/>, under an optional heading.</summary>
public abstract record PromptSection(string? Heading);

/// <summary>Things named one per bullet, an item's icon before its name.</summary>
public sealed record PromptList(IReadOnlyList<PromptCell> Items, string? Heading = null) : PromptSection(Heading);

/// <summary>
/// A table whose items can offer a pick: one row per item, or, for an item with several ways, one row per way with a radio button
/// before it, on the question box's background. Its pick answers the window's choice <see cref="PromptPickItem.Choice"/>, which is
/// not drawn again as a question. The columns are the item's own (<see cref="PromptPickItem.Lead"/>: item, quantity) then the ways'
/// (pay with, cost, you have), the same for every item, so a list where some items have one way and others several reads as one.
/// </summary>
public sealed record PromptPicks(IReadOnlyList<PromptColumn> Columns, IReadOnlyList<PromptPickItem> Items, string? Heading = null,
                                 IReadOnlyList<PromptCell>? Total = null, string? Note = null) : PromptSection(Heading)
{
    /// <summary>Which of the ways' cells holds the dropdown (and shows the picked way when closed): its first by default.</summary>
    public int PickAt { get; init; }
}

/// <summary>
/// An item of a <see cref="PromptPicks"/> table: its own cells, its ways (the cells after them, one row each), the index of the
/// window's choice its pick answers when it has several ways, and per way more about it shown on hover.
/// </summary>
public sealed record PromptPickItem(IReadOnlyList<PromptCell> Lead, IReadOnlyList<IReadOnlyList<PromptCell>> Ways, int? Choice = null,
                                    IReadOnlyList<string?>? Hints = null);

/// <summary>More label and value pairs, under their own heading: a third-party plugin's, kept apart from XIV MCP's own facts.</summary>
public sealed record PromptFacts(IReadOnlyList<PromptFact> Facts, string? Heading = null) : PromptSection(Heading);

public enum PromptAlign { Left, Right }

/// <summary>
/// A table cell or list item: its text, the item whose game icon goes before it (<paramref name="Item"/>, gil being item 1;
/// <paramref name="Hq"/> for its HQ icon), and how many, drawn before the icon ("5x", then the icon, then the name). Plain text
/// converts to a cell by itself.
/// </summary>
public sealed record PromptCell(string Text, uint? Item = null, bool Hq = false, long? Count = null)
{
    public static implicit operator PromptCell(string text) => new(text);

    /// <summary>A plugin's internal name, for its icon (as Dalamud's plugin installer shows it) instead of an item's.</summary>
    public string? Plugin { get; init; }

    /// <summary>A plugin by its shown name, with its icon: <c>PromptCell.OfPlugin("Questionable", "Questionable")</c>.</summary>
    public static PromptCell OfPlugin(string name, string internalName) => new(name) { Plugin = internalName };

    /// <summary>A color (0xRRGGBB) drawn as a swatch before the text instead of an icon: a dye's color.</summary>
    public uint? Swatch { get; init; }

    /// <summary>A dye by its name, with a swatch of its color (the Stain sheet's Color): <c>PromptCell.OfDye("Snow White", 0xE4DFD0)</c>.</summary>
    public static PromptCell OfDye(string name, uint color) => new(name) { Swatch = color & 0xFFFFFF };

    /// <summary>The count before the icon, as drawn: "5x".</summary>
    public string? CountText => Count is { } n ? $"{PromptText.Number(n)}x" : null;

    /// <summary>The cell as plain text, for logs and the assistant: "5x Grade 4 Dark Matter", "481 gil" (<see cref="PlainText"/>).</summary>
    public string Plain => PlainText.Of(CountText is { } c ? $"{c} {Text}" : Text);

    public override string ToString() => Plain;
}

/// <summary>A table column; numbers go right-aligned.</summary>
public sealed record PromptColumn(string Name, PromptAlign Align = PromptAlign.Left);

/// <summary>
/// A table: muted headers with a line under them, no borders. <paramref name="Total"/> is a last row set apart by a line, and
/// <paramref name="Note"/> a muted line under the table (where its numbers come from, say). Long tables scroll under their headers,
/// so every row stays reachable.
/// </summary>
public sealed record PromptTable(IReadOnlyList<PromptColumn> Columns, IReadOnlyList<IReadOnlyList<PromptCell>> Rows, string? Heading = null,
                                 IReadOnlyList<PromptCell>? Total = null, string? Note = null) : PromptSection(Heading)
{
    /// <summary>Rows shown before the table scrolls.</summary>
    public const int VisibleRows = 12;

    /// <summary>From this many rows on, every other row is faintly striped so a row can be followed across.</summary>
    public const int StripedFrom = 6;
}

/// <summary>
/// A question of <see cref="ApprovalPrompt.Choices"/>: its label and the options to pick one from. With <see cref="Columns"/> and
/// <see cref="Rows"/> the options are drawn as a table, one row per option with a radio button before its cells, so options with
/// several parts (worlds, cost, savings) line up however long they get; <see cref="Options"/> stay their plain names (log, picks).
/// </summary>
public sealed record PromptChoice(string Label, IReadOnlyList<string> Options)
{
    public IReadOnlyList<PromptColumn>? Columns { get; init; }

    /// <summary>One row per option, in the same order, one cell per column.</summary>
    public IReadOnlyList<IReadOnlyList<PromptCell>>? Rows { get; init; }

    /// <summary>Per option (in the same order), more about it shown when the pointer rests on it; null where there is nothing more.</summary>
    public IReadOnlyList<string?>? Hints { get; init; }

    /// <summary>The option picked when the window opens (a "Next time?" question's "ask again"); none by default.</summary>
    public int? Default { get; init; }
}

/// <summary>
/// How a question in the approval window ended: approved, the decline button clicked, the window closed without an answer (its close
/// button), no answer in time, or XIV MCP stopped (a reload) while it was open.
/// </summary>
public enum PromptEnd { Approved, Declined, Closed, TimedOut, Stopped }

public static class PromptEnds
{
    /// <summary>The end in a few words, for the job's log and the assistant: "declined (clicked Decline)".</summary>
    public static string Words(PromptEnd how, string declineText = "Decline") => how switch
    {
        PromptEnd.Approved => "approved",
        PromptEnd.Declined => $"declined (clicked {declineText})",
        PromptEnd.Closed => "window closed without an answer",
        PromptEnd.TimedOut => "not answered in time",
        _ => "XIV MCP stopped before an answer",
    };

    /// <summary>The end as a code: approved, declined, closed, timed_out, stopped.</summary>
    public static string Code(PromptEnd how) => how switch
    {
        PromptEnd.TimedOut => "timed_out",
        _ => how.ToString().ToLowerInvariant(),
    };
}

/// <summary>The player's answer to an <see cref="ApprovalPrompt"/>: the decision, the option picked per choice, and how it ended.</summary>
public sealed record PromptAnswer(ApprovalDecision Decision, IReadOnlyList<int> Picks, PromptEnd How, ApprovalPrompt Prompt)
{
    public bool Approved => Decision != ApprovalDecision.Denied;

    public bool TimedOut => How == PromptEnd.TimedOut;

    /// <summary>
    /// This answer when approved; otherwise throws the standard <see cref="ApprovalPrompt.Refusal"/>, saying what was left undone
    /// (<paramref name="otherwise"/>), then <paramref name="note"/> if given.
    /// </summary>
    public PromptAnswer OrThrow(string otherwise = ApprovalPrompt.NothingWasDone, string? note = null) => Approved
        ? this
        : throw new ToolException(Prompt.Refusal(How, otherwise) + (note is null ? "" : " " + note)) { Cause = FailureCause.Declined };
}

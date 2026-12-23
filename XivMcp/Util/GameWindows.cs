using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Mcp;
using XivMcp.Tools;

namespace XivMcp.Util;

/// <summary>
/// Pressing buttons of game windows by their label (in the game's language, from the Addon text sheet), and the "Gil Transfer"
/// window (addon "Bank") that retainers and the company chest use to move gil.
/// </summary>
internal static class GameWindows
{
    /// <summary>The texts of Addon sheet rows, in the client's language, without the parts that hold numbers.</summary>
    public static IReadOnlySet<string> Texts(params uint[] rows) => rows
        .Select(r => Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRowOrDefault(r)?.Text.ExtractText().Trim())
        .Where(t => !string.IsNullOrEmpty(t)).Select(t => t!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The fixed text pieces of an Addon sheet row, in the client's language: the parts between its placeholders (item names,
    /// numbers). Match a prompt against them with <see cref="Ui.PromptTemplate"/>.
    /// </summary>
    public static IReadOnlyList<string> TemplatePieces(uint row)
    {
        var pieces = new List<string> { "" };
        if (Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRowOrDefault(row) is not { } addon) return pieces;
        foreach (var payload in addon.Text)
        {
            if (payload.Type == Lumina.Text.ReadOnly.ReadOnlySePayloadType.Text)
                pieces[^1] += System.Text.Encoding.UTF8.GetString(payload.Body.Span);
            else if (pieces[^1].Length > 0)
                pieces.Add("");
        }
        return pieces;
    }

    /// <summary>The text of the Yes/No prompt that is open and ready, or null. Framework thread.</summary>
    public static unsafe string? YesNoPrompt()
    {
        if (!GameWindows.Ready("SelectYesno")) return null;
        var yesno = (FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno*)Addon("SelectYesno");
        if (yesno == null || yesno->PromptText == null) return "";
        return Dalamud.Game.Text.SeStringHandling.SeString.Parse(yesno->PromptText->NodeText).TextValue;
    }

    /// <summary>Answers the open Yes/No prompt like a click on Yes or No. Framework thread.</summary>
    public static unsafe void AnswerYesNo(bool yes)
    {
        if (!Ready("SelectYesno")) throw new ToolException("No Yes/No prompt is open.");
        Fire(Addon("SelectYesno"), true, yes ? 0 : 1);
    }

    /// <summary>The check box is there and visible. Framework thread.</summary>
    public static unsafe bool Shown(AtkComponentCheckBox* box) =>
        box != null && box->AtkComponentButton.AtkComponentBase.OwnerNode != null && box->AtkComponentButton.AtkComponentBase.OwnerNode->AtkResNode.IsVisible();

    /// <summary>
    /// Ticks a window's check box like the player's click; false (and unticked) when it can't be clicked. A mouse click ticks the box
    /// itself and then tells the window, which enables what waits for it (a Yes/No's OK); the window's event alone leaves it unticked.
    /// Framework thread.
    /// </summary>
    public static unsafe bool Tick(AtkUnitBase* window, AtkComponentCheckBox* box)
    {
        box->SetChecked(true);
        if (VentureTools.Click(window, &box->AtkComponentButton)) return true;
        box->SetChecked(false);
        return false;
    }

    /// <summary>The window by its name (its first instance); null when the game has none. Framework thread.</summary>
    public static Dalamud.Game.NativeWrapper.AtkUnitBasePtr Ptr(string name) => Svc.GameGui.GetAddonByName(name, 1);

    public static unsafe AtkUnitBase* Addon(string name) => (AtkUnitBase*)Ptr(name).Address;

    /// <summary>The window is shown and has finished setting up (takes callbacks). Framework thread.</summary>
    public static bool Ready(string name) => Ptr(name) is { IsNull: false, IsVisible: true, IsReady: true };

    /// <summary>The window is shown, set up or not. Framework thread.</summary>
    public static unsafe bool Visible(string name) => Addon(name) is var a && a != null && a->IsVisible;

    /// <summary>A number from a window's values (bools as 0 or 1); 0 when the index is past the end.</summary>
    public static unsafe uint Value(AtkUnitBase* addon, int index)
    {
        if (addon == null || index >= addon->AtkValuesCount) return 0;
        var v = addon->AtkValues[index];
        return v.Type switch { AtkValueType.UInt => v.UInt, AtkValueType.Int => (uint)v.Int, AtkValueType.Bool => v.Byte != 0 ? 1u : 0u, _ => 0 };
    }

    /// <summary>A text from a window's values, or null.</summary>
    public static unsafe string? Text(AtkUnitBase* addon, int index)
    {
        if (addon == null || index >= addon->AtkValuesCount) return null;
        var v = addon->AtkValues[index];
        if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) return null;
        return Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
    }

    /// <summary>The callback values: int, uint, bool, or null for an empty one.</summary>
    private static unsafe void Values(AtkValue* atk, object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            atk[i] = default;
            switch (values[i])
            {
                case int v: atk[i].Type = AtkValueType.Int; atk[i].Int = v; break;
                case uint v: atk[i].Type = AtkValueType.UInt; atk[i].UInt = v; break;
                case bool v: atk[i].Type = AtkValueType.Bool; atk[i].Byte = v ? (byte)1 : (byte)0; break;
                case null: atk[i].Type = AtkValueType.Undefined; break;
                default: throw new ArgumentException($"Unsupported callback value {values[i]}");
            }
        }
    }

    /// <summary>Fires a window's callback, as its own buttons and lists do. Framework thread.</summary>
    public static unsafe void Fire(AtkUnitBase* addon, bool updateState, params object?[] values)
    {
        if (addon == null) throw new ToolException("Window disappeared.");
        var atk = stackalloc AtkValue[values.Length];
        Values(atk, values);
        addon->FireCallback((uint)values.Length, atk, updateState);
    }

    /// <summary>Sends an event to a game agent (what its window sends when clicked). Framework thread.</summary>
    public static unsafe void AgentEvent(FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInterface* agent, ulong kind, params object?[] values)
    {
        var atk = stackalloc AtkValue[values.Length];
        Values(atk, values);
        var result = new AtkValue();
        agent->ReceiveEvent(&result, atk, (uint)values.Length, kind);
    }

    /// <summary>Every text shown in a window (its own text nodes and those inside its components).</summary>
    public static unsafe List<string> AllTexts(AtkUnitBase* addon)
    {
        var texts = new List<string>();
        if (addon == null) return texts;
        var uld = &addon->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (node->Type == NodeType.Text) Add(texts, node);
            else if ((int)node->Type >= 1000 && ((AtkComponentNode*)node)->Component is var c && c != null)
                for (var j = 0; j < c->UldManager.NodeListCount; j++)
                    if (c->UldManager.NodeList[j] is var inner && inner != null && inner->Type == NodeType.Text) Add(texts, inner);
        }
        return texts;
    }

    private static unsafe void Add(List<string> texts, AtkResNode* node)
    {
        var text = ((AtkTextNode*)node)->NodeText.ToString().Trim();
        if (text.Length > 0) texts.Add(text);
    }

    /// <summary>The first text inside a component (a button's label).</summary>
    public static unsafe string? Label(AtkComponentBase* component)
    {
        for (var j = 0; j < component->UldManager.NodeListCount; j++)
        {
            var n = component->UldManager.NodeList[j];
            if (n == null || n->Type != NodeType.Text) continue;
            var text = ((AtkTextNode*)n)->NodeText.ToString().Trim();
            if (text.Length > 0) return text;
        }
        return null;
    }

    /// <summary>
    /// The gil both sides offer in the trade window, from its node ids (as inspect_window shows them): our own in the gil field
    /// (component 13, text 2), the other player's in text 31.
    /// </summary>
    public static unsafe (long Own, long Theirs) TradeGil(AtkUnitBase* addon)
    {
        if (addon == null) return (0, 0);
        long own = 0, theirs = 0;
        var field = addon->GetNodeById(13);
        if (field != null && (int)field->Type >= 1000 && ((AtkComponentNode*)field)->Component is var c && c != null
            && c->UldManager.SearchNodeById(2) is var t && t != null && t->Type == NodeType.Text && Number(((AtkTextNode*)t)->NodeText.ToString()) is { } n)
            own = n;
        var other = addon->GetNodeById(31);
        if (other != null && other->Type == NodeType.Text && Number(((AtkTextNode*)other)->NodeText.ToString()) is { } m) theirs = m;
        return (own, theirs);
    }

    /// <summary>
    /// A whole number a window shows, read from its digits alone: the thousands separator differs by client language ("," English
    /// and Japanese, "." German, a no-break space French). Null when the text has no digit.
    /// </summary>
    public static long? Number(string? text)
    {
        var digits = text is null ? "" : new string(text.Where(char.IsAsciiDigit).ToArray());
        return digits.Length > 0 && long.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>Presses the first visible, enabled button (or tab) of a window whose label is one of <paramref name="labels"/>.</summary>
    public static unsafe bool Press(AtkUnitBase* addon, IReadOnlySet<string> labels)
    {
        if (addon == null) return false;
        var uld = &addon->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000 || !node->IsVisible()) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null) continue;
            if (component->GetComponentType() is not (ComponentType.Button or ComponentType.RadioButton or ComponentType.HoldButton)) continue;
            if (Label(component) is not { } label || !labels.Contains(label)) continue;
            if (VentureTools.Click(addon, (AtkComponentButton*)component)) return true;
        }
        return false;
    }

    /// <summary>How often <see cref="WaitFor"/> looks by default: a few frames, short enough that a window is used as soon as it is up.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Waits until <paramref name="condition"/> (checked on the framework thread every <paramref name="poll"/>, by default
    /// <see cref="Poll"/>, and once more when <paramref name="timeout"/> has passed) holds; false when it never did. With
    /// <paramref name="settle"/>, the first look comes that much later: right after an action the game may not have reacted yet, so a
    /// condition such as "no longer melding" would hold before it starts.
    /// </summary>
    public static async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout, CancellationToken ct, TimeSpan? poll = null, TimeSpan? settle = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        if (settle is { } first) await Task.Delay(first, ct).ConfigureAwait(false);
        while (true)
        {
            if (await Game.Run(condition).ConfigureAwait(false)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(poll ?? Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the window is open and ready; false when <paramref name="timeout"/> passes first.</summary>
    public static Task<bool> WaitOpen(string window, TimeSpan timeout, CancellationToken ct) => WaitFor(() => Ready(window), timeout, ct);

    /// <summary>Waits until the window is gone; false when <paramref name="timeout"/> passes first.</summary>
    public static Task<bool> WaitGone(string window, TimeSpan timeout, CancellationToken ct) => WaitFor(() => !Ready(window), timeout, ct);

    // ------------------------------------------------------------------ the Gil Transfer window

    /// <summary>"Select amount to withdraw." and "Select amount to deposit." (Addon 914 and 915): which way the window moves gil.</summary>
    private static unsafe bool? BankDeposits()
    {
        var texts = AllTexts(Addon("Bank"));
        if (texts.Any(Texts(915).Contains)) return true;
        if (texts.Any(Texts(914).Contains)) return false;
        return null;
    }

    /// <summary>
    /// Moves gil with the open Gil Transfer window: switches it to deposit or withdraw, enters the amount and confirms, as AutoRetainer
    /// drives the same window (callbacks: 2 switches the direction, 3 sets the amount, 0 confirms). The window does not show its
    /// direction in a way that can be read, and it opens differently: in withdraw mode at a retainer, in deposit mode at the
    /// company chest (<paramref name="opensDepositing"/>).
    /// </summary>
    public static async Task Bank(bool deposit, long amount, bool opensDepositing, CancellationToken ct)
    {
        if (!await WaitFor(() => Ready("Bank"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The Gil Transfer window did not open.");
        await Task.Delay(300, ct).ConfigureAwait(false);
        if ((await Game.Run(BankDeposits).ConfigureAwait(false) ?? opensDepositing) != deposit)
        {
            await Game.Run(() => FireBank(2, null)).ConfigureAwait(false);
            await Task.Delay(400, ct).ConfigureAwait(false);
            if (await Game.Run(BankDeposits).ConfigureAwait(false) is { } now && now != deposit)
                throw new ToolException($"The Gil Transfer window did not switch to {(deposit ? "deposit" : "withdraw")}.");
        }
        await Game.Run(() => FireBank(3, (uint)amount)).ConfigureAwait(false);
        await Task.Delay(400, ct).ConfigureAwait(false);
        await Game.Run(() => FireBank(0, null, close: true)).ConfigureAwait(false);
    }

    private static unsafe bool FireBank(int command, object? value, bool close = false)
    {
        var bank = Addon("Bank");
        if (bank == null) throw new ToolException("The Gil Transfer window closed unexpectedly.");
        GameWindows.Fire(bank, false, command, value);
        if (close) bank->Close(true);
        return true;
    }

    /// <summary>Closes the Gil Transfer window without moving gil.</summary>
    public static Task CancelBank() => Game.Run(CloseBank);

    private static unsafe bool CloseBank()
    {
        if (Ready("Bank")) Addon("Bank")->Close(true);
        return true;
    }

    /// <summary>The InputNumeric "how many" window: enters a number and confirms.</summary>
    public static unsafe bool EnterNumber(int value)
    {
        if (!Ready("InputNumeric")) return false;
        GameWindows.Fire(Addon("InputNumeric"), true, value);
        return true;
    }
}

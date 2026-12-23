using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Tools;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// Discarding a stack as the item's context menu does: the game asks "Discard ...?", with a box to tick for some items, and Yes is
/// pressed only when that question names the very stack the player approved.
/// </summary>
internal static class ItemDiscard
{
    /// <summary>Where items are discarded from: the bags, then the armoury chest. Never what is worn.</summary>
    public static readonly InventoryType[] From = [.. Containers.Bags, .. Containers.Armoury];

    /// <summary>The game's questions (Addon rows): "Discard 5 X?", from the item and how many; "Discard X (Collectability Rating: 400)?", from the item and its rating.</summary>
    private const uint Question = 110, CollectableQuestion = 153;

    /// <summary>The boxes the question can have (Addon rows): "Discard unique/untradable item.", "Discard collectable.", "Discard housing item.".</summary>
    private static readonly uint[] Boxes = [541, 152, 575];

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>A stack as it was read: anything different later means it is not the one the player was asked about.</summary>
    public sealed record Stack(InventoryType Container, int Slot, SlotContent Content, int Materia, uint Glamour);

    /// <summary>The item's stacks in these containers. Framework thread.</summary>
    public static unsafe List<Stack> StacksOf(uint itemId, IEnumerable<InventoryType> containers)
    {
        var stacks = new List<Stack>();
        foreach (var container in containers)
        {
            var c = InventoryManager.Instance()->GetInventoryContainer(container);
            if (c == null) continue;
            for (var i = 0; i < c->Size; i++)
                if (Read(container, i) is { } stack && stack.Content.ItemId == itemId) stacks.Add(stack);
        }
        return stacks;
    }

    /// <summary>What the player should be careful about with these stacks of an item. <paramref name="gearsets"/>: <see cref="Gearsets.ItemIds"/>.</summary>
    public static DiscardCare Care(uint itemId, IReadOnlyCollection<Stack> stacks, IReadOnlySet<uint> gearsets) =>
        new(gearsets.Contains(itemId), stacks.Sum(s => s.Materia), stacks.Any(s => s.Glamour != 0));

    /// <summary>
    /// Discards one stack the player approved, and waits until it is gone. Returns why it was left alone when its slot no longer
    /// holds that stack, else null; throws when the game doesn't discard it. Whatever happens, no discard question stays open.
    /// </summary>
    public static async Task<string?> Discard(Stack stack, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // YesAlready could answer the question before it is checked.
        using var yesAlready = PluginCompat.PauseYesAlready("discarding");
        using var feedback = new GameCommands.Feedback();
        // The question about the stack before this one may still be closing; one that stays open makes Start refuse.
        await GameWindows.WaitFor(() => GameWindows.YesNoPrompt() is null, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        var (changed, questions) = await Game.Run(() => Start(stack)).ConfigureAwait(false);
        if (changed is not null) return changed;
        var gone = false;
        try
        {
            var confirmed = false;
            var deadline = DateTime.UtcNow + Timeout;
            while (!gone && DateTime.UtcNow < deadline)
            {
                await Task.Delay(GameWindows.Poll, ct).ConfigureAwait(false);
                await Game.Run(() =>
                {
                    if (Read(stack.Container, stack.Slot) != stack) gone = !InventoryActionTools.HasPendingOperation();
                    else if (!confirmed && GameWindows.YesNoPrompt() is { } prompt && Answer(prompt, questions, name))
                    {
                        confirmed = true;
                        deadline = DateTime.UtcNow + Timeout;
                    }
                    return true;
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!gone)
                await Game.Run(() =>
                {
                    if (GameWindows.YesNoPrompt() is { } left && questions.Any(q => PromptTemplate.Same(left, q))) GameWindows.AnswerYesNo(false);
                    return true;
                }).ConfigureAwait(false);
        }
        if (gone) return null;
        var said = feedback.Messages;
        throw new ToolException($"The game did not discard {name}{(said.Count > 0 ? $": {string.Join(" ", said)}" : ".")}");
    }

    /// <summary>
    /// In one frame: checks that the slot still holds the stack, and has the game ask about it. Returns why it was left alone, or the
    /// questions the game may ask about this stack. Framework thread.
    /// </summary>
    private static unsafe (string? Changed, List<string> Questions) Start(Stack stack)
    {
        InventoryActionTools.EnsureNotBusy();
        if (GameWindows.YesNoPrompt() is { } open)
            throw new ToolException($"The game is already asking \"{open.ReplaceLineEndings(" ")}\". Answer that first, then discard.");
        var now = Read(stack.Container, stack.Slot);
        if (now != stack) return (WholeStacks.Changed(stack.Content, now?.Content) ?? "its materia or glamour changed", []);
        var slot = InventoryManager.Instance()->GetInventorySlot(stack.Container, stack.Slot);
        var questions = new List<string>();
        // The item's id as it is and with the game's offset for HQ and collectables, which adds their symbol to the name.
        foreach (var id in new[] { slot->GetItemId(), slot->ItemId }.Distinct())
        {
            questions.Add(Text(Question, id, stack.Content.Quantity));
            if (slot->IsCollectable()) questions.Add(Text(CollectableQuestion, id, slot->GetCollectability()));
        }
        AgentInventoryContext.Instance()->DiscardItem(slot, stack.Container, stack.Slot, 0);
        return (null, questions);
    }

    /// <summary>The question's text as the game builds it in the client's language. Framework thread.</summary>
    private static unsafe string Text(uint row, uint itemId, int number) =>
        Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)RaptureTextModule.Instance()->FormatAddonText2IntInt(row, (int)itemId, number).Value).TextValue;

    /// <summary>
    /// Answers the open Yes/No: true when Yes was pressed, false when its box was ticked first (Yes follows on a later call, once the
    /// window enabled it). A question that isn't about this stack, or one with a box XIV MCP doesn't know, is answered No and throws.
    /// Framework thread.
    /// </summary>
    private static unsafe bool Answer(string prompt, IReadOnlyList<string> questions, string name)
    {
        if (!questions.Any(q => PromptTemplate.Same(prompt, q))) throw No($"The game asked \"{prompt.ReplaceLineEndings(" ")}\" instead of the question about {name}");
        var yesno = (AddonSelectYesno*)GameWindows.Addon("SelectYesno");
        if (yesno->YesButton != null && yesno->YesButton->IsEnabled)
        {
            Svc.Log.Information($"[MCP] Discard: answered Yes to \"{prompt.ReplaceLineEndings(" ")}\".");
            GameWindows.AnswerYesNo(true);
            return true;
        }
        var box = yesno->ConfirmCheckBox;
        if (!GameWindows.Shown(box) || box->IsChecked) return false;
        var label = GameWindows.Label(&box->AtkComponentButton.AtkComponentBase);
        if (label is null || !GameWindows.Texts(Boxes).Contains(label)) throw No($"The question about {name} has a box XIV MCP doesn't know (\"{label}\")");
        if (!GameWindows.Tick(&yesno->AtkUnitBase, box)) throw No($"The box \"{label}\" for {name} could not be ticked");
        return false;

        static ToolException No(string why)
        {
            GameWindows.AnswerYesNo(false);
            return new ToolException($"{why}, so it was answered No and nothing more was discarded.");
        }
    }

    /// <summary>The stack in the slot, or null when it is empty or can't be read. Framework thread.</summary>
    private static unsafe Stack? Read(InventoryType container, int index)
    {
        var c = InventoryManager.Instance()->GetInventoryContainer(container);
        var slot = c == null ? null : c->GetInventorySlot(index);
        return slot == null || slot->ItemId == 0 || slot->Quantity <= 0
            ? null
            : new Stack(container, index, new SlotContent(slot->ItemId, slot->IsHighQuality(), slot->Quantity), slot->GetMateriaCount(), slot->GlamourId);
    }
}

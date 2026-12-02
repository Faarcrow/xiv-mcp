using System;
using System.Collections.Generic;

namespace XivMcp.CustomDeliveries;

public enum HandOverAction { Wait, PressHandOver, FillRequest, PickRequest, AdvanceTalk, PickMenuEntry, TalkToClient, Failed }

/// <summary>
/// What the rank-up hand-in sees in one frame. <paramref name="Question"/>: a Yes/No question is open. <paramref name="TradeOpen"/>: the
/// hand-over (NpcTrade) is active; <paramref name="RequestWindowReady"/>: its window is shown; <paramref name="HandOverEnabled"/>: its
/// Hand Over button can be pressed; <paramref name="ChoosingItem"/>: a slot is being filled (its item list is open, or the item is on
/// its way); <paramref name="RequestIndex"/>: the slot that asks for the item, -1 when none does. <paramref name="SupplyOpen"/>: the
/// client's delivery window is active for this client; <paramref name="SupplyWindowReady"/>: it is shown. <paramref name="Menu"/>: the
/// entries of an open menu, null when none is. <paramref name="Occupied"/>: the game holds the character (a conversation, a scene).
/// <paramref name="ClientDistance"/>: yalms to the client, null when it is not loaded.
/// </summary>
public sealed record HandOverLook(bool Question, bool TradeOpen, bool RequestWindowReady, bool HandOverEnabled, bool ChoosingItem, int RequestIndex,
                                  bool Talk, bool SupplyOpen, bool SupplyWindowReady, IReadOnlyList<string>? Menu, bool Occupied, float? ClientDistance);

/// <summary>One action of the hand-in; <paramref name="Index"/> is the slot or menu entry, <paramref name="Problem"/> why it failed.</summary>
public sealed record HandOverStep(HandOverAction Action, int Index = -1, string? Problem = null);

/// <summary>
/// The delivery that ranks a client up, handed in for player_ranks_up the way a player does it: talk to the client, pick "Make a
/// delivery" in its menu, pick the request in its delivery window, put the item in and press Hand Over. Everything after Hand Over is
/// the client's story, which is the player's. One decision per look; a window acted on gets <see cref="Settle"/> to answer before it is
/// acted on again, and each window at most <see cref="MaxTries"/> tries.
/// </summary>
/// <param name="client">The client's name, for the reasons.</param>
/// <param name="deliveryEntry">The client's menu entry that opens the delivery window, its text up to the remaining count ("Make a delivery").</param>
public sealed class HandOverPlanner(string client, string deliveryEntry)
{
    public const int MaxTries = 3;

    /// <summary>How long a window that was acted on gets to answer before it is acted on again.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// How far from the client a talk is tried. MappingTheRealm and Satisfier stop where the game's own interaction check says the
    /// client is in reach, which counts both sizes (6.5 yalms seen); farther than this the character is not at the client.
    /// </summary>
    public const float Reach = 8f;

    private enum Window { Client, Menu, Supply, Request }

    private int talks, menus, delivers, fills;
    private Window? acted;
    private DateTime actedAt;

    public HandOverStep Next(HandOverLook l, DateTime now)
    {
        // A question before the hand-over (the game asks e.g. when the scrips would cap) is the player's to answer.
        if (l.Question) return Fail("the game asked a question");

        if (l.TradeOpen)
        {
            if (!l.RequestWindowReady) return Wait;
            if (l.HandOverEnabled) return new(HandOverAction.PressHandOver);
            if (l.ChoosingItem || Answering(Window.Request, now)) return Wait;
            if (l.RequestIndex < 0) return Fail("the hand-over window does not ask for the item");
            if (++fills > MaxTries) return Fail("the item did not go into the hand-over window");
            Acted(Window.Request, now);
            return new(HandOverAction.FillRequest, l.RequestIndex);
        }

        // The client's lines before the delivery window (the story only starts after Hand Over).
        if (l.Talk) return new(HandOverAction.AdvanceTalk);

        if (l.SupplyOpen)
        {
            if (!l.SupplyWindowReady || l.Menu is not null || Answering(Window.Supply, now)) return Wait;
            if (++delivers > MaxTries) return Fail("the delivery window did not open the hand-over");
            Acted(Window.Supply, now);
            return new(HandOverAction.PickRequest);
        }

        if (l.Menu is { } entries)
        {
            if (Answering(Window.Menu, now)) return Wait;
            var entry = MenuEntry(entries, deliveryEntry);
            if (entry < 0) return Fail($"{client}'s menu has no \"{deliveryEntry}\" entry");
            if (++menus > MaxTries) return Fail($"\"{deliveryEntry}\" in {client}'s menu did not open the delivery window");
            Acted(Window.Menu, now);
            return new(HandOverAction.PickMenuEntry, entry);
        }

        if (l.Occupied || Answering(Window.Client, now)) return Wait;
        if (l.ClientDistance is not { } distance) return Fail($"{client} is not nearby");
        if (distance > Reach) return Fail($"the character is not next to {client}");
        if (++talks > MaxTries) return Fail($"talking to {client} did not open the delivery window");
        Acted(Window.Client, now);
        return new(HandOverAction.TalkToClient);
    }

    /// <summary>The menu entry that starts with the delivery entry's text (the menu adds the deliveries left), -1 when none does.</summary>
    public static int MenuEntry(IReadOnlyList<string> entries, string deliveryEntry)
    {
        for (var i = 0; i < entries.Count; i++)
            if (entries[i].Trim().StartsWith(deliveryEntry, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// The menu text of the delivery entry from the game's line ("Make a delivery ( remaining)."): up to the count, which Japanese
    /// puts in full-width brackets.
    /// </summary>
    public static string EntryText(string line)
    {
        var cut = line.IndexOfAny(['(', '\uFF08']);
        return (cut > 0 ? line[..cut] : line).Trim().TrimEnd('.', '\u3002');
    }

    /// <summary>
    /// Which of the copies the game offers for the slot to put in: the highest collectability, since a delivery below the top tier
    /// gives less satisfaction (the first of equals, as the game lists them).
    /// </summary>
    public static int BestOption(IReadOnlyList<int> collectabilities)
    {
        var best = -1;
        for (var i = 0; i < collectabilities.Count; i++)
            if (best < 0 || collectabilities[i] > collectabilities[best]) best = i;
        return best;
    }

    private static HandOverStep Wait { get; } = new(HandOverAction.Wait);

    private static HandOverStep Fail(string problem) => new(HandOverAction.Failed, Problem: problem);

    /// <summary>The window was just acted on and may still be answering: acting again could do it twice.</summary>
    private bool Answering(Window window, DateTime now) => acted == window && now - actedAt < Settle;

    private void Acted(Window window, DateTime now)
    {
        acted = window;
        actedAt = now;
    }
}

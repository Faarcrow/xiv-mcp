using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Fashion;

/// <summary>A glamour plate slot's content: the item whose look it puts on (0 = none) and its two dyes.</summary>
public readonly record struct PlateEntry(uint ItemId, byte Stain0, byte Stain1)
{
    /// <summary>The same entry with the item id as the item sheet has it (no HQ or collectable offset).</summary>
    public PlateEntry Plain => this with { ItemId = ItemId % 1_000_000 % 500_000 };
}

/// <summary>Why the player is asked before a plate is written: nothing to ask, the plate asked for is in use, or every plate is.</summary>
public enum PlateAsk { No, NamedInUse, AllInUse }

/// <summary>A stack of dyes in the bags, by its place in the order they are searched.</summary>
public readonly record struct DyeStack(uint ItemId, int Quantity);

/// <summary>Glamour plates: their slots, which plate XIV MCP writes to, and the dyes a plate uses up.</summary>
public static class GlamourPlates
{
    public const int Count = 20;

    /// <summary>The gear slot (numbered like <see cref="GearSlots"/>) of each of a plate's 12 slots, in the game's order: no waist, no soul crystal.</summary>
    public static readonly int[] Slots =
    [
        GearSlots.MainHand, GearSlots.OffHand, GearSlots.Head, GearSlots.Body, GearSlots.Hands, GearSlots.Legs, GearSlots.Feet,
        GearSlots.Ears, GearSlots.Neck, GearSlots.Wrists, GearSlots.RingRight, GearSlots.RingLeft,
    ];

    /// <summary>The plate slot (0-11) of a gear slot; -1 for the waist and the soul crystal.</summary>
    public static int SlotOf(int gearSlot) => Array.IndexOf(Slots, gearSlot);

    /// <summary>A plate slot by name: a gear slot as <see cref="GearSlots.FromName"/> knows it, or right_ring / left_ring.</summary>
    public static int SlotNamed(string name)
    {
        var gearSlot = name.Trim().ToLowerInvariant().Replace(' ', '_') switch
        {
            "right_ring" or "rightring" => GearSlots.RingRight,
            "left_ring" or "leftring" => GearSlots.RingLeft,
            "off_hand" => GearSlots.OffHand,
            "main_hand" => GearSlots.MainHand,
            var other => GearSlots.FromName(other),
        };
        return SlotOf(gearSlot) is >= 0 and var slot ? slot : throw new ArgumentException($"A glamour plate has no '{name}' slot.");
    }

    public static bool IsEmpty(IReadOnlyList<PlateEntry> plate) => plate.All(e => e.ItemId == 0);

    /// <summary>
    /// The plate (1-20) to write, and whether to ask the player first. <paramref name="requested"/>: the plate the caller named, asked
    /// about when it is in use, unless the player chose it in the settings or it still holds what XIV MCP wrote there. Otherwise the
    /// plate the player chose (<paramref name="setting"/>); else the plate XIV MCP last wrote (<paramref name="own"/>), while it still
    /// holds exactly <paramref name="ownLooks"/> (dyes included); else the last empty one, counting down from 20; else plate 20, asked
    /// about. <paramref name="plates"/> are the plates' 12 slots, plate 1 first.
    /// </summary>
    public static (int Plate, PlateAsk Ask) Choose(IReadOnlyList<IReadOnlyList<PlateEntry>> plates, int? requested, int setting, int? own,
                                                   IReadOnlyList<PlateEntry>? ownLooks)
    {
        bool Ours(int plate) => own == plate && ownLooks is not null && plate <= plates.Count && plates[plate - 1].Select(e => e.Plain).SequenceEqual(ownLooks.Select(e => e.Plain));
        bool Free(int plate) => plate > plates.Count || IsEmpty(plates[plate - 1]);
        if (requested is { } named)
            return (named, named == setting || Free(named) || Ours(named) ? PlateAsk.No : PlateAsk.NamedInUse);
        if (setting is >= 1 and <= Count) return (setting, PlateAsk.No);
        if (own is >= 1 and <= Count && Ours(own.Value)) return (own.Value, PlateAsk.No);
        for (var plate = Math.Min(Count, plates.Count); plate >= 1; plate--)
            if (Free(plate)) return (plate, PlateAsk.No);
        return (Count, PlateAsk.AllInUse);
    }

    /// <summary>
    /// The dye colors (stain ids) a plate slot uses up when saved: each channel whose color changes from what the slot has
    /// (<paramref name="have0"/>, <paramref name="have1"/>) to another color. A channel left at 0 keeps its color.
    /// </summary>
    public static IEnumerable<byte> DyesUsed(byte have0, byte have1, byte want0, byte want1)
    {
        if (want0 != 0 && want0 != have0) yield return want0;
        if (want1 != 0 && want1 != have1) yield return want1;
    }

    /// <summary>
    /// The stack in the bags each changed channel takes its dye from, slot by slot in order (channel 1 before 2), each color's dye items
    /// in the game's order (<paramref name="dyeItems"/>), counting what earlier channels took from a stack. <c>Missing</c>: the
    /// (slot index, channel, color) of every channel no stack covers.
    /// </summary>
    public static (Dictionary<(int Look, int Channel), int> Taken, List<(int Look, int Channel, byte Color)> Missing) AllocateDyes(
        IReadOnlyList<(byte Have0, byte Have1, byte Want0, byte Want1)> looks, Func<byte, IReadOnlyList<uint>> dyeItems, IReadOnlyList<DyeStack> stacks)
    {
        var used = new int[stacks.Count];
        var taken = new Dictionary<(int, int), int>();
        var missing = new List<(int, int, byte)>();
        for (var i = 0; i < looks.Count; i++)
            foreach (var (channel, have, want) in new[] { (0, looks[i].Have0, looks[i].Want0), (1, looks[i].Have1, looks[i].Want1) })
            {
                if (want == 0 || want == have) continue;
                var stack = dyeItems(want).Select(item => Enumerable.Range(0, stacks.Count).FirstOrDefault(s => stacks[s].ItemId == item && used[s] < stacks[s].Quantity, -1))
                    .FirstOrDefault(s => s >= 0, -1);
                if (stack < 0) { missing.Add((i, channel, want)); continue; }
                used[stack]++;
                taken[(i, channel)] = stack;
            }
        return (taken, missing);
    }
}

/// <summary>Which copy of an item to put on, when the player carries several: any, one with no glamour, or one showing a given look.</summary>
public static class EquipLook
{
    /// <summary>A copy with no glamour (the base for a glamour plate's look).</summary>
    public const uint None = 0;

    /// <summary>Whether a copy with <paramref name="glamourId"/> (0 = none) shows <paramref name="look"/> (null = any copy will do).</summary>
    public static bool Matches(uint glamourId, uint? look) =>
        look is not { } wanted || (wanted == None ? glamourId == 0 : glamourId % 1_000_000 % 500_000 == wanted);

    /// <summary>Among the copies that match, the one to take first: for <see cref="None"/>, an undyed copy, as a plate's dye goes on it.</summary>
    public static int Rank(uint? look, byte stain0, byte stain1) => look == None && (stain0 != 0 || stain1 != 0) ? 1 : 0;
}

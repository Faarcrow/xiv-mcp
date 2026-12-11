using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Deliveries;

/// <summary>The Personnel Officer's three tabs, numbered as the list window and its agent number them.</summary>
public enum GcTab { Supply = 0, Provisioning = 1, Expert = 2 }

/// <summary>
/// One of today's supply or provisioning missions as the game holds it: the job it is for (ClassJob 8 CRP to 15 CUL on Supply, 16 MIN
/// to 18 FSH on Provisioning), the item and how many, the star, the seals and EXP for a normal-quality item (the star included), and
/// whether it is still open (not delivered today).
/// </summary>
public sealed record Mission(uint JobId, uint ItemId, int Quantity, bool Star, uint Seals, uint Exp, bool Open = true)
{
    public GcTab Tab => JobId >= 16 ? GcTab.Provisioning : GcTab.Supply;
}

/// <summary>A stack in the four bags (InventoryType 0-3), and what keeps it from being handed in: materia melded, or a collectable.</summary>
public sealed record BagStack(uint ItemId, uint Container, int Slot, int Quantity, bool HighQuality, bool Melded, bool Collectable);

/// <summary>One hand-in: a mission with the stack it takes, or an expert delivery entry; the seals it is expected to give.</summary>
public sealed record GcHandIn(GcTab Tab, uint ItemId, int Quantity, uint Container, int Slot, bool HighQuality, long Seals, long Exp,
                              Mission? Mission = null, ExpertEntry? Expert = null);

/// <summary>
/// Something left out of a delivery, and why (JobId 0 for expert delivery). <paramref name="Short"/> (a
/// <see cref="XivMcp.Mcp.LeftOutCodes"/> code) when the delivery fell short on it: ready to hand in and not handed in (split across
/// stacks, past the seal cap, the delivery stopped, not listed by the officer). Null for what isn't ready (none in the bags, a gear set
/// uses it, already delivered).
/// </summary>
public sealed record GcLeftOut(GcTab Tab, uint ItemId, uint JobId, string Why, string? Short = null);

/// <summary>
/// A delivery: what fits under the seal cap, what would pass it (handed in only when the player says so in game), what is left out,
/// the seals after the fitting part, and the seals lost if the rest goes too.
/// </summary>
public sealed record GcPlan(IReadOnlyList<GcHandIn> Fits, IReadOnlyList<GcHandIn> PastCap, IReadOnlyList<GcLeftOut> Left, long SealsAfter, long SealsLost);

/// <summary>
/// Grand Company delivery done by XIV MCP: supply and provisioning missions and expert delivery in one visit. Missions go first (they
/// also give EXP), then expert items, while the seals stay under the cap; whatever would pass it waits for the player's answer.
/// </summary>
public static class GrandCompanyDelivery
{
    /// <summary>Today's eight supply and three provisioning missions, one entry each (FFXIVClientStructs' SupplyProvisioningItem).</summary>
    public const int MissionCount = 11, EntrySize = 0xA8, MissionBlockSize = MissionCount * EntrySize;

    // Per entry, beyond what FFXIVClientStructs names (item 0x00, EXP 0x04, seals 0x08, amount 0x1A): the star at 0x18, "still open"
    // at 0x1B and the job at 0x1C. Read 2026-12-05 with 10 of 11 delivered: 0x1B was set only on the open one (FSH), the one the Timers
    // detail still listed; the star on the four whose seals were twice their level's rate.
    private const int StarAt = 0x18, OpenAt = 0x1B, JobAt = 0x1C;

    /// <summary>The missions in a block of <see cref="MissionCount"/> entries (empty when the game holds none yet).</summary>
    public static List<Mission> ReadMissions(ReadOnlySpan<byte> block)
    {
        var missions = new List<Mission>();
        for (var i = 0; i < MissionCount && (i + 1) * EntrySize <= block.Length; i++)
        {
            var e = block.Slice(i * EntrySize, EntrySize);
            var item = BinaryPrimitives.ReadUInt32LittleEndian(e);
            var job = e[JobAt];
            if (item == 0 || job is < 8 or > 18) continue;
            missions.Add(new Mission(job, item, e[0x1A], e[StarAt] != 0, BinaryPrimitives.ReadUInt32LittleEndian(e[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[4..]), e[OpenAt] != 0));
        }
        return missions;
    }

    /// <summary>When the current mission day began: missions reset daily at 20:00 UTC (the Timers window, 2026-12-05).</summary>
    public static DateTime MissionDayStart(DateTime utcNow)
    {
        var start = utcNow.Date.AddHours(20);
        return utcNow >= start ? start : start.AddDays(-1);
    }

    /// <summary>
    /// The stack a mission takes from the bags, or why none: one stack holding the whole amount, without materia, not a collectable,
    /// of an item no gear set uses. Supply takes a high-quality stack first (it doubles the rewards), Provisioning a normal one; then
    /// the smallest stack that holds enough.
    /// </summary>
    public static (BagStack? Stack, string? Why) StackFor(Mission m, IReadOnlyList<BagStack> bags, IReadOnlySet<uint> gearsetItems)
    {
        var copies = bags.Where(b => b.ItemId == m.ItemId && b.Quantity > 0).ToList();
        if (copies.Count == 0) return (null, "none in your bags");
        if (gearsetItems.Contains(m.ItemId)) return (null, "a gear set uses it");
        var usable = copies.Where(b => !b.Melded && !b.Collectable).ToList();
        var held = usable.Sum(b => b.Quantity);
        if (held == 0) return (null, "the copies in your bags carry materia or are collectables");
        if (held < m.Quantity) return (null, $"you have {held} of {m.Quantity} in your bags");
        var preferHq = m.Tab == GcTab.Supply;
        var stack = usable.Where(b => b.Quantity >= m.Quantity)
            .OrderBy(b => b.HighQuality == preferHq ? 0 : 1).ThenBy(b => b.Quantity).ThenBy(b => b.Container).ThenBy(b => b.Slot)
            .FirstOrDefault();
        if (stack is not null) return (stack, null);
        // Enough, but the hand-in takes one stack: sorting merges stacks of one quality, never NQ with HQ.
        var oneQuality = Math.Max(usable.Where(b => b.HighQuality).Sum(b => b.Quantity), usable.Where(b => !b.HighQuality).Sum(b => b.Quantity));
        return (null, oneQuality >= m.Quantity ? SplitAcrossStacks : "split between NQ and HQ");
    }

    public const string SplitAcrossStacks = "split across stacks";

    /// <summary>A high-quality item doubles a supply mission's seals and EXP.</summary>
    public static long Doubled(GcTab tab, bool highQuality, long amount) => tab == GcTab.Supply && highQuality ? amount * 2 : amount;

    /// <summary>
    /// What to hand in, in that order: the missions (by job) whose item the bags hold, then the expert entries XIV MCP hands in
    /// (<see cref="ExpertDelivery.WhyLeft"/>), each fitting while the seals stay at or below <paramref name="maxSeals"/>; the rest of
    /// them is past the cap; the others are left out with why.
    /// </summary>
    public static GcPlan Plan(IReadOnlyList<Mission> missions, IReadOnlyList<BagStack> bags, IReadOnlyList<ExpertEntry> expert,
                              IReadOnlySet<uint> gearsetItems, long seals, long maxSeals)
    {
        var candidates = new List<GcHandIn>();
        var left = new List<GcLeftOut>();
        foreach (var m in missions.OrderBy(m => m.JobId))
        {
            var (stack, why) = StackFor(m, bags, gearsetItems);
            // Enough in the bags, only in several stacks: ready, and not handed in.
            if (stack is null) { left.Add(new GcLeftOut(m.Tab, m.ItemId, m.JobId, why!, why == SplitAcrossStacks ? XivMcp.Mcp.LeftOutCodes.Failed : null)); continue; }
            candidates.Add(new GcHandIn(m.Tab, m.ItemId, m.Quantity, stack.Container, stack.Slot, stack.HighQuality,
                Doubled(m.Tab, stack.HighQuality, m.Seals), Doubled(m.Tab, stack.HighQuality, m.Exp), Mission: m));
        }
        foreach (var e in expert)
        {
            if (ExpertDelivery.WhyLeft(e, gearsetItems) is { } why) { left.Add(new GcLeftOut(GcTab.Expert, e.ItemId, 0, why)); continue; }
            candidates.Add(new GcHandIn(GcTab.Expert, e.ItemId, 1, e.Container, e.Slot, false, e.Seals, 0, Expert: e));
        }

        var fits = new List<GcHandIn>();
        var pastCap = new List<GcHandIn>();
        foreach (var c in candidates)
        {
            if (seals + c.Seals > maxSeals) { pastCap.Add(c); continue; }
            fits.Add(c);
            seals += c.Seals;
        }
        var lost = Math.Max(0, seals + pastCap.Sum(c => c.Seals) - maxSeals);
        return new GcPlan(fits, pastCap, left, seals, lost);
    }

    /// <summary>
    /// The missions a mission tab's rows show (item and amount per row, in the window's order), or null unless every row is exactly
    /// one of <paramref name="tabMissions"/>, so a row index always means the mission XIV MCP checked.
    /// </summary>
    public static List<Mission>? Listed(IReadOnlyList<Mission> tabMissions, IReadOnlyList<(uint ItemId, int Quantity)> rows)
    {
        var listed = new List<Mission>();
        foreach (var row in rows)
        {
            var matches = tabMissions.Where(m => m.ItemId == row.ItemId && m.Quantity == row.Quantity).ToList();
            if (matches.Count != 1 || listed.Contains(matches[0])) return null;
            listed.Add(matches[0]);
        }
        return listed;
    }

    /// <summary>The row of a mission tab that shows <paramref name="m"/>, or -1.</summary>
    public static int RowOf(IReadOnlyList<(uint ItemId, int Quantity)> rows, Mission m)
    {
        var at = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].ItemId != m.ItemId || rows[i].Quantity != m.Quantity) continue;
            if (at >= 0) return -1;
            at = i;
        }
        return at;
    }
}

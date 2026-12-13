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
                              Mission? Mission = null, ExpertEntry? Expert = null)
{
    /// <summary>Seals a Challenge Log entry this mission completes adds on top (Give 'Em What They Want), when it is handed in at its place.</summary>
    public long Bonus { get; init; }
}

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
/// The seals today's open missions would bring (S79): now, after the ones ready in the bags (as they are, an HQ copy doubling Supply),
/// and after all of them NQ or HQ. Not capped, so what would pass the cap shows.
/// </summary>
public sealed record SealProjection(long Now, long Max, long AfterReady, long AfterAllNq, long AfterAllHq)
{
    public long PastCapReady => Math.Max(0, AfterReady - Max);

    public long PastCapAllNq => Math.Max(0, AfterAllNq - Max);

    public long PastCapAllHq => Math.Max(0, AfterAllHq - Max);
}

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
    /// The seals the open missions would bring; per mission, whether the stack ready in the bags is HQ (null: none ready).
    /// <paramref name="bonuses"/>: the Challenge Log's seals that land after that many more missions (S84).
    /// </summary>
    public static SealProjection Project(IReadOnlyList<(Mission Mission, bool? ReadyHq)> open, long now, long max,
                                         IReadOnlyList<(int After, long Amount)>? bonuses = null)
    {
        var ready = open.Where(o => o.ReadyHq is not null).ToList();
        long Bonus(int missions) => bonuses?.Where(b => b.After <= missions).Sum(b => b.Amount) ?? 0;
        return new(now, max,
            now + ready.Sum(o => Doubled(o.Mission.Tab, o.ReadyHq!.Value, o.Mission.Seals)) + Bonus(ready.Count),
            now + open.Sum(o => (long)o.Mission.Seals) + Bonus(open.Count),
            now + open.Sum(o => Doubled(o.Mission.Tab, true, o.Mission.Seals)) + Bonus(open.Count));
    }

    /// <summary>
    /// What to hand in, in that order: the missions (by job) whose item the bags hold, then the expert entries XIV MCP hands in
    /// (<see cref="ExpertDelivery.WhyLeft"/>), each fitting while the seals stay at or below <paramref name="maxSeals"/>; the rest of
    /// them is past the cap; the others are left out with why. <paramref name="bonuses"/>: the Challenge Log's seals that land with the
    /// n-th mission handed in (S84; expert deliveries don't count): a mission whose seals and bonus together would pass the cap is past
    /// it (the game would drop what passes it, as on 2026-12-11: 89,360 + 1,000 became 90,000).
    /// </summary>
    public static GcPlan Plan(IReadOnlyList<Mission> missions, IReadOnlyList<BagStack> bags, IReadOnlyList<ExpertEntry> expert,
                              IReadOnlySet<uint> gearsetItems, long seals, long maxSeals, IReadOnlyList<(int After, long Amount)>? bonuses = null)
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
        // Missions handed in so far: a Challenge Log bonus lands with the one that reaches its count.
        var handed = 0;
        long BonusAt(int n) => bonuses?.Where(b => b.After == n).Sum(b => b.Amount) ?? 0;
        foreach (var c in candidates)
        {
            var bonus = c.Mission is not null ? BonusAt(handed + 1) : 0;
            if (seals + c.Seals + bonus > maxSeals) { pastCap.Add(c); continue; }
            fits.Add(c with { Bonus = bonus });
            seals += c.Seals + bonus;
            if (c.Mission is not null) handed++;
        }
        // Handed in anyway, the items past the cap go after the fitting ones: their bonuses land in that order.
        var after = new List<GcHandIn>();
        foreach (var c in pastCap)
        {
            var bonus = c.Mission is not null ? BonusAt(++handed) : 0;
            after.Add(c with { Bonus = bonus });
        }
        pastCap = after;
        var lost = Math.Max(0, seals + pastCap.Sum(c => c.Seals + c.Bonus) - maxSeals);
        return new GcPlan(fits, pastCap, left, seals, lost);
    }

    /// <summary>
    /// The visit after buying with the seals past the cap (S79): the hand-ins the first window approved, found again in the new plan by
    /// tab, item and amount; those that fit now, those still past the cap, and those not found. Whatever else the new plan holds wasn't
    /// approved and stays out (an item just bought that the officer would take, say).
    /// </summary>
    public static (List<GcHandIn> Fits, List<GcHandIn> PastCap, List<GcHandIn> Missing) Again(IReadOnlyList<GcHandIn> approved, GcPlan plan)
    {
        var wanted = approved.ToList();
        List<GcHandIn> Take(IEnumerable<GcHandIn> from)
        {
            var found = new List<GcHandIn>();
            foreach (var h in from)
            {
                var i = wanted.FindIndex(w => w.Tab == h.Tab && w.ItemId == h.ItemId && w.Quantity == h.Quantity);
                if (i < 0) continue;
                wanted.RemoveAt(i);
                found.Add(h);
            }
            return found;
        }
        var fits = Take(plan.Fits);
        var pastCap = Take(plan.PastCap);
        return (fits, pastCap, wanted);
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

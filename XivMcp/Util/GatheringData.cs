using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Crafting;

namespace XivMcp.Util;

/// <summary>
/// The game's gathering points and fish by item, read once from the sheets (off the game thread at start, see <see cref="Warm"/>):
/// the one place that answers who gathers an item, at what level, in which zones, and whether only timed nodes have it.
/// </summary>
internal static class GatheringData
{
    /// <summary>A gathering point base (the item list a kind of node gives) that has the item.</summary>
    /// <param name="Job">The ClassJob row that gathers it (Miner, Botanist; Fisher for spearfishing).</param>
    /// <param name="PointLevel">The point's gathering level.</param>
    /// <param name="ItemLevel">The item's own gathering level, when the sheet gives one.</param>
    /// <param name="Zones">The territories its nodes stand in; empty when no node of it is placed.</param>
    /// <param name="AnyTime">A placed node of it is up at any time (not only in a time window).</param>
    public sealed record Point(uint Base, uint Job, int PointLevel, int? ItemLevel, IReadOnlySet<uint> Zones, bool AnyTime);

    private sealed record Data(Dictionary<uint, List<Point>> Points, Dictionary<uint, int> LineFish, HashSet<uint> Spearfish);

    private static readonly Lazy<Data> Index = new(Build, System.Threading.LazyThreadSafetyMode.PublicationOnly); // a failed read is tried again

    /// <summary>Reads the sheets in the background (at plugin start, and awaited before a call that asks on the game thread).</summary>
    public static Task Warm() => Task.Run(() => Index.Value);

    /// <summary>The point bases that have the item, in the sheet's order.</summary>
    public static IReadOnlyList<Point> Points(uint itemId) => Index.Value.Points.GetValueOrDefault(itemId) ?? [];

    /// <summary>Who gathers the item most easily: the job and lowest level of a point that has it (the item's own level where it has one).</summary>
    public static (uint Job, int Level)? Easiest(uint itemId) =>
        Points(itemId).Select(p => (p.Job, Level: p.ItemLevel ?? p.PointLevel)).OrderBy(p => p.Level).Select(p => ((uint, int)?)p).FirstOrDefault();

    /// <summary>The territories the item's gathering nodes stand in.</summary>
    public static IReadOnlySet<uint> Zones(uint itemId) => Points(itemId).SelectMany(p => p.Zones).ToHashSet();

    /// <summary>
    /// The item only grows on timed nodes (unspoiled, legendary, ephemeral: each placed node's GatheringPointTransient has a pop time
    /// table or an ephemeral window).
    /// </summary>
    public static bool TimedOnly(uint itemId) => Points(itemId).Where(p => p.Zones.Count > 0).ToList() is { Count: > 0 } placed && placed.All(p => !p.AnyTime);

    /// <summary>A fish of the fishing log (line fishing), with its level: the first FishParameter row that has it.</summary>
    public static int? LineFishLevel(uint itemId) => Index.Value.LineFish.TryGetValue(itemId, out var level) ? level : null;

    public static bool IsLineFish(uint itemId) => Index.Value.LineFish.ContainsKey(itemId);

    /// <summary>A fish caught with a line or a spear.</summary>
    public static bool IsFish(uint itemId) => IsLineFish(itemId) || Index.Value.Spearfish.Contains(itemId);

    private static Data Build()
    {
        var started = DateTime.UtcNow;
        var transient = Svc.Data.GetExcelSheet<GatheringPointTransient>();
        var zones = new Dictionary<uint, HashSet<uint>>();
        var anyTime = new Dictionary<uint, bool>();
        foreach (var point in Svc.Data.GetExcelSheet<GatheringPoint>())
        {
            if (point.TerritoryType.RowId == 0 || point.GatheringPointBase.RowId == 0) continue;
            var id = point.GatheringPointBase.RowId;
            if (!zones.TryGetValue(id, out var z)) zones[id] = z = [];
            z.Add(point.TerritoryType.RowId);
            var timed = transient.GetRowOrDefault(point.RowId) is { } t && (t.GatheringRarePopTimeTable.RowId != 0 || t.EphemeralStartTime != 65535);
            anyTime[id] = anyTime.GetValueOrDefault(id) || !timed;
        }

        var gatheringItems = Svc.Data.GetExcelSheet<GatheringItem>();
        var points = new Dictionary<uint, List<Point>>();
        foreach (var b in Svc.Data.GetExcelSheet<GatheringPointBase>())
        {
            var job = GatheringJobs.Of(b.GatheringType.RowId);
            if (job == 0) continue;
            var placed = zones.GetValueOrDefault(b.RowId) ?? (IReadOnlySet<uint>)new HashSet<uint>();
            foreach (var gi in b.Item)
            {
                if (gi.RowId == 0 || gatheringItems.GetRowOrDefault(gi.RowId) is not { } row || row.Item.RowId == 0) continue;
                if (!points.TryGetValue(row.Item.RowId, out var list)) points[row.Item.RowId] = list = [];
                list.Add(new Point(b.RowId, job, b.GatheringLevel, row.GatheringItemLevel.ValueNullable?.GatheringItemLevel, placed, anyTime.GetValueOrDefault(b.RowId)));
            }
        }

        var lineFish = new Dictionary<uint, int>();
        foreach (var fish in Svc.Data.GetExcelSheet<FishParameter>())
            if (fish.Item.RowId != 0) lineFish.TryAdd(fish.Item.RowId, fish.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? 0);
        var spearfish = Svc.Data.GetExcelSheet<SpearfishingItem>().Select(s => s.Item.RowId).Where(i => i != 0).ToHashSet();
        Svc.Log.Debug($"[MCP] Gathering data read in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms.");
        return new Data(points, lineFish, spearfish);
    }
}

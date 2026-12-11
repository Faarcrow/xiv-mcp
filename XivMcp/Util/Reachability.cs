using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;

namespace XivMcp.Util;

/// <summary>
/// Whether the gathering and fishing plugins can take the character to a zone: they teleport there (Gather &amp; Chill tried to
/// teleport to Garlemald without its aetheryte and only spammed "not attuned", 2026-12-08; WahTools refuses "no attuned aetheryte in
/// (zone)"), so the zone must be the one the character is in or have an attuned aetheryte. Framework thread.
/// </summary>
internal static class Reachability
{
    /// <summary>Why the zone can't be reached by teleport ("no attuned aetheryte in Garlemald"), or null when it can.</summary>
    public static string? Why(uint territoryId)
    {
        if (territoryId == 0 || Svc.ClientState.TerritoryType == territoryId) return null;
        // The teleport list holds only attuned aetherytes (and the player's houses).
        if (Svc.Aetherytes.Any(a => a.TerritoryId == territoryId)) return null;
        return $"no attuned aetheryte in {Tools.NavigationTools.TerritoryName(territoryId)}";
    }

    /// <summary>The zones (territories) where an item grows on a mining or harvesting node, from the game data. Any thread.</summary>
    public static IReadOnlySet<uint> GatheringZones(uint itemId) => GatherZones.Value.GetValueOrDefault(itemId) ?? (IReadOnlySet<uint>)new HashSet<uint>();

    private static readonly Lazy<Dictionary<uint, HashSet<uint>>> GatherZones = new(() =>
    {
        var gatheringItems = Svc.Data.GetExcelSheet<GatheringItem>();
        var basesByItem = new Dictionary<uint, List<uint>>();
        foreach (var b in Svc.Data.GetExcelSheet<GatheringPointBase>())
            foreach (var gi in b.Item)
                if (gi.RowId != 0 && gatheringItems.GetRowOrDefault(gi.RowId) is { } row && row.Item.RowId != 0)
                {
                    if (!basesByItem.TryGetValue(row.Item.RowId, out var list)) basesByItem[row.Item.RowId] = list = [];
                    list.Add(b.RowId);
                }
        var zonesByBase = new Dictionary<uint, HashSet<uint>>();
        foreach (var p in Svc.Data.GetExcelSheet<GatheringPoint>())
        {
            if (p.TerritoryType.RowId == 0 || p.GatheringPointBase.RowId == 0) continue;
            if (!zonesByBase.TryGetValue(p.GatheringPointBase.RowId, out var zones)) zonesByBase[p.GatheringPointBase.RowId] = zones = [];
            zones.Add(p.TerritoryType.RowId);
        }
        return basesByItem.ToDictionary(kv => kv.Key, kv => kv.Value.SelectMany(b => zonesByBase.GetValueOrDefault(b) ?? []).ToHashSet());
    });
}

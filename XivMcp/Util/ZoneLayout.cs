using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace XivMcp.Util;

/// <summary>
/// The event objects a zone's layout files place (summoning bells, market boards, ...), read the first time a zone is needed and kept
/// per territory. They stand in planevent, planlive or planmap (a sweep of every zone on 2026-12-03 found summoning bells in all three).
/// Static data, so any thread.
/// </summary>
internal static class ZoneLayout
{
    private static readonly string[] Files = ["planevent.lgb", "planlive.lgb", "planmap.lgb"];
    private static readonly ConcurrentDictionary<uint, IReadOnlyList<(uint BaseId, Vector3 Position)>> Placed = new();

    /// <summary>Whether the zone places any of these event objects.</summary>
    public static bool Places(uint territory, IReadOnlyCollection<uint> ids) => Placed.GetOrAdd(territory, Read).Any(o => ids.Contains(o.BaseId));

    /// <summary>The event objects the zone places that <paramref name="wanted"/> picks, with where they stand.</summary>
    public static List<(uint BaseId, Vector3 Position)> EventObjects(uint territory, Func<uint, bool> wanted) =>
        Placed.GetOrAdd(territory, Read).Where(o => wanted(o.BaseId)).ToList();

    private static IReadOnlyList<(uint, Vector3)> Read(uint territory)
    {
        var found = new List<(uint, Vector3)>();
        try
        {
            if (Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory) is not { } row) return found;
            var bg = row.Bg.ExtractText();
            var slash = bg.LastIndexOf('/');
            if (slash < 0) return found;
            foreach (var file in Files)
            {
                if (Svc.Data.GetFile<LgbFile>($"bg/{bg[..(slash + 1)]}{file}") is not { } lgb) continue;
                foreach (var layer in lgb.Layers)
                    foreach (var o in layer.InstanceObjects)
                        if (o.AssetType == LayerEntryType.EventObject && o.Object is LayerCommon.EventInstanceObject e)
                            found.Add((e.ParentData.BaseId, new Vector3(o.Transform.Translation.X, o.Transform.Translation.Y, o.Transform.Translation.Z)));
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Reading the layout of territory {territory} failed: {ex.Message}");
        }
        return found;
    }
}

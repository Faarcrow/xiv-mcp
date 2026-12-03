using System.Collections.Generic;
using System.Numerics;
using Lumina.Excel.Sheets;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>Where a fishing spot is, for navigate_to place: the ground near it. Getting to the water and fishing are WahTools' (fish_until).</summary>
internal static partial class NavigationTools
{
    /// <summary>How close to a fishing spot's centre (a map position, often out on the water) the trip ends, in yalms.</summary>
    private const float SpotReach = 30f;

    /// <summary>A fishing spot's zone, its centre in the world and its name.</summary>
    internal sealed record FishingPlace(uint Spot, string Name, uint Territory, Vector3 Centre);

    /// <summary>
    /// Where a fishing spot is. The map coordinates come from Teamcraft's fishing data when it is loaded; otherwise from the
    /// FishingSpot sheet, whose X and Z are map marker positions (0–2048 on the map) like MapMarker's.
    /// </summary>
    internal static FishingPlace? FindFishingSpot(uint spot)
    {
        if (Svc.Data.GetExcelSheet<FishingSpot>().GetRowOrDefault(spot) is not { } row || row.TerritoryType.RowId == 0) return null;
        if (row.TerritoryType.ValueNullable?.Map.ValueNullable is not { } map) return null;
        var scale = map.SizeFactor / 100f;
        var centre = FishingSources.Cached?.Spots.GetValueOrDefault(spot) is { MapX: > 0 } info
            ? MapToWorld(map, info.MapX, info.MapY)
            : new Vector3((row.X - 1024) / scale - map.OffsetX, 0, (row.Z - 1024) / scale - map.OffsetY);
        return new FishingPlace(spot, FishingTools.SpotName(spot), row.TerritoryType.RowId, centre);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;
using static XivMcp.Util.Navigation;

namespace XivMcp.Tools;

/// <summary>Where NPCs and places are: NPC spots, map coordinates, map markers and zone names.</summary>
internal static partial class NavigationTools
{
    /// <summary>
    /// A place where an NPC stands. <paramref name="SameSpot"/>: other NPCs of its name placed on the same spot, of which the game
    /// shows one per story stage (Ehll Tou in the Firmament stands there three times, and only one can be talked to).
    /// </summary>
    internal sealed record NpcSpot(uint NpcId, string Name, uint Territory, uint Map, Vector3 Position, bool ExactHeight, IReadOnlyList<uint>? SameSpot = null)
    {
        /// <summary>The NPC and its copies on the same spot.</summary>
        public IReadOnlyList<uint> Ids => SameSpot is { Count: > 0 } copies ? [NpcId, .. copies] : [NpcId];
    }

    /// <summary>An NPC spot from a zone and map coordinates (as Item Vendor Location reports them, on the zone's default map). Framework thread.</summary>
    internal static NpcSpot? FindNpc(uint npcId, uint territory, float mapX, float mapY)
    {
        if (territory == 0 || Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Map.ValueNullable is not { } map) return null;
        return new NpcSpot(npcId, ItemSourceTools.NpcName(npcId), territory, map.RowId, MapToWorld(map, mapX, mapY), false);
    }

    /// <summary>Map coordinates (as shown on the in-game map) → world X/Z. Y is unknown (0).</summary>
    internal static Vector3 MapToWorld(Map map, double x, double y)
    {
        var scale = map.SizeFactor / 100.0;
        double World(double c, short offset) => ((c - 1) * scale * 2048 / 41 - 1024) / scale - offset;
        return new Vector3((float)World(x, map.OffsetX), 0, (float)World(y, map.OffsetY));
    }

    /// <summary>World X/Z → map coordinates.</summary>
    internal static (double X, double Y) WorldToMap(Map map, Vector3 p)
    {
        var scale = map.SizeFactor / 100.0;
        double Coord(float w, short offset) => Math.Round(41 / scale * (((w + offset) * scale + 1024) / 2048) + 1, 1);
        return (Coord(p.X, map.OffsetX), Coord(p.Z, map.OffsetY));
    }

    /// <summary>Where a map shows markers with this icon (world X/Z; Y unknown, 0). Framework thread.</summary>
    internal static List<Vector3> MarkerPositions(uint mapId, uint icon)
    {
        if (Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(mapId) is not { } map) return [];
        if (Svc.Data.GetSubrowExcelSheet<MapMarker>().GetRowOrDefault(map.MapMarkerRange) is not { } markers) return [];
        var scale = map.SizeFactor / 100f;
        return markers.Where(m => m.Icon == icon)
            .Select(m => new Vector3((m.X - 1024) / scale - map.OffsetX, 0, (m.Y - 1024) / scale - map.OffsetY)).ToList();
    }

    internal static string TerritoryName(uint territory) =>
        Excel.Name(Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName ?? default) ?? $"territory {territory}";

    /// <summary>Waits until vnavmesh has the zone's mesh, for the farm's and the fishing spot's own short walks.</summary>
    private static async Task WaitForMesh(CancellationToken ct)
    {
        var waited = DateTime.UtcNow;
        while (!await Game.Run(() => NavReady).ConfigureAwait(false))
        {
            if (DateTime.UtcNow - waited > TimeSpan.FromSeconds(90)) throw new ToolException("vnavmesh did not finish building the navmesh for this zone.");
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    private static TResult? Ipc<T1, T2, T3, TResult>(string name, T1 a, T2 b, T3 c)
    {
        try { return Svc.PluginInterface.GetIpcSubscriber<T1, T2, T3, TResult>(name).InvokeFunc(a, b, c); }
        catch (Exception ex) { Svc.Log.Debug($"IPC {name} failed: {ex.Message}"); return default; }
    }
}

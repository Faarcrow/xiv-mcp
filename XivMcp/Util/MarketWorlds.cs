using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>A world a market board trip can go to.</summary>
internal sealed record MarketWorld(uint Id, string Name, uint DataCenterId, string DataCenter);

/// <summary>
/// The worlds the market board tools reach: every public world of the home world's region, which World Visit reaches since patch 7.58
/// (another data center of the region included). Framework thread.
/// </summary>
internal static class MarketWorlds
{
    public static MarketWorld Of(World w) => new(w.RowId, w.Name.ExtractText(), Worlds.DataCenterId(w), Worlds.DataCenterName(w));

    public static MarketWorld Home() =>
        Of(Svc.PlayerState.HomeWorld.ValueNullable ?? throw new ToolException("Home world unknown; log in first."));

    public static MarketWorld Current() =>
        Of(Svc.Data.GetExcelSheet<World>().GetRowOrDefault(Svc.PlayerState.CurrentWorld.RowId) ?? throw new ToolException("Current world unknown; log in first."));

    /// <summary>Every public world of the home world's region, home data center first.</summary>
    public static List<MarketWorld> Region()
    {
        var home = Svc.PlayerState.HomeWorld.ValueNullable ?? throw new ToolException("Home world unknown; log in first.");
        var region = Worlds.RegionId(home);
        var homeDc = Worlds.DataCenterId(home);
        return Svc.Data.GetExcelSheet<World>()
            .Where(w => w.IsPublic && !w.Name.IsEmpty && region != 0 && Worlds.RegionId(w) == region)
            .Select(Of)
            .OrderBy(w => w.DataCenterId != homeDc).ThenBy(w => w.DataCenter).ThenBy(w => w.Name)
            .ToList();
    }

    /// <summary>
    /// The worlds a tool argument names: "home" (default), "current", "data_center" (the home world's), "region", or world names,
    /// as one string or a list. Worlds outside the region are refused: only Data Center Travel reaches them.
    /// </summary>
    public static List<MarketWorld> Parse(JsonNode? node)
    {
        var names = node switch
        {
            null => ["home"],
            JsonArray a => a.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0).ToList(),
            _ => [node.ToString()],
        };
        var region = Region();
        var home = Home();
        var picked = new List<MarketWorld>();
        foreach (var name in names.Select(n => n.Trim()))
        {
            IEnumerable<MarketWorld> these = name.ToLowerInvariant() switch
            {
                "home" => [home],
                "current" => [Current()],
                "data_center" or "datacenter" => region.Where(w => w.DataCenterId == home.DataCenterId),
                "region" => region,
                _ => [region.FirstOrDefault(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ToolException(Svc.Data.GetExcelSheet<World>().Any(w => w.IsPublic && w.Name.ExtractText().Equals(name, StringComparison.OrdinalIgnoreCase))
                          ? $"{name} is not in your home world's region: only Data Center Travel reaches it, which the market board tools don't do."
                          : $"'{name}' is not a world. Use world names, \"home\", \"current\", \"data_center\" or \"region\".")],
            };
            foreach (var w in these)
                if (picked.All(p => p.Id != w.Id)) picked.Add(w);
        }
        if (picked.Count == 0) throw new ToolException("No world given.");
        return picked;
    }
}

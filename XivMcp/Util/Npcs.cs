using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Excel.Sheets;
using XivMcp.Tools;

namespace XivMcp.Util;

/// <summary>
/// NPCs anywhere in the world, from the game data: where the Level sheet places them, which one a name means, and what they are called.
/// Every feature that goes to or lists an NPC asks here.
/// </summary>
internal static class Npcs
{
    private static readonly Lazy<Dictionary<uint, (uint Territory, uint Map, Vector3 Position)>> Places = new(BuildPlaces);

    /// <summary>The NPC's name as the game writes it, in title case; "NPC 123" when it has none.</summary>
    public static string Name(uint npcId) =>
        Svc.Data.GetExcelSheet<ENpcResident>().GetRowOrDefault(npcId)?.Singular.ExtractText() is { Length: > 0 } n ? Game.TitleCase(n) : $"NPC {npcId}";

    /// <summary>Whether the Level sheet places the NPC.</summary>
    public static bool IsPlaced(uint npcId) => Places.Value.ContainsKey(npcId);

    /// <summary>Where an NPC stands (from the Level sheet), as a spot to travel to; null if the game doesn't place it.</summary>
    public static NavigationTools.NpcSpot? Locate(uint npcId, string name)
    {
        if (!Places.Value.TryGetValue(npcId, out var p)) return null;
        return new NavigationTools.NpcSpot(npcId, name, p.Territory, p.Map, p.Position, true);
    }

    /// <summary>
    /// What a name found: the NPC to go to (<see cref="Spot"/>; a spot without a place when only MappingTheRealm knows where it stands),
    /// or, when several NPCs of that name stand where the game data does not say, all of them (<see cref="Unplaced"/>), since going to
    /// one would be a guess. <see cref="Name"/> is the name as the game spells it.
    /// </summary>
    internal sealed record NpcFound(string Name, NavigationTools.NpcSpot? Spot, IReadOnlyList<uint> Unplaced);

    /// <summary>
    /// An NPC anywhere in the world by name (as the game spells it, ignoring case; a unique part of a name also works) or id. Of several NPCs
    /// with that name, prefers the one that stands there for good over copies a quest places (<see cref="Maps.NpcPick"/>), then the
    /// nearest: placed in <paramref name="preferTerritory"/>, then in its area, then anywhere the Level sheet places it, then those it
    /// does not (many town NPCs, E'bolaff among them, only stand in their zone's layout; MappingTheRealm finds them by id). With
    /// <paramref name="zone"/>, only NPCs whose zone or area name contains it count, so only placed ones. Null when no NPC has the
    /// name. Off the framework thread is fine.
    /// </summary>
    public static NpcFound? Find(string name, uint preferTerritory, string? zone = null)
    {
        var q = name.Trim();
        var residents = Svc.Data.GetExcelSheet<ENpcResident>();
        var zones = Svc.Data.GetExcelSheet<TerritoryType>();
        bool InZone(uint territory) => zone is null || zones.GetRowOrDefault(territory) is { } t &&
            new[] { Excel.Name(t.PlaceName), Excel.Name(t.PlaceNameZone) }.Any(n => n?.Contains(zone.Trim(), StringComparison.OrdinalIgnoreCase) == true);
        bool Placed(uint id) => Places.Value.ContainsKey(id);
        var named = residents.Select(r => (Id: r.RowId, Name: r.Singular.ExtractText()))
            .Where(r => r.Name.Length > 0 && (Placed(r.Id) ? InZone(Places.Value[r.Id].Territory) : zone is null)).ToList();
        // An id (find_vendors gives them) is that NPC.
        var exact = uint.TryParse(q, out var byId) ? named.Where(r => r.Id == byId).ToList()
                  : named.Where(r => r.Name.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
        // A part of a name: placed NPCs first, as before unplaced ones were known (far more names would match otherwise).
        var matches = exact.Count > 0 || byId != 0 ? exact
            : named.Where(r => Placed(r.Id) && r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } partial ? partial
            : named.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return null;
        if (matches.Select(m => m.Name.ToLowerInvariant()).Distinct().Count() > 1)
            throw new Mcp.ToolException($"'{q}' matches several NPCs: {string.Join(", ", matches.Select(m => m.Name).Distinct().Take(8))}. Give the full name.");
        var bases = Svc.Data.GetExcelSheet<ENpcBase>();
        uint Area(uint territory) => zones.GetRowOrDefault(territory)?.PlaceNameZone.RowId ?? 0;
        var candidates = matches.Select(m =>
        {
            var territory = Placed(m.Id) ? Places.Value[m.Id].Territory : 0;
            return new Maps.NpcCandidate(m.Id, territory, territory == 0 ? 0 : Area(territory),
                bases.GetRowOrDefault(m.Id)?.ENpcData.Select(d => d.RowId).Where(d => d != 0).ToList() ?? []);
        }).ToList();
        var pick = Maps.NpcPick.Best(candidates, preferTerritory, Area(preferTerritory))!;
        var best = matches.First(m => m.Id == pick.Id);
        var display = char.ToUpperInvariant(best.Name[0]) + best.Name[1..];
        if (Maps.NpcPick.UnplacedTies(candidates, pick) is { Count: > 0 } ties)
            return new NpcFound(display, null, [pick.Id, .. ties.Select(t => t.Id)]);
        if (Locate(best.Id, display) is not { } spot)
            return new NpcFound(display, new NavigationTools.NpcSpot(best.Id, display, 0, 0, default, false), []);
        // The game shows one NPC of several on a spot per story stage: whichever can be talked to is the one.
        var copies = matches.Where(m => m.Id != best.Id && m.Name.Equals(best.Name, StringComparison.OrdinalIgnoreCase) &&
                                        Places.Value.TryGetValue(m.Id, out var p) && p.Territory == spot.Territory &&
                                        Vector3.Distance(p.Position, spot.Position) <= SameSpotRange).Select(m => m.Id).ToList();
        return new NpcFound(display, copies.Count > 0 ? spot with { SameSpot = copies } : spot, []);
    }

    /// <summary>The NPC <see cref="Find"/> picks, or null when it finds none or only a guess among several.</summary>
    public static NavigationTools.NpcSpot? FindNpc(string name, uint preferTerritory, string? zone = null) => Find(name, preferTerritory, zone)?.Spot;

    /// <summary>How close two NPCs of a name stand to count as one spot, in yalms.</summary>
    private const float SameSpotRange = 2f;

    private static Dictionary<uint, (uint, uint, Vector3)> BuildPlaces()
    {
        var places = new Dictionary<uint, (uint, uint, Vector3)>();
        foreach (var level in Svc.Data.GetExcelSheet<Level>())
            if (level.Type == 8 && level.Object.RowId != 0 && level.Territory.RowId != 0)
                places.TryAdd(level.Object.RowId, (level.Territory.RowId, level.Map.RowId, new Vector3(level.X, level.Y, level.Z)));
        return places;
    }
}

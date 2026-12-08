using System.Collections.Generic;
using System.Numerics;

namespace XivMcp.Maps;

/// <summary>
/// When a route into reach of an NPC or object fails close by it (it flew in and landed on a ledge above the NPC, with no way down),
/// it is tried once more on the ground: back to where the character came into the zone, then to the NPC without flying.
/// </summary>
public static class GroundRetry
{
    /// <summary>The failed route has to end at most this far from the target on the ground plane (yalms) for the retry.</summary>
    public const float NearTarget = 15f;

    /// <summary>Closer than this to where it came into the zone (yalms), the character walks from where it stands.</summary>
    public const float AtEntry = 5f;

    /// <summary>The failed route ended near enough the target on the ground plane, whatever the height between them.</summary>
    public static bool Worth(Vector3 player, Vector3 target) => new Vector2(player.X - target.X, player.Z - target.Z).Length() <= NearTarget;

    /// <summary>Whether to go back to where the character came into the zone first, rather than walk from where it stands.</summary>
    public static bool GoBackFirst(Vector3 player, Vector3 entry) => Vector3.Distance(player, entry) > AtEntry;
}

/// <summary>
/// The first spot the character was at in each zone during one route: the start in the zone it starts in, the arrival after a
/// teleport or a zone change in the others. Any thread.
/// </summary>
public sealed class ZoneEntries
{
    private readonly Dictionary<uint, Vector3> first = [];

    public void Seen(uint territory, Vector3 position)
    {
        lock (first) first.TryAdd(territory, position);
    }

    public Vector3? Of(uint territory)
    {
        lock (first) return first.TryGetValue(territory, out var at) ? at : null;
    }
}

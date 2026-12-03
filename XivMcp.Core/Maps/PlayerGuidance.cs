using System;

namespace XivMcp.Maps;

/// <summary>
/// What XIV MCP asks the player to do when no plugin can do it for them: go to a flag, go into a place, open a shop. The
/// tools then wait until the player is there. Shown in chat and as a notification, so keep each one sentence or two, no contractions.
/// </summary>
public static class PlayerGuidance
{
    /// <summary>TerritoryIntendedUse of inn rooms.</summary>
    public const uint InnUse = 2;

    /// <summary>TerritoryIntendedUse of housing interiors: houses, chambers, apartments and workshops.</summary>
    public const uint HousingInteriorUse = 14;

    /// <summary>TerritoryIntendedUse of residential districts (Mist, the Goblet, Empyreum, ...).</summary>
    public const uint HousingAreaUse = 13;

    /// <summary>
    /// After asking the travel plugin to go to a property: true when the trip evidently didn't happen (still in the zone it started
    /// in, and that zone isn't housing, where the property may already be or be reached without a zone change).
    /// </summary>
    public static bool PropertyTripFailed(uint startTerritory, uint startUse, uint nowTerritory) =>
        nowTerritory == startTerritory && startUse != HousingAreaUse && startUse != HousingInteriorUse;

    /// <summary>A place anywhere in the world: in another zone the player gets there first, by teleport or however they like.</summary>
    public static string WalkTo(string label, string zone, double mapX, double mapY) =>
        $"Go to {label}: XIV MCP put the flag on your map in {zone} at ({mapX:0.0}, {mapY:0.0}).";

    /// <summary>A zone to get into, any way the player likes.</summary>
    public static string GoToZone(string zone) => $"Go to {zone}. XIV MCP waits until you are there.";

    /// <summary>The flag the player has on the map.</summary>
    public const string GoToFlag = "Go to the flag on your map. XIV MCP waits until you are there.";

    /// <summary>Where to go, for the places travel plugins reach ("lifestream" means the preferred property, which without one is the inn).</summary>
    public static string GoTo(string destination) => destination switch
    {
        "inn" or "lifestream" => "Go to your inn room: talk to an innkeeper in any city and enter your room.",
        "fc" => "Go into your free company house.",
        "workshop" => "Go into your free company workshop.",
        "home" => "Go into your house.",
        "apartment" => "Go into your apartment.",
        _ => throw new ArgumentException($"Unknown place '{destination}'.", nameof(destination)),
    };

    /// <summary>Whether the player is in the kind of area <see cref="GoTo"/> asked for.</summary>
    public static bool Reached(string destination, uint intendedUse) =>
        destination is "inn" or "lifestream" ? intendedUse == InnUse : intendedUse == HousingInteriorUse;

    /// <summary>
    /// How the game gets there since patch 7.58: World Visit reaches every world of the region (another data center of it is picked
    /// in the World Visit window, only at Limsa Lominsa's, Gridania's and Ul'dah's aetherytes); Data Center Travel only another region.
    /// </summary>
    public static string VisitWorld(string world, string dataCenter, bool sameDataCenter, bool sameRegion) =>
        sameDataCenter ? $"Travel to {world}: use World Visit at a large aetheryte."
        : sameRegion ? $"Travel to {world} on the {dataCenter} data center: use World Visit at the aetheryte in Limsa Lominsa, Gridania or Ul'dah, and pick {dataCenter} in its window."
        : $"Travel to {world} on the {dataCenter} data center: use Data Center Travel.";

    public static string OpenShop(string item) =>
        $"Talk to a vendor that sells {item} and open their shop. XIV MCP buys as soon as the shop window is open.";

    public const string FindAppraiser =
        "Go to a Collectable Appraiser and stand next to them. XIV MCP hands in your collectables once you are there.";
}

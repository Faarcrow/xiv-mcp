namespace XivMcp.Jobs;

/// <summary>
/// What the character looks like it is doing on a trip, read from the game every half second: the travel plugins (MappingTheRealm,
/// Lifestream) report no progress, so the status line comes from this. <see cref="Distance"/>: to the destination on the ground, in
/// yalms, when it is in this zone and known.
/// </summary>
public readonly record struct TravelLook(bool Loading, bool Teleporting, bool Flying, bool Mounted, bool Moving, float? Distance);

/// <summary>The status line of a trip: "Flying to Mowen's Merchant · 120 y", "Teleporting, on the way to Moraby Drydocks".</summary>
public static class TravelPhase
{
    public static (string Text, string Activity) Describe(TravelLook look, string label)
    {
        if (look.Loading) return ($"Loading the zone, on the way to {label}", Activities.Zone);
        if (look.Teleporting) return ($"Teleporting, on the way to {label}", Activities.Teleport);
        var far = look.Distance is >= 1 and var d ? $" · {d:0} y" : "";
        if (look.Flying) return ($"Flying to {label}{far}", Activities.Ride);
        if (look.Mounted) return ($"Riding to {label}{far}", Activities.Ride);
        if (look.Moving) return ($"Walking to {label}{far}", Activities.Walk);
        return ($"Travelling to {label}{far}", Activities.Walk);
    }
}

using System.Collections.Generic;

namespace XivMcp.Jobs;

/// <summary>
/// What a tool call is doing, as the mascot acts it out: tools and their status lines name one of these, the mascot's sheet decides
/// how it looks. A more specific id falls back to its parent ("gather.mine" → "gather" → "work") when the sheet has no frames for it.
/// Third-party plugins may only name these.
/// </summary>
public static class Activities
{
    public const string Idle = "idle", Work = "work", Think = "think", Talk = "talk", Wait = "wait";
    public const string Travel = "travel", Walk = "travel.walk", Ride = "travel.ride", Teleport = "travel.teleport", Zone = "travel.zone";
    public const string Craft = "craft", Gather = "gather", Mine = "gather.mine", Log = "gather.log", Fish = "fish";
    public const string Fight = "fight", Shop = "shop", Deliver = "deliver";

    public static readonly IReadOnlySet<string> All = new HashSet<string>
    {
        Idle, Work, Think, Talk, Wait, Travel, Walk, Ride, Teleport, Zone, Craft, Gather, Mine, Log, Fish, Fight, Shop, Deliver,
    };

    public static bool Known(string? id) => id is not null && All.Contains(id);

    /// <summary>What plays when <paramref name="id"/> has no frames: "gather.mine" → "gather", "gather" → "work", "work" → "idle".</summary>
    public static string? Parent(string id) => id switch
    {
        Idle => null,
        Work => Idle,
        _ when id.LastIndexOf('.') is var dot and > 0 => id[..dot],
        _ => Work,
    };
}

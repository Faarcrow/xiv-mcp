namespace XivMcp.Crafting;

/// <summary>The gathering jobs as ClassJob rows (the same in every client language), and the one that gathers at a gathering point.</summary>
public static class GatheringJobs
{
    public const uint Miner = 16, Botanist = 17, Fisher = 18;

    /// <summary>
    /// The job that gathers at a point of this GatheringType row: Mining and Quarrying (0, 1) are Miner's, Logging and Harvesting
    /// (2, 3) Botanist's, the two spearfishing types (4, 5) Fisher's. 0 for a type the sheet did not have (rows 0-5, 2026-12-13).
    /// </summary>
    public static uint Of(uint gatheringType) => gatheringType switch { 0 or 1 => Miner, 2 or 3 => Botanist, 4 or 5 => Fisher, _ => 0 };
}

namespace XivMcp.Crafting;

/// <summary>
/// Which recipes a crafter can attempt by level: the crafting log opens recipes in brackets of five levels (71-75, 76-80, ...), and a
/// job crafts any recipe up to the top of the bracket its level is in. Seen in game: ALC 74 crafted Starch Glue (recipe level 75,
/// 2026-12-08); GSM 76 got "Unable to display. You have not unlocked this recipe." for Chloroschist Whetstone (81, 2026-12-11).
/// Artisan's own check (skip when more than 5 levels below) is looser: it tries such a recipe and stops on the game's refusal.
/// Whether a craft the job can open finishes is the solver's to judge (Raphael's check in prepare_craft_plan).
/// </summary>
public static class CraftLevel
{
    /// <summary>The crafting log's bracket size.</summary>
    public const int Bracket = 5;

    /// <summary>The highest recipe level a job at <paramref name="jobLevel"/> can open: the top of its bracket (74 and 75: 75; 76: 80).</summary>
    public static int Highest(int jobLevel) => jobLevel <= 0 ? 0 : ((jobLevel - 1) / Bracket + 1) * Bracket;

    /// <summary>True when the job is unlocked and the recipe is in its bracket or below.</summary>
    public static bool CanAttempt(int jobLevel, int recipeLevel) => jobLevel > 0 && recipeLevel <= Highest(jobLevel);

    /// <summary>Why the job can't attempt the recipe, or null when it can.</summary>
    public static string? Problem(string job, int jobLevel, int recipeLevel) =>
        CanAttempt(jobLevel, recipeLevel) ? null
        : jobLevel <= 0 ? $"{job} isn't unlocked; the recipe is level {recipeLevel}."
        : $"{job} is level {jobLevel} and the recipe is level {recipeLevel}: the crafting log opens recipes up to the top of the job's " +
          $"five-level bracket ({Highest(jobLevel)}), so {job} needs level {(recipeLevel - 1) / Bracket * Bracket + 1}.";

    /// <summary>A note for a recipe above the job's level but in its bracket (the solver decides), or null.</summary>
    public static string? Note(string job, int jobLevel, int recipeLevel) =>
        jobLevel > 0 && jobLevel < recipeLevel && CanAttempt(jobLevel, recipeLevel)
            ? $"{job} is level {jobLevel}, below the recipe's {recipeLevel}: it can try it, and prepare_craft_plan checks the craft finishes with your stats."
            : null;
}

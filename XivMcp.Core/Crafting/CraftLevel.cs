namespace XivMcp.Crafting;

/// <summary>
/// Which recipes a crafter can attempt by level. The game lets a job try recipes above its own level (a level 75 recipe crafted
/// at 74 in game), and Artisan, which does XIV MCP's crafting, skips a recipe only when the job is more than <see cref="Above"/>
/// levels below it (CraftingList.ProcessList). Whether a craft within that reach can finish is the solver's to judge (Raphael's
/// check in prepare_craft_plan), not a level rule.
/// </summary>
public static class CraftLevel
{
    /// <summary>How far above its level a crafter may try a recipe (Artisan's limit).</summary>
    public const int Above = 5;

    /// <summary>True when the job is unlocked and at most <see cref="Above"/> levels below the recipe.</summary>
    public static bool CanAttempt(int jobLevel, int recipeLevel) => jobLevel > 0 && jobLevel >= recipeLevel - Above;

    /// <summary>Why the job can't attempt the recipe, or null when it can.</summary>
    public static string? Problem(string job, int jobLevel, int recipeLevel) =>
        CanAttempt(jobLevel, recipeLevel) ? null
        : jobLevel <= 0 ? $"{job} isn't unlocked; the recipe is level {recipeLevel}."
        : $"{job} is level {jobLevel} and the recipe is level {recipeLevel}: a crafter can try recipes up to {Above} levels above its own, " +
          $"so {job} needs level {recipeLevel - Above}.";

    /// <summary>A note for a recipe above the job's level but within reach (the solver decides), or null.</summary>
    public static string? Note(string job, int jobLevel, int recipeLevel) =>
        jobLevel > 0 && jobLevel < recipeLevel && CanAttempt(jobLevel, recipeLevel)
            ? $"{job} is level {jobLevel}, below the recipe's {recipeLevel}: it can try it, and prepare_craft_plan checks the craft finishes with your stats."
            : null;
}

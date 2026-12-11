namespace XivMcp.Crafting;

/// <summary>
/// Which recipes a crafter can attempt by level. The crafting log has a page per five recipe levels (71-75, 76-80, ...), and each page
/// opens three levels before its first recipe: the game data's NotebookDivision.CraftOpeningLevel (71-75 at 68, 76-80 at 73, 81-85 at
/// 78). Seen in game: ALC 74 crafted Starch Glue (75, 2026-12-08); GSM 76 got "Unable to display. You have not unlocked this recipe."
/// for Chloroschist Whetstone (81: its page opens at 78, 2026-12-11). Artisan's own check (skip when more than 5 levels below) is
/// looser: it tries such a recipe and stops on the game's refusal. Whether a craft the job can open finishes is the solver's to judge
/// (Raphael's check in prepare_craft_plan).
/// </summary>
public static class CraftLevel
{
    /// <summary>
    /// The level the crafting log page of a recipe at <paramref name="recipeLevel"/> opens at, as the leveling pages do (three levels
    /// before the page's first recipe: 76-80 at 73), for a recipe whose page the game data doesn't give.
    /// </summary>
    public static int OpeningLevel(int recipeLevel) => recipeLevel <= 5 ? 0 : (recipeLevel + 4) / 5 * 5 - 7;

    /// <summary>True when the job is unlocked and has reached the level the recipe's page opens at.</summary>
    public static bool CanAttempt(int jobLevel, int openingLevel) => jobLevel > 0 && jobLevel >= openingLevel;

    /// <summary>Why the job can't attempt the recipe, or null when it can. <paramref name="page"/>: the page's name ("81-85"), if known.</summary>
    public static string? Problem(string job, int jobLevel, int recipeLevel, int openingLevel, string? page = null) =>
        CanAttempt(jobLevel, openingLevel) ? null
        : jobLevel <= 0 ? $"{job} isn't unlocked; the recipe is level {recipeLevel}."
        : $"{job} is level {jobLevel}: the crafting log {(page is null ? "page" : $"page {page}")} with this level {recipeLevel} recipe opens at level {openingLevel}.";

    /// <summary>A note for a recipe above the job's level whose page is open (the solver decides), or null.</summary>
    public static string? Note(string job, int jobLevel, int recipeLevel, int openingLevel) =>
        jobLevel > 0 && jobLevel < recipeLevel && CanAttempt(jobLevel, openingLevel)
            ? $"{job} is level {jobLevel}, below the recipe's {recipeLevel}: it can try it, and prepare_craft_plan checks the craft finishes with your stats."
            : null;
}

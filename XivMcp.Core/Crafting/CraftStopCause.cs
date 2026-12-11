using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Crafting;

/// <summary>An ingredient the bags lack for a recipe's next craft: how many more are needed.</summary>
public sealed record Shortage(string Item, int Short);

/// <summary>
/// Why Artisan stopped at a recipe, from what can be seen rather than a guess: full bags, the ingredients the bags lack for its next
/// craft, a recipe beyond the job's reach (<see cref="CraftLevel"/>), and Artisan's own lines in chat. Artisan has no stop reason over
/// IPC, but prints why it skips a recipe ("[Artisan] Insufficient materials for X. Moving on.", in the game's language) and moves on
/// to the next one, so a list ends short at the first recipe it skipped.
/// </summary>
public static class CraftStopCause
{
    /// <summary>What Artisan's chat lines start with (ECommons' DuoLog puts the plugin's name first).</summary>
    public const string ArtisanPrefix = "[Artisan] ";

    // Artisan's one skip line without the prefix, printed as a game error message in English only.
    private const string RecipeBookLine = "for this recipe. Moving on.";

    /// <summary>The line without its prefix when the chat message is Artisan's, else null.</summary>
    public static string? ArtisanLine(string chat)
    {
        var text = chat.Trim();
        if (text.StartsWith(ArtisanPrefix, StringComparison.Ordinal)) return text[ArtisanPrefix.Length..].Trim() is { Length: > 0 } line ? line : null;
        return text.EndsWith(RecipeBookLine, StringComparison.Ordinal) ? text : null;
    }

    /// <summary>The cause, for an error that names the recipe before it.</summary>
    /// <param name="gameSaid">The game's own error text meanwhile ("You have not unlocked this recipe."), oldest first.</param>
    public static string Describe(bool bagsFull, IReadOnlyList<Shortage> shortages, string? levelProblem, IReadOnlyList<string> artisanSaid,
                                  IReadOnlyList<string>? gameSaid = null)
    {
        var parts = new List<string>();
        if (bagsFull) parts.Add("the bags are full: free some slots first");
        if (shortages.Count > 0) parts.Add("its next craft lacks " + string.Join(", ", shortages.Select(s => $"{s.Short} {s.Item}")));
        if (levelProblem is not null) parts.Add(levelProblem.TrimEnd('.'));
        var game = (gameSaid ?? []).Reverse().Distinct().Take(3).Reverse().ToList();
        if (game.Count > 0) parts.Add("the game said: " + string.Join(" ", game.Select(l => $"\"{l}\"")));
        // The last few, as the reason for the stop comes last.
        var said = artisanSaid.Reverse().Distinct().Take(5).Reverse().ToList();
        if (said.Count > 0) parts.Add("Artisan said: " + string.Join(" ", said.Select(l => $"\"{l}\"")));
        return parts.Count > 0 ? string.Join("; ", parts) : "Artisan gave no reason (the wrong job or gear, or a window in the way?)";
    }
}

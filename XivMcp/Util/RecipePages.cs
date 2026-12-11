using System;
using System.Collections.Generic;
using Lumina.Excel.Sheets;
using XivMcp.Crafting;

namespace XivMcp.Util;

/// <summary>
/// The crafting log page of a recipe and the level it opens at, from the game data: RecipeNotebookList has 40 leveling pages per crafter
/// (rows job * 40 + page), and NotebookDivision row "page" holds its name ("81-85") and CraftOpeningLevel. A recipe on no leveling page
/// (housing, special categories) gets the leveling pages' pattern from its level (<see cref="CraftLevel.OpeningLevel"/>). Any thread.
/// </summary>
internal static class RecipePages
{
    private const int PagesPerCrafter = 40, Crafters = 8;

    private static readonly Lazy<Dictionary<uint, (int Opening, string Page)>> Pages = new(() =>
    {
        var divisions = Svc.Data.GetExcelSheet<NotebookDivision>();
        var result = new Dictionary<uint, (int, string)>();
        foreach (var list in Svc.Data.GetExcelSheet<RecipeNotebookList>())
        {
            if (list.RowId >= PagesPerCrafter * Crafters || divisions.GetRowOrDefault(list.RowId % PagesPerCrafter) is not { } page) continue;
            for (var i = 0; i < list.Count && i < list.Recipe.Count; i++)
                if (list.Recipe[i].RowId != 0) result[list.Recipe[i].RowId] = (page.CraftOpeningLevel, page.Name.ExtractText());
        }
        return result;
    });

    /// <summary>The level the recipe's page opens at and the page's name (null when the recipe is on no leveling page).</summary>
    public static (int Opening, string? Page) Of(Recipe recipe) =>
        Pages.Value.TryGetValue(recipe.RowId, out var p) ? (p.Opening, p.Page)
        : (CraftLevel.OpeningLevel(recipe.RecipeLevelTable.ValueNullable?.ClassJobLevel ?? 0), null);
}

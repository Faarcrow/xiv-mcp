using Dalamud.Game;
using Lumina.Excel.Sheets;

namespace XivMcp.Util;

/// <summary>
/// The ClassJobCategory sheet has one column per class and job, named after its English abbreviation (BLM, SGE, ...). A client in
/// another language calls the job otherwise (SMA for a black mage in German), so the column is found from the English ClassJob sheet.
/// </summary>
internal static class JobCategories
{
    /// <summary>The column of the class or job; null when the job is not known.</summary>
    public static string? Column(uint jobId) =>
        Svc.Data.GetExcelSheet<ClassJob>(ClientLanguage.English).GetRowOrDefault(jobId)?.Abbreviation.ExtractText() is { Length: > 0 } abbreviation
            ? abbreviation : null;

    /// <summary>Whether the category includes the class or job; null when the sheet has no column for it.</summary>
    public static bool? Includes(ClassJobCategory category, uint jobId) =>
        Column(jobId) is { } column && typeof(ClassJobCategory).GetProperty(column)?.GetValue(category) is bool included ? included : null;
}

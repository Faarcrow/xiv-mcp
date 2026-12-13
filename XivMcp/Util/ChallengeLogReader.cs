using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Note = FFXIVClientStructs.FFXIV.Client.Game.UI.ContentsNote;
using XivMcp.Progress;

namespace XivMcp.Util;

/// <summary>
/// Reads the Challenge Log (S84). Whether an entry is done this week is always in memory (ContentsNote's completion bits); how far an
/// entry is comes from the server one category at a time, for the category the log shows: ContentsNote's display ids are the entries'
/// rows and its display statuses their counts, shown as "1/5" (checked 2026-12-12: Dungeon Master 2:1 at 1/5, Give 'Em What They Want
/// I and II 14:5, 13:10 when done), its selected tab the category's row (ContentsNoteCategory; the window's tabs go by the sort key,
/// which differs for Field Operations and Complete). So a read opens the log
/// for a moment, shows each category asked for, and puts the log back as it was (closed, or on its category).
/// </summary>
internal static class ChallengeLogReader
{
    private const string Window = "ContentsNote";

    /// <summary>The window's values 14 to 27: per tab, 0 when the category isn't open to the character yet.</summary>
    private const int TabStates = 14;

    /// <summary>The window's callbacks a tab click sends (seen 2026-12-12): (1, tab) as the list is clicked, (0, tab) as it is selected.</summary>
    private const int TabClick = 1, TabSelect = 0;

    /// <summary>
    /// The log's entries, with the progress of the categories read (<paramref name="categories"/>: ContentsNoteCategory rows; null:
    /// every one open to the character). Also the categories read (an entry of one that the log didn't list isn't open to the character
    /// yet), and why progress couldn't be read (in a duty, the window didn't open); completion is filled in either way.
    /// </summary>
    public static async Task<(List<ChallengeEntry> Entries, HashSet<uint> Read, string? Problem)> Read(IReadOnlyCollection<uint>? categories, CancellationToken ct)
    {
        var progress = new Dictionary<uint, int>();
        var read = new HashSet<uint>();
        string? problem = null;
        if (await Game.RunLoggedIn(DutyExit.InDuty).ConfigureAwait(false))
            problem = "In a duty the Challenge Log can't be read; only what is done this week is known.";
        else
        {
            var wasOpen = await Game.Run(() => GameWindows.Ready(Window)).ConfigureAwait(false);
            var shownTab = await Game.Run(() => { unsafe { return TabOf(Note.Instance()->SelectedTab); } }).ConfigureAwait(false);
            try
            {
                if (!wasOpen)
                {
                    await Game.Run(() => { Show(true); return true; }).ConfigureAwait(false);
                    if (!await GameWindows.WaitFor(() => GameWindows.Ready(Window), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                        problem = "The Challenge Log didn't open, so its progress wasn't read.";
                }
                if (problem is null)
                {
                    var unread = new List<string>();
                    foreach (var (category, tab) in await Game.Run(() => Tabs(categories)).ConfigureAwait(false))
                    {
                        var shown = await ShowTab(category, tab, ct).ConfigureAwait(false);
                        if (shown is null) { unread.Add(CategoryName(category)); continue; }
                        read.Add(category);
                        foreach (var (id, count) in shown) progress[id] = count;
                    }
                    if (unread.Count > 0) problem = $"The Challenge Log's {string.Join(", ", unread)} didn't load, so their progress isn't known.";
                }
            }
            finally
            {
                await Game.Run(() =>
                {
                    if (!wasOpen) Show(false);
                    else if (GameWindows.Ready(Window) && shownTab >= 0) SelectTab(shownTab);
                    return true;
                }).ConfigureAwait(false);
            }
        }
        var entries = await Game.Run(() => Entries(progress)).ConfigureAwait(false);
        return (entries, read, problem);
    }

    /// <summary>Every entry from the ContentsNote sheet, with what is done this week and the progress read. Framework thread.</summary>
    private static unsafe List<ChallengeEntry> Entries(IReadOnlyDictionary<uint, int> progress)
    {
        var note = Note.Instance();
        var list = new List<ChallengeEntry>();
        foreach (var row in Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentsNote>())
        {
            if (row.Name.IsEmpty) continue;
            var rewards = new List<ChallengeReward>();
            if (row.Reward0 != 0) rewards.Add(new ChallengeReward(ChallengeLog.Kind(row.Reward0), row.ExpCap, row.Reward0));
            if (row.Reward1 != 0) rewards.Add(new ChallengeReward(ChallengeLog.Kind(row.Reward1), row.GilRward, row.Reward1));
            var done = note != null && note->IsContentNoteComplete((int)row.RowId);
            list.Add(new ChallengeEntry(row.RowId, row.Name.ExtractText(), row.Description.ExtractText(), row.ContentType.RowId, (int)row.RequiredAmount,
                                        progress.TryGetValue(row.RowId, out var p) ? p : null, done, rewards));
        }
        return list;
    }

    /// <summary>The categories to read with their tabs, those open to the character. Framework thread.</summary>
    private static unsafe List<(uint Category, int Tab)> Tabs(IReadOnlyCollection<uint>? categories)
    {
        var addon = GameWindows.Addon(Window);
        return Svc.Data.GetExcelSheet<ContentsNoteCategory>()
            .Where(c => c.RowId != 0 && !c.Name.IsEmpty && (categories is null || categories.Contains(c.RowId)))
            .Select(c => (c.RowId, ChallengeLog.Tab(c.SortKey)))
            .Where(t => addon == null || Shopping.ShopUi.Value(addon, TabStates + t.Item2) != 0)
            .ToList();
    }

    /// <summary>The window's tab of a category row, -1 for none.</summary>
    private static int TabOf(uint category) =>
        category != 0 && Svc.Data.GetExcelSheet<ContentsNoteCategory>().GetRowOrDefault(category) is { } c ? ChallengeLog.Tab(c.SortKey) : -1;

    public static string CategoryName(uint category) => Svc.Data.GetExcelSheet<ContentsNoteCategory>().GetRowOrDefault(category)?.Name.ExtractText() ?? $"category {category}";

    /// <summary>
    /// Shows a tab and waits for the server's answer: the tab selected, the log loaded, and the same entries twice in a row. Its entries
    /// with their counts, or null when it didn't load within 5 s.
    /// </summary>
    private static async Task<List<(uint Id, int Count)>?> ShowTab(uint category, int tab, CancellationToken ct)
    {
        await Game.Run(() => { SelectTab(tab); return true; }).ConfigureAwait(false);
        List<(uint, int)>? last = null;
        for (var until = DateTime.UtcNow.AddSeconds(5); DateTime.UtcNow < until;)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var now = await Game.Run(() => Shown(category)).ConfigureAwait(false);
            if (now is not null && last is not null && now.SequenceEqual(last)) return now;
            last = now;
        }
        return null;
    }

    /// <summary>The entries the log shows for <paramref name="category"/> once it has them, else null. Framework thread.</summary>
    private static unsafe List<(uint, int)>? Shown(uint category)
    {
        var note = Note.Instance();
        if (note == null || note->SelectedTab != category || note->State != Note.ContentsNoteState.Loaded) return null;
        var shown = new List<(uint, int)>();
        for (var i = 0; i < note->DisplayCount && i < note->DisplayIds.Length; i++)
            if (note->DisplayIds[i] > 0) shown.Add(((uint)note->DisplayIds[i], note->DisplayStatuses[i]));
        return shown;
    }

    private static unsafe void SelectTab(int tab)
    {
        var addon = GameWindows.Addon(Window);
        if (addon == null) return;
        Shopping.ShopUi.Fire(addon, true, TabClick, tab);
        Shopping.ShopUi.Fire(addon, true, TabSelect, tab);
    }

    private static unsafe void Show(bool show)
    {
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsNote);
        if (show) agent->Show(); else agent->Hide();
    }
}

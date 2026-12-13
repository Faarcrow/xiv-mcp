using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;

namespace XivMcp.Util;

/// <summary>
/// Achievement and title unlocks are only available after the game loaded them (Achievements window / title list opened once per
/// session — by the player or any plugin). This tracker snapshots them whenever they are loaded, so they can be answered later.
/// </summary>
internal sealed class ProgressTracker : SnapshotTracker<ProgressSnapshot>
{
    private static readonly TimeSpan NewVisitGap = TimeSpan.FromMinutes(5);

    public const string AchievementHint = "use load_game_data with data=\"achievements\" (or open the Achievements window once).";
    public const string TitleHint = "use load_game_data with data=\"titles\" (or open_window \"Titles\").";

    public static ProgressTracker? Instance { get; private set; }

    /// <summary>How often the lists are read again with nothing new: reading them walks the whole Achievement and Title sheets.</summary>
    private static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(1);

    private DateTime lastScan = DateTime.MinValue;
    private (bool Achievements, bool Titles) loadedBefore;
    private volatile bool unlocked;

    /// <summary>
    /// Looks every 10 seconds, and reads the lists when one has just loaded (the player or a plugin opened it), the game reported
    /// something unlocked, or a minute has passed.
    /// </summary>
    public ProgressTracker() : base("progress.json", TimeSpan.FromSeconds(10))
    {
        Svc.Unlocks.Unlock += OnUnlock;
        Instance = this;
    }

    public override void Dispose()
    {
        Svc.Unlocks.Unlock -= OnUnlock;
        base.Dispose();
        if (Instance == this) Instance = null;
    }

    private void OnUnlock(Lumina.Excel.RowRef row) => unlocked = true;

    public override string Id => "progress";
    public override string Title => "Achievements & titles";
    public override string Description => "Completed achievements and unlocked titles, captured whenever the game has them loaded.";

    public override IEnumerable<CacheEntryStatus> Entries()
    {
        foreach (var s in All())
        {
            var mine = Svc.PlayerState.IsLoaded && Svc.PlayerState.ContentId == s.ContentId;
            yield return new CacheEntryStatus(s.Character, "achievements", s.AchievementsCapturedUtc, AchievementHint, mine && Svc.Unlocks.IsAchievementListLoaded);
            yield return new CacheEntryStatus(s.Character, "titles", s.TitlesCapturedUtc, TitleHint, mine && Svc.Unlocks.IsTitleListLoaded);
        }
    }

    public override object Read() => All().Select(s => new
    {
        s.Character,
        s.AchievementsCapturedUtc,
        completedAchievements = s.Achievements.Count,
        s.TitlesCapturedUtc,
        unlockedTitles = s.Titles.Count,
    }).ToList();

    public ProgressSnapshot? Current() => Svc.PlayerState.IsLoaded ? Store.Get(Svc.PlayerState.ContentId) : null;

    /// <summary>Cached unlocked row ids for "achievement" or "title", with capture time; null if nothing was captured.</summary>
    public (HashSet<uint> Ids, DateTime Captured, string Hint)? Cached(string category)
    {
        var s = Current();
        return category switch
        {
            "achievement" when s?.AchievementsCapturedUtc is { } t => (s.Achievements.ToHashSet(), t, AchievementHint),
            "title" when s?.TitlesCapturedUtc is { } t => (s.Titles.ToHashSet(), t, TitleHint),
            _ => null,
        };
    }

    protected override void Poll()
    {
        if (!Svc.ClientState.IsLoggedIn || !Svc.PlayerState.IsLoaded) return;
        var achievementsLoaded = Svc.Unlocks.IsAchievementListLoaded;
        var titlesLoaded = Svc.Unlocks.IsTitleListLoaded;
        var justLoaded = achievementsLoaded && !loadedBefore.Achievements || titlesLoaded && !loadedBefore.Titles;
        loadedBefore = (achievementsLoaded, titlesLoaded);
        if (!achievementsLoaded && !titlesLoaded) return;
        var now = DateTime.UtcNow;
        if (!justLoaded && !unlocked && now - lastScan < ScanEvery) return;
        unlocked = false;
        lastScan = now;

        var contentId = Svc.PlayerState.ContentId;
        var current = Store.Get(contentId) ?? new ProgressSnapshot { ContentId = contentId };
        var next = current with { Character = Svc.PlayerState.CharacterName };
        var refreshed = false;

        if (achievementsLoaded)
        {
            var done = Svc.Data.GetExcelSheet<Achievement>().Where(a => a.RowId != 0 && !a.Name.IsEmpty && Svc.Unlocks.IsAchievementComplete(a)).Select(a => a.RowId).ToList();
            refreshed |= !done.SequenceEqual(current.Achievements) || current.AchievementsCapturedUtc is not { } t || now - t > NewVisitGap;
            next = next with { Achievements = done, AchievementsCapturedUtc = now };
        }
        if (titlesLoaded)
        {
            var titles = Svc.Data.GetExcelSheet<Title>().Where(x => x.RowId != 0 && Svc.Unlocks.IsTitleUnlocked(x)).Select(x => x.RowId).ToList();
            refreshed |= !titles.SequenceEqual(current.Titles) || current.TitlesCapturedUtc is not { } t || now - t > NewVisitGap;
            next = next with { Titles = titles, TitlesCapturedUtc = now };
        }

        Captured(next, refreshed);
    }
}

public sealed record ProgressSnapshot : ICharacterSnapshot
{
    public ulong ContentId { get; init; }
    public string Character { get; init; } = "";
    public DateTime? AchievementsCapturedUtc { get; init; }
    public List<uint> Achievements { get; init; } = [];
    public DateTime? TitlesCapturedUtc { get; init; }
    public List<uint> Titles { get; init; } = [];
}

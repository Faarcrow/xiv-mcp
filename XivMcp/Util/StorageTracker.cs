using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace XivMcp.Util;

/// <summary>
/// Storages the game only sends after they were opened: the chocobo saddlebag (once per session) and the free company chest.
/// Snapshotted whenever loaded (by the player or a plugin such as FCCH), persisted per character; an empty read counts only while
/// the storage's window is open (<see cref="Transfers.StorageRead"/>).
/// </summary>
internal sealed class StorageTracker : SnapshotTracker<StorageSnapshot>
{
    private static readonly TimeSpan NewVisitGap = TimeSpan.FromMinutes(2);

    /// <summary>The window each storage shows in: open, an empty read of it is real.</summary>
    private static readonly Dictionary<string, string[]> Windows = new()
    {
        ["saddlebag"] = ["InventoryBuddy", "InventoryBuddy2"],
        ["fc_chest"] = ["FreeCompanyChest"],
    };

    public static readonly Dictionary<string, (string Title, GameInventoryType[] Containers, string Hint)> Groups = new()
    {
        ["saddlebag"] = ("Chocobo saddlebag",
            [GameInventoryType.SaddleBag1, GameInventoryType.SaddleBag2, GameInventoryType.PremiumSaddleBag1, GameInventoryType.PremiumSaddleBag2],
            "open the chocobo saddlebag once (or use open_window \"Chocobo Saddlebag\")."),
        ["fc_chest"] = ("Free company chest",
            [GameInventoryType.FreeCompanyPage1, GameInventoryType.FreeCompanyPage2, GameInventoryType.FreeCompanyPage3, GameInventoryType.FreeCompanyPage4,
             GameInventoryType.FreeCompanyPage5, GameInventoryType.FreeCompanyCrystals],
            "open the company chest (or use interact_with_object \"Company Chest\")."),
    };

    public static StorageTracker? Instance { get; private set; }

    public StorageTracker() : base("storage.json", TimeSpan.FromSeconds(3)) => Instance = this;

    public override void Dispose()
    {
        base.Dispose();
        if (Instance == this) Instance = null;
    }

    public override string Id => "storage";
    public override string Title => "Saddlebag & FC chest";
    public override string Description => "Contents of the chocobo saddlebag and the free company chest, captured whenever the game has them loaded.";

    public override IEnumerable<CacheEntryStatus> Entries()
    {
        foreach (var s in All())
        {
            var mine = Svc.PlayerState.IsLoaded && Svc.PlayerState.ContentId == s.ContentId;
            foreach (var (key, group) in Groups)
                yield return new CacheEntryStatus(s.Character, group.Title, s.Groups.GetValueOrDefault(key)?.CapturedUtc, group.Hint, mine && IsLoaded(key));
        }
    }

    public StoredGroup? Get(string group) => Svc.PlayerState.IsLoaded ? Store.Get(Svc.PlayerState.ContentId)?.Groups.GetValueOrDefault(group) : null;

    /// <summary>
    /// Whether the game currently holds the group's data: its first container is loaded, and it holds something or its window is open
    /// (loaded and empty is how it looks before the game sent it).
    /// </summary>
    public static unsafe bool IsLoaded(string group)
    {
        var c = InventoryManager.Instance()->GetInventoryContainer((InventoryType)Groups[group].Containers[0]);
        if (c == null || !c->IsLoaded) return false;
        var stacks = Groups[group].Containers.Sum(container => Svc.Inventory.GetInventoryItems(container).ToArray().Count(i => !i.IsEmpty));
        return Transfers.StorageRead.Counts(stacks, group == "fc_chest" ? InventoryManager.Instance()->GetFreeCompanyGil() : 0, Windows[group].Any(GameWindows.Ready));
    }

    protected override unsafe void Poll()
    {
        if (!Svc.ClientState.IsLoggedIn || !Svc.PlayerState.IsLoaded) return;
        var contentId = Svc.PlayerState.ContentId;
        var current = Store.Get(contentId) ?? new StorageSnapshot { ContentId = contentId };
        var groups = new Dictionary<string, StoredGroup>(current.Groups);
        var now = DateTime.UtcNow;
        var refreshed = false;

        foreach (var (key, group) in Groups)
        {
            if (!IsLoaded(key)) continue;
            var items = new List<StoredItem>();
            foreach (var container in group.Containers)
                foreach (var item in Svc.Inventory.GetInventoryItems(container))
                    if (!item.IsEmpty)
                        items.Add(new StoredItem(container.ToString(), (int)item.InventorySlot, item.BaseItemId, item.IsHq, item.Quantity));
            uint? gil = key == "fc_chest" ? InventoryManager.Instance()->GetFreeCompanyGil() : null;
            var previous = groups.GetValueOrDefault(key);
            refreshed |= previous is null || !previous.Items.SequenceEqual(items) || previous.Gil != gil || now - previous.CapturedUtc > NewVisitGap;
            groups[key] = new StoredGroup(now, items, gil);
        }
        if (groups.Count == current.Groups.Count && !refreshed && groups.All(g => current.Groups.TryGetValue(g.Key, out var p) && p.CapturedUtc == g.Value.CapturedUtc))
            return;

        Captured(current with { Character = Svc.PlayerState.CharacterName, Groups = groups }, refreshed);
    }
}

public sealed record StorageSnapshot : ICharacterSnapshot
{
    public ulong ContentId { get; init; }
    public string Character { get; init; } = "";
    public Dictionary<string, StoredGroup> Groups { get; init; } = [];
}

public sealed record StoredGroup(DateTime CapturedUtc, List<StoredItem> Items, uint? Gil);

public sealed record StoredItem(string Container, int Slot, uint ItemId, bool Hq, int Quantity);

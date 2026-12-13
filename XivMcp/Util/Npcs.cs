using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using XivMcp.Maps;
using XivMcp.Tools;

namespace XivMcp.Util;

/// <summary>
/// NPCs anywhere in the world, from the game data: where the Level sheet places them, which one a name means, what they are called,
/// and whether the story has put them up for this character (<see cref="StoryGate"/>). Every feature that goes to or lists an NPC asks here.
/// </summary>
internal static class Npcs
{
    private static readonly Lazy<Dictionary<uint, (uint Territory, uint Map, Vector3 Position)>> Places = new(BuildPlaces);

    /// <summary>The NPC's name as the game writes it, in title case; "NPC 123" when it has none.</summary>
    public static string Name(uint npcId) =>
        Svc.Data.GetExcelSheet<ENpcResident>().GetRowOrDefault(npcId)?.Singular.ExtractText() is { Length: > 0 } n ? Game.TitleCase(n) : $"NPC {npcId}";

    /// <summary>The NPC's English name (an assistant may name an NPC in English for another client), or "" when it has none.</summary>
    public static string EnglishName(uint npcId) =>
        Svc.Data.GetExcelSheet<ENpcResident>(Dalamud.Game.ClientLanguage.English).GetRowOrDefault(npcId)?.Singular.ExtractText() ?? "";

    /// <summary>Whether the Level sheet places the NPC.</summary>
    public static bool IsPlaced(uint npcId) => Places.Value.ContainsKey(npcId);

    /// <summary>Where an NPC stands (from the Level sheet), as a spot to travel to; null if the game doesn't place it.</summary>
    public static NavigationTools.NpcSpot? Locate(uint npcId, string name)
    {
        if (!Places.Value.TryGetValue(npcId, out var p)) return null;
        return new NavigationTools.NpcSpot(npcId, name, p.Territory, p.Map, p.Position, true);
    }

    /// <summary>
    /// What a name found: the NPC to go to (<see cref="Spot"/>; a spot without a place when only MappingTheRealm knows where it stands),
    /// or, when several NPCs of that name stand where the game data does not say, all of them (<see cref="Unplaced"/>), since going to
    /// one would be a guess. <see cref="Name"/> is the name as the game spells it.
    /// </summary>
    internal sealed record NpcFound(string Name, NavigationTools.NpcSpot? Spot, IReadOnlyList<uint> Unplaced);

    /// <summary>
    /// An NPC anywhere in the world by name (as the game spells it in the client's language or English, ignoring case; a unique part of
    /// a name in the client's language also works) or id. Of several NPCs
    /// with that name, prefers one the story has put up for the player (with <paramref name="quests"/>, a <see cref="Snapshot"/>), then the
    /// one that stands there for good over copies a quest places (<see cref="Maps.NpcPick"/>), then the
    /// nearest: placed in <paramref name="preferTerritory"/>, then in its area, then anywhere the Level sheet places it, then those it
    /// does not (many town NPCs, E'bolaff among them, only stand in their zone's layout; MappingTheRealm finds them by id). With
    /// <paramref name="zone"/>, only NPCs whose zone or area name contains it count, so only placed ones. Null when no NPC has the
    /// name. Off the framework thread is fine.
    /// </summary>
    public static NpcFound? Find(string name, uint preferTerritory, string? zone = null, IQuestProgress? quests = null)
    {
        var q = name.Trim();
        var residents = Svc.Data.GetExcelSheet<ENpcResident>();
        var zones = Svc.Data.GetExcelSheet<TerritoryType>();
        bool InZone(uint territory) => zone is null || zones.GetRowOrDefault(territory) is { } t &&
            new[] { Excel.Name(t.PlaceName), Excel.Name(t.PlaceNameZone) }.Any(n => n?.Contains(zone.Trim(), StringComparison.OrdinalIgnoreCase) == true);
        bool Placed(uint id) => Places.Value.ContainsKey(id);
        var named = residents.Select(r => (Id: r.RowId, Name: r.Singular.ExtractText()))
            .Where(r => r.Name.Length > 0 && (Placed(r.Id) ? InZone(Places.Value[r.Id].Territory) : zone is null)).ToList();
        // An id (find_vendors gives them) is that NPC.
        var exact = uint.TryParse(q, out var byId) ? named.Where(r => r.Id == byId).ToList()
                  : named.Where(r => r.Name.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } byName ? byName
                  : Svc.ClientState.ClientLanguage == Dalamud.Game.ClientLanguage.English ? []
                  : named.Where(r => EnglishName(r.Id).Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
        // A part of a name: placed NPCs first, as before unplaced ones were known (far more names would match otherwise).
        var matches = exact.Count > 0 || byId != 0 ? exact
            : named.Where(r => Placed(r.Id) && r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } partial ? partial
            : named.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return null;
        if (matches.Select(m => m.Name.ToLowerInvariant()).Distinct().Count() > 1)
            throw new Mcp.ToolException($"'{q}' matches several NPCs: {string.Join(", ", matches.Select(m => m.Name).Distinct().Take(8))}. Give the full name.");
        var bases = Svc.Data.GetExcelSheet<ENpcBase>();
        uint Area(uint territory) => zones.GetRowOrDefault(territory)?.PlaceNameZone.RowId ?? 0;
        var candidates = matches.Select(m =>
        {
            var territory = Placed(m.Id) ? Places.Value[m.Id].Territory : 0;
            return new Maps.NpcCandidate(m.Id, territory, territory == 0 ? 0 : Area(territory),
                bases.GetRowOrDefault(m.Id)?.ENpcData.Select(d => d.RowId).Where(d => d != 0).ToList() ?? [], quests is null || Live(m.Id, quests));
        }).ToList();
        var pick = Maps.NpcPick.Best(candidates, preferTerritory, Area(preferTerritory))!;
        var best = matches.First(m => m.Id == pick.Id);
        var display = char.ToUpperInvariant(best.Name[0]) + best.Name[1..];
        if (Maps.NpcPick.UnplacedTies(candidates, pick) is { Count: > 0 } ties)
            return new NpcFound(display, null, [pick.Id, .. ties.Select(t => t.Id)]);
        if (Locate(best.Id, display) is not { } spot)
            return new NpcFound(display, new NavigationTools.NpcSpot(best.Id, display, 0, 0, default, false), []);
        // The game shows one NPC of several on a spot per story stage: whichever can be talked to is the one.
        var copies = matches.Where(m => m.Id != best.Id && m.Name.Equals(best.Name, StringComparison.OrdinalIgnoreCase) &&
                                        Places.Value.TryGetValue(m.Id, out var p) && p.Territory == spot.Territory &&
                                        Vector3.Distance(p.Position, spot.Position) <= SameSpotRange).Select(m => m.Id).ToList();
        return new NpcFound(display, copies.Count > 0 ? spot with { SameSpot = copies } : spot, []);
    }

    /// <summary>The NPC <see cref="Find"/> picks, or null when it finds none or only a guess among several.</summary>
    public static NavigationTools.NpcSpot? FindNpc(string name, uint preferTerritory, string? zone = null, IQuestProgress? quests = null) =>
        Find(name, preferTerritory, zone, quests)?.Spot;

    /// <summary>How close two NPCs of a name stand to count as one spot, in yalms.</summary>
    private const float SameSpotRange = 2f;

    // ---------------------------------------------------------------- the story

    private const uint StoryKind = 0x1A, ArrayKind = 0x0D;

    /// <summary>The stories of each NPC whose own ENpcBase row has one (directly or in an array handler), with its ranges in each.</summary>
    private static readonly Lazy<Dictionary<uint, StoryPart[]>> Stories = new(BuildStories);

    /// <summary>Every quest a story step names.</summary>
    private static readonly Lazy<uint[]> StoryQuests = new(() => Stories.Value.Values.SelectMany(parts => parts).SelectMany(p => p.Steps)
        .SelectMany(s => s.Completed.Concat(s.Accepted.Select(a => a.Quest))).Distinct().ToArray());

    /// <summary>
    /// Reads the stories now, away from the framework thread, so the first story check there does not stall the game (a few hundred ms
    /// over every NPC). Every async path that checks NPCs awaits it first; background builds call <see cref="Load"/>.
    /// </summary>
    public static Task Warm() => Stories.IsValueCreated ? Task.CompletedTask : Task.Run(Load);

    /// <summary>Reads the stories and where NPCs stand on this thread, if not done yet. Not on the framework thread.</summary>
    public static void Load()
    {
        _ = Stories.Value;
        _ = Places.Value;
    }

    /// <summary>The player's quests, read live from the game. Framework thread.</summary>
    public static IQuestProgress Quests { get; } = new LiveQuests();

    /// <summary>The quests the stories ask about, read now, for deciding away from the framework thread. Framework thread.</summary>
    public static unsafe QuestSnapshot Snapshot()
    {
        var done = StoryQuests.Value.Where(q => QuestManager.IsQuestComplete(q)).ToHashSet();
        var on = new Dictionary<uint, byte>();
        var qm = QuestManager.Instance();
        if (qm != null)
            foreach (ref var q in qm->NormalQuests)
                if (q.QuestId != 0) on[q.QuestId + 65536u] = QuestManager.GetQuestSequence(q.QuestId);
        return new QuestSnapshot(done, on);
    }

    /// <summary>Whether the story has put the NPC up for the player (an NPC in no story always is).</summary>
    public static bool Live(uint npcId, IQuestProgress quests) => !Stories.Value.TryGetValue(npcId, out var parts) || StoryGate.Live(parts, quests);

    /// <summary>"Agora Merchant is there only after you finish "Endwalker"": why the story has not put the NPC up; null when it has.</summary>
    public static string? NotThere(uint npcId, IQuestProgress quests) =>
        Stories.Value.TryGetValue(npcId, out var parts) && StoryGate.Why(parts, quests, QuestName) is { } why ? $"{Name(npcId)} {why}" : null;

    /// <summary>For an NPC and its copies on one spot: null when one of them is up, else why the first is not.</summary>
    public static string? NotThere(IEnumerable<uint> npcIds, IQuestProgress quests)
    {
        string? first = null;
        foreach (var id in npcIds)
        {
            if (NotThere(id, quests) is not { } why) return null;
            first ??= why;
        }
        return first;
    }

    /// <summary>
    /// What the story says about whether a loaded NPC can be targeted: null when it does not say (an NPC in no story, or one with nothing
    /// but its story and quests, which other rules decide). Framework thread.
    /// </summary>
    public static bool? ExpectTargetable(uint npcId, IQuestProgress quests) =>
        Stories.Value.ContainsKey(npcId) && Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(npcId) is { } row
        && row.ENpcData.Any(d => d.RowId != 0 && d.RowId >> 16 is not (StoryKind or QuestKind))
            ? Live(npcId, quests) : null;

    private const uint QuestKind = 0x1;

    private static string QuestName(uint quest) => Excel.QuestName(quest) ?? $"quest {quest}";

    private sealed class LiveQuests : IQuestProgress
    {
        public bool IsComplete(uint quest) => QuestManager.IsQuestComplete(quest);

        public unsafe byte Sequence(uint quest)
        {
            var qm = QuestManager.Instance();
            return qm != null && qm->IsQuestAccepted(quest) ? QuestManager.GetQuestSequence(quest) : (byte)0;
        }
    }

    /// <summary>
    /// The stories behind each NPC, as the client attaches them: only from the NPC's own row (being listed in another story does nothing).
    /// A story that does not list the NPC is left out, so the NPC counts as up rather than wrongly missing. Sheets that cannot be read
    /// (a patch changed them) leave every NPC counted as up, so buying and travel go on as before the story check.
    /// </summary>
    private static Dictionary<uint, StoryPart[]> BuildStories()
    {
        try { return ReadStories(); }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[MCP] The story sheets could not be read: every NPC counts as there.");
            return [];
        }
    }

    private static Dictionary<uint, StoryPart[]> ReadStories()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var sheet = Svc.Data.GetExcelSheet<Story>();
        var arrays = Svc.Data.GetExcelSheet<ArrayEventHandler>();
        var stories = new Dictionary<uint, (List<StoryStep> Steps, ILookup<uint, StoryRange> Ranges)?>();
        (List<StoryStep> Steps, ILookup<uint, StoryRange> Ranges)? Read(uint id)
        {
            if (stories.TryGetValue(id, out var known)) return known;
            if (sheet.GetRowOrDefault(id) is not { } row) return stories[id] = null;
            var steps = StoryGate.Usable(row.StoryDefine.Select(d => new StoryStep(d.Sequence,
                d.CompletedQuest.Select(q => q.RowId).Where(q => q != 0).ToList(), d.CompletedQuestOperator,
                d.AcceptedQuest.Select((q, i) => new QuestAtStep(q.RowId, d.AcceptedQuestSequence[i])).Where(a => a.Quest != 0).ToList(),
                d.AcceptedQuestOperator)));
            var ranges = row.StoryListener.Where(l => l.Listener.RowId != 0)
                .ToLookup(l => l.Listener.RowId, l => new StoryRange(l.SequenceBegin, l.SequenceEnd));
            return stories[id] = (steps, ranges);
        }

        var gates = new Dictionary<uint, StoryPart[]>();
        foreach (var npc in Svc.Data.GetExcelSheet<ENpcBase>())
        {
            var own = new List<uint>();
            foreach (var data in npc.ENpcData)
            {
                if (data.RowId >> 16 == StoryKind) own.Add(data.RowId);
                else if (data.RowId >> 16 == ArrayKind && arrays.GetRowOrDefault(data.RowId) is { } array)
                    own.AddRange(array.Data.Select(d => d.RowId).Where(d => d >> 16 == StoryKind));
            }
            var parts = own.Distinct().Select(Read).OfType<(List<StoryStep> Steps, ILookup<uint, StoryRange> Ranges)>()
                .Where(s => s.Ranges.Contains(npc.RowId))
                .Select(s => new StoryPart(s.Steps, s.Ranges[npc.RowId].ToList())).ToArray();
            if (parts.Length > 0) gates[npc.RowId] = parts;
        }
        Svc.Log.Information($"[MCP] Story gates read in {watch.ElapsedMilliseconds} ms: {gates.Count} NPCs.");
        return gates;
    }

    private static Dictionary<uint, (uint, uint, Vector3)> BuildPlaces()
    {
        var places = new Dictionary<uint, (uint, uint, Vector3)>();
        foreach (var level in Svc.Data.GetExcelSheet<Level>())
            if (level.Type == 8 && level.Object.RowId != 0 && level.Territory.RowId != 0)
                places.TryAdd(level.Object.RowId, (level.Territory.RowId, level.Map.RowId, new Vector3(level.X, level.Y, level.Z)));
        return places;
    }
}

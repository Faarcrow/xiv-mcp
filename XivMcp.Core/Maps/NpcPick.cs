using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Maps;

/// <summary>
/// One NPC of a name: where the game places it (its zone, and the area the zone belongs to, e.g. Ishgard for Fortemps Manor and the
/// Pillars; 0 and 0 when the Level sheet does not place it, as for many town NPCs that only the zone's layout has), and what its
/// ENpcData lists (quests, talk, shops, a door, ...). <paramref name="Live"/>: the story has put it up for the player (<see cref="StoryGate"/>;
/// true for an NPC in no story).
/// </summary>
public sealed record NpcCandidate(uint Id, uint Territory, uint Area, IReadOnlyList<uint> Data, bool Live = true);

/// <summary>
/// Which of several NPCs with the same name to go to. Many names are placed in several zones (over a thousand): a quest puts copies
/// of an NPC where its story happens, and those copies only show while the quest asks for them. Their ENpcData lists quests and
/// nothing else, so the NPC that also does something else (talks, sells, plays Triple Triad, opens a door) is the one that stands
/// there for good.
/// </summary>
public static class NpcPick
{
    private const uint QuestHandler = 1; // EventHandlerType of a Quest row: the high 16 bits of its id

    /// <summary>
    /// The NPC to go to: one that stands there for good, the story having put it up for the player (story copies of an NPC take turns,
    /// like Eulmore's two Aymarks on one spot), then one the story has not put up yet (going there is refused, saying which quest does),
    /// then a quest copy; then the nearest (in the player's zone, then in the player's area, then anywhere placed, then unplaced), then
    /// the one with the most data. Two NPCs that both stand there for good share a name too (two House Fortemps guards, in the Pillars
    /// and in Coerthas): then only nearness decides.
    /// </summary>
    public static NpcCandidate? Best(IEnumerable<NpcCandidate> candidates, uint playerTerritory, uint playerArea) =>
        candidates.OrderBy(c => OnlyQuests(c) ? 2 : c.Live ? 0 : 1)
                  .ThenBy(c => c.Territory == 0 ? 3 : c.Territory == playerTerritory ? 0 : playerArea != 0 && c.Area == playerArea ? 1 : 2)
                  .ThenByDescending(c => c.Data.Count)
                  .FirstOrDefault();

    /// <summary>
    /// When the best NPC is one the game data does not place: the other unplaced NPCs as good as it (both up or both not, and both stand
    /// there for good, or both are quest copies). Going to one of them would be a guess, as nothing says which is nearer. Empty when the
    /// pick is sure.
    /// </summary>
    public static IReadOnlyList<NpcCandidate> UnplacedTies(IEnumerable<NpcCandidate> candidates, NpcCandidate best) =>
        best.Territory != 0 ? []
        : candidates.Where(c => c.Id != best.Id && c.Territory == 0 && c.Live == best.Live && OnlyQuests(c) == OnlyQuests(best)).ToList();

    /// <summary>An NPC whose data lists only quests (or nothing): a copy that appears during a quest.</summary>
    public static bool OnlyQuests(NpcCandidate c) => c.Data.All(d => d >> 16 == QuestHandler);
}

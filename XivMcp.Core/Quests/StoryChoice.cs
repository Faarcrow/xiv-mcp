using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Quests;

/// <summary>
/// Story quests the player chooses between: quests that shut each other out once one is done (the Quest sheet's QuestLock, either
/// way), such as the Qitari's Third Stela (A Famine for Fishmen or A Feast for Fishmen), two versions of the society's history.
/// Taking one is a permanent story choice, so it is the player's.
/// </summary>
public static class StoryChoice
{
    public static bool Exclusive(QuestInfo a, QuestInfo b) => a.Id != b.Id && (a.Locks.Contains(b.Id) || b.Locks.Contains(a.Id));

    /// <summary>
    /// The choice a story quest is part of: the quest and those its QuestLock names, when they shut each other out (empty when it is
    /// part of none). Repeatable quests (dailies) never are a choice.
    /// </summary>
    public static IReadOnlyList<QuestInfo> ChoiceOf(QuestInfo quest, System.Func<uint, QuestInfo?> find) =>
        quest.Repeatable ? []
            : Groups([quest, .. quest.Locks.Select(find).OfType<QuestInfo>()]).FirstOrDefault(g => g.Any(q => q.Id == quest.Id)) ?? [];

    /// <summary>The groups of quests among <paramref name="quests"/> that shut each other out, each in the order given (two or more).</summary>
    public static IReadOnlyList<IReadOnlyList<QuestInfo>> Groups(IEnumerable<QuestInfo> quests)
    {
        var list = quests.DistinctBy(q => q.Id).ToList();
        var groups = new List<List<QuestInfo>>();
        foreach (var quest in list)
        {
            var joined = groups.Where(g => g.Any(q => Exclusive(q, quest))).ToList();
            var group = new List<QuestInfo> { quest };
            foreach (var g in joined)
            {
                group.InsertRange(0, g);
                groups.Remove(g);
            }
            groups.Add(group);
        }
        return [.. groups.Where(g => g.Count >= 2).Select(g => (IReadOnlyList<QuestInfo>)[.. list.Where(g.Contains)])];
    }
}

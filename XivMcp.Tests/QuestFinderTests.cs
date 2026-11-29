using XivMcp.Quests;

namespace XivMcp.Tests;

public class QuestFinderTests
{
    private static readonly QuestFacts Pirates = new(new QuestInfo(65781, "It's Probably Pirates") { Kind = QuestKind.MainScenario, Level = 15 })
    {
        Expansion = "A Realm Reborn", Area = "Limsa Lominsa", Zone = "Limsa Lominsa Upper Decks", Gil = 668,
        Unlocks = [new("duty", "Sastasha")], Complete = true,
    };

    private static readonly QuestFacts Raiders = new(new QuestInfo(69239, "Raiders of the Lost Pork") { Kind = QuestKind.AlliedSociety, Level = 80, Repeatable = true })
    {
        Expansion = "Shadowbringers", Area = "Il Mheg", Zone = "Il Mheg", Items = ["Pixie Seed"], Accepted = true,
    };

    private static readonly QuestFacts Side = new(new QuestInfo(70100, "A Sidequest in Limsa") { Kind = QuestKind.Sidequests, Level = 20 })
    {
        Expansion = "A Realm Reborn", Area = "Limsa Lominsa", Zone = "Lower La Noscea", Unlocks = [new("emote", "Pirate Salute")],
    };

    private static IEnumerable<string> Find(QuestFilter filter) => new[] { Pirates, Raiders, Side }.Where(filter.Matches).Select(f => f.Quest.Name);

    [Fact]
    public void No_filter_finds_everything() => Assert.Equal(3, Find(new()).Count());

    [Fact]
    public void Filters_by_kind_expansion_zone_and_level()
    {
        Assert.Equal(["A Sidequest in Limsa"], Find(new() { Kind = QuestKind.Sidequests }));
        Assert.Equal(["Raiders of the Lost Pork"], Find(new() { Expansion = "shadow" }));
        // The journal's area or the giver's zone.
        Assert.Equal(["It's Probably Pirates", "A Sidequest in Limsa"], Find(new() { Zone = "Limsa" }));
        Assert.Equal(["A Sidequest in Limsa"], Find(new() { Zone = "Lower La Noscea" }));
        Assert.Equal(["It's Probably Pirates", "A Sidequest in Limsa"], Find(new() { MaxLevel = 50 }));
        Assert.Equal(["Raiders of the Lost Pork"], Find(new() { MinLevel = 50 }));
    }

    [Fact]
    public void Filters_by_the_characters_state()
    {
        Assert.Equal(["It's Probably Pirates"], Find(new() { State = "complete" }));
        Assert.Equal(["Raiders of the Lost Pork"], Find(new() { State = "accepted" }));
        Assert.Equal(["Raiders of the Lost Pork", "A Sidequest in Limsa"], Find(new() { State = "not_complete" }));
        // Questionable judges the rest; what is done or in the journal is never asked about.
        Assert.Equal(["A Sidequest in Limsa"], Find(new() { State = "available" }));
        // A daily done on an earlier day can be taken again.
        var daily = Raiders with { Accepted = false, Complete = true };
        Assert.True(new QuestFilter { State = "available" }.Matches(daily));
    }

    [Fact]
    public void Filters_by_what_it_unlocks_or_rewards()
    {
        Assert.Equal(["It's Probably Pirates", "A Sidequest in Limsa"], Find(new() { Unlocks = "any" }));
        Assert.Equal(["It's Probably Pirates"], Find(new() { Unlocks = "duty" }));
        Assert.Equal(["A Sidequest in Limsa"], Find(new() { Unlocks = "salute" }));
        Assert.Equal(["It's Probably Pirates"], Find(new() { Reward = "gil" }));
        Assert.Equal(["Raiders of the Lost Pork"], Find(new() { Reward = "seed" }));
    }

    [Fact]
    public void Every_filter_given_has_to_match() =>
        Assert.Empty(Find(new() { Zone = "Limsa", State = "accepted" }));
}

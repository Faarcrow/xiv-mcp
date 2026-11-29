using System.Text.Json.Nodes;
using XivMcp.Quests;

namespace XivMcp.Tests;

public class WatchListTests
{
    private static readonly QuestInfo Msq = new(70000, "A Dream of Home") { Kind = QuestKind.MainScenario };
    private static readonly QuestInfo Side = new(70001, "Raiders of the Lost Pork") { Kind = QuestKind.Sidequests };
    private static readonly QuestInfo Stela = new(69500, "A Famine for Fishmen") { Kind = QuestKind.AlliedSociety, Society = 13 };
    private static readonly QuestInfo Daily = new(69400, "The Qitari Book of Records") { Kind = QuestKind.AlliedSociety, Society = 13, Repeatable = true };

    private static WatchList Kinds(params QuestKind[] kinds) => new(kinds.ToHashSet(), new HashSet<uint>(), false);

    [Fact]
    public void Watch_the_main_scenario_skip_the_side_quests_or_the_other_way_round()
    {
        Assert.True(Kinds(QuestKind.MainScenario).Watches(Msq));
        Assert.False(Kinds(QuestKind.MainScenario).Watches(Side));
        Assert.True(Kinds(QuestKind.Sidequests).Watches(Side));
        Assert.False(Kinds(QuestKind.Sidequests).Watches(Msq));
    }

    [Fact]
    public void A_kind_covers_its_story_quests_not_its_dailies()
    {
        Assert.True(Kinds(QuestKind.AlliedSociety).Watches(Stela));
        Assert.False(Kinds(QuestKind.AlliedSociety).Watches(Daily));
        Assert.False(new WatchList(new HashSet<QuestKind>(), new HashSet<uint>(), true).Watches(Daily));
        Assert.True(new WatchList(new HashSet<QuestKind>(), new HashSet<uint> { Daily.Id }, false).Watches(Daily));
    }

    [Fact]
    public void Nothing_is_watched_unless_asked()
    {
        Assert.False(WatchList.None.Any);
        Assert.False(WatchList.None.Watches(Msq));
        Assert.True(new WatchList(new HashSet<QuestKind>(), new HashSet<uint>(), true).Watches(Side));
    }

    [Fact]
    public void Kinds_are_named_as_players_say_them()
    {
        Assert.Equal(QuestKind.MainScenario, QuestKinds.Parse("MSQ"));
        Assert.Equal(QuestKind.MainScenario, QuestKinds.Parse("main_scenario"));
        Assert.Equal(QuestKind.Sidequests, QuestKinds.Parse("side quests"));
        Assert.Equal(QuestKind.AlliedSociety, QuestKinds.Parse("beast tribe"));
        Assert.Equal(QuestKind.ClassJob, QuestKinds.Parse("class & job"));
        Assert.Null(QuestKinds.Parse("Raiders of the Lost Pork"));
        Assert.Equal(QuestKind.AlliedSociety, QuestKinds.OfSection(5));
        Assert.Null(QuestKinds.OfSection(8)); // levequests
    }

    [Fact]
    public void A_watch_list_goes_into_a_job_step_and_back_by_name()
    {
        var json = new WatchList(new HashSet<QuestKind> { QuestKind.MainScenario }, new HashSet<uint> { 69500 }, false).ToJson();
        Assert.Equal(["main_scenario", "69500"], json.Select(n => n!.ToString()));
    }
}

public class ManagedProfileTests
{
    [Fact]
    public void Without_a_profile_of_the_players_it_only_changes_what_watching_needs()
    {
        var patches = JsonNode.Parse(ManagedProfile.Build("", ManagedProfile.WatchSettings()))!.AsObject();
        Assert.Single(patches);
        Assert.Single(patches["General"]!.AsObject());
        Assert.True(patches["General"]!["DontSkipCutscenes"]!.GetValue<bool>());
    }

    [Fact]
    public void It_starts_from_the_players_profile_and_keeps_the_rest_of_it()
    {
        const string player = """{"General":{"CombatJob":"BLM","DontSkipCutscenes":false},"Duties":{"RunUnsynced":true}}""";
        var patches = JsonNode.Parse(ManagedProfile.Build(player, ManagedProfile.WatchSettings()))!.AsObject();
        Assert.Equal("BLM", patches["General"]!["CombatJob"]!.GetValue<string>());
        Assert.True(patches["General"]!["DontSkipCutscenes"]!.GetValue<bool>());
        Assert.True(patches["Duties"]!["RunUnsynced"]!.GetValue<bool>());
    }

    [Fact]
    public void A_profile_it_cannot_read_is_left_out()
    {
        var patches = JsonNode.Parse(ManagedProfile.Build("not json", ManagedProfile.WatchSettings()))!.AsObject();
        Assert.Single(patches);
        Assert.Equal("XIV MCP (managed)", ManagedProfile.Name);
    }
}

public class ChoiceOfferTests
{
    private static readonly QuestInfo Famine = new(69503, "A Famine for Fishmen") { Issuer = 1032650 };
    private static readonly QuestInfo Feast = new(69504, "A Feast for Fishmen") { Issuer = 1032651 };

    [Fact]
    public void The_player_is_taken_to_the_other_giver_after_leaving_one_without_a_quest()
    {
        var offer = new ChoiceOffer([Famine, Feast]);
        Assert.Equal(Famine, offer.Current);
        Assert.Equal(OfferStep.Wait, offer.Next(taken: false, talkingToGiver: false, inConversation: false));
        Assert.Equal(OfferStep.Wait, offer.Next(false, true, true));
        Assert.Equal(OfferStep.Wait, offer.Next(false, false, false));
        Assert.Equal(OfferStep.Next, offer.Next(false, false, false));
        Assert.Equal(Feast, offer.Current);
        offer.Next(false, true, true);
        offer.Next(false, false, false);
        Assert.Equal(OfferStep.Next, offer.Next(false, false, false));
        Assert.Equal(Famine, offer.Current);
    }

    [Fact]
    public void Another_conversation_in_between_does_not_count_as_leaving()
    {
        var offer = new ChoiceOffer([Famine, Feast]);
        offer.Next(false, true, true);
        Assert.Equal(OfferStep.Wait, offer.Next(false, false, true));
        Assert.Equal(OfferStep.Wait, offer.Next(false, false, false));
        Assert.Equal(OfferStep.Next, offer.Next(false, false, false));
    }

    [Fact]
    public void Taking_either_quest_ends_it()
    {
        var offer = new ChoiceOffer([Famine, Feast]);
        Assert.Equal(OfferStep.Taken, offer.Next(true, true, true));
    }

    [Fact]
    public void With_one_giver_for_both_the_player_stays_there()
    {
        var offer = new ChoiceOffer([Famine, Feast with { Issuer = Famine.Issuer }]);
        offer.Next(false, true, true);
        offer.Next(false, false, false);
        Assert.Equal(OfferStep.Wait, offer.Next(false, false, false));
        Assert.Equal(Famine, offer.Current);
    }
}

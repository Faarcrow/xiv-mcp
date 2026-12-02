using XivMcp.Quests;

namespace XivMcp.Tests;

public class DailiesTests
{
    // As Questionable 16.0.0.8 writes them (DailiesPlan.PreviewJson / Result).
    private const string Preview =
        """{"StopReason":null,"RankUps":["3826","3827"],"Planned":["3916","3917","3918"],"Unfinished":{},"NotAccepted":{"3703":"Needs Botanist 80."},"Societies":{"Qitari":"Society is not unlocked."}}""";

    private static string Result(bool finished, string done, string unfinished = "{}", string rankUps = "[]") =>
        "{\"Finished\":" + (finished ? "true" : "false") + ",\"StopReason\":\"" + (finished ? "Dailies finished" : "ESC pressed") +
        "\",\"Done\":" + done + ",\"RankUps\":" + rankUps + ",\"Unfinished\":" + unfinished + ",\"NotAccepted\":{},\"Societies\":{}}";

    [Fact]
    public void Reads_the_preview()
    {
        var preview = DailiesPreview.Parse(Preview)!;
        Assert.Null(preview.StopReason);
        Assert.Equal([3826, 3827], preview.RankUps.Select(i => (int)i));
        Assert.Equal([3916, 3917, 3918], preview.Planned.Select(i => (int)i));
        Assert.Equal("Needs Botanist 80.", preview.NotAccepted[3703]);
        Assert.Equal("Society is not unlocked.", preview.Societies["Qitari"]);
    }

    [Fact]
    public void No_preview_or_result_is_null()
    {
        Assert.Null(DailiesPreview.Parse(""));
        Assert.Null(DailiesPreview.Parse("not json"));
        Assert.Null(DailiesOutcome.Parse(null));
    }

    [Fact]
    public void Runs_add_up_after_the_player_stopped_one()
    {
        // Seen 2026-11-29: a stop after 6 dailies, a new start that did the last 3; each result covers its own start only.
        var tally = new DailiesTally();
        tally.Add(DailiesOutcome.Parse(Result(false, """["3916","3917","3918","3703","3704","3705"]""", """{"3118":""}"""))!);
        tally.Add(DailiesOutcome.Parse(Result(true, """["3117","3118","3119"]"""))!);
        Assert.Equal(2, tally.Runs);
        Assert.Equal(9, tally.Done.Count);
        Assert.Empty(tally.Unfinished);
        Assert.Equal("Dailies finished", tally.LastStopReason);
    }

    [Fact]
    public void A_quest_finished_after_the_daily_reset_counts_as_done()
    {
        // Handed in after the reset, Do dailies listed it as left ("Daily quest is no longer accepted").
        var tally = new DailiesTally();
        tally.Add(DailiesOutcome.Parse(Result(false, """["3916"]""", """{"3069":""}"""))!);
        tally.MarkDone([3069, 3916]);
        Assert.Equal([3916, 3069], tally.Done);
        Assert.Empty(tally.Unfinished);
    }

    [Fact]
    public void The_tally_survives_the_step_memory()
    {
        var tally = new DailiesTally();
        tally.Add(DailiesOutcome.Parse(Result(false, """["3916"]""", """{"3917":"Stuck"}""", """["3826"]"""))!);
        var back = DailiesTally.FromJson(System.Text.Json.Nodes.JsonNode.Parse(tally.ToJson().ToJsonString())!.AsObject());
        Assert.Equal(1, back.Runs);
        Assert.Equal([3916], back.Done.Select(i => (int)i));
        Assert.Equal([3826], back.RankUps.Select(i => (int)i));
        Assert.Equal("Stuck", back.Unfinished[3917]);
        Assert.Equal("ESC pressed", back.LastStopReason);
        Assert.Equal(0, DailiesTally.FromJson(null).Runs);
    }

    [Fact]
    public void The_tally_survives_the_step_memory_without_a_round_trip_through_text()
    {
        // The job keeps step memory as JSON nodes (DeepClone), not as text: values keep the type they were set with.
        var tally = new DailiesTally();
        tally.Add(DailiesOutcome.Parse(Result(false, """["3916","3917"]""", rankUps: """["3826"]"""))!);
        var back = DailiesTally.FromJson((System.Text.Json.Nodes.JsonObject)tally.ToJson().DeepClone());
        Assert.Equal([3916, 3917], back.Done.Select(i => (int)i));
        Assert.Equal([3826], back.RankUps.Select(i => (int)i));
    }
}

public class StoryChoiceTests
{
    private static QuestInfo Q(uint id, params uint[] locks) => new(65536 + id, $"Quest {id}") { Locks = [.. locks.Select(l => 65536 + l)] };

    [Fact]
    public void Quests_that_shut_each_other_out_are_a_choice()
    {
        // The Third Stela: each locks the other.
        var groups = StoryChoice.Groups([Q(1), Q(2, 3), Q(3, 2), Q(4)]);
        Assert.Single(groups);
        Assert.Equal([65538u, 65539u], groups[0].Select(q => q.Id));
    }

    [Fact]
    public void A_lock_one_way_is_enough()
    {
        Assert.Single(StoryChoice.Groups([Q(2, 3), Q(3)]));
        Assert.True(StoryChoice.Exclusive(Q(3), Q(2, 3)));
    }

    [Fact]
    public void Quests_on_their_own_are_no_choice()
    {
        Assert.Empty(StoryChoice.Groups([Q(1), Q(2), Q(5, 9)]));
        Assert.False(StoryChoice.Exclusive(Q(2, 2), Q(2, 2)));
    }

    [Fact]
    public void The_quest_do_dailies_turns_to_brings_its_choice_with_it()
    {
        // Mid-run, after a rank-up: Do dailies turns to one of the two, and the other comes from its QuestLock.
        var quests = new[] { Q(2, 3), Q(3, 2) }.ToDictionary(q => q.Id);
        var choice = StoryChoice.ChoiceOf(Q(2, 3), id => quests.GetValueOrDefault(id));
        Assert.Equal([65538u, 65539u], choice.Select(q => q.Id));
    }

    [Fact]
    public void A_daily_or_a_quest_without_a_lock_is_no_choice()
    {
        Assert.Empty(StoryChoice.ChoiceOf(Q(1), _ => null));
        Assert.Empty(StoryChoice.ChoiceOf(Q(2, 3) with { Repeatable = true }, _ => Q(3, 2)));
        Assert.Empty(StoryChoice.ChoiceOf(Q(2, 3), _ => null));
    }
}

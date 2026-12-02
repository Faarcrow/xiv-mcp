using XivMcp.Quests;

namespace XivMcp.Tests;

public class SetAsideTests
{
    [Fact]
    public void A_quest_left_at_its_duty_step_for_another_is_set_aside()
    {
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, SetAsideWatch.DutyStep, "Sastasha");
        watch.Step("1300", 1, "Interact", null);
        Assert.True(watch.IsSetAside("1234", 3, "1300"));
        Assert.Equal("Sastasha", watch.Comment("1234"));
    }

    [Fact]
    public void Questionable_stopping_with_only_that_quest_left_counts_too()
    {
        // "No quest active": no step change follows, Questionable is on no quest.
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, SetAsideWatch.DutyStep, null);
        Assert.True(watch.IsSetAside("1234", 3, null));
    }

    [Fact]
    public void A_duty_questionable_runs_keeps_the_quest_current()
    {
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, SetAsideWatch.DutyStep, null);
        Assert.False(watch.IsSetAside("1234", 3, "1234"));
    }

    [Fact]
    public void Once_the_duty_is_done_the_quest_is_not_set_aside_any_more()
    {
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, SetAsideWatch.DutyStep, null);
        Assert.False(watch.IsSetAside("1234", 4, "1300"));
        watch.Step("1234", 4, "Interact", null);
        Assert.False(watch.IsSetAside("1234", 4, "1300"));
    }

    [Fact]
    public void A_logout_forgets_them_as_questionable_does()
    {
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, SetAsideWatch.DutyStep, "Sastasha");
        watch.Clear();
        Assert.False(watch.IsSetAside("1234", 3, null));
        Assert.Null(watch.Comment("1234"));
    }

    [Fact]
    public void Other_steps_are_never_set_aside()
    {
        var watch = new SetAsideWatch();
        watch.Step("1234", 3, "SinglePlayerDuty", null);
        Assert.False(watch.IsSetAside("1234", 3, "1300"));
        Assert.False(watch.IsSetAside("9999", 0, "1300"));
    }

    [Fact]
    public void The_message_names_each_quest_and_its_duty()
    {
        var one = SetAsideWatch.Message([("Shadow of Darkness", "The Tam-Tara Deepcroft")]);
        Assert.StartsWith("Questionable set Shadow of Darkness (the duty: The Tam-Tara Deepcroft) aside: its next step is a duty", one);
        var two = SetAsideWatch.Message([("A", "Sastasha"), ("B", null)]);
        Assert.Contains("A (the duty: Sastasha) and B aside: their next steps are duties", two);
        Assert.DoesNotMatch(@"(n't|'re|'ve|'ll|'d|(it|that|there|what)'s|I'm)", one + two);
    }
}

using XivMcp.Jobs;

namespace XivMcp.Tests;

public class FinallyStepsTests
{
    private enum State { Queued, Running, Done, Failed, Skipped }

    private sealed record Step(string Id, bool Finally = false, State State = State.Queued);

    private static List<string> Arrange(params Step[] steps) => FinallySteps.Arrange(steps, s => s.Finally).Select(s => s.Id).ToList();

    private static bool Unfinished(Step s) => s.State is State.Queued or State.Running or State.Failed;

    private static bool CleansUp(bool cancelling, params Step[] steps) => FinallySteps.CleansUp(steps, s => s.Finally, Unfinished, cancelling);

    [Fact]
    public void Finally_steps_run_last_in_the_order_they_came()
    {
        Assert.Equal(["switch", "replan", "back", "restore"],
            Arrange(new("back", true), new("switch"), new("restore", true), new("replan")));
    }

    [Fact]
    public void Steps_added_later_go_before_the_finally_steps()
    {
        // update_job append, or a step adding steps after itself: the change back still comes last.
        Assert.Equal(["switch", "replan", "buy", "present", "back"],
            Arrange(new("switch", State: State.Done), new("replan", State: State.Running), new("back", true), new("buy"), new("present")));
    }

    [Fact]
    public void Cancelling_runs_the_finally_steps_that_have_not_run()
    {
        Assert.True(CleansUp(false, new("buy", State: State.Running), new("present"), new("back", true)));
    }

    [Fact]
    public void Cancelling_while_a_finally_step_fails_or_runs_still_lets_it_finish()
    {
        // The job finished its other steps and is changing back: a cancel skips nothing and the change back goes on.
        Assert.True(CleansUp(false, new("present", State: State.Done), new("back", true, State.Running)));
        Assert.True(CleansUp(false, new("present", State: State.Done), new("back", true, State.Failed)));
    }

    [Fact]
    public void Cancelling_again_or_with_no_finally_step_left_stops_the_job()
    {
        Assert.False(CleansUp(true, new("present", State: State.Skipped), new("back", true, State.Running)));
        Assert.False(CleansUp(false, new("present"), new("back", true, State.Done)));
        Assert.False(CleansUp(false, new Step("present")));
    }

    [Fact]
    public void A_cancel_skips_the_other_steps_waiting_but_not_the_running_one_or_the_finally_steps()
    {
        var steps = new[] { new Step("got", State: State.Done), new Step("buy", State: State.Running), new Step("dye"), new Step("failed", State: State.Failed), new Step("back", true) };
        var skipped = FinallySteps.SkippedByCancel(steps, s => s.Finally, s => s.State is State.Queued or State.Failed).Select(s => s.Id);
        Assert.Equal(["dye", "failed"], skipped);
    }
}

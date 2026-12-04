using XivMcp.Mcp;

namespace XivMcp.Tests;

public class JobTasksTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 21, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_task_works_while_its_job_runs_and_completes_when_it_stops()
    {
        var book = new JobTasks();
        var r = book.Create(new ToolTask("abc12345", null), "claude-code 2.1.337", Now);
        Assert.StartsWith("xivtask-", r.TaskId);
        Assert.Equal(40, r.TaskId.Length); // 16 random bytes
        Assert.Equal("working", JobTasks.StateOf(r, "running", "2/5", false, Now).Status);
        Assert.Equal("working", JobTasks.StateOf(r, "queued", null, false, Now).Status);
        foreach (var stopped in new[] { "completed", "failed", "cancelled", "pending", "paused" })
        {
            var s = JobTasks.StateOf(r, stopped, null, false, Now);
            Assert.Equal("completed", s.Status); // the answer says how it ended: failed and pending jobs are tool results, not task failures
            Assert.True(s.Ended);
        }
    }

    [Fact]
    public void The_player_being_asked_shows_in_the_status_line() =>
        Assert.StartsWith("Waiting for the player", JobTasks.StateOf(new JobTasks().Create(new ToolTask("j", null), null, Now), "running", "1/2", true, Now).StatusMessage);

    [Fact]
    public void A_wait_with_a_limit_completes_when_it_runs_out()
    {
        var r = new JobTasks().Create(new ToolTask("j", Now.AddMinutes(1)), null, Now);
        Assert.Equal("working", JobTasks.StateOf(r, "running", null, false, Now.AddSeconds(59)).Status);
        Assert.Equal("completed", JobTasks.StateOf(r, "running", null, false, Now.AddSeconds(61)).Status);
    }

    [Fact]
    public void Cancelling_ends_the_wait_not_the_job()
    {
        var book = new JobTasks();
        var r = book.Create(new ToolTask("j", null), null, Now);
        Assert.True(book.Cancel(r.TaskId));
        Assert.Equal("cancelled", JobTasks.StateOf(book.Get(r.TaskId)!, "running", null, false, Now).Status);
        Assert.False(book.Cancel("xivtask-unknown"));
    }

    [Fact]
    public void A_gone_job_completes_its_task() =>
        Assert.Equal("completed", JobTasks.StateOf(new JobTasks().Create(new ToolTask("j", null), null, Now), null, null, false, Now).Status);

    [Fact]
    public void Records_survive_a_reload_and_old_ones_are_dropped()
    {
        var book = new JobTasks();
        var r = book.Create(new ToolTask("j", null), "opencode 2.4.3", Now);
        var old = new JobTaskRecord("xivtask-old", "k", Now.AddDays(-8), null, null);
        var reloaded = new JobTasks();
        reloaded.Load(JobTasks.Deserialize(JobTasks.Serialize([.. book.All, old])), Now);
        Assert.Equal(r, reloaded.Get(r.TaskId));
        Assert.Null(reloaded.Get("xivtask-old"));
        Assert.Empty(JobTasks.Deserialize("not json"));
    }

    [Fact]
    public void The_task_answer_has_every_field_the_extension_requires()
    {
        var r = new JobTasks().Create(new ToolTask("j", null), null, Now);
        var t = JobTasks.Task(r, JobTasks.StateOf(r, "running", "1/3", false, Now), Now.AddSeconds(5));
        foreach (var field in new[] { "taskId", "status", "createdAt", "lastUpdatedAt", "ttlMs", "pollIntervalMs" }) Assert.NotNull(t[field]);
        Assert.Equal(JobTasks.PollIntervalMs, t["pollIntervalMs"]!.GetValue<int>());
    }
}

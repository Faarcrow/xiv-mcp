using XivMcp.Jobs;

namespace XivMcp.Tests;

public class JobTimelineTests
{
    private static readonly DateTime T0 = new(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Working_time_adds_finished_steps_and_the_running_one_up_to_now()
    {
        var steps = new[]
        {
            new StepTiming(T0, T0.AddSeconds(30)),
            new StepTiming(T0.AddMinutes(1), T0.AddMinutes(3)),
            new StepTiming(T0.AddMinutes(5), null),   // running
            new StepTiming(null, null),               // queued
        };
        Assert.Equal(TimeSpan.FromSeconds(30 + 120 + 60), JobTimeline.Working(steps, T0.AddMinutes(6)));
    }

    [Fact]
    public void Working_time_ignores_clock_skew()
    {
        Assert.Equal(TimeSpan.Zero, JobTimeline.Working([new StepTiming(T0, T0.AddSeconds(-5))], T0));
    }

    [Fact]
    public void Elapsed_runs_until_now_or_until_the_job_ended()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), JobTimeline.Elapsed(T0, null, T0.AddMinutes(10)));
        Assert.Equal(TimeSpan.FromMinutes(4), JobTimeline.Elapsed(T0, T0.AddMinutes(4), T0.AddMinutes(10)));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59, "0:59")]
    [InlineData(61, "1:01")]
    [InlineData(3599, "59:59")]
    [InlineData(3600 + 125, "1:02:05")]
    [InlineData(26 * 3600, "26:00:00")]
    public void Clock_reads_like_a_stopwatch(int seconds, string expected)
    {
        Assert.Equal(expected, JobTimeline.Clock(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(42, "42s")]
    [InlineData(192, "3m 12s")]
    [InlineData(7500, "2h 05m")]
    [InlineData(97200, "1d 3h")]
    public void Compact_durations_keep_the_two_largest_units(int seconds, string expected)
    {
        Assert.Equal(expected, JobTimeline.Compact(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Log_lines_split_into_time_and_text()
    {
        Assert.Equal(("12:03:04", "Step s1: wait started."), JobTimeline.SplitLog("12:03:04 Step s1: wait started."));
        Assert.Equal(("", "no time here"), JobTimeline.SplitLog("no time here"));
    }

    [Fact]
    public void A_log_lines_time_is_todays_or_yesterdays_in_utc()
    {
        var now = new DateTime(2026, 12, 8, 0, 10, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 12, 8, 0, 5, 3, DateTimeKind.Utc), JobTimeline.LogMoment("00:05:03", now));
        // Written before midnight.
        Assert.Equal(new DateTime(2026, 12, 7, 23, 59, 0, DateTimeKind.Utc), JobTimeline.LogMoment("23:59:00", now));
        Assert.Null(JobTimeline.LogMoment("", now));
    }

    [Fact]
    public void Latest_progress_is_the_last_line_reported_by_that_step()
    {
        string[] log =
        [
            "12:00:00 Created with 2 step(s).",
            "12:00:01 Step farm: myplugin_farm started.",
            "12:00:05 farm: 3 kills",
            "12:00:09 farm: 7 kills",
            "12:00:10 other: 1 thing",
        ];
        Assert.Equal("7 kills", JobTimeline.LatestProgress(log, "farm"));
        Assert.Null(JobTimeline.LatestProgress(log, "missing"));
    }

    [Fact]
    public void A_resumed_step_shows_nothing_from_its_earlier_run()
    {
        string[] log =
        [
            "15:19:31 Step quests: do_quests started.",
            "16:02:22 quests: Questionable has not moved for 2 minutes on Clammed Up.",
            "16:02:25 Paused by stop_questing; resume_job to carry on.",
            "16:02:25 Step quests interrupted (paused).",
            "16:02:25 Step quests: recovery: closed Talk. The character is free.",
            "16:02:27 Resumed.",
            "16:02:27 Step quests: do_quests started.",
        ];
        Assert.Null(JobTimeline.LatestProgress(log, "quests"));
        Assert.Equal("On Clammed Up.", JobTimeline.LatestProgress([.. log, "16:03:00 quests: On Clammed Up."], "quests"));
    }

    [Theory]
    [InlineData(10, 0, 0)]
    [InlineData(10, 2, 0)]
    [InlineData(10, 6, 4)]
    [InlineData(10, -1, 8)]   // finished: keep only the last two
    [InlineData(2, -1, 0)]
    public void Earlier_steps_fold_away_leaving_two_before_the_current(int count, int current, int hidden)
    {
        Assert.Equal(hidden, JobTimeline.HiddenBefore(count, current));
    }
}

public class StepWindowTests
{
    [Theory]
    [InlineData(5, 2, 3, 1, 4)]    // the step before, the current one, the one after
    [InlineData(5, 0, 3, 0, 3)]    // at the start: the next two
    [InlineData(5, 4, 3, 2, 5)]    // at the end: the two before
    [InlineData(2, 1, 3, 0, 2)]    // fewer steps than room
    [InlineData(5, -1, 3, 2, 5)]   // the job is over: the last ones
    [InlineData(30, 10, 12, 6, 18)] // a long job: some before, more ahead
    [InlineData(30, 1, 12, 0, 12)]
    [InlineData(30, 29, 12, 18, 30)]
    public void The_window_keeps_the_current_step_in_view(int count, int current, int size, int start, int end)
    {
        Assert.Equal((start, end), XivMcp.Jobs.JobTimeline.StepWindow(count, current, size));
    }
}

public class WaitTimeTests
{
    private static readonly DateTime T0 = new(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_wait_for_seconds_ends_that_long_after_it_started()
    {
        var args = new System.Text.Json.Nodes.JsonObject { ["seconds"] = 90 };
        Assert.Equal(T0.AddSeconds(90), JobTimeline.WaitEnds("wait", args, T0));
    }

    [Fact]
    public void A_wait_until_a_time_ends_then()
    {
        var args = new System.Text.Json.Nodes.JsonObject { ["until"] = "2026-10-04T12:30:00Z" };
        Assert.Equal(T0.AddMinutes(30), JobTimeline.WaitEnds("wait", args, T0));
    }

    [Fact]
    public void A_gathering_session_ends_its_minutes_after_it_started()
    {
        var args = new System.Text.Json.Nodes.JsonObject { ["session_minutes"] = 52 };
        Assert.Equal(T0.AddMinutes(52), JobTimeline.WaitEnds("gather_until", args, T0));
    }

    [Fact]
    public void Gathering_without_a_session_has_no_end()
    {
        Assert.Null(JobTimeline.WaitEnds("gather_until", new System.Text.Json.Nodes.JsonObject { ["timeout_minutes"] = 60 }, T0));
    }

    [Fact]
    public void Other_tools_and_unreadable_waits_have_no_end()
    {
        Assert.Null(JobTimeline.WaitEnds("run_duty", new System.Text.Json.Nodes.JsonObject { ["seconds"] = 90 }, T0));
        Assert.Null(JobTimeline.WaitEnds("wait", new System.Text.Json.Nodes.JsonObject { ["until"] = "soon" }, T0));
        Assert.Null(JobTimeline.WaitEnds("wait", null, T0));
    }

    [Fact]
    public void Time_left_counts_down_to_the_end()
    {
        Assert.Equal("12m 30s left", JobTimeline.Left(T0.AddMinutes(12).AddSeconds(30), T0));
        Assert.Equal("1h 05m left", JobTimeline.Left(T0.AddMinutes(65), T0));
        Assert.Equal("done", JobTimeline.Left(T0, T0.AddSeconds(1)));
    }
}

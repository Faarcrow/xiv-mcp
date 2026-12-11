using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using XivMcp.Api;
using XivMcp.Jobs;
using XivMcp.Mcp;
using Xunit;

namespace XivMcp.Tests;

public class CallStatusTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

    private static (StatusSink Sink, List<string> Log, Func<DateTime> Now, Action<int> Advance) Make()
    {
        var now = T0;
        var log = new List<string>();
        var sink = new StatusSink(() => now) { Log = log.Add };
        return (sink, log, () => now, s => now = now.AddSeconds(s));
    }

    [Fact]
    public void A_helpers_line_shows_over_the_tools_own_and_goes_back_when_done()
    {
        var (sink, _, _, _) = Make();
        sink.Set(new StatusLine("Crafting Cordial (HQ)", 4, 12));
        using (var travel = sink.Push(new StatusLine("Travelling to Mowen's Merchant")))
        {
            Assert.Equal("Travelling to Mowen's Merchant", sink.Snapshot.Line?.Text);
            // The tool's own count keeps moving underneath.
            sink.Count(5, null);
            travel.Set("Flying to Mowen's Merchant · 120 y", activity: Activities.Ride);
            Assert.Equal(Activities.Ride, sink.Snapshot.Line?.Activity);
        }
        Assert.Equal(new StatusLine("Crafting Cordial (HQ)", 5, 12), sink.Snapshot.Line);
    }

    [Fact]
    public void A_nested_call_has_its_own_line_and_the_callers_comes_back()
    {
        var (sink, _, _, _) = Make();
        sink.Set(new StatusLine("Buying 3 items"));
        using (sink.Nest())
        {
            sink.Set(new StatusLine("Opening the retainer list"));
            Assert.Equal("Opening the retainer list", sink.Snapshot.Line?.Text);
        }
        Assert.Equal("Buying 3 items", sink.Snapshot.Line?.Text);
    }

    [Fact]
    public void A_handle_disposed_out_of_order_removes_only_its_line()
    {
        var (sink, _, _, _) = Make();
        var outer = sink.Push(new StatusLine("Outer"));
        var inner = sink.Push(new StatusLine("Inner"));
        outer.Dispose();
        Assert.Equal("Inner", sink.Snapshot.Line?.Text);
        inner.Dispose();
        inner.Dispose();
        Assert.Null(sink.Snapshot.Line);
    }

    [Fact]
    public void A_line_keeps_when_it_began_while_only_its_count_changes()
    {
        var (sink, _, _, advance) = Make();
        sink.Set(new StatusLine("Crafting", 1, 9));
        advance(30);
        sink.Set(new StatusLine("Crafting", 2, 9));
        Assert.Equal(T0, sink.Snapshot.LineSince);
        sink.Set(new StatusLine("Repairing"));
        Assert.Equal(T0.AddSeconds(30), sink.Snapshot.LineSince);
    }

    [Fact]
    public void A_warning_repeated_is_logged_once_and_keeps_its_start()
    {
        var (sink, log, _, advance) = Make();
        sink.Warn("Questionable hasn't moved on Clammed Up.", T0.AddMinutes(-2));
        advance(120);
        sink.Warn("Questionable hasn't moved on Clammed Up.");
        Assert.Equal(T0.AddMinutes(-2), sink.Snapshot.Warning?.Since);
        sink.ClearWarning();
        sink.ClearWarning();
        Assert.Null(sink.Snapshot.Warning);
        Assert.Equal(["Warning: Questionable hasn't moved on Clammed Up.", "Warning over: Questionable hasn't moved on Clammed Up."], log);
    }

    [Fact]
    public void Milestones_go_to_the_log_and_not_the_line()
    {
        var (sink, log, _, _) = Make();
        sink.Milestone("Crafted 999 Cordials");
        Assert.Null(sink.Snapshot.Line);
        Assert.Equal(["Crafted 999 Cordials"], log);
    }

    [Fact]
    public void Text_is_one_short_line_and_unknown_activities_are_dropped()
    {
        var (sink, _, _, _) = Make();
        sink.Set(new StatusLine("Line one\nline\ttwo" + new string('x', 400), -3, 0, " ", "dance"));
        var line = sink.Snapshot.Line!;
        Assert.StartsWith("Line one line twoxxx", line.Text);
        Assert.Equal(CallStatus.MaxText, line.Text.Length);
        Assert.EndsWith("…", line.Text);
        Assert.Equal(0, line.Done);
        Assert.Null(line.Total);
        Assert.Null(line.Unit);
        Assert.Null(line.Activity);
    }

    [Fact]
    public void Outside_a_call_status_does_nothing()
    {
        CallStatus.Current = null;
        CallStatus.Set("Crafting");
        using var pushed = CallStatus.Push("Travelling");
        pushed.Set("Flying");
        CallStatus.Warn("Stuck");
        CallStatus.Milestone("Done");
        Assert.Same(StatusHandle.None, pushed);
    }

    [Fact]
    public async Task The_status_follows_the_call_into_what_it_awaits()
    {
        var sink = new StatusSink();
        async Task Tool()
        {
            CallStatus.Current = sink;
            await Task.Run(() => CallStatus.Set("Inside a task")).ConfigureAwait(false);
            await Task.Yield();
            CallStatus.Count(3, 9);
        }
        await Tool();
        Assert.Equal(new StatusLine("Inside a task", 3, 9), sink.Snapshot.Line);
        // Set inside an awaited method, it doesn't leak back to the caller.
        Assert.Null(CallStatus.Current);
    }

    [Fact]
    public void The_player_reads_the_line_with_its_count()
    {
        Assert.Equal("Crafting Cordial (HQ) · 1,412 of 1,999", StatusText.Line(new StatusLine("Crafting Cordial (HQ)", 1412, 1999), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Clammed Up · 4 of 9 quests", StatusText.Line(new StatusLine("Clammed Up", 4, 9, "quests")));
        Assert.Equal("12 kills", StatusText.Count(12, null, "kills"));
        Assert.Equal("Questionable hasn't moved on Clammed Up · 25 min",
            StatusText.Warning(new StatusWarning("Questionable hasn't moved on Clammed Up.", T0), T0.AddMinutes(25.6)));
        Assert.Equal("Stuck · 40 s", StatusText.Warning(new StatusWarning("Stuck", T0), T0.AddSeconds(40)));
        Assert.Equal("Stuck · 2 h 05 min", StatusText.Warning(new StatusWarning("Stuck", T0), T0.AddMinutes(125)));
    }
}

public class ActivitiesTests
{
    [Theory]
    [InlineData("gather.mine", "gather")]
    [InlineData("gather", "work")]
    [InlineData("travel.teleport", "travel")]
    [InlineData("work", "idle")]
    [InlineData("idle", null)]
    public void An_activity_falls_back_to_its_parent(string id, string? parent) => Assert.Equal(parent, Activities.Parent(id));

    [Fact]
    public void Every_parent_of_a_known_activity_is_known()
    {
        foreach (var id in Activities.All)
            for (var p = Activities.Parent(id); p is not null; p = Activities.Parent(p))
                Assert.True(Activities.Known(p), $"{id} falls back to unknown {p}");
    }

    [Fact]
    public void A_plugin_may_name_a_known_activity_only()
    {
        var def = ToolDefinitionParser.Parse("""{ "name": "brewer_brew", "description": "Brews.", "readOnly": true, "activity": "craft" }""");
        Assert.Equal(Activities.Craft, def.Activity);
        Assert.Throws<ToolException>(() => ToolDefinitionParser.Parse("""{ "name": "brewer_brew", "description": "Brews.", "readOnly": true, "activity": "brew" }"""));
    }
}

public class TravelPhaseTests
{
    [Fact]
    public void A_trip_says_what_the_character_is_doing_on_the_way()
    {
        Assert.Equal(("Loading the zone, on the way to Mowen's Merchant", Activities.Zone),
            TravelPhase.Describe(new TravelLook(true, false, false, false, false, 50), "Mowen's Merchant"));
        Assert.Equal(("Teleporting, on the way to Mowen's Merchant", Activities.Teleport),
            TravelPhase.Describe(new TravelLook(false, true, false, false, false, null), "Mowen's Merchant"));
        Assert.Equal(("Flying to Mowen's Merchant · 120 y", Activities.Ride),
            TravelPhase.Describe(new TravelLook(false, false, true, true, true, 119.6f), "Mowen's Merchant"));
        Assert.Equal(("Riding to Mowen's Merchant", Activities.Ride),
            TravelPhase.Describe(new TravelLook(false, false, false, true, true, null), "Mowen's Merchant"));
        Assert.Equal(("Walking to Mowen's Merchant · 8 y", Activities.Walk),
            TravelPhase.Describe(new TravelLook(false, false, false, false, true, 8.2f), "Mowen's Merchant"));
        Assert.Equal(("Travelling to Mowen's Merchant", Activities.Walk),
            TravelPhase.Describe(new TravelLook(false, false, false, false, false, 0.5f), "Mowen's Merchant"));
    }
}

public class StallWatchWarningTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_stall_stays_until_the_character_moves_or_gets_busy()
    {
        var watch = new XivMcp.Quests.StallWatch(TimeSpan.FromMinutes(2));
        var here = new Vector3(10, 0, 10);
        Assert.False(watch.Stalled(T0, here, false));
        Assert.True(watch.Stalled(T0.AddMinutes(3), here, false));
        Assert.True(watch.StillStalled);
        // Counting again, still in the same spot: still stalled.
        Assert.False(watch.Stalled(T0.AddMinutes(3.5), here, false));
        Assert.True(watch.StillStalled);
        Assert.False(watch.Stalled(T0.AddMinutes(4), here + new Vector3(5, 0, 0), false));
        Assert.False(watch.StillStalled);

        Assert.True(watch.Stalled(T0.AddMinutes(7), here + new Vector3(5, 0, 0), false));
        Assert.False(watch.Stalled(T0.AddMinutes(7.5), here + new Vector3(5, 0, 0), true));
        Assert.False(watch.StillStalled);
    }
}

public class StepTitlesTests
{
    private static string? Title(string tool, string args) =>
        StepTitles.For(tool, (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(args)!, s => s == "21800" ? "Glamour Prism" : s);

    [Fact]
    public void A_step_reads_as_what_it_does()
    {
        Assert.Equal("Buy 5 Grade 6 Dark Matter", Title("buy_item", """{ "items": [{ "item": "Grade 6 Dark Matter", "quantity": 5 }] }"""));
        Assert.Equal("Buy Glamour Prism", Title("buy_item", """{ "items": ["21800"] }"""));
        Assert.Equal("Buy Cordial up to 20", Title("buy_item", """{ "items": [{ "item": "Cordial", "own": 20 }] }"""));
        Assert.Equal("Buy 3 items on the market board", Title("buy_from_market_board", """{ "items": [{ "item": "A" }, { "item": "B" }, { "item": 5 }] }"""));
        Assert.Equal("Do 9 quests", Title("do_quests", """{ "quests": ["69350", "69351", "68586", "68531", "68532", "68533", "69446", "69447", "69448"] }"""));
        Assert.Equal("Do Clammed Up", Title("do_quests", """{ "quests": ["Clammed Up"] }"""));
        Assert.Equal("Do dailies: Kojin, Dwarves", Title("do_quests", """{ "tribes": ["Kojin", "Dwarves"] }"""));
        Assert.Equal("Craft 999 Cordial", Title("craft_item", """{ "item": "Cordial", "amount": 999 }"""));
        Assert.Equal("Go to Mowen's Merchant", Title("navigate_to", """{ "destination": "npc", "name": "Mowen's Merchant" }"""));
        Assert.Equal("Go to a summoning bell", Title("navigate_to", """{ "destination": "summoning_bell" }"""));
        Assert.Equal("Wait 2m 00s", Title("wait", """{ "seconds": 120 }"""));
        Assert.Equal("Gather 2 items", Title("gather_until", """{ "items": [{ "item": "Cobalt Ore", "quantity": 20 }, { "item": "Iron Ore", "quantity": 5 }] }"""));
        Assert.Equal("Gather 20 Cobalt Ore", Title("gather_until", """{ "items": [{ "item": "Cobalt Ore", "quantity": 20 }] }"""));
        Assert.Equal("Meld 2 materia into the ring", Title("meld_materia", """{ "slot": "ring", "materia": ["Savage Might Materia X", 41762] }"""));
    }

    [Fact]
    public void Unexpected_arguments_give_no_title_and_unknown_tools_read_as_their_name()
    {
        Assert.Null(Title("craft_item", """{ "amount": "lots" }"""));
        Assert.Null(Title("buy_item", """{ "items": 5 }"""));
        Assert.Null(Title("myplugin_farm", "{}"));
        Assert.Equal("Craft item", StepTitles.Readable("craft_item"));
    }

    [Fact]
    public void Every_titled_tool_is_one_of_xiv_mcps()
    {
        foreach (var tool in StepTitles.Tools) Assert.True(ToolSummaries.For(tool) is not null, $"{tool} is not a tool");
    }
}

public class JobViewTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_steps_time_belongs_to_its_run()
    {
        Assert.Equal("1:23", JobView.StepTime(true, false, T0, null, null, T0.AddSeconds(83)));
        Assert.Equal("3m 12s left", JobView.StepTime(true, false, T0, null, T0.AddSeconds(200), T0.AddSeconds(8)));
        Assert.Equal("1m 03s", JobView.StepTime(false, true, T0, T0.AddSeconds(63), null, T0.AddHours(1)));
        Assert.Equal("<1s", JobView.StepTime(false, true, T0, T0.AddMilliseconds(400), null, T0.AddHours(1)));
        // Not run yet, or queued again after a try: no time.
        Assert.Null(JobView.StepTime(false, false, null, null, null, T0));
        Assert.Null(JobView.StepTime(false, false, T0, T0.AddSeconds(5), null, T0.AddMinutes(1)));
        // A resumed step's old end isn't this run's: no negative stopwatch.
        Assert.Equal("0:00", JobView.StepTime(true, false, T0, null, null, T0.AddSeconds(-1)));
    }

    [Fact]
    public void Time_left_is_exact_for_a_wait_and_estimated_from_a_steady_count()
    {
        var wait = new StatusSnapshot(new StatusLine("Waiting until 15:05", Ends: T0.AddMinutes(5)), null, T0);
        Assert.Equal("4m 00s left", JobView.TimeLeft(wait, T0.AddMinutes(1)));
        Assert.Null(JobView.TimeLeft(wait, T0.AddMinutes(6)));

        var crafting = new StatusSnapshot(new StatusLine("Crafting Cordial (HQ)", 412, 999), null, T0, new StatusCount(T0, 230));
        // 182 crafts in 9.5 minutes: 587 more take about 30.6 minutes.
        Assert.Equal("~31 min left", JobView.TimeLeft(crafting, T0.AddMinutes(9.5)));
        // Too early, or not moved enough: no guess.
        Assert.Null(JobView.TimeLeft(crafting, T0.AddSeconds(30)));
        Assert.Null(JobView.TimeLeft(crafting with { CountFrom = new StatusCount(T0, 411) }, T0.AddMinutes(9.5)));
        Assert.Null(JobView.TimeLeft(new StatusSnapshot(new StatusLine("Gathering", 4), null, T0, new StatusCount(T0, 0)), T0.AddMinutes(10)));
        Assert.Equal("2 h 05 min", JobView.Rough(TimeSpan.FromMinutes(125)));
        Assert.Equal("1 min", JobView.Rough(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void A_counting_steps_segment_fills_with_its_count()
    {
        Assert.Equal(1f, JobView.Fill(true, null));
        Assert.Equal(0.5f, JobView.Fill(false, new StatusLine("x", 5, 10)));
        Assert.Equal(0f, JobView.Fill(false, new StatusLine("x", 5)));
        Assert.Equal(1f, JobView.Fill(false, new StatusLine("x", 50, 10)));
    }

    [Fact]
    public void The_count_starts_over_on_a_new_line_or_total()
    {
        var now = T0;
        var sink = new StatusSink(() => now);
        sink.Set(new StatusLine("Crafting", 3, 10));
        now = now.AddMinutes(1);
        sink.Count(5, null);
        Assert.Equal(new StatusCount(T0, 3), sink.Snapshot.CountFrom);
        sink.Set(new StatusLine("Crafting", 6, 20));
        Assert.Equal(new StatusCount(now, 6), sink.Snapshot.CountFrom);
        now = now.AddMinutes(1);
        sink.Set(new StatusLine("Selling", 1, 4));
        Assert.Equal(new StatusCount(now, 1), sink.Snapshot.CountFrom);
        sink.Set(new StatusLine("Selling"));
        Assert.Null(sink.Snapshot.CountFrom);
    }
}

public class JobLogTests
{
    [Fact]
    public void A_line_repeated_back_to_back_is_one_entry()
    {
        string[] log =
        [
            "15:19:31 Step quests: do_quests started.",
            "15:37:44 quests: Questionable has not moved for 2 minutes on Clammed Up.",
            "15:39:47 quests: Questionable has not moved for 2 minutes on Clammed Up.",
            "15:41:51 quests: Questionable has not moved for 2 minutes on Clammed Up.",
            "16:02:25 Paused by stop_questing; resume_job to carry on.",
        ];
        var entries = JobLog.Collapse(log);
        Assert.Equal(3, entries.Count);
        Assert.Equal(new[] { "quests: Questionable has not moved for 2 minutes on Clammed Up." }, entries[1].Lines);
        Assert.Equal(("15:37:44", "15:41:51", 3), (entries[1].First, entries[1].Last, entries[1].Times));
        Assert.Equal("15:37:44 to 15:41:51, 3 times: quests: Questionable has not moved for 2 minutes on Clammed Up.", JobLog.Text(entries[1]));
        Assert.Equal("16:02:25 Paused by stop_questing; resume_job to carry on.", JobLog.Text(entries[2]));
    }

    [Fact]
    public void A_retry_cycle_that_repeats_is_one_entry()
    {
        var log = new List<string> { "13:50:00 Step quests interrupted (paused)." };
        var times = new[] { "13:57:42", "13:58:35", "13:58:55", "14:06:02" };
        foreach (var t in times)
            log.AddRange([$"{t} Step quests failed: Questionable did not start Do dailies.", $"{t} Step quests (do_quests) will be retried.",
                          $"{t} Resumed.", $"{t} Step quests: do_quests started."]);
        log.Add("14:32:51 Completed.");
        var entries = JobLog.Collapse(log);
        Assert.Equal(3, entries.Count);
        Assert.Equal(4, entries[1].Lines.Count);
        Assert.Equal(4, entries[1].Times);
        Assert.Equal("14:06:02", entries[1].Last);
        Assert.Equal(["13:50:00 Step quests interrupted (paused).", JobLog.Text(entries[1]), "14:32:51 Completed."], JobLog.Text(log, 5));
        Assert.Single(JobLog.Text(log, 1));
    }

    [Fact]
    public void Lines_that_differ_stay_apart()
    {
        string[] log = ["12:00:00 a", "12:00:01 b", "12:00:02 a", "12:00:03 c"];
        Assert.All(JobLog.Collapse(log), e => Assert.Equal(1, e.Times));
        Assert.Empty(JobLog.Collapse([]));
    }
}

public class WorkingTimeTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Every_run_of_a_step_counts()
    {
        // Ran 10 minutes, was paused, now runs again for 2.
        var resumed = new StepTiming(T0.AddMinutes(20), null, TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.FromMinutes(12), JobTimeline.Working([resumed], T0.AddMinutes(22)));
        // Paused again: both runs.
        var paused = new StepTiming(T0.AddMinutes(20), T0.AddMinutes(25), TimeSpan.FromMinutes(15));
        Assert.Equal(TimeSpan.FromMinutes(15), JobTimeline.Working([paused], T0.AddHours(1)));
        // Saved before runs were added up: its latest run.
        Assert.Equal(TimeSpan.FromMinutes(5), JobTimeline.Working([new StepTiming(T0, T0.AddMinutes(5))], T0.AddHours(1)));
    }
}

public class JobWordsTests
{
    [Theory]
    [InlineData("Paused from the overlay.", "Paused by you")]
    [InlineData("Paused in game.", "Paused by you")]
    [InlineData("Paused by the agent.", "Paused by your assistant")]
    [InlineData("Paused by a plugin.", "Paused by a plugin")]
    [InlineData("Paused by stop_questing; resume_job to carry on.", "Paused when Questionable was stopped")]
    [InlineData("You stopped Questionable, so the job is paused; resume_job carries on.", "Paused: you stopped Questionable")]
    [InlineData("Paused because the plugin was reloaded; resume_job to continue.", "Paused when XIV MCP was reloaded")]
    [InlineData("Paused because the plugin was unloaded; resume_job to continue.", "Paused when XIV MCP stopped")]
    [InlineData("Paused: the connection to the game server was lost (logout code 90002) during step deliver. It resumes by itself when the player logs back in as the same character; otherwise resume_job.",
                "Paused: connection lost, goes on when you log back in")]
    [InlineData("Paused: the connection to the game server was lost, and the player logged in as another character next; resume_job once the job's character is back in.",
                "Paused: connection lost, then another character")]
    [InlineData("Paused: the player logged out during step gather; resume_job once they are back in.", "Paused: you logged out")]
    [InlineData("Interrupted.", "Paused")]
    [InlineData(null, "Paused")]
    public void A_pause_says_who_paused_it(string? reason, string words) => Assert.Equal(words, JobWords.Paused(reason));
}

public class StepEditsTests
{
    // a done, b failed (current), c and d queued.
    private static readonly string[] Ids = ["a", "b", "c", "d"];
    private static readonly bool[] Open = [false, true, true, true];

    [Theory]
    [InlineData("b", null, 1)]   // before the failed step: the new steps run first
    [InlineData(null, "a", 1)]   // right after the last step that ran
    [InlineData(null, "c", 3)]
    [InlineData(null, "d", 4)]   // at the end
    public void New_steps_go_among_the_steps_still_to_come(string? before, string? after, int at) =>
        Assert.Equal(at, StepEdits.InsertAt(Ids, Open, before, after));

    [Fact]
    public void A_replaced_step_kept_as_history_frees_its_id()
    {
        // The new steps reuse "plan" (2026-12-05: "Duplicate step id 'plan'" when a failed step's id was still taken).
        Assert.Equal("plan-replaced", StepEdits.HistoryId("plan", new HashSet<string> { "plan", "craft" }));
        Assert.Equal("plan-replaced2", StepEdits.HistoryId("plan", new HashSet<string> { "plan", "plan-replaced" }));
    }

    [Fact]
    public void The_running_step_waits_for_a_pause()
    {
        var ex = Assert.Throws<XivMcp.Mcp.ToolException>(() => StepEdits.Changeable(Ids, [false, false, true, true], "b", "edit", running: "b"));
        Assert.Contains("is running now", ex.Message);
        Assert.Equal(2, StepEdits.Changeable(Ids, [false, false, true, true], "c", "edit", running: "b"));
    }

    [Fact]
    public void New_steps_never_go_among_steps_that_ran()
    {
        Assert.Throws<ToolException>(() => StepEdits.InsertAt(Ids, Open, "a", null));
        Assert.Throws<ToolException>(() => StepEdits.InsertAt(["a", "b", "c"], [false, false, true], null, "a"));
        Assert.Throws<ToolException>(() => StepEdits.InsertAt(Ids, Open, null, null));
        Assert.Throws<ToolException>(() => StepEdits.InsertAt(Ids, Open, "b", "c"));
        Assert.Contains("'a', 'b', 'c', 'd'", Assert.Throws<ToolException>(() => StepEdits.InsertAt(Ids, Open, "x", null)).Message);
    }

    [Fact]
    public void Only_a_step_still_to_come_changes()
    {
        Assert.Equal(2, StepEdits.Changeable(Ids, Open, "c", "edit"));
        Assert.Throws<ToolException>(() => StepEdits.Changeable(Ids, Open, "a", "edit"));
        Assert.Throws<ToolException>(() => StepEdits.Changeable(Ids, Open, null, "remove"));
    }

    [Fact]
    public void Edited_arguments_change_and_the_rest_stay()
    {
        var args = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "item": "Cordial", "amount": 999, "stall_minutes": 5 }""")!;
        var changes = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "amount": 500, "stall_minutes": null }""")!;
        var merged = StepEdits.Merge(args, changes);
        Assert.Equal("""{"item":"Cordial","amount":500}""", merged.ToJsonString());
        Assert.Equal(999, args["amount"]!.GetValue<int>());
    }
}

public class ToolActivitiesTests
{
    [Fact]
    public void Every_tool_the_table_names_is_one_of_xiv_mcps_and_its_activity_is_known()
    {
        foreach (var tool in ToolActivities.Tools)
        {
            Assert.True(ToolSummaries.For(tool) is not null, $"{tool} is not a tool");
            Assert.True(Activities.Known(ToolActivities.For(tool)), tool);
        }
        Assert.Equal(Activities.Craft, ToolActivities.For("craft_item"));
        Assert.Equal(Activities.Work, ToolActivities.For("get_inventory"));
        Assert.Equal(Activities.Fish, ToolActivities.For("myplugin_fish", Activities.Fish));
        Assert.Equal(Activities.Work, ToolActivities.For("myplugin_fish", "swim"));
    }

    [Theory]
    [InlineData("Interact", false, false, false, "talk")]
    [InlineData("Interact", true, false, false, "travel.walk")]
    [InlineData("Interact", true, true, false, "travel.ride")]
    [InlineData("Interact", false, false, true, "fight")]
    [InlineData("Combat", false, false, false, "fight")]
    [InlineData("Craft", false, false, false, "craft")]
    [InlineData("Gather", false, false, false, "gather")]
    [InlineData("AttuneAetheryte", false, false, false, "travel.teleport")]
    [InlineData("WaitForManualProgress", false, false, false, "wait")]
    [InlineData(null, false, false, false, "talk")]
    public void A_quest_step_is_acted_out_by_what_it_is(string? interaction, bool moving, bool mounted, bool combat, string activity) =>
        Assert.Equal(activity, ToolActivities.ForQuestStep(interaction, moving, mounted, combat));
}

public class CraftListWhereTests
{
    [Fact]
    public void A_list_says_what_it_crafts_and_how_far_it_is()
    {
        var t0 = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var recipes = new List<XivMcp.Crafting.ListRecipe>
        {
            new(1, "Grade 8 Tincture", 101, 3, 1, []),
            new(2, "Cordial", 102, 10, 3, []),
        };
        var progress = new XivMcp.Crafting.CraftListProgress(recipes, new Dictionary<uint, int> { [101] = 0, [102] = 0 }, t0);
        Assert.Equal(("Grade 8 Tincture", 0, 13), progress.Where());
        progress.Observe(new Dictionary<uint, int> { [101] = 3, [102] = 6 }, t0.AddMinutes(1));
        Assert.Equal(("Cordial", 5, 13), progress.Where());
        progress.Observe(new Dictionary<uint, int> { [101] = 3, [102] = 30 }, t0.AddMinutes(2));
        Assert.Equal(("Cordial", 13, 13), progress.Where());
    }
}

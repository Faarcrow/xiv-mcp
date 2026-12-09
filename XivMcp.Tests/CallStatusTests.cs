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

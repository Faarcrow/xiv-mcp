using XivMcp.Fishing;

namespace XivMcp.Tests;

public class WahToolsWatchTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static WahToolsWatch Watch() => new(T0, TimeSpan.FromMinutes(60), "the catch");

    [Fact]
    public void A_line_is_read_by_its_first_word()
    {
        Assert.Equal("fishing", WahToolsLine.Parse("fishing Merlthor Goby 1/3").Word);
        Assert.Equal("stopped", WahToolsLine.Parse("Stopped · could not release").Word);
        Assert.Equal("partial", WahToolsLine.Parse("partial Merlthor Goby 2/3: the window closed").Word);
        Assert.True(WahToolsLine.Parse(null).Idle);
        Assert.True(WahToolsLine.Parse("Idle").Idle);
    }

    [Fact]
    public void The_end_of_an_earlier_catch_says_nothing_about_this_one()
    {
        var watch = Watch();
        Assert.Equal(WatchEnd.Wait, watch.Next("done Merlthor Goby 3/3", null, T0).End);
        Assert.Equal(WatchEnd.Wait, watch.Next("fishing Merlthor Goby 0/3", null, T0).End);
        Assert.Equal(WatchEnd.Done, watch.Next("done Merlthor Goby 3/3", null, T0).End);
    }

    [Fact]
    public void A_catch_that_ends_short_fails_with_wahtools_words()
    {
        var watch = Watch();
        watch.Next("fishing Merlthor Goby 1/3", null, T0);
        var (end, why) = watch.Next("partial Merlthor Goby 2/3: the window closed", null, T0);
        Assert.Equal(WatchEnd.Failed, end);
        Assert.Equal("WahTools: partial Merlthor Goby 2/3: the window closed", why);
    }

    [Fact]
    public void The_done_event_decides_at_once()
    {
        Assert.Equal(WatchEnd.Done, Watch().Next("finishing Merlthor Goby 3/3", true, T0).End);
        Assert.Equal(WatchEnd.Failed, Watch().Next("failed Merlthor Goby 0/3: no bait", false, T0).End);
    }

    [Fact]
    public void Going_idle_after_working_is_a_failure()
    {
        var watch = Watch();
        watch.Next("fishing Merlthor Goby 1/3", null, T0);
        Assert.Contains("without saying why", watch.Next("Idle", null, T0).Why);
    }

    [Fact]
    public void A_hunt_ends_by_its_event_or_fails_when_hunter_goes_idle()
    {
        var watch = new WahToolsWatch(T0, TimeSpan.FromMinutes(60), "the hunt");
        Assert.Equal(WatchEnd.Wait, watch.Next("Idle", null, T0, isCatch: false).End);
        Assert.Equal(WatchEnd.Wait, watch.Next("Gigantoad 1/10, 1 of 1: fighting", null, T0, isCatch: false).End);
        Assert.Equal(WatchEnd.Failed, watch.Next("Idle", null, T0, isCatch: false).End);
    }

    [Fact]
    public void It_gives_up_at_the_timeout()
    {
        var (end, why) = Watch().Next("fishing Merlthor Goby 0/3", null, T0.AddMinutes(61));
        Assert.Equal(WatchEnd.Failed, end);
        Assert.Contains("not done after 60 minutes", why);
    }
}

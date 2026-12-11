using XivMcp.Crafting;

namespace XivMcp.Tests;

public class RepeatedRefusalTests
{
    private const string Mounted = "Unable to execute command while mounted.";

    [Fact]
    public void The_same_refusal_four_times_fixes_once_then_fails()
    {
        var r = new RepeatedRefusal();
        for (var i = 0; i < 3; i++) r.Saw(Mounted);
        Assert.Equal(RefusalAction.None, r.Next());
        r.Saw(Mounted);
        Assert.Equal(RefusalAction.Fix, r.Next());
        // After the fix it counts again from nothing.
        Assert.Equal(RefusalAction.None, r.Next());
        for (var i = 0; i < 4; i++) r.Saw(Mounted);
        Assert.Equal(RefusalAction.Fail, r.Next());
        Assert.Equal(Mounted, r.Last);
    }

    [Fact]
    public void A_craft_landing_or_another_message_starts_over()
    {
        var r = new RepeatedRefusal();
        for (var i = 0; i < 3; i++) r.Saw(Mounted);
        r.Saw("You cannot do that right now.");
        Assert.Equal(RefusalAction.None, r.Next());
        for (var i = 0; i < 4; i++) r.Saw(Mounted);
        Assert.Equal(RefusalAction.Fix, r.Next());
        r.Progress();
        for (var i = 0; i < 4; i++) r.Saw(Mounted);
        // A craft landed after the fix: a new run of refusals gets its own fix.
        Assert.Equal(RefusalAction.Fix, r.Next());
    }
}

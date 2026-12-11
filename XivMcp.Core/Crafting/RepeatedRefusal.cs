namespace XivMcp.Crafting;

public enum RefusalAction
{
    /// <summary>Nothing repeats: go on.</summary>
    None,

    /// <summary>The game refuses the same way again and again: get the character into shape once (dismount, leave the bell).</summary>
    Fix,

    /// <summary>It still refuses after that: stop the crafting plugin and fail with the game's words.</summary>
    Fail,
}

/// <summary>
/// The game refusing the crafting plugin's command the same way, again and again, with nothing crafted in between. Artisan retries
/// such a command every few seconds for ever (2026-12-11, mounted: "Unable to execute command while mounted." for minutes until the
/// stall watch stopped it), so the run waits only <see cref="Times"/> refusals: then the state is fixed once, and if the refusals go on,
/// the run fails saying what the game said. Not thread-safe: the caller locks.
/// </summary>
public sealed class RepeatedRefusal(int times = RepeatedRefusal.Times)
{
    public const int Times = 4;

    private string? last;
    private int count;
    private bool fixedOnce;

    /// <summary>The refusal that repeated, for the messages.</summary>
    public string? Last => last;

    /// <summary>The game said this (its red error text).</summary>
    public void Saw(string error)
    {
        if (error == last) count++;
        else
        {
            last = error;
            count = 1;
        }
    }

    /// <summary>A craft landed: whatever was refused before is past.</summary>
    public void Progress()
    {
        last = null;
        count = 0;
        fixedOnce = false;
    }

    /// <summary>What to do now; a Fix starts the count again, so the run waits as many refusals after it before failing.</summary>
    public RefusalAction Next()
    {
        if (last is null || count < times) return RefusalAction.None;
        if (fixedOnce) return RefusalAction.Fail;
        fixedOnce = true;
        count = 0;
        return RefusalAction.Fix;
    }
}

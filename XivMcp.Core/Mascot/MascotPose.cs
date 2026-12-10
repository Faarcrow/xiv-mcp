using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Mascot;

/// <summary>The mascot's own poses and bubbles, besides the activities (<see cref="XivMcp.Jobs.Activities"/>): names of the sheet's tags.</summary>
public static class Poses
{
    public const string Idle = "idle", Nap = "nap", WaitTurn = "wait-turn", Puzzled = "puzzled", Approval = "approval", Cheer = "cheer", Shrug = "shrug";

    public const string BubbleApproval = "bubble.approval", BubblePuzzled = "bubble.puzzled", BubbleWaitTurn = "bubble.wait-turn",
                        BubbleNap = "bubble.nap", BubbleWarning = "bubble.warning", BubbleDone = "bubble.done";
}

/// <summary>Where a call or job is, as the mascot sees it.</summary>
public enum MascotState
{
    /// <summary>A tool call running, or a job running a step.</summary>
    Acting,

    /// <summary>A job waiting for its turn.</summary>
    Queued,

    /// <summary>A job stopped after a step failed, waiting for its assistant.</summary>
    Pending,

    Paused,

    /// <summary>Ended well: a call that returned, a job completed.</summary>
    Done,

    /// <summary>Ended otherwise: a call that failed, a job cancelled.</summary>
    Stopped,
}

/// <summary>
/// A call or job on screen: its state, what it is doing when acting (an activity id), whether it has a warning, and when it ended.
/// </summary>
public sealed record MascotItem(MascotState State, string? Activity = null, bool Warning = false, DateTime? Ended = null);

/// <summary>
/// What the mascot shows: the body's animation (an activity or a pose, resolved against the sheet) and a bubble over her head, if any.
/// </summary>
public sealed record MascotPose(string Body, string? Bubble = null)
{
    /// <summary>
    /// One pose for everything on screen, by what matters most to the player: an approval window waiting for them; the first acting item's
    /// activity (a sweat drop when it has a warning); a job waiting its turn; one waiting for its assistant (puzzled); a paused one
    /// (napping); then how the last thing that ended went (a cheer or a shrug). Nothing at all: idle.
    /// </summary>
    public static MascotPose Choose(IEnumerable<MascotItem> items, bool approvalOpen)
    {
        if (approvalOpen) return new(Poses.Approval, Poses.BubbleApproval);
        var list = items as IReadOnlyList<MascotItem> ?? items.ToList();
        if (list.FirstOrDefault(i => i.State == MascotState.Acting) is { } acting)
            return new(acting.Activity ?? XivMcp.Jobs.Activities.Work, acting.Warning ? Poses.BubbleWarning : null);
        if (list.Any(i => i.State == MascotState.Queued)) return new(Poses.WaitTurn, Poses.BubbleWaitTurn);
        if (list.Any(i => i.State == MascotState.Pending)) return new(Poses.Puzzled, Poses.BubblePuzzled);
        if (list.Any(i => i.State == MascotState.Paused)) return new(Poses.Nap, Poses.BubbleNap);
        var last = list.Where(i => i.State is MascotState.Done or MascotState.Stopped).MaxBy(i => i.Ended ?? DateTime.MinValue);
        return last?.State switch
        {
            MascotState.Done => new(Poses.Cheer, Poses.BubbleDone),
            MascotState.Stopped => new(Poses.Shrug),
            _ => new(Poses.Idle),
        };
    }
}

/// <summary>
/// How long the mascot has shown her pose: an animation starts over when the pose changes (a cheer plays from its start), and runs on
/// while it stays.
/// </summary>
public sealed class MascotClock
{
    private MascotPose? pose;
    private DateTime since;

    public TimeSpan Elapsed(MascotPose now, DateTime at)
    {
        if (now != pose)
        {
            pose = now;
            since = at;
        }
        return at - since;
    }
}

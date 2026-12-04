using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Jobs;

/// <summary>
/// A job's finally steps, like a finally block: they run after its other steps, and also when the job is cancelled, to put back what
/// the job changed (the gear set worn at the start, for example). Cancelling skips the other steps that have not run and runs these;
/// cancelling again while they run stops the job at once. A failed step still leaves the job waiting for a fix, and a pause or a plugin
/// reload runs nothing.
/// </summary>
public static class FinallySteps
{
    /// <summary>The steps in the order they run: the others first, then the finally steps, each kept in the order they came.</summary>
    public static List<T> Arrange<T>(IEnumerable<T> steps, Func<T, bool> isFinally)
    {
        var list = steps.ToList();
        return [.. list.Where(s => !isFinally(s)), .. list.Where(isFinally)];
    }

    /// <summary>
    /// Whether cancelling runs the finally steps first: some have still to run, and the job is not cancelling already (then a cancel
    /// stops it at once).
    /// </summary>
    public static bool CleansUp<T>(IEnumerable<T> steps, Func<T, bool> isFinally, Func<T, bool> unfinished, bool cancelling) =>
        !cancelling && steps.Any(s => isFinally(s) && unfinished(s));

    /// <summary>The steps a cancel skips: the ones that are not finally steps and have not run, except the one running now.</summary>
    public static List<T> SkippedByCancel<T>(IEnumerable<T> steps, Func<T, bool> isFinally, Func<T, bool> waiting) =>
        steps.Where(s => !isFinally(s) && waiting(s)).ToList();
}

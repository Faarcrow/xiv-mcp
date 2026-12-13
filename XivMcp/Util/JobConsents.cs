using System.Collections.Generic;
using System.Linq;
using System.Threading;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// What a job's start window approved besides spending (S81): items a step of the job may use up (desynthesize, reduce) without
/// asking again, per tool, bound to the job and ended with it. Kept in memory only: after a reload the step asks again.
/// </summary>
internal static class JobConsents
{
    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, Dictionary<(string Tool, uint Item), int>> ByJob = [];

    /// <summary>The job's window approved using up these items with <paramref name="tool"/>, at most so many each.</summary>
    public static void Add(string jobId, string tool, IEnumerable<(uint Item, int Count)> items)
    {
        lock (Sync)
        {
            if (!ByJob.TryGetValue(jobId, out var granted)) ByJob[jobId] = granted = [];
            foreach (var (item, count) in items) granted[(tool, item)] = granted.GetValueOrDefault((tool, item)) + count;
        }
    }

    /// <summary>
    /// Whether the running job's window approved this call of <paramref name="tool"/> (a step of that job) using up these items, and if
    /// so takes them from what is left.
    /// </summary>
    public static bool Use(ToolArgs args, string tool, IReadOnlyCollection<(uint Item, int Count)> items)
    {
        if (!args.InJob || JobManager.Instance?.RunningJobId is not { } job || items.Count == 0) return false;
        lock (Sync)
        {
            if (!ByJob.TryGetValue(job, out var granted) || items.Any(i => granted.GetValueOrDefault((tool, i.Item)) < i.Count)) return false;
            foreach (var (item, count) in items) granted[(tool, item)] -= count;
            return true;
        }
    }

    /// <summary>Whether the job's window already approved using up these items with the tool (a later pass doesn't ask again).</summary>
    public static bool Has(string? jobId, string tool, IEnumerable<(uint Item, int Count)> items)
    {
        if (jobId is null) return false;
        lock (Sync) return ByJob.TryGetValue(jobId, out var granted) && items.All(i => granted.GetValueOrDefault((tool, i.Item)) >= i.Count);
    }

    /// <summary>A job ended: what its window approved ends with it.</summary>
    public static void End(string jobId)
    {
        lock (Sync) ByJob.Remove(jobId);
    }
}

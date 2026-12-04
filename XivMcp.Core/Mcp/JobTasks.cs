using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Mcp;

/// <summary>
/// A tool call that goes on as an MCP task (the tasks extension of 2026-07-28) instead of answering at once: returned by a handler
/// when the request allows it (<see cref="ToolArgs.AsTask"/>). Today only wait_for_job does: its task ends when the job stops
/// running, or at <paramref name="Until"/>.
/// </summary>
public sealed record ToolTask(string JobId, DateTime? Until);

/// <summary>What a task records: kept on disk, so polling apps still get an answer after a plugin reload (jobs outlive it too).</summary>
public sealed record JobTaskRecord(string TaskId, string JobId, DateTime CreatedUtc, DateTime? UntilUtc, string? Client, bool Cancelled = false);

/// <summary>The task's state for tasks/get: its status, a line on progress, and whether it has ended.</summary>
public sealed record JobTaskState(string Status, string? StatusMessage, bool Ended);

/// <summary>
/// The tasks of wait_for_job calls: ids, records, and how a job's state maps to a task's status. A task stays "working" while the job
/// is queued or running (and its wait hasn't run out); any other job state ends it as "completed", carrying wait_for_job's normal
/// answer, so the app wakes the assistant when the job finishes, fails, is cancelled, or waits for it (pending, paused).
/// </summary>
public sealed class JobTasks
{
    /// <summary>Apps poll tasks/get this often (Claude Code honours it between 0.25 and 30 s).</summary>
    public const int PollIntervalMs = 5000;

    /// <summary>Records are kept as long as finished jobs are.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(7);

    private readonly Dictionary<string, JobTaskRecord> records = new(StringComparer.Ordinal);
    private readonly object sync = new();

    public JobTaskRecord Create(ToolTask task, string? client, DateTime now)
    {
        // Ids are bearer handles (anyone who has one may poll or cancel it), so they must not be guessable.
        var record = new JobTaskRecord("xivtask-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), task.JobId, now, task.Until, client);
        lock (sync) records[record.TaskId] = record;
        return record;
    }

    public JobTaskRecord? Get(string taskId)
    {
        lock (sync) return records.GetValueOrDefault(taskId);
    }

    public bool Cancel(string taskId)
    {
        lock (sync)
        {
            if (!records.TryGetValue(taskId, out var r)) return false;
            records[taskId] = r with { Cancelled = true };
            return true;
        }
    }

    public IReadOnlyList<JobTaskRecord> All
    {
        get { lock (sync) return records.Values.ToList(); }
    }

    /// <summary>Takes in records read from disk, leaving out those older than <see cref="Kept"/>.</summary>
    public void Load(IEnumerable<JobTaskRecord> saved, DateTime now)
    {
        lock (sync)
            foreach (var r in saved.Where(r => now - r.CreatedUtc <= Kept))
                records.TryAdd(r.TaskId, r);
    }

    public static string Serialize(IEnumerable<JobTaskRecord> records) => JsonSerializer.Serialize(records);

    public static List<JobTaskRecord> Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<List<JobTaskRecord>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// The task's state from its job's: <paramref name="jobState"/> is the job's state name (queued, running, paused, pending,
    /// completed, failed, cancelled) or null when the job no longer exists.
    /// </summary>
    public static JobTaskState StateOf(JobTaskRecord record, string? jobState, string? progress, bool playerAsked, DateTime now)
    {
        if (record.Cancelled) return new("cancelled", "The wait was cancelled; the job itself goes on.", true);
        if (jobState is null) return new("completed", "The job no longer exists.", true);
        var running = jobState is "queued" or "running";
        if (running && (record.UntilUtc is not { } until || now < until))
            return new("working", (playerAsked ? "Waiting for the player to answer in game. " : "") + (progress ?? "Running."), false);
        return new("completed", running ? "Still running; the wait ran out." : $"The job is {jobState}.", true);
    }

    /// <summary>The answer to a tools/call that became a task, or to tasks/get (with the state's extra fields added by the caller).</summary>
    public static JsonObject Task(JobTaskRecord record, JobTaskState state, DateTime lastUpdatedUtc) => new()
    {
        ["taskId"] = record.TaskId,
        ["status"] = state.Status,
        ["statusMessage"] = state.StatusMessage,
        ["createdAt"] = record.CreatedUtc.ToString("O"),
        ["lastUpdatedAt"] = (lastUpdatedUtc > record.CreatedUtc ? lastUpdatedUtc : record.CreatedUtc).ToString("O"),
        ["ttlMs"] = (long)Kept.TotalMilliseconds,
        ["pollIntervalMs"] = PollIntervalMs,
    };
}

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Util;

namespace XivMcp.Mcp;

/// <summary>
/// MCP tasks (2026-07-28's tasks extension): a wait_for_job call from an app that declared tasks returns at once as a task, and the
/// app polls tasks/get until the job stops (Claude Code moves it to the background and wakes the model then). Records are saved,
/// so a task still answers after a plugin reload; the job's own state decides the rest.
/// </summary>
public sealed partial class McpServer
{
    private readonly JobTasks jobTasks = new();
    private bool jobTasksLoaded;

    private static string JobTasksFile => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "tasks.json");

    private JobTasks Tasks
    {
        get
        {
            if (jobTasksLoaded) return jobTasks;
            jobTasksLoaded = true;
            try
            {
                SharedFile.Locked(JobTasksFile, () =>
                {
                    if (File.Exists(JobTasksFile)) jobTasks.Load(JobTasks.Deserialize(File.ReadAllText(JobTasksFile)), DateTime.UtcNow);
                });
            }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not read the saved tasks: {ex.Message}"); }
            return jobTasks;
        }
    }

    /// <summary>Saves the records, keeping those other game clients on this PC saved (several share the folder).</summary>
    private void SaveTasks()
    {
        try
        {
            SharedFile.Locked(JobTasksFile, () =>
            {
                if (File.Exists(JobTasksFile)) jobTasks.Load(JobTasks.Deserialize(File.ReadAllText(JobTasksFile)), DateTime.UtcNow);
                var keep = jobTasks.All.Where(r => DateTime.UtcNow - r.CreatedUtc <= JobTasks.Kept);
                SharedFile.WriteAtomic(JobTasksFile, JobTasks.Serialize(keep));
            });
        }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not save the tasks: {ex.Message}"); }
    }

    /// <summary>A tool returned <see cref="ToolTask"/>: the task is recorded first (tasks/get must already know it), then answered.</summary>
    private JsonObject StartTask(ToolTask task, string? client)
    {
        var record = Tasks.Create(task, client, DateTime.UtcNow);
        SaveTasks();
        var (state, _) = TaskNow(record);
        var answer = JobTasks.Task(record, state, DateTime.UtcNow);
        answer["resultType"] = "task";
        return answer;
    }

    /// <summary>The task's state now, and its tool result once it has ended.</summary>
    private (JobTaskState State, JsonObject? Result) TaskNow(JobTaskRecord record)
    {
        JobManager.Job? job = null;
        try { job = JobManager.Instance?.Get(record.JobId); }
        catch (ToolException) { /* deleted: finished jobs are kept for a week */ }
        var state = job?.State.ToString().ToLowerInvariant();
        if (job is not null) JobManager.Instance?.Told([job.Id]);
        var progress = job is null ? null : JobProgress(job);
        var taskState = JobTasks.StateOf(record, state, progress, Consent.Open.Count > 0, DateTime.UtcNow);
        if (!taskState.Ended || taskState.Status != "completed") return (taskState, null);
        var text = job is null
            ? $"Job {record.JobId} no longer exists (finished jobs are kept for 7 days)."
            : PlainText.OfJson(JsonSerializer.Serialize(XivMcp.Tools.JobTools.WaitResult(job, record.CreatedUtc), JsonOptions));
        return (taskState, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = job is null,
        });
    }

    private static string JobProgress(JobManager.Job job)
    {
        // What it is doing right now, when the step says.
        if (JobManager.Instance?.StatusOf(job) is { Line: { } line } status && job.State == JobManager.JobState.Running)
        {
            var text = XivMcp.Jobs.StatusText.Line(line, System.Globalization.CultureInfo.InvariantCulture);
            var warning = status.Warning is { } w ? $" Warning: {w.Text}." : "";
            return line.From is { } from
                ? $"Job '{job.Name}': [from the third-party plugin {from}] {text}.{warning}"
                : $"Job '{job.Name}': {text}.{warning}";
        }
        var done = job.Steps.Count(s => s.State is JobManager.StepState.Done or JobManager.StepState.Skipped);
        var current = job.Current is { } c ? $", now {c.Tool}" : "";
        return $"Job '{job.Name}': {done} of {job.Steps.Count} steps done{current}.";
    }

    /// <summary>tasks/get, tasks/update and tasks/cancel, for apps that declared the tasks extension on the request.</summary>
    private JsonObject TaskMethod(ModernProtocol.Request request)
    {
        if (!request.Has(ModernProtocol.TasksExtension))
            throw new RpcException(ModernProtocol.MissingCapability, $"{request.Method} needs the tasks extension declared on the request.",
                new JsonObject { ["requiredCapabilities"] = new JsonObject { ["extensions"] = new JsonObject { [ModernProtocol.TasksExtension] = new JsonObject() } } });
        var taskId = request.Params["taskId"]?.GetValueKind() == JsonValueKind.String ? request.Params["taskId"]!.GetValue<string>() : null;
        var record = taskId is null ? null : Tasks.Get(taskId);
        if (record is null) throw new RpcException(ModernProtocol.InvalidParams, "Failed to retrieve task: Task not found");
        switch (request.Method)
        {
            case "tasks/cancel":
                // The wait ends; the job goes on (pause_job or cancel_job stop it).
                Tasks.Cancel(record.TaskId);
                SaveTasks();
                return new JsonObject();
            case "tasks/update":
                return new JsonObject(); // these tasks never ask the app for input: the game asks the player
            default:
                var (state, result) = TaskNow(record);
                JobManager.Job? job = null;
                try { job = JobManager.Instance?.Get(record.JobId); } catch (ToolException) { }
                var answer = JobTasks.Task(record, state, job?.UpdatedUtc ?? record.CreatedUtc);
                if (result is not null) answer["result"] = result;
                return answer;
        }
    }
}

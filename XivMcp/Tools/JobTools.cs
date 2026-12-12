using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>Starting and controlling background jobs (queues of tool calls run by the plugin; see <see cref="JobManager"/>).</summary>
internal static class JobTools
{
    private const string StepsSchema = """
        "steps": {
          "type": "array",
          "description": "Tool calls in order: [{ \"id\": optional step id, \"tool\": tool name, \"args\": { ... }, \"note\": optional, \"finally\": optional, \"accept_partial\": optional, \"best_effort\": optional }]. A string argument \"{{stepId.path}}\" is replaced by that value from the result of an earlier step (e.g. \"{{plan.list.id}}\").",
          "items": {
            "type": "object",
            "properties": {
              "id": { "type": "string" }, "tool": { "type": "string" }, "args": { "type": "object" },
              "note": { "type": "string", "description": "The step's title for the player, a few words (e.g. \"Buy the crystals\"). Optional: without it the step is titled from its tool and arguments." },
              "finally": { "type": "boolean", "description": "Run it after the other steps, and also when the job is cancelled, like a finally block: to put back what the job changed (default false)." },
              "accept_partial": { "type": "boolean", "description": "Falling short is fine for this step: when it does only part of its work (outcome partial), the job goes on instead of waiting (default false)." },
              "best_effort": { "type": "boolean", "description": "The job goes on whatever this step does: short counts as done, a failure is logged and skipped, for a later step that checks the outcome (default false)." }
            },
            "required": ["tool"]
          }
        }
        """;

    public static IEnumerable<McpTool> Create(Func<JobManager> manager, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "start_job",
            Description = "Starts a background job: a queue of tool calls run one after another in the game, for as long as they take.\n" +
                          "E.g. gather_until for hours, then prepare_craft_plan, then run_crafting_list. It runs on without this conversation or " +
                          "connection. Watch it with wait_for_job. A step that fails, falls short (did only part of its work: outcome " +
                          "partial, with what is left) or is stopped makes the job 'pending': it waits for update_job (accept, retry, skip, " +
                          "append, replace the remaining steps) and resume_job. Steps marked 'finally' run last, also " +
                          "when the job is cancelled, to put back what it changed (a gear set, say). While a step runs, other tool calls that " +
                          "change the game are refused (reading is fine). Each step still needs its own permission.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Short name shown in game (e.g. \"Tacos scrip farm\")." },
                    {{StepsSchema}}
                  },
                  "required": ["name", "steps"]
                }
                """,
            ReadOnly = false,
            Handler = (args, _) =>
            {
                var name = args.String("name") ?? throw new ToolException("'name' is required.");
                var job = manager().Start(name, ParseSteps(args.Node("steps")), client());
                return Task.FromResult<object?>(new { started = JobManager.Describe(job), next = $"wait_for_job id={job.Id}" });
            },
        };

        yield return new McpTool
        {
            Name = "list_jobs",
            Description = "Lists background jobs, newest first, with state, progress and current step.\n" +
                          "States: queued, running, paused, pending (a failed or stopped step waits for the agent), completed, cancelled. " +
                          "Finished jobs are kept 7 days; a paused or pending job nobody touched for 7 days is cancelled.",
            InputSchema = """{ "type": "object", "properties": { "include_finished": { "type": "boolean", "description": "Default true." } } }""",
            Handler = (args, _) =>
            {
                var all = args.Bool("include_finished", true);
                var listed = manager().All().Where(j => all || !j.Finished).ToList();
                manager().Told(listed.Where(j => !j.Finished).Select(j => j.Id));
                return Task.FromResult<object?>(listed.Select(j => JobManager.Describe(j)).ToList());
            },
        };

        yield return new McpTool
        {
            Name = "get_job",
            Description = "Shows one background job in detail: every step's state, arguments, result or error, and the job log.\n" +
                          "As of the call (asOf), with each step's timing and attempts. brief=true lists the steps by id, tool and state only, " +
                          "with arguments and results just for the current step.",
            InputSchema = """{ "type": "object", "properties": { "id": { "type": "string", "description": "Job id (or name)." }, "log_lines": { "type": "integer", "description": "How many log entries, newest last (default 30). Lines that repeat are folded into one entry: \"15:37:44 to 16:02:22, 13 times: …\"." }, "brief": { "type": "boolean", "description": "Only the current step in full (default false)." } }, "required": ["id"] }""",
            Handler = (args, _) =>
            {
                var job = manager().Get(args.String("id") ?? throw new ToolException("'id' is required."));
                manager().Told([job.Id]);
                var lines = args.Int("log_lines", 30, 0, 200);
                var brief = args.Bool("brief", false);
                var current = job.Steps.FirstOrDefault(s => s.State is not (JobManager.StepState.Done or JobManager.StepState.Skipped));
                return Task.FromResult<object?>(new
                {
                    asOf = DateTime.UtcNow,
                    job = JobManager.Describe(job),
                    steps = job.Steps.Select(s => brief && s != current
                        ? (object)new { s.Id, s.Tool, @finally = s.Finally ? true : (bool?)null, state = s.State.ToString().ToLowerInvariant() }
                        : new
                        {
                            s.Id, s.Tool, s.Note, s.Title,
                            @finally = s.Finally ? true : (bool?)null,
                            state = s.State.ToString().ToLowerInvariant(),
                            status = JobManager.StatusJson(s == current ? manager().StatusOf(job) : s.LastStatus),
                            args = s.Args,
                            result = s.Result,
                            error = s.Error,
                            outcome = s.Short ? "partial" : null,
                            cause = s.Cause,
                            acceptPartial = s.AcceptPartial ? true : (bool?)null,
                            bestEffort = s.BestEffort ? true : (bool?)null,
                            started = s.StartedUtc,
                            finished = s.FinishedUtc,
                            attempts = s.Attempts,
                        }).ToList(),
                    log = XivMcp.Jobs.JobLog.Text(job.Log, lines),
                });
            },
        };

        yield return new McpTool
        {
            Name = "wait_for_job",
            Description = "Waits until a background job stops running, then returns it.\n" +
                          "It returns as soon as the job completes, fails, is cancelled, becomes pending (a step failed and waits for you: " +
                          "update_job, then resume_job) or is paused, and when a step starts waiting for the player (job.waitingOn: an approval " +
                          "window, or something only they can do; tell them), with the job, its current step and the last log lines. A job still " +
                          "running when max_seconds is up comes back with stillRunning=true. The default and the maximum wait fit your app's " +
                          "time limit for one call. Use it instead of calling get_job again and again.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string", "description": "Job id (or name)." },
                    "max_seconds": { "type": "integer", "description": "Longest wait; the default is the longest your app allows for one call." }
                  },
                  "required": ["id"]
                }
                """,
            Handler = async (args, ct) =>
            {
                var id = args.String("id") ?? throw new ToolException("'id' is required.");
                var m = manager();
                // The app runs the call as a task (2026-07-28): no wait here; the app polls the task until the job stops.
                if (args.AsTask)
                {
                    var found = m.Get(id);
                    var until = args.Node("max_seconds") is null ? (DateTime?)null : DateTime.UtcNow.AddSeconds(args.Int("max_seconds", 60, 1, 7 * 24 * 3600));
                    return new ToolTask(found.Id, until);
                }
                var limit = (int)XivMcp.Guide.ClientApps.Waiting(XivMcp.Guide.ClientApps.FromName(client())).Limit.TotalSeconds;
                var max = TimeSpan.FromSeconds(args.Int("max_seconds", limit, 1, limit));
                var started = DateTime.UtcNow;
                var job = m.Get(id);
                while (KeepWaiting(job, started) && DateTime.UtcNow - started < max)
                {
                    // Woken by every change to the jobs; the job is read again outside the manager's lock.
                    var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnUpdated(ICache _) => changed.TrySetResult();
                    m.Updated += OnUpdated;
                    try
                    {
                        job = m.Get(id);
                        if (!KeepWaiting(job, started)) break;
                        var left = max - (DateTime.UtcNow - started);
                        if (left <= TimeSpan.Zero) break;
                        await Task.WhenAny(changed.Task, Task.Delay(left, ct)).ConfigureAwait(false);
                    }
                    finally { m.Updated -= OnUpdated; }
                    ct.ThrowIfCancellationRequested();
                    job = m.Get(id);
                }
                return WaitResult(job, started);
            },
        };

        yield return new McpTool
        {
            Name = "update_job",
            Description = "Changes a background job: retries or skips its stopped step, or edits, removes or adds steps, also while it runs.\n" +
                          "action=retry runs the current step again (a list tool goes on with what is left); skip moves past it; accept takes " +
                          "a step that fell short as it is (its result stays usable); edit changes one step still to come ('step', with " +
                          "'args' to change, null removes an argument, and/or 'note'); remove drops one step still to come ('step'); insert " +
                          "puts 'steps' before or after a step id ('before'/'after', only among steps still to come); append adds steps " +
                          "before its finally steps; replace_remaining swaps every step not yet run, a failed or interrupted current one " +
                          "included (kept as skipped history under '<id>-replaced', so the new steps may reuse its id and a new step of its " +
                          "tool continues where it stopped; the first new step becomes current, so don't skip afterwards; finally steps stay " +
                          "unless new ones are given). Steps still to come: queued, failed or paused ones. While a step runs, every action " +
                          "but retry and skip changes the steps after it and the job goes on. resume=true continues right away. Returns the " +
                          "job and all its steps.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string" },
                    "action": { "type": "string", "enum": ["retry", "skip", "accept", "edit", "remove", "insert", "append", "replace_remaining"] },
                    "step": { "type": "string", "description": "For edit and remove: the step's id (get_job lists them)." },
                    "args": { "type": "object", "description": "For edit: the arguments to change; a null value removes that argument, the others stay." },
                    "note": { "type": "string", "description": "For edit: the step's new title for the player (\"\" removes it)." },
                    "before": { "type": "string", "description": "For insert: the step id the new steps go before." },
                    "after": { "type": "string", "description": "For insert: the step id the new steps go after." },
                    {{StepsSchema}},
                    "resume": { "type": "boolean", "description": "Continue the job after the change (default false)." }
                  },
                  "required": ["id", "action"]
                }
                """,
            ReadOnly = false,
            Handler = (args, _) =>
            {
                var steps = args.Node("steps") is null ? null : ParseSteps(args.Node("steps"));
                if (args.Node("args") is { } changes and not JsonObject) throw new ToolException("'args' must be an object of argument values.");
                var change = new JobManager.StepChange(args.String("step"), args.Node("args") as JsonObject is { } a ? (JsonObject)a.DeepClone() : null,
                                                      args.Node("note") is null ? null : args.String("note") ?? "", args.String("before"), args.String("after"));
                var job = manager().Update(args.String("id") ?? throw new ToolException("'id' is required."), args.String("action") ?? "", steps,
                                           args.Bool("resume", false), change);
                // A copy taken under the runner's lock: a running job's steps may change once its step ends.
                job = manager().Get(job.Id);
                return Task.FromResult<object?>(new
                {
                    job = JobManager.Describe(job),
                    steps = job.Steps.Select(s => new { s.Id, s.Tool, title = s.Shown, @finally = s.Finally ? true : (bool?)null, state = s.State.ToString().ToLowerInvariant() }),
                });
            },
        };

        yield return new McpTool
        {
            Name = "wait",
            Description = "Waits a number of seconds, or until a time (UTC, ISO 8601), e.g. for ventures or voyages to return.\n" +
                          "Meant as a job step before the next one. Stops early when the job is paused or cancelled.",
            InputSchema = """
                { "type": "object", "properties": { "seconds": { "type": "integer" }, "until": { "type": "string", "description": "UTC time, e.g. 2026-10-04T08:00:00Z." } } }
                """,
            Handler = async (args, ct) =>
            {
                TimeSpan delay;
                if (args.String("until") is { } until)
                {
                    if (!DateTime.TryParse(until, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when))
                        throw new ToolException("'until' must be an ISO 8601 time.");
                    delay = when - DateTime.UtcNow;
                }
                else delay = TimeSpan.FromSeconds(args.Int("seconds", 0, 0, 7 * 24 * 3600));
                var ends = DateTime.UtcNow + delay;
                XivMcp.Jobs.CallStatus.Set($"Waiting until {XivMcp.Locale.GameLocale.Current.When(ends)}", activity: XivMcp.Jobs.Activities.Wait, ends: ends);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                return new { waited = Math.Round(Math.Max(0, delay.TotalSeconds)), now = DateTime.UtcNow };
            },
        };

        foreach (var (toolName, verb, description) in new[]
                 {
                     ("pause_job", "pause", "Pauses a job.\nThe running step stops (it runs again on resume) and nothing else starts."),
                     ("resume_job", "resume", "Resumes a paused or pending job.\nA failed step needs update_job first."),
                     ("cancel_job", "cancel", "Cancels a job for good, stopping the running step.\nIts finally steps still run first (the " +
                                              "job shows 'cancelling'); cancelling again stops them too."),
                 })
        {
            yield return new McpTool
            {
                Name = toolName,
                Description = description,
                InputSchema = """{ "type": "object", "properties": { "id": { "type": "string", "description": "Job id (or name)." } }, "required": ["id"] }""",
                ReadOnly = false,
                Handler = (args, _) =>
                {
                    var id = args.String("id") ?? throw new ToolException("'id' is required.");
                    var m = manager();
                    switch (verb)
                    {
                        case "pause": m.Pause(id, "Paused by the agent."); break;
                        case "resume": m.Resume(id); break;
                        default: m.Cancel(id); break;
                    }
                    return Task.FromResult<object?>(JobManager.Describe(m.Get(id)));
                },
            };
        }
    }

    /// <summary>wait_for_job's answer, also the result of its task once the job stops.</summary>
    internal static object WaitResult(JobManager.Job job, DateTime started)
    {
        JobManager.Instance?.Told([job.Id]);
        return WaitAnswer(job, started);
    }

    private static object WaitAnswer(JobManager.Job job, DateTime started) => new
    {
        asOf = DateTime.UtcNow,
        waitedSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds),
        stillRunning = Running(job),
        job = JobManager.Describe(job),
        log = XivMcp.Jobs.JobLog.Text(job.Log, 10),
        next = job.WaitingOn is not null && Running(job)
            ? $"The job waits for the player ({(job.WaitingOn == "approval" ? "an approval window in game" : "something only they can do")}): " +
              "tell them, then wait_for_job again."
            : job.State switch
        {
            JobManager.JobState.Pending => job.Current is { Short: true }
                ? "A step fell short (did part of its work; currentStep.left says what is left): update_job accept (take it as it is), retry, skip or new steps, with resume=true."
                : "A step failed or was stopped: read its error, then update_job (retry, skip or new steps) with resume=true.",
            JobManager.JobState.Paused => "Paused: resume_job continues it.",
            JobManager.JobState.Queued or JobManager.JobState.Running => "Still running: wait_for_job again while the player waits, or end your turn.",
            _ => null,
        },
    };

    /// <summary>Still to come or under way.</summary>
    private static bool Running(JobManager.Job job) => job.State is JobManager.JobState.Queued or JobManager.JobState.Running;

    /// <summary>
    /// wait_for_job waits while the job runs, unless a step waits for the player (an approval window, or something only they can do)
    /// and the assistant hasn't heard of it: the wait began since this call, or since the assistant last read the job (a step asking
    /// right after start_job). A wait it was told about doesn't end the next call again.
    /// </summary>
    private static bool KeepWaiting(JobManager.Job job, DateTime started) =>
        Running(job) && !(job.WaitingSince is { } since && (since >= started || job.ToldUtc is not { } told || since > told));

    private static List<JobManager.Step> ParseSteps(JsonNode? node)
    {
        if (node is not JsonArray array || array.Count == 0) throw new ToolException("'steps' must be a non-empty array.");
        return array.OfType<JsonObject>().Select(s => new JobManager.Step
        {
            Id = s["id"]?.ToString() ?? "",
            Tool = s["tool"]?.ToString() ?? throw new ToolException("Each step needs 'tool'."),
            Args = s["args"] as JsonObject is { } a ? (JsonObject)a.DeepClone() : [],
            Note = s["note"]?.ToString(),
            Finally = Finally(s),
            AcceptPartial = Flag(s, "accept_partial"),
            BestEffort = Flag(s, "best_effort"),
        }).ToList();
    }

    /// <summary>A step's "finally" flag (true or "true"); anything else is not one.</summary>
    internal static bool Finally(JsonObject step) => Flag(step, "finally");

    /// <summary>A step's flag (true or "true"); anything else is false.</summary>
    internal static bool Flag(JsonObject step, string name) =>
        step[name] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var t) && bool.TryParse(t, out var p) && p);
}

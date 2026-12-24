using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Jobs;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// Background jobs: a queue of tool calls the plugin runs one after another, for as long as they take (gathering for hours, a whole
/// crafting list, ...), independent of any MCP client connection. Agents start jobs, poll them, and fix them up when a step fails:
/// a failed or stopped step puts the job into "pending" (waiting for the agent: retry, skip, change steps or cancel).
/// Later steps can use earlier results: a string argument "{{stepId.path.to.value}}" is replaced by that value from the result of the
/// step with that id. Jobs are kept in pluginConfigs/XivMcp/jobs.json; after a plugin reload a running job comes back paused.
/// Only one job step runs at a time (the game has one character). Finally steps run last, also when the job is cancelled (see
/// XivMcp.Jobs.FinallySteps).
/// </summary>
internal sealed class JobManager : IDisposable, ICache
{
    public enum JobState { Queued, Running, Paused, Pending, Completed, Cancelled }
    public enum StepState { Queued, Running, Done, Failed, Interrupted, Skipped }

    public sealed class Step
    {
        public string Id { get; set; } = "";
        public string Tool { get; set; } = "";
        public JsonObject Args { get; set; } = [];
        public string? Note { get; set; }
        public StepState State { get; set; } = StepState.Queued;
        public JsonNode? Result { get; set; }
        public string? Error { get; set; }

        /// <summary>Why its last run failed (<see cref="FailureCauses.Code"/>): "no_answer", "precondition", …; null when it didn't.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Cause { get; set; }

        /// <summary>
        /// Its last run fell short (<see cref="PartialResult"/>): it did part of its work, <see cref="Result"/> says what is left. A step that
        /// fell short waits like a failed one (state failed) until the assistant accepts it as it is, retries or skips it.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Short { get; set; }

        /// <summary>Falling short is fine for this step (the assistant said so): it counts as done and the job goes on.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool AcceptPartial { get; set; }

        /// <summary>
        /// The job goes on whatever this step does: falling short counts as done, a failure is logged and the step skipped (a later step
        /// checks the outcome, as obtain_items' next pass does). Being stopped (a pause, a logout) still stops the job.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool BestEffort { get; set; }

        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public int Attempts { get; set; }

        /// <summary>What the step's tool keeps between its runs (resume after a pause, retry), e.g. crafts already made. Kept in jobs.json.</summary>
        public JsonObject? Memory { get; set; }

        /// <summary>Runs after the job's other steps, and also when the job is cancelled: it puts back what the job changed.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Finally { get; set; }

        /// <summary>How long its runs that ended took, added up (a resumed or retried step ran more than once).</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public TimeSpan? Worked { get; set; }

        /// <summary>Ends the step's current run at <paramref name="at"/>, adding it to <see cref="Worked"/>.</summary>
        public void EndRun(DateTime at)
        {
            if (StartedUtc is { } start && FinishedUtc is null && at > start) Worked = (Worked ?? TimeSpan.Zero) + (at - start);
            FinishedUtc = at;
        }

        /// <summary>
        /// The step in a few words for the player, from its tool and arguments (<see cref="StepTitles"/>), set when it is added and again
        /// when it runs; <see cref="Note"/> wins over it.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Title { get; set; }

        /// <summary>What the player reads for the step: its note, its title, or its tool's name made readable.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Shown => !string.IsNullOrWhiteSpace(Note) ? Note! : Title ?? StepTitles.Readable(Tool);

        /// <summary>What its latest run said it was doing when it ended (live while it runs: <see cref="JobManager.StatusOf"/>).</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public StatusSnapshot? LastStatus { get; set; }
    }

    public sealed class Job
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Client { get; set; }

        /// <summary>The game account whose client runs the job (several clients on one PC share jobs.json); none: any client.</summary>
        public string? Owner { get; set; }
        public JobState State { get; set; } = JobState.Queued;
        public string? Reason { get; set; }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<Step> Steps { get; set; } = [];

        /// <summary>
        /// Set when a step left the summoning bell open (<see cref="RetainerUi.LeftOpenStamp"/> then): the job closes it when it ends,
        /// unless something else used the bell since. Not saved: after a plugin reload the bell is the player's.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public long BellStamp { get; set; }
        public List<string> Log { get; set; } = [];

        /// <summary>When it last began to wait for its assistant (pending): a failed step, or steps changed without resuming.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? PendingSince { get; set; }

        /// <summary>When the client that runs it (its assistant, or its plugin) last read it: get_job, wait_for_job, list_jobs, a task's state.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? ToldUtc { get; set; }

        /// <summary>Pending, and its client has read it since it began to wait: the assistant knows (as far as XIV MCP can tell).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool AssistantTold => ToldUtc is { } told && PendingSince is { } since && told >= since;

        /// <summary>
        /// What its running step waits for from the player now: "approval" (an approval window) or "player" (something only they can
        /// do, such as walking somewhere), with <see cref="WaitingFor"/> saying what and <see cref="WaitingSince"/> since when.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? WaitingOn { get; set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? WaitingFor { get; set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? WaitingSince { get; set; }

        /// <summary>Cancelled while finally steps were left: the other steps are skipped, these run, and then the job is cancelled.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Cancelling { get; set; }

        public Step? Current => Steps.FirstOrDefault(s => s.State is StepState.Queued or StepState.Running or StepState.Interrupted or StepState.Failed);
        public bool Finished => State is JobState.Completed or JobState.Cancelled;

        /// <summary>
        /// Changes with every change to the job (<see cref="JobManager.Changed"/>): its serialized form, saved and copied for readers, is
        /// made again only then. Not saved.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal long Revision { get; set; }
    }

    /// <summary>Tools that may not be steps (job control itself).</summary>
    public static readonly HashSet<string> ControlTools = ["start_job", "list_jobs", "get_job", "update_job", "pause_job", "resume_job", "cancel_job"];

    /// <summary>The tool that logs the character a lost connection threw out back in.</summary>
    public const string LogBackInTool = "log_back_in";

    /// <summary>Tools that stop what a job step drives and pause that job themselves, so they may run while a step does.</summary>
    public static readonly HashSet<string> StopTools = ["stop_questing"];

    /// <summary>Steps that only wait (for time, or for the player to get somewhere): while they run, the agent may still act.</summary>
    public static readonly HashSet<string> PassiveTools = ["wait", "wait_until_arrived"];

    private readonly ToolRegistry tools;
    private readonly string file = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "jobs.json");
    private readonly List<Job> jobs;
    private readonly Lock sync = new();
    private readonly CancellationTokenSource shutdown = new();

    // Set at unload, after the last write. What still changes then (a step's run unwinding) is not written: a reloaded plugin has
    // taken the file over, and a late write would put back the states it changed and drop the jobs it added.
    private bool disposed;

    // jobs.json could not be read at the last save: said once, until a save goes through again.
    private bool unreadableSaid;
    private readonly SemaphoreSlim wake = new(0);
    private CancellationTokenSource? stepCts;
    private string? runningJobId;
    private long version;

    /// <summary>The last <see cref="Job.Revision"/> handed out. Under the lock.</summary>
    private long revisions;

    /// <summary>Each job serialized as of its revision, for the file and the copies readers get. Under the lock.</summary>
    private readonly Dictionary<string, (long Revision, string Json)> serialized = [];

    /// <summary>The copies the windows read, per job as of its revision (<see cref="AllForUi"/>). Under the lock.</summary>
    private readonly Dictionary<string, (long Revision, Job Copy)> uiCopies = [];

    /// <summary>Something to save (released by <see cref="RequestSave"/>), and something to save at once (a state change).</summary>
    private readonly SemaphoreSlim saveWanted = new(0, 1), saveAtOnce = new(0, 1);
    private bool saveUrgent;

    /// <summary>One write of jobs.json at a time, so a later snapshot is never overwritten by an earlier one.</summary>
    private readonly Lock writeSync = new();

    /// <summary>The other clients' entries as last read from the file, to take them into memory only when they changed.</summary>
    private string? othersOnDisk;

    /// <summary>How long log lines are gathered before they are written; a state change is written at once.</summary>
    private static readonly TimeSpan LogSaveDelay = TimeSpan.FromSeconds(1);

    public static JobManager? Instance { get; private set; }

    private readonly XivMcp.Permissions.ToolGate gate;

    private readonly Func<string?> account;

    private readonly PluginCompat compat;

    /// <summary>Jobs that ended outside the runner (cancelled, completed by update_job) and may still have to leave the bell.</summary>
    private readonly Queue<Job> leaveBell = new();

    /// <summary>A job this client shows and runs: its account's, or one without an owner.</summary>
    private bool Mine(Job j) => Owns(j.Owner, account());

    /// <summary>A job of this owner is this client's when the account is <paramref name="me"/> (ownerless jobs are anyone's).</summary>
    private static bool Owns(string? owner, string? me) => owner is null || owner == me;

    private readonly ConnectionWatch connection;

    /// <summary>Whether the player wants a job's lost connection answered by logging back in.</summary>
    private readonly Func<bool> logsBackIn;

    /// <summary>Gets the character into the state each step's tool needs before it runs.</summary>
    private readonly CharacterState character;

    /// <summary>
    /// Jobs a lost connection paused, by id: the character it was on and the reason it was given. They go on when the player logs back
    /// in as that character (<see cref="XivMcp.Jobs.ConnectionLoss"/>). Not saved: after a game restart they wait for a resume.
    /// </summary>
    private readonly Dictionary<string, (ulong ContentId, string Reason)> lostConnection = [];

    /// <summary>The game logged out during the running step's run: whatever the step reports, the logout stopped it.</summary>
    private bool loggedOutDuringRun;

    public JobManager(ToolRegistry tools, XivMcp.Permissions.ToolGate gate, Func<string?> account, PluginCompat compat, ConnectionWatch connection,
                      CharacterState character, Func<bool> logsBackIn)
    {
        this.character = character;
        this.logsBackIn = logsBackIn;
        this.tools = tools;
        this.gate = gate;
        this.account = account;
        this.compat = compat;
        this.connection = connection;
        connection.LoggedOut += OnLogout;
        connection.LoggedIn += OnLogin;
        try { jobs = File.Exists(file) ? JsonSerializer.Deserialize<List<Job>>(File.ReadAllText(file), JsonOptions) ?? [] : []; }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] jobs.json unreadable, starting empty: {ex.Message}"); jobs = []; }
        // Steps saved under a tool's old name run as the tool now (XivMcp.Mcp.ToolRenames).
        foreach (var s in jobs.SelectMany(j => j.Steps).Where(s => XivMcp.Mcp.ToolRenames.Current(s.Tool) != s.Tool)) s.Tool = XivMcp.Mcp.ToolRenames.Current(s.Tool);
        // Whatever was running when the plugin stopped resumes only when someone says so. Before the game's account is known (a fresh
        // start, until the lobby), every job counts: this account's would otherwise start by themselves at the first login. Other
        // accounts' jobs paused here are only this client's view; it never writes them, and takes them in from the file as they are.
        var known = account() is not null;
        foreach (var j in jobs.Where(j => !known || Mine(j)))
        {
            (j.WaitingOn, j.WaitingFor, j.WaitingSince) = (null, null, null);
            if (j.State is JobState.Running or JobState.Queued)
            {
                j.State = JobState.Paused;
                j.Reason = "Paused because the plugin was reloaded; resume_job to continue.";
            }
            // A step left running (also in a job paused at unload) stopped then, at the job's last change at the latest.
            foreach (var s in j.Steps.Where(s => s.State == StepState.Running))
            {
                s.State = StepState.Interrupted;
                if (s.FinishedUtc is null) s.EndRun(j.UpdatedUtc);
            }
        }
        lock (sync)
        {
            foreach (var j in jobs) Touch(j);
            Expire(DateTime.UtcNow);
        }
        Instance = this;
        _ = Task.Run(RunLoop);
        _ = Task.Run(SaveLoop);
        // The windows' first copy of every job (42 to 92 ms with 75 jobs, most of it the serializer's first use) is made now, off the
        // draw thread: the overlay asks for it on the first frame after loading.
        _ = Task.Run(AllForUi);
    }

    public void Dispose()
    {
        connection.LoggedOut -= OnLogout;
        connection.LoggedIn -= OnLogin;
        shutdown.Cancel();
        stepCts?.Cancel();
        lock (sync)
        {
            foreach (var j in jobs.Where(j => Mine(j) && j.State == JobState.Running))
            {
                j.State = JobState.Paused;
                j.Reason = "Paused because the plugin was unloaded; resume_job to continue.";
                foreach (var s in j.Steps.Where(s => s.State == StepState.Running))
                {
                    s.State = StepState.Interrupted;
                    s.EndRun(DateTime.UtcNow);
                }
                Touch(j);
            }
            disposed = true;
        }
        // Everything left unsaved, now: the background writer stopped with the plugin.
        WriteNow();
        Instance = null;
    }

    /// <summary>True while a job step is executing (other state-changing tool calls are refused then).</summary>
    public bool StepRunning
    {
        get { lock (sync) return runningJobId is not null; }
    }

    /// <summary>True while a step that acts in the game is running. Waiting steps (<see cref="PassiveTools"/>) don't block other calls.</summary>
    public bool ActingStepRunning
    {
        get { lock (sync) return runningJobId is not null && !runningPassive; }
    }

    private bool runningPassive;

    /// <summary>Whether a job step of <paramref name="tool"/> would be accepted: the tool exists, the plugin it needs is loaded and its module is on.</summary>
    public bool CanRun(string tool) => tools.TryGet(tool, out var t) && t.IsAvailable && gate.IsListed(t);

    /// <summary>A step update_job may still change: it hasn't run, or its run failed or was stopped by a pause.</summary>
    private static bool StillToCome(Step s) => s.State is StepState.Queued or StepState.Failed or StepState.Interrupted;

    /// <summary>A tool call in a few words for the player (<see cref="StepTitles"/>), item ids named.</summary>
    public static string? TitleOf(string tool, JsonObject? args) =>
        StepTitles.For(tool, args, s => uint.TryParse(s, out var id) && id > 0 && Items.Name(id) is { Length: > 0 } name ? name : s);

    private static void Titled(IEnumerable<Step> steps)
    {
        foreach (var s in steps) s.Title ??= TitleOf(s.Tool, s.Args);
    }

    /// <summary>The status of the step run going on now, and the job it belongs to (null between runs).</summary>
    private volatile StatusSink? liveStatus;
    private volatile string? liveStatusJob;

    /// <summary>
    /// What <paramref name="job"/>'s current step is doing: live while it runs (windows read this every frame, without the lock), else
    /// what its latest run said when it ended.
    /// </summary>
    public StatusSnapshot? StatusOf(Job job)
    {
        if (liveStatus is { } live && liveStatusJob == job.Id) return live.Snapshot;
        return job.Current?.LastStatus;
    }

    /// <summary>
    /// Notes that the client running these jobs just read them (for "your assistant has been told" on the overlay). Only the windows
    /// learn of it: nothing is saved or sent, so a waiting call that reads the job isn't woken by its own read.
    /// </summary>
    public void Told(IEnumerable<string> ids)
    {
        lock (sync)
        {
            var now = DateTime.UtcNow;
            foreach (var id in ids)
                if (jobs.FirstOrDefault(j => j.Id == id) is { } job)
                {
                    job.ToldUtc = now;
                    Touch(job);
                }
            Interlocked.Increment(ref version);
        }
    }

    /// <summary>A step run's milestones and warnings, in its job's log.</summary>
    private void StatusLog(Job job, Step step, string text)
    {
        lock (sync)
        {
            AddLog(job, $"{step.Id}: {text}");
            Changed(job, urgent: false);
        }
    }

    /// <summary>
    /// The memory of the running step if it is <paramref name="tool"/> (a copy), or null — also when the tool isn't running as a job
    /// step. Lets a step continue where an earlier run of it stopped instead of starting over. With <paramref name="lend"/> false,
    /// only the step's own memory (a retry or resume of this very step), never one lent by an earlier step.
    /// </summary>
    public JsonObject? StepMemory(string tool, bool lend = true)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || jobs.FirstOrDefault(j => j.Id == id) is not { } job || job.Current is not { } step || step.Tool != tool) return null;
            if (step.Memory is { } own) return own.DeepClone() as JsonObject;
            if (!lend) return null;
            // A step added in place of one that failed or was skipped (update_job replace_remaining) continues where that one
            // stopped: the most recent earlier unfinished step of the same tool lends its memory. A finished one doesn't, so
            // running the same list again after it completed starts over. The tool checks the memory still fits (same list).
            var index = job.Steps.IndexOf(step);
            for (var i = index - 1; i >= 0; i--)
            {
                var earlier = job.Steps[i];
                if (earlier.Tool != tool || earlier.Memory is null) continue;
                return earlier.State == StepState.Done ? null : earlier.Memory.DeepClone() as JsonObject;
            }
            return null;
        }
    }

    /// <summary>Stores the running step's memory (if that step is <paramref name="tool"/>) and saves the jobs.</summary>
    public void SetStepMemory(string tool, JsonObject memory)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || jobs.FirstOrDefault(j => j.Id == id) is not { } job || job.Current is not { } step || step.Tool != tool) return;
            step.Memory = memory.DeepClone() as JsonObject;
            Changed(job);
        }
    }

    /// <summary>
    /// Puts steps right after the running step, if it is <paramref name="tool"/>: for a step that plans the rest of its own job
    /// (do_custom_deliveries after a rank-up). They take the place of the unfinished steps an earlier run of the same step added, and
    /// every other step stays (see <see cref="XivMcp.Jobs.StepInsert"/>). Their ids get the running step's id in front. False when
    /// the tool is not running as a job step.
    /// </summary>
    public bool InsertAfterCurrent(string tool, List<Step> steps)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || jobs.FirstOrDefault(j => j.Id == id) is not { } job || job.Current is not { } step || step.Tool != tool) return false;
            foreach (var s in steps)
            {
                s.Id = XivMcp.Jobs.StepInsert.Id(step.Id, s.Id);
                if (step.Finally) s.Finally = true;
            }
            static bool Unfinished(Step s) => s.State is StepState.Queued or StepState.Failed or StepState.Interrupted;
            if (steps.Count > 0) Validate(steps, new Job { Steps = XivMcp.Jobs.StepInsert.Insert(job.Steps, step, [], s => s.Id, Unfinished) });
            Titled(steps);
            job.Steps = XivMcp.Jobs.FinallySteps.Arrange(XivMcp.Jobs.StepInsert.Insert(job.Steps, step, steps, s => s.Id, Unfinished), s => s.Finally);
            AddLog(job, $"Step {step.Id} added {steps.Count} step(s) after it.");
            Changed(job);
            return true;
        }
    }

    /// <summary>
    /// The steps still to come after the running step of <paramref name="tool"/>, in order: their tool and arguments (a copy). Empty when
    /// no step of that tool runs.
    /// </summary>
    public List<(string Tool, JsonObject Args)> StepsAfter(string tool)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || jobs.FirstOrDefault(j => j.Id == id) is not { } job || job.Current is not { } step || step.Tool != tool) return [];
            return job.Steps.SkipWhile(s => s != step).Skip(1).Where(s => s.State == StepState.Queued)
                .Select(s => (s.Tool, (JsonObject)s.Args.DeepClone())).ToList();
        }
    }

    /// <summary>A wait of the running step on the player (<see cref="WaitOnPlayer"/>); ending it says how it ended in the job's log.</summary>
    public sealed class PlayerWait(JobManager manager, Job job, DateTime since)
    {
        private int ended;

        /// <summary>Ends the wait (only this one: a later wait of the job stays); <paramref name="outcome"/> (e.g. "approved") goes into the log.</summary>
        public void End(string? outcome = null)
        {
            if (Interlocked.Exchange(ref ended, 1) == 0) manager.EndWait(job, since, outcome);
        }
    }

    /// <summary>
    /// The running step now waits for the player (an approval window: "approval"; something only they can do: "player"): its job says
    /// so (get_job, list_jobs, waitingOn) and wait_for_job returns, so the assistant can tell them. Only when the asking call is the
    /// running step itself, not a direct call made meanwhile. Null when it isn't.
    /// </summary>
    public PlayerWait? WaitOnPlayer(string kind, string what)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || liveStatus is not { } live || !ReferenceEquals(CallStatus.Current, live) ||
                jobs.FirstOrDefault(j => j.Id == id) is not { } job)
                return null;
            var since = DateTime.UtcNow;
            what = PlainText.Of(what);
            (job.WaitingOn, job.WaitingFor, job.WaitingSince) = (kind, what, since);
            AddLog(job, $"{job.Current?.Id}: waiting for {(kind == "approval" ? "your approval" : "you")}: {what}");
            Changed(job, urgent: false);
            return new PlayerWait(this, job, since);
        }
    }

    private void EndWait(Job job, DateTime since, string? outcome)
    {
        lock (sync)
        {
            if (job.WaitingOn is null || job.WaitingSince != since) return;
            if (outcome is not null) AddLog(job, $"{job.Current?.Id}: {outcome}.");
            (job.WaitingOn, job.WaitingFor, job.WaitingSince) = (null, null, null);
            Changed(job, urgent: false);
        }
    }

    /// <summary>What a tool that starts a job did: started one (<see cref="Job"/>), or added its steps to the job it runs in.</summary>
    public sealed record Launch(Job? Job, int Added)
    {
        /// <summary>The job it started, for the assistant: a copy read under the runner's lock, which may have started it already.</summary>
        public object? Started => Job is null ? null : Describe(Instance?.Get(Job.Id) ?? Job);

        /// <summary>When it ran as a job step: where its steps went.</summary>
        public string? AddedText => Job is null ? $"{Added} step(s) right after this one in the running job, which goes on with them." : null;

        public string? Next => Job is null ? null : $"wait_for_job id={Job.Id}";
    }

    /// <summary>
    /// For a tool that starts a job of its own: running as a job step, it puts its steps right after itself in that job
    /// (<see cref="InsertAfterCurrent"/>), so the job does them before going on; called directly, it starts a job with them.
    /// </summary>
    public Launch StartOrInsert(string tool, string name, List<Step> steps, string? client) =>
        InsertAfterCurrent(tool, steps) ? new Launch(null, steps.Count) : new Launch(Start(name, steps, client), 0);

    /// <summary>
    /// While the running step (if it is <paramref name="tool"/>) has the player in a conversation they want to see, such as a client's
    /// rank-up story: when it fails or is stopped then, the runner leaves the game as it is instead of recovering.
    /// </summary>
    public void PlayerInConversation(string tool, bool inConversation)
    {
        lock (sync)
        {
            if (runningJobId is not { } id || jobs.FirstOrDefault(j => j.Id == id)?.Current is not { } step || step.Tool != tool) return;
            playerInConversation = inConversation;
        }
    }

    private bool playerInConversation;

    /// <summary>The player took over during the running step (<see cref="PauseRunning"/>): until the next step starts.</summary>
    private bool playerTookOver;

    /// <summary>
    /// Pauses the running job if its current step is <paramref name="tool"/>, because the player took over (they stopped the plugin
    /// the step drives): the game is left as it is, without recovery, whatever the step reports on its way out, and the step's
    /// cancellation ends it. False when no such step runs.
    /// </summary>
    public bool PauseRunning(string tool, string reason)
    {
        string id;
        lock (sync)
        {
            if (runningJobId is not { } running || jobs.FirstOrDefault(j => j.Id == running)?.Current is not { } step || step.Tool != tool) return false;
            playerTookOver = true;
            id = running;
        }
        Pause(id, reason);
        return true;
    }

    /// <summary>
    /// The game logged out (not XIV MCP's own logout): every active job pauses. The running step is stopped, and a step that failed just
    /// before counts as stopped by the logout, since the game stops answering before it reports a lost connection. After a lost
    /// connection the jobs go on when the player logs back in as the same character (<see cref="OnLogin"/>); otherwise they wait. If the
    /// player wants that, a job of its own logs the character back in.
    /// </summary>
    private void OnLogout(ConnectionWatch.Logout logout)
    {
        if (logout.Kind == XivMcp.Jobs.ConnectionLoss.Kind.Deliberate) return;
        var lost = logout.Kind == XivMcp.Jobs.ConnectionLoss.Kind.ConnectionLost;
        CancellationTokenSource? stop = null;
        var waiting = false;
        lock (sync)
        {
            // A logout the player made: no job goes on by itself at the next login, whatever paused it before.
            if (!lost) lostConnection.Clear();
            foreach (var job in jobs.Where(j => Mine(j) && !j.Finished).ToList())
            {
                string? stepId = null;
                if (runningJobId == job.Id && job.State == JobState.Running)
                {
                    stepId = job.Current?.Id;
                    loggedOutDuringRun = true;
                    stop = stepCts;
                }
                // Only a lost connection: the game stops answering before it reports it, so a step that failed just before failed
                // because of it. Before a logout the player made, a failure is a failure.
                else if (lost && job.State == JobState.Pending && job.Current is { State: StepState.Failed, Short: false, FinishedUtc: { } failed } step &&
                         XivMcp.Jobs.ConnectionLoss.FailedBecause(failed, logout.At, FailureCauses.FromCode(step.Cause)))
                {
                    stepId = step.Id;
                    step.State = StepState.Interrupted;
                    step.Cause = null;
                    job.PendingSince = null;
                    AddLog(job, $"Step {step.Id} failed just before the logout ({step.Error}): counted as stopped by it.");
                }
                else if (job.State is not (JobState.Queued or JobState.Running)) continue;
                job.State = JobState.Paused;
                job.Reason = XivMcp.Jobs.ConnectionLoss.Reason(logout.Kind, logout.Code, stepId);
                AddLog(job, job.Reason);
                if (lost) lostConnection[job.Id] = (logout.ContentId, job.Reason);
            }
            // Also a job an earlier drop paused: lost again right after the login, it had no time to go on.
            waiting = lostConnection.Any(l => l.Value.ContentId == logout.ContentId && jobs.Any(j => j.Id == l.Key && j.State == JobState.Paused && j.Reason == l.Value.Reason));
            Changed();
        }
        // Stopped outside the lock and off the game's thread: cancelling runs the step's continuations right where it is called.
        if (stop is not null)
            _ = Task.Run(() =>
            {
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
            });
        // Nobody may be there to start it again, so it keeps trying through a long outage.
        if (lost && waiting && logsBackIn() && MayLogBackIn && !compat.AutoRetainerMultiMode)
            _ = Task.Run(() =>
            {
                try { LogBackIn(logout.Character, new JsonObject { ["timeout_minutes"] = 720 }, null); }
                catch (Exception ex) { Svc.Log.Warning($"[MCP] Logging back in after the lost connection didn't start: {ex.Message}"); }
            });
    }

    /// <summary>Whether the player's permissions let the login run (on Ask it asks first).</summary>
    private bool MayLogBackIn => CanRun(LogBackInTool) && tools.TryGet(LogBackInTool, out var tool) && gate.CheckTool(tool) != XivMcp.Permissions.PolicyMode.Deny;

    /// <summary>
    /// The job that logs the character a lost connection threw out back in: the one at work already, or a new one, which takes the place
    /// of one that gave up.
    /// </summary>
    public Job LogBackIn(string? character, JsonObject args, string? client)
    {
        lock (sync)
        {
            var earlier = jobs.Where(j => Mine(j) && !j.Finished && j.Steps is [{ Tool: LogBackInTool }]).ToList();
            if (earlier.FirstOrDefault(j => j.State is JobState.Queued or JobState.Running) is { } going) return Get(going.Id);
            foreach (var job in earlier) Cancel(job.Id);
            return Get(Start($"Log {character ?? "your character"} back in", [new Step { Id = "login", Tool = LogBackInTool, Args = args }], client).Id);
        }
    }

    private void OnLogin()
    {
        lock (sync)
            if (lostConnection.Count == 0) return;
        _ = Task.Run(ResumeAfterLogin);
    }

    /// <summary>
    /// After a login: once the character is in the world and plugins had a moment, the jobs a lost connection paused go on if this is
    /// their character, and keep waiting with a new reason if not. A job someone changed meanwhile is left as it is.
    /// </summary>
    private async Task ResumeAfterLogin()
    {
        static bool InWorld() => Svc.ClientState.IsLoggedIn && Svc.Objects.LocalPlayer is not null &&
                                 !Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas] &&
                                 !Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas51];
        try
        {
            // In the world, and still after a moment for plugins (a teleport right after the login is waited out); logged out again:
            // the next login looks again.
            ulong who = 0;
            string? name = null;
            while (who == 0)
            {
                while (!await Game.Run(InWorld).ConfigureAwait(false))
                {
                    if (!await Game.Run(() => Svc.ClientState.IsLoggedIn).ConfigureAwait(false)) return;
                    await Task.Delay(500, shutdown.Token).ConfigureAwait(false);
                }
                await Task.Delay(XivMcp.Jobs.ConnectionLoss.Settle, shutdown.Token).ConfigureAwait(false);
                (who, name) = await Game.Run(() => InWorld() ? (Svc.PlayerState.ContentId, Svc.Objects.LocalPlayer?.Name.TextValue) : (0UL, null))
                                        .ConfigureAwait(false);
            }
            var resumed = false;
            lock (sync)
            {
                foreach (var (id, mark) in lostConnection.ToList())
                {
                    lostConnection.Remove(id);
                    if (jobs.FirstOrDefault(j => j.Id == id) is not { State: JobState.Paused } job || job.Reason != mark.Reason) continue;
                    if (!XivMcp.Jobs.ConnectionLoss.ResumesAfterLogin(mark.ContentId, who))
                    {
                        job.Reason = XivMcp.Jobs.ConnectionLoss.OtherCharacter(name);
                        AddLog(job, job.Reason);
                        continue;
                    }
                    job.State = JobState.Queued;
                    job.Reason = null;
                    AddLog(job, "Back in as the same character after the lost connection: resumed.");
                    resumed = true;
                }
                Changed();
            }
            if (resumed) wake.Release();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Resuming jobs after the login failed: {ex.Message}"); }
    }

    /// <summary>
    /// A tool calling another inside its own call (deliver_to_grand_company buying what its window approved): through the permission
    /// gate like any call (audited; Deny refuses it), as the same caller, its status a level of the calling tool's.
    /// </summary>
    public Task<object?> CallInside(string tool, ToolArgs args, ToolArgs outer, CancellationToken ct)
    {
        if (!tools.TryGet(tool, out var found)) throw new ToolException($"The tool '{tool}' isn't there (its module may be off).");
        args.InsideCall = true;
        return gate.InvokeAsync(found, args, ct, outer.InJob, outer.Caller);
    }

    /// <summary>The id of the step running now, or null.</summary>
    public string? RunningStepId
    {
        get { lock (sync) return runningJobId is { } id && jobs.FirstOrDefault(j => j.Id == id)?.Current is { State: StepState.Running } step ? step.Id : null; }
    }

    /// <summary>The job whose step runs now, or null.</summary>
    public string? RunningJobId
    {
        get { lock (sync) return runningJobId; }
    }

    public string? RunningJobName
    {
        get { lock (sync) return runningJobId is { } id ? jobs.FirstOrDefault(j => j.Id == id)?.Name : null; }
    }

    // ------------------------------------------------------------------ control

    public Job Start(string name, List<Step> steps, string? client)
    {
        Validate(steps);
        Titled(steps);
        var job = new Job { Id = NewId(), Name = name, Client = client, Owner = account(), Steps = XivMcp.Jobs.FinallySteps.Arrange(steps, s => s.Finally) };
        lock (sync)
        {
            jobs.Add(job);
            AddLog(job, $"Created with {steps.Count} step(s).");
            Changed(job);
        }
        wake.Release();
        return job;
    }

    private List<Job>? uiSnapshot;
    private long uiSnapshotVersion = -1;

    /// <summary>
    /// Fresh copies of all jobs (newest first), taken under the runner's lock at the moment of the call. Tools and the plugin API read
    /// this: an answer to the agent must show the job as it is now, never a copy shared with (and kept alive by) someone else.
    /// </summary>
    public List<Job> All()
    {
        lock (sync) return Copy(jobs.Where(Mine).OrderByDescending(j => j.CreatedUtc));
    }

    /// <summary>
    /// The same for windows drawn every frame (overlay, Jobs tab): shared copies, rebuilt when the jobs changed and then only for the
    /// jobs that did, so a frame never serializes every job. Not for tool answers — use <see cref="All"/> or <see cref="Get"/>.
    /// </summary>
    public List<Job> AllForUi()
    {
        lock (sync)
        {
            var v = Interlocked.Read(ref version);
            if (uiSnapshot is null || uiSnapshotVersion != v)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var list = new List<Job>();
                foreach (var job in jobs.Where(Mine).OrderByDescending(j => j.CreatedUtc))
                {
                    if (job.Revision == 0 || !uiCopies.TryGetValue(job.Id, out var known) || known.Revision != job.Revision)
                        uiCopies[job.Id] = known = (job.Revision, CopyOf(job));
                    list.Add(known.Copy);
                }
                Prune(uiCopies);
                uiSnapshot = list;
                uiSnapshotVersion = v;
                if (watch.Elapsed > TimeSpan.FromMilliseconds(5))
                    Svc.Log.Information($"[MCP] Copying the jobs for the windows took {watch.ElapsedMilliseconds} ms.");
            }
            return uiSnapshot;
        }
    }

    /// <summary>A fresh copy of one job, read under the runner's lock (throws if unknown).</summary>
    public Job Get(string id)
    {
        lock (sync) return CopyOf(Find(id));
    }

    /// <summary>True while a job waits to run or runs (cheap: no copies).</summary>
    public bool AnyActive
    {
        get { lock (sync) return jobs.Any(j => Mine(j) && j.State is JobState.Queued or JobState.Running); }
    }

    /// <summary>Deep copies (JSON round trip), so readers never share objects with the runner. Under the lock.</summary>
    private List<Job> Copy(IEnumerable<Job> source) => source.Select(CopyOf).ToList();

    private Job CopyOf(Job job) => JsonSerializer.Deserialize<Job>(JsonOf(job), JsonOptions)!;

    public void Pause(string id, string reason = "Paused.")
    {
        lock (sync)
        {
            var job = Find(id);
            if (job.Finished) throw new ToolException($"Job {job.Id} has already {job.State.ToString().ToLowerInvariant()}.");
            job.State = JobState.Paused;
            job.Reason = reason;
            AddLog(job, reason);
            if (runningJobId == job.Id) stepCts?.Cancel();
            Changed(job);
        }
    }

    public void Resume(string id)
    {
        lock (sync)
        {
            var job = Find(id);
            if (job.Finished) throw new ToolException($"Job {job.Id} has already {job.State.ToString().ToLowerInvariant()}.");
            if (job.Current is { State: StepState.Failed } failed)
                throw new ToolException(failed.Short
                    ? "The current step fell short; use update_job with action accept (take it as it is), retry or skip (or change the steps) first."
                    : "The current step failed; use update_job with action retry or skip (or change the steps) first.") { Cause = FailureCause.Precondition };
            job.State = JobState.Queued;
            job.Reason = null;
            AddLog(job, "Resumed.");
            Changed(job);
        }
        wake.Release();
    }

    /// <summary>
    /// Cancels a job. With finally steps left, the other steps that have not run are skipped (a running one is stopped) and the finally
    /// steps run first; cancelling again stops the job at once.
    /// </summary>
    public void Cancel(string id)
    {
        lock (sync)
        {
            var job = Find(id);
            if (job.Finished) return;
            if (XivMcp.Jobs.FinallySteps.CleansUp(job.Steps, s => s.Finally, s => s.State is not (StepState.Done or StepState.Skipped), job.Cancelling))
            {
                job.Cancelling = true;
                foreach (var s in XivMcp.Jobs.FinallySteps.SkippedByCancel(job.Steps, s => s.Finally, s => s.State is StepState.Queued or StepState.Failed or StepState.Interrupted))
                {
                    s.State = StepState.Skipped;
                    s.FinishedUtc = DateTime.UtcNow;
                }
                job.Reason = "Cancelling: its finally steps run first. Cancel again to stop at once.";
                AddLog(job, "Cancelled: the steps left are skipped, and the finally steps run.");
                // A finally step running now goes on; any other running step is stopped, and the runner skips it.
                if (runningJobId == job.Id) { if (job.Current is { Finally: false }) stepCts?.Cancel(); }
                else job.State = JobState.Queued;
                Changed(job);
            }
            else
            {
                job.State = JobState.Cancelled;
                job.Reason = "Cancelled.";
                Approvals.EndJob(job.Id);
                JobConsents.End(job.Id);
                AddLog(job, "Cancelled.");
                if (runningJobId == job.Id) stepCts?.Cancel();
                else leaveBell.Enqueue(job);
                Changed(job);
            }
        }
        wake.Release();
    }

    /// <summary>One step's change for <see cref="Update"/>: which step (edit, remove), its new arguments and note, where new steps go (insert).</summary>
    public sealed record StepChange(string? Step = null, JsonObject? Args = null, string? Note = null, string? Before = null, string? After = null);

    /// <summary>
    /// Changes a job that is not running a step right now: retry / skip the current step, append, insert or replace steps, edit or
    /// remove one step still to come.
    /// </summary>
    public Job Update(string id, string action, List<Step>? steps, bool resume, StepChange? change = null)
    {
        change ??= new StepChange();
        lock (sync)
        {
            var job = Find(id);
            if (job.Finished) throw new ToolException($"Job {job.Id} has already {job.State.ToString().ToLowerInvariant()}.");
            // While a step runs, the steps still to come can change (the runner reads the job's steps again once the step ends); the
            // running step itself, and retry or skip, wait for a pause.
            var running = runningJobId == job.Id;
            if (running && action is "retry" or "skip" or "accept") throw new ToolException($"A step of this job is running; pause_job first to {action} it.");
            var runningStep = running ? job.Steps.FirstOrDefault(s => s.State == StepState.Running) : null;
            // New steps are arranged before the finally steps: with a finally step running they would come after a clean-up that ran.
            if (runningStep is { Finally: true } && steps?.Any(s => !s.Finally) == true)
                throw new ToolException($"Step {runningStep.Id} is a finally step running now: only finally steps can be added until it ends.");
            if (job.Cancelling && steps?.Any(s => !s.Finally) == true)
                throw new ToolException("The job is being cancelled: only its finally steps run, so only finally steps can be added.");
            var current = job.Current;
            switch (action)
            {
                case "retry":
                    if (current is null) throw new ToolException("No step to retry.");
                    current.State = StepState.Queued; current.Error = null; current.Cause = null; current.Short = false;
                    job.Reason = null; // the failure it said is dealt with
                    AddLog(job, $"Step {current.Id} ({current.Tool}) will be retried.");
                    break;
                case "accept":
                    if (current is not { State: StepState.Failed, Short: true })
                        throw new ToolException("accept takes a step that fell short as it is; the current step " +
                                                (current is null ? "doesn't exist." : current.State == StepState.Failed ? "failed: retry or skip it." : "didn't fall short."));
                    current.State = StepState.Done; current.Error = null;
                    job.Reason = null;
                    AddLog(job, $"Step {current.Id} ({current.Tool}) accepted as it is.");
                    break;
                case "skip":
                    if (current is null) throw new ToolException("No step to skip.");
                    current.State = StepState.Skipped; current.FinishedUtc = DateTime.UtcNow;
                    job.Reason = null;
                    AddLog(job, $"Skipped step {current.Id} ({current.Tool}).");
                    break;
                case "append":
                    Validate(steps ?? throw new ToolException("append needs 'steps'."), job);
                    Titled(steps);
                    job.Steps = XivMcp.Jobs.FinallySteps.Arrange(job.Steps.Concat(steps), s => s.Finally);
                    AddLog(job, $"Appended {steps.Count} step(s).");
                    break;
                case "insert":
                {
                    Validate(steps ?? throw new ToolException("insert needs 'steps'."), job);
                    Titled(steps);
                    var at = StepEdits.InsertAt(job.Steps.Select(s => s.Id).ToList(), job.Steps.Select(StillToCome).ToList(), change.Before, change.After);
                    job.Steps.InsertRange(at, steps);
                    job.Steps = XivMcp.Jobs.FinallySteps.Arrange(job.Steps, s => s.Finally);
                    AddLog(job, $"Inserted {steps.Count} step(s) {(change.Before is { Length: > 0 } b ? $"before {b}" : $"after {change.After}")}.");
                    break;
                }
                case "edit":
                {
                    var step = job.Steps[StepEdits.Changeable(job.Steps.Select(s => s.Id).ToList(), job.Steps.Select(StillToCome).ToList(), change.Step, "edit", runningStep?.Id)];
                    if (change.Args is null && change.Note is null) throw new ToolException("edit needs 'args' (the arguments to change) or 'note'.");
                    if (change.Args is { } changes)
                    {
                        step.Args = StepEdits.Merge(step.Args, changes);
                        step.Title = TitleOf(step.Tool, step.Args);
                    }
                    if (change.Note is { } note) step.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
                    AddLog(job, $"Edited step {step.Id}" + (change.Args is { Count: > 0 } a ? $": {string.Join(", ", a.Select(kv => kv.Key))}." : "."));
                    break;
                }
                case "remove":
                {
                    var step = job.Steps[StepEdits.Changeable(job.Steps.Select(s => s.Id).ToList(), job.Steps.Select(StillToCome).ToList(), change.Step, "remove", runningStep?.Id)];
                    job.Steps.Remove(step);
                    AddLog(job, $"Removed step {step.Id} ({step.Shown}).");
                    break;
                }
                case "replace_remaining":
                {
                    if (steps is null) throw new ToolException("replace_remaining needs 'steps'.");
                    // The finally steps left stay, unless new finally steps take their place.
                    var newFinally = steps.Any(s => s.Finally);
                    bool Replaced(Step s) => s.State is StepState.Queued or StepState.Failed or StepState.Interrupted && (!s.Finally || newFinally);
                    // A step that ran and stopped (failed, or paused) stays as skipped history under a new id, so the new steps may use its
                    // id and a new step of its tool picks up where it stopped (StepMemory); steps that never ran go.
                    var history = job.Steps.Where(s => Replaced(s) && s.State is StepState.Failed or StepState.Interrupted).ToList();
                    var kept = job.Steps.Where(s => !Replaced(s) || history.Contains(s)).ToList();
                    var taken = kept.Select(s => s.Id).Concat(steps.Select(s => s.Id)).Where(i => !string.IsNullOrWhiteSpace(i)).ToHashSet();
                    var renamed = new Dictionary<Step, string>();
                    foreach (var h in history)
                    {
                        renamed[h] = StepEdits.HistoryId(h.Id, taken);
                        taken.Add(renamed[h]);
                    }
                    Validate(steps, new Job { Steps = kept.Select(s => new Step { Id = renamed.TryGetValue(s, out var r) ? r : s.Id }).ToList() });
                    Titled(steps);
                    foreach (var (h, newId) in renamed)
                    {
                        AddLog(job, $"Step {h.Id} ({h.Tool}) replaced: kept as {newId}, skipped.");
                        h.Id = newId;
                        h.State = StepState.Skipped;
                        h.FinishedUtc ??= DateTime.UtcNow;
                    }
                    job.Steps = XivMcp.Jobs.FinallySteps.Arrange(kept.Concat(steps), s => s.Finally);
                    AddLog(job, $"Replaced the remaining steps with {steps.Count} step(s).");
                    break;
                }
                default:
                    throw new ToolException("action must be retry, skip, accept, append, insert, edit, remove or replace_remaining.");
            }
            // A running job goes on as it is: the runner takes the changed steps after the running one. A paused one whose step is still
            // winding down is resumed when asked: the runner then runs the stopped step again.
            if (resume && (!running || job.State == JobState.Paused)) { job.State = JobState.Queued; job.Reason = null; }
            else if (!running && job.State != JobState.Paused)
            {
                if (job.State != JobState.Pending) job.PendingSince = DateTime.UtcNow;
                job.State = JobState.Pending;
                job.Reason ??= "Changed; resume_job to continue.";
            }
            if (job.Current is null && job.State == JobState.Queued)
            {
                Complete(job);
                leaveBell.Enqueue(job);
                wake.Release();
            }
            Changed(job);
            if (resume && job.State == JobState.Queued) wake.Release();
            return job;
        }
    }

    // ------------------------------------------------------------------ running

    private async Task RunLoop()
    {
        while (!shutdown.IsCancellationRequested)
        {
            try { await wake.WaitAsync(TimeSpan.FromSeconds(5), shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            while (true)
            {
                Job? ended;
                lock (sync) ended = leaveBell.Count > 0 ? leaveBell.Dequeue() : null;
                if (ended is null) break;
                await LeaveBell(ended).ConfigureAwait(false);
            }

            Job? job;
            Step? step;
            JsonObject args;
            StatusSink? status = null;
            lock (sync)
            {
                job = jobs.Where(j => Mine(j) && j.State is JobState.Queued or JobState.Running).OrderBy(j => j.CreatedUtc).FirstOrDefault();
                if (job is null) continue;
                step = job.Current;
                if (step is null) args = new JsonObject(); // completed below, once the bell its steps left open is closed
                else
                {
                    try { args = Resolve(job, step.Args); }
                    catch (ToolException ex) { Fail(job, step, ex.Message); Changed(job); continue; }
                    step.Title = TitleOf(step.Tool, args) ?? step.Title;
                    job.State = JobState.Running;
                    job.Reason = null;
                    step.State = StepState.Running;
                    step.StartedUtc = DateTime.UtcNow;
                    step.FinishedUtc = null; // a resumed or retried step: its earlier run's end is not this run's
                    step.LastStatus = null;
                    step.Attempts++;
                    // This run's status: the tool, the helpers it uses and the runner after it (recovery, retry, the bell) report here.
                    var (runJob, runStep) = (job, step);
                    status = new StatusSink { Log = text => StatusLog(runJob, runStep, text) };
                    liveStatus = status;
                    liveStatusJob = job.Id;
                    CallStatus.Current = status;
                    runningJobId = job.Id;
                    runningPassive = PassiveTools.Contains(step.Tool);
                    playerInConversation = false;
                    playerTookOver = false;
                    loggedOutDuringRun = false;
                    stepCts?.Dispose();
                    stepCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    AddLog(job, $"Step {step.Id}: {step.Tool} started.");
                    Changed(job);
                }
            }
            if (step is null)
            {
                await LeaveBell(job).ConfigureAwait(false);
                lock (sync)
                {
                    if (job.Current is null && job.State is JobState.Queued or JobState.Running) Complete(job);
                    Changed(job);
                }
                continue;
            }

            object? result = null;
            string? error = null;
            var cause = FailureCause.Unknown;
            object? details = null;
            var interrupted = false;
            var keptRetainer = false;
            try
            {
                if (!tools.TryGet(step.Tool, out var stepTool)) throw new ToolException($"The tool '{step.Tool}' no longer exists (its plugin was unloaded or unregistered it).");
                if (!stepTool.IsAvailable) throw new ToolException($"'{step.Tool}' is not available right now (the plugin it needs is not loaded or not allowed).");
                // The state the step's tool needs (ToolNeeds): a zone loaded, the bell left or reached, the character out of a menu. A
                // step that acts in game right after travel would find the zone still loading; crafting started at the bell fails.
                if (!runningPassive)
                {
                    var need = stepTool.Provider.Trust == ProviderTrust.ThirdParty ? XivMcp.Ui.CharacterNeed.Any : XivMcp.Ui.ToolNeeds.Of(step.Tool);
                    var ready = await character.Reach(need, CallerOf(job), stepCts.Token).ConfigureAwait(false);
                    if (ready.Count > 0) lock (sync) { AddLog(job, $"Step {step.Id}: before it: {string.Join(" ", ready)}"); Changed(job, urgent: false); }
                }
                result = await gate.InvokeAsync(stepTool, new ToolArgs(args), stepCts.Token, inJob: true, caller: CallerOf(job), status: status).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { interrupted = true; }
            catch (ToolException ex) { error = ex.Message; cause = FailureCauses.Of(ex); details = ex.Details; keptRetainer = RetainerUi.DismissalDeclined(ex); }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; cause = FailureCause.Internal; Svc.Log.Error(ex, $"[MCP] Job step {step.Tool} failed"); }
            var partial = result as PartialResult;
            // The bell this step left open, for the job to leave at its end. Not during a waiting step: direct calls may use the bell then,
            // and what they leave open is theirs. Not when the player kept a retainer for its buyback: asking again would only repeat it.
            if (keptRetainer) job.BellStamp = 0;
            else if (!runningPassive && RetainerUi.LeftOpenStamp is var stamp && stamp != 0 && stamp >= step.StartedUtc!.Value.Ticks) job.BellStamp = stamp;

            // A step that failed or was stopped can leave the character in a conversation or window that blocks everything after it.
            // A retainer the player chose to keep (buyback) is left too: recovery would only ask the same question again.
            bool leftToPlayer, loggedOut;
            lock (sync)
            {
                leftToPlayer = playerInConversation || playerTookOver || keptRetainer;
                loggedOut = loggedOutDuringRun;
            }
            // After a logout there is no character to free.
            var recovery = !loggedOut && XivMcp.Jobs.StepRecovery.ShouldRecover(error is not null || interrupted, runningPassive, shutdown.IsCancellationRequested, leftToPlayer)
                ? await Recover(job).ConfigureAwait(false) : null;

            // Failures that only mean the game was briefly busy (still loading after travel, the market board not answering) are run again.
            var autoRetry = error is not null && !interrupted && !loggedOut && XivMcp.Jobs.StepRetry.ShouldRetry(error, step.Attempts);
            if (autoRetry)
            {
                using var retrying = CallStatus.Push($"Trying again in {XivMcp.Jobs.StepRetry.Delay.TotalSeconds:0} s", Activities.Wait,
                                                     ends: DateTime.UtcNow + XivMcp.Jobs.StepRetry.Delay);
                try { await Task.Delay(XivMcp.Jobs.StepRetry.Delay, shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            var finishing = false;
            var finishCt = shutdown.Token;
            lock (sync)
            {
                if ((error is not null || interrupted) && leftToPlayer)
                    AddLog(job, $"Step {step.Id}: no recovery: the game is left as the player has it (a conversation they want to see, or they took over).");
                if (recovery is { Actions.Count: > 0 } || recovery?.Problem is not null)
                    AddLog(job, $"Step {step.Id}: recovery: {string.Join(" ", recovery.Actions)}{(recovery.Problem is { } p ? $" Not free: {p}" : " The character is free.")}");
                runningJobId = null;
                runningPassive = false;
                (job.WaitingOn, job.WaitingFor, job.WaitingSince) = (null, null, null);
                step.EndRun(DateTime.UtcNow);
                step.LastStatus = status?.Snapshot is { IsEmpty: false } last ? last : null;
                // The game logged out during the run (also during recovery or the wait before a retry): the logout stopped the step,
                // whatever it reported, and the job is paused (OnLogout).
                if (loggedOutDuringRun && !interrupted && (error ?? partial?.Summary) is { } ended)
                {
                    AddLog(job, $"Step {step.Id} ended after the logout: {ended}");
                    interrupted = true;
                }
                if (job.Cancelling && !step.Finally && (interrupted || error is not null || partial is not null))
                {
                    // Stopped by the cancel: skipped, and the finally steps run next.
                    step.State = StepState.Skipped;
                    step.Error = error;
                    AddLog(job, $"Step {step.Id} stopped by the cancel; the finally steps run next.");
                    if (job.State == JobState.Running) job.State = JobState.Queued;
                }
                else if (interrupted)
                {
                    step.State = StepState.Interrupted;
                    AddLog(job, $"Step {step.Id} interrupted ({job.State.ToString().ToLowerInvariant()}).");
                    if (job.State == JobState.Running) { job.State = JobState.Paused; job.Reason = "Interrupted."; }
                }
                else if (error is not null && autoRetry && job.State == JobState.Running)
                {
                    step.State = StepState.Queued;
                    step.Error = error;
                    AddLog(job, $"Step {step.Id} failed ({error}); trying again by itself (attempt {step.Attempts + 1}).");
                    job.State = JobState.Queued;
                }
                else if (error is not null && !step.BestEffort)
                {
                    Fail(job, step, error, cause, details);
                }
                else if (partial is not null && !step.AcceptPartial && !step.BestEffort)
                {
                    FallShort(job, step, partial);
                }
                else
                {
                    if (error is not null)
                    {
                        // Best effort: the failure is kept on the step, which is skipped, and the job goes on.
                        step.State = StepState.Skipped;
                        step.Error = PlainText.Of(error);
                        step.Cause = FailureCauses.Code(cause == FailureCause.Unknown ? FailureCauses.Classify(error) : cause);
                        step.Result = details is null ? null : ToNode(details);
                        AddLog(job, $"Step {step.Id} failed, and the job goes on (best effort): {step.Error}");
                    }
                    else
                    {
                        step.State = StepState.Done;
                        step.Error = null;
                        step.Cause = null;
                        step.Short = partial is not null;
                        step.Result = ToNode(result);
                        AddLog(job, partial is null ? $"Step {step.Id}: {step.Tool} done." : $"Step {step.Id}: {step.Tool} done, short as the step allows: {partial.Summary}");
                    }
                    // The last step: the job completes once the bell its steps left open is closed. Until then it still counts as a
                    // running step: other acting calls and update_job wait, and pause or cancel stop the leaving.
                    if (job.Current is null && job.BellStamp != 0)
                    {
                        finishing = true;
                        runningJobId = job.Id;
                        finishCt = stepCts?.Token ?? shutdown.Token;
                    }
                    else if (job.Current is null) Complete(job);
                    else if (job.State == JobState.Running) job.State = JobState.Queued;
                }
                Changed(job);
            }
            if (finishing)
            {
                await LeaveBell(job, finishCt).ConfigureAwait(false);
                lock (sync)
                {
                    runningJobId = null;
                    if (job.Current is null && !job.Finished) Complete(job);
                    Changed(job);
                }
            }
            liveStatus = null;
            liveStatusJob = null;
            CallStatus.Current = null;
            if (!finishing && job.Finished) await LeaveBell(job).ConfigureAwait(false);
            wake.Release();
        }
    }

    /// <summary>
    /// Retainer tools leave the retainer they used open for the next one; once the job is over nothing comes after its steps, so
    /// the summoning bell they left open is closed (asking the player first, as ever, when a retainer still holds what it sold).
    /// </summary>
    private async Task LeaveBell(Job job, CancellationToken? cancel = null)
    {
        if (job.BellStamp == 0) return;
        var stamp = job.BellStamp;
        job.BellStamp = 0;
        var ct = cancel ?? shutdown.Token;
        // Retainer tools wait for this: none can open a retainer while the bell is being left.
        try { await Tools.InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            // Untouched since the job's step: anything that used the bell after it (a direct call, the player) keeps it.
            if (RetainerUi.LeftOpenStamp != stamp || !await Game.Run(() => RetainerUi.AtBellAtAll).ConfigureAwait(false)) return;
            using var leaving = CallStatus.Push("Leaving the summoning bell", Activities.Work);
            if (await RetainerUi.GoTo(XivMcp.Ui.RetainerTarget.Away, compat, CallerOf(job), ct).ConfigureAwait(false))
                lock (sync) { AddLog(job, "Left the summoning bell its steps had left open."); Changed(job, urgent: false); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lock (sync) { AddLog(job, $"The summoning bell its steps left open is still open: {ex.Message}"); Changed(job, urgent: false); }
        }
        finally { Tools.InventoryActionTools.Gate.Release(); }
    }

    /// <summary>Recovery after a step of <paramref name="job"/>, asking (where it must) in the name of whoever runs the job.</summary>
    private async Task<Recovery.Result?> Recover(Job job)
    {
        // At the title screen there is no character to free.
        if (!await Game.Run(() => Svc.ClientState.IsLoggedIn).ConfigureAwait(false)) return null;
        try { return await Recovery.Run(shutdown.Token, caller: CallerOf(job)).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Recovery after a job step failed: {ex.Message}");
            return new Recovery.Result(false, [], ex.Message);
        }
    }

    private void Fail(Job job, Step step, string error, FailureCause cause = FailureCause.Unknown, object? details = null)
    {
        error = PlainText.Of(error);
        step.State = StepState.Failed;
        step.Error = error;
        step.Short = false;
        step.Cause = FailureCauses.Code(cause == FailureCause.Unknown ? FailureCauses.Classify(error) : cause);
        // What the step did and found before it failed: the assistant reads it in get_job, the reason and log stay one line.
        step.Result = details is null ? null : ToNode(details);
        job.State = JobState.Pending;
        job.PendingSince = DateTime.UtcNow;
        var left = job.Steps.Where(s => s.Finally && s.State is StepState.Queued).Select(s => s.Note ?? s.Tool).ToList();
        job.Reason = job.Cancelling
            ? $"Step {step.Id} ({step.Tool}) failed while the job is being cancelled: {error}. Retry or skip it (update_job), or cancel again to stop at once."
            : $"Step {step.Id} ({step.Tool}) failed: {error} — waiting for retry, skip, new steps or cancel (update_job)." +
              (step.Finally || left.Count == 0 ? "" : $" Cancelling still runs its finally steps: {string.Join("; ", left)}.");
        AddLog(job, $"Step {step.Id} failed: {error}");
        Svc.Log.Information($"[MCP] Job '{job.Name}' pending: step {step.Id} ({step.Tool}) failed");
    }

    /// <summary>
    /// A step that did part of its work (<see cref="PartialResult"/>): it waits like a failed one, so the steps after it don't go on as if
    /// everything was done, with what it did and what is left as its result. accept takes it as it is.
    /// </summary>
    private void FallShort(Job job, Step step, PartialResult partial)
    {
        var summary = PlainText.Of(partial.Summary);
        step.State = StepState.Failed;
        step.Short = true;
        step.Error = summary;
        step.Cause = null;
        // Too big for the job file whole: what is left stays readable, the rest is cut.
        step.Result = ToNode(partial) is JsonObject whole ? whole
            : new JsonObject { ["outcome"] = "partial", ["summary"] = summary, ["left"] = JsonSerializer.SerializeToNode(partial.Left, JsonOptions), ["cut"] = true };
        job.State = JobState.Pending;
        job.PendingSince = DateTime.UtcNow;
        var left = job.Steps.Where(s => s.Finally && s.State is StepState.Queued).Select(s => s.Note ?? s.Tool).ToList();
        job.Reason = job.Cancelling
            ? $"Step {step.Id} ({step.Tool}) fell short while the job is being cancelled: {summary} Accept, retry or skip it (update_job), or cancel again to stop at once."
            : $"Step {step.Id} ({step.Tool}) fell short: {summary} Waiting for accept (take it as it is), retry, skip, new steps or cancel (update_job)." +
              (step.Finally || left.Count == 0 ? "" : $" Cancelling still runs its finally steps: {string.Join("; ", left)}.");
        AddLog(job, $"Step {step.Id} fell short: {summary}");
        Svc.Log.Information($"[MCP] Job '{job.Name}' pending: step {step.Id} ({step.Tool}) fell short");
    }

    private void Complete(Job job)
    {
        Approvals.EndJob(job.Id);
        JobConsents.End(job.Id);
        if (job.Cancelling)
        {
            job.State = JobState.Cancelled;
            job.Reason = "Cancelled after its finally steps ran.";
            AddLog(job, "Cancelled after the finally steps ran.");
            return;
        }
        job.State = JobState.Completed;
        job.Reason = null;
        AddLog(job, "Completed.");
    }

    /// <summary>Replaces "{{stepId.path}}" placeholders with values from earlier step results (see XivMcp.Jobs.Placeholders).</summary>
    private static JsonObject Resolve(Job job, JsonObject args) => XivMcp.Jobs.Placeholders.Resolve(args, stepId =>
    {
        var step = job.Steps.FirstOrDefault(s => s.Id == stepId) ?? throw new ToolException($"No step '{stepId}' in this job.");
        return step.State == StepState.Done && step.Result is not null ? step.Result : throw new ToolException($"Step '{stepId}' has no result yet.");
    });

    private void Validate(List<Step> steps, Job? job = null)
    {
        if (steps.Count == 0) throw new ToolException("A job needs at least one step.");
        var used = new HashSet<string>((job?.Steps ?? []).Select(s => s.Id));
        var n = used.Count;
        foreach (var s in steps)
        {
            if (!tools.TryGet(s.Tool, out var stepTool)) throw new ToolException($"Unknown tool '{s.Tool}' in a step.");
            if (ControlTools.Contains(s.Tool)) throw new ToolException($"'{s.Tool}' can't be a job step.");
            if (!stepTool.IsAvailable) throw new ToolException($"'{s.Tool}' is not available right now (the plugin it needs is not loaded).");
            if (!gate.IsListed(stepTool)) throw new ToolException($"'{s.Tool}' is turned off in /xivmcp → Modules.");
            if (string.IsNullOrWhiteSpace(s.Id)) s.Id = $"s{++n}";
            if (!used.Add(s.Id)) throw new ToolException($"Duplicate step id '{s.Id}'.");
        }
    }

    private Job Find(string id) =>
        jobs.Where(Mine).FirstOrDefault(j => j.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? jobs.Where(j => Mine(j) && j.Name.Equals(id, StringComparison.OrdinalIgnoreCase) && !j.Finished).OrderByDescending(j => j.CreatedUtc).FirstOrDefault()
        ?? jobs.Where(j => Mine(j) && j.Name.Equals(id, StringComparison.OrdinalIgnoreCase)).OrderByDescending(j => j.CreatedUtc).FirstOrDefault()
        ?? throw new ToolException($"No job '{id}'. Use list_jobs.");

    private static void AddLog(Job job, string line)
    {
        // UTC, ":" whatever the culture: the window splits the time off by that shape (JobTimeline.SplitLog).
        job.Log.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss} {PlainText.Of(line)}"));
        if (job.Log.Count > 200) job.Log.RemoveRange(0, job.Log.Count - 200);
        job.UpdatedUtc = DateTime.UtcNow;
    }

    /// <summary>Finished jobs are kept this long; a paused or waiting job nobody touched for this long is cancelled.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);

    /// <summary>
    /// After <paramref name="job"/> changed (null: any number of jobs did): readers see it, waiting calls wake, and it is saved, at once
    /// when <paramref name="urgent"/> (a state change: what a reload or a crash resumes from), else with the next moment's other log
    /// lines. Under the lock; the file is written by <see cref="SaveLoop"/>, outside it.
    /// </summary>
    private void Changed(Job? job = null, bool urgent = true)
    {
        var now = DateTime.UtcNow;
        Expire(now);
        // Keep finished jobs for a while, then drop them.
        jobs.RemoveAll(j => j.Finished && now - j.UpdatedUtc > KeptFor);
        if (job is not null) Touch(job);
        else foreach (var j in jobs) Touch(j);
        RequestSave(urgent);
        Interlocked.Increment(ref version);
        Updated?.Invoke(this);
    }

    /// <summary>Gives the job a new revision: what was serialized or copied of it is out of date. Under the lock.</summary>
    private void Touch(Job job) => job.Revision = ++revisions;

    /// <summary>Asks <see cref="SaveLoop"/> to write the file. Under the lock.</summary>
    private void RequestSave(bool urgent)
    {
        if (disposed) return;
        if (urgent)
        {
            saveUrgent = true;
            Signal(saveAtOnce);
        }
        Signal(saveWanted);

        static void Signal(SemaphoreSlim s)
        {
            if (s.CurrentCount > 0) return;
            try { s.Release(); }
            catch (SemaphoreFullException) { /* released meanwhile */ }
        }
    }

    /// <summary>
    /// Writes jobs.json whenever something changed, off the lock and off the game's thread: a state change at once, log lines gathered
    /// for <see cref="LogSaveDelay"/>. Ends with the plugin (<see cref="Dispose"/> writes what is left).
    /// </summary>
    private async Task SaveLoop()
    {
        while (true)
        {
            try
            {
                await saveWanted.WaitAsync(shutdown.Token).ConfigureAwait(false);
                bool urgent;
                lock (sync) urgent = saveUrgent;
                if (!urgent) await saveAtOnce.WaitAsync(LogSaveDelay, shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            saveAtOnce.Wait(0);
            try { WriteNow(); }
            catch (Exception ex) { Svc.Log.Warning(ex, "[MCP] Saving jobs failed"); }
        }
    }

    /// <summary>
    /// Writes this client's jobs as they are now and keeps the other clients' entries (several game clients on one PC share the file)
    /// as the file has them (<see cref="XivMcp.Jobs.JobFile"/>), then takes those into memory too. Only the serializing of jobs that
    /// changed happens under the lock; reading, merging and writing the file don't. The file is replaced whole, through a temporary file.
    /// </summary>
    private void WriteNow()
    {
        lock (writeSync)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var underLock = TimeSpan.Zero;
            try
            {
                // The account once: what counts as this client's is the same for the snapshot, the merge and taking in the others.
                List<(string Id, string Json)> mine;
                string? me;
                lock (sync)
                {
                    saveUrgent = false;
                    me = account();
                    mine = jobs.Where(j => Owns(j.Owner, me)).Select(j => (j.Id, JsonOf(j))).ToList();
                    Prune(serialized);
                }
                underLock = watch.Elapsed;
                var composed = SharedFile.Locked(file, () =>
                {
                    string? onDisk = null;
                    // A file that is there but can't be read now (another program holds it) is not empty: the other clients' jobs are in it.
                    try { if (File.Exists(file)) onDisk = File.ReadAllText(file); }
                    catch (IOException) { return null; }
                    var written = XivMcp.Jobs.JobFile.Compose(mine, onDisk, owner => Owns(owner, me));
                    SharedFile.WriteAtomic(file, written.Text);
                    return written;
                });
                if (composed is null)
                {
                    if (!unreadableSaid) Svc.Log.Warning("[MCP] jobs.json could not be read; trying again every second until it can.");
                    unreadableSaid = true;
                    lock (sync) RequestSave(urgent: false);
                }
                else
                {
                    unreadableSaid = false;
                    TakeOthers(composed.Others, me);
                }
            }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not save jobs: {ex.Message}"); }
            if (underLock > TimeSpan.FromMilliseconds(5) || watch.Elapsed > TimeSpan.FromMilliseconds(500))
                Svc.Log.Information($"[MCP] Saving jobs took {watch.ElapsedMilliseconds} ms ({underLock.TotalMilliseconds:0} ms holding the jobs).");
        }
    }

    /// <summary>The other clients' jobs as the file has them now, taken into memory when they changed (a client may take them over).</summary>
    private void TakeOthers(IReadOnlyList<string> others, string? me)
    {
        var joined = string.Join('\n', others);
        if (joined == othersOnDisk) return;
        othersOnDisk = joined;
        var parsed = new List<Job>();
        foreach (var json in others)
            try { if (JsonSerializer.Deserialize<Job>(json, JsonOptions) is { } job) parsed.Add(job); }
            catch (JsonException) { /* another client's entry XIV MCP can't read: left in the file as it is */ }
        lock (sync)
        {
            // The job a step runs stays the object it runs, also when the account it counts as changes meanwhile.
            jobs.RemoveAll(j => !Owns(j.Owner, me) && j.Id != runningJobId);
            foreach (var job in parsed.Where(j => !Owns(j.Owner, me) && j.Id != runningJobId))
            {
                Touch(job);
                jobs.Add(job);
            }
        }
    }

    /// <summary>The job serialized as of its revision, made again only after it changed. Under the lock.</summary>
    private string JsonOf(Job job)
    {
        if (job.Revision != 0 && serialized.TryGetValue(job.Id, out var known) && known.Revision == job.Revision) return known.Json;
        var json = JsonSerializer.Serialize(job, JsonOptions);
        if (job.Revision != 0) serialized[job.Id] = (job.Revision, json);
        return json;
    }

    /// <summary>Drops what is kept for jobs that are gone. Under the lock.</summary>
    private void Prune<T>(Dictionary<string, T> perJob)
    {
        if (perJob.Count <= jobs.Count) return;
        var ids = jobs.Select(j => j.Id).ToHashSet();
        foreach (var gone in perJob.Keys.Where(k => !ids.Contains(k)).ToList()) perJob.Remove(gone);
    }

    /// <summary>
    /// Cancels this client's paused or waiting jobs that nobody touched for <see cref="KeptFor"/>, so a forgotten job doesn't stay for
    /// good. Nothing runs: not even its finally steps, which would act in the game a week later with nobody watching. Under the lock.
    /// </summary>
    private void Expire(DateTime now)
    {
        foreach (var job in jobs.Where(j => Mine(j) && j.State is JobState.Paused or JobState.Pending && now - j.UpdatedUtc > KeptFor))
        {
            var left = job.Steps.Where(s => s.Finally && s.State is StepState.Queued).Select(s => s.Shown).ToList();
            job.State = JobState.Cancelled;
            Approvals.EndJob(job.Id);
            JobConsents.End(job.Id);
            job.Reason = $"Cancelled: nobody touched it for {KeptFor.TotalDays:0} days." +
                         (left.Count > 0 ? $" Its finally steps were not run: {string.Join("; ", left)}." : "");
            AddLog(job, job.Reason);
            Touch(job);
            Svc.Log.Information($"[MCP] Job '{job.Name}' cancelled: untouched for {KeptFor.TotalDays:0} days");
        }
    }

    /// <summary>Deletes this client's finished jobs (the Jobs tab's "Clear finished"). Returns how many.</summary>
    public int ClearFinished()
    {
        lock (sync)
        {
            var removed = jobs.RemoveAll(j => Mine(j) && j.Finished);
            if (removed > 0) Changed();
            return removed;
        }
    }

    /// <summary>Two account keys turned out to be one account: its jobs follow the surviving key.</summary>
    public void RenameOwner(string from, string to)
    {
        lock (sync)
        {
            foreach (var j in jobs.Where(j => j.Owner == from)) j.Owner = to;
            Changed();
        }
    }

    private static JsonNode? ToNode(object? result)
    {
        if (result is null) return null;
        if (result is ToolResultWithImages withImages) result = withImages.Data;
        if (result is string s) return JsonValue.Create(s);
        return XivMcp.Jobs.StepResult.Compact(JsonSerializer.SerializeToNode(result, JsonOptions));
    }

    private static string NewId() => Convert.ToHexString(Guid.NewGuid().ToByteArray())[..8].ToLowerInvariant();

    /// <summary>
    /// A step's status as the assistant reads it: what it is doing now, its count, how long the line has been up, its warning. A
    /// third-party plugin's words are marked as such. Null when it said nothing.
    /// </summary>
    public static object? StatusJson(StatusSnapshot? s)
    {
        if (s is null || s.IsEmpty) return null;
        static string Mark(string text, string? from) => from is null ? text : $"[From the third-party plugin {from}] {text}";
        var line = s.Line;
        return new
        {
            now = line is null ? null : Mark(line.Text, line.From),
            done = line?.Done,
            total = line?.Total,
            unit = line?.Unit,
            ends = line?.Ends,
            since = s.LineSince,
            warning = s.Warning is { } w ? Mark(w.Text, w.From) : null,
            warningSince = s.Warning?.Since,
        };
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // ------------------------------------------------------------------ ICache (xiv://cache/jobs, so clients can subscribe)

    public string Id => "jobs";
    public string Title => "Background jobs";
    public string Description => "Jobs started by agents: their steps, state (queued, running, paused, pending, completed, failed, cancelled) and log.";
    public long Version => Interlocked.Read(ref version);
    public event Action<ICache>? Updated;

    public IEnumerable<CacheEntryStatus> Entries()
    {
        lock (sync)
            return jobs.Where(j => Mine(j) && !j.Finished)
                .Select(j => new CacheEntryStatus("jobs", $"{j.Name} ({j.State.ToString().ToLowerInvariant()})", j.UpdatedUtc, "updates live", true)).ToList();
    }

    public object Read()
    {
        lock (sync) return jobs.Where(Mine).Select(j => Describe(j)).ToList();
    }

    /// <summary>
    /// Who a job's steps run for: a plugin's jobs ("plugin:&lt;id&gt;") are held to that plugin's permissions as well; everything else
    /// is the assistant's (by its client's name).
    /// </summary>
    internal static XivMcp.Permissions.Caller CallerOf(Job job)
    {
        if (job.Client is { } c && c.StartsWith("plugin:", StringComparison.Ordinal))
        {
            var id = c["plugin:".Length..];
            var name = Svc.PluginInterface.InstalledPlugins.FirstOrDefault(p => p.InternalName == id)?.Name ?? id;
            return XivMcp.Permissions.Caller.ForPlugin(new XivMcp.Mcp.ToolProvider(id, name, XivMcp.Mcp.ProviderTrust.ThirdParty));
        }
        return XivMcp.Permissions.Caller.Assistant(job.Client);
    }

    /// <summary>A job for the assistant; <paramref name="status"/>: its current step's (default: live, or what its last run said).</summary>
    public static object Describe(Job j, StatusSnapshot? status = null) => new
    {
        id = j.Id,
        name = j.Name,
        state = j.State.ToString().ToLowerInvariant(),
        cancelling = j.Cancelling ? true : (bool?)null,
        reason = j.Reason,
        waitingOn = j.WaitingOn,
        waitingFor = j.WaitingFor,
        waitingSince = j.WaitingSince,
        progress = $"{j.Steps.Count(s => s.State is StepState.Done or StepState.Skipped)}/{j.Steps.Count}",
        currentStep = j.Current is { } c
            ? new
            {
                c.Id, c.Tool, title = c.Shown, state = c.State.ToString().ToLowerInvariant(), outcome = c.Short ? "partial" : null, since = c.StartedUtc, c.Error,
                cause = c.Cause, left = c.Short && c.Result is JsonObject r ? r["left"] : null, status = StatusJson(status ?? Instance?.StatusOf(j)),
            }
            : null,
        created = j.CreatedUtc,
        updated = j.UpdatedUtc,
    };
}

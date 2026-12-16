// XivMcpClient.cs: a drop-in client for the XIV MCP plugin API (API version 3).
//
// Copy this file into your Dalamud plugin. It has no dependencies besides Dalamud and System.Text.Json, and
// it works whether or not XIV MCP is installed: tools are (re)registered whenever XIV MCP loads.
//
//     mcp = new XivMcpClient(pluginInterface);
//     mcp.AddTool(new("myplugin_status", "What My Plugin is doing right now.") { ReadOnly = true },
//                 args => new { running = IsRunning });
//     ...
//     mcp.Dispose();   // in your plugin's Dispose
//
// The full guide: https://individualgather.github.io/xiv-mcp/docs/developer/plugin-api (also docs/plugin-api.md in the
// XIV MCP repository). MIT licensed like XIV MCP.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace XivMcp.Client;

/// <summary>Describes one tool. Its <see cref="Description"/> is what the assistant reads to decide when to call it, so write it for that reader.</summary>
public sealed record McpToolDefinition(string Name, string Description)
{
    /// <summary>JSON schema of the arguments (an object schema). Null means "no arguments".</summary>
    public string? InputSchema { get; init; }

    /// <summary>True if the tool only reads. Tools that change something keep the default (false): XIV MCP won't run them while a job step runs.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>True if the tool's changes are hard to undo (deleting, overwriting files, spending currency).</summary>
    public bool Destructive { get; init; }

    /// <summary>
    /// What the tool may do, from <see cref="McpCapabilities"/>. Required for tools that aren't read-only: the player decides per
    /// capability whether the tool runs, asks first or is blocked, and XIV MCP checks each call against what you declared.
    /// </summary>
    public string[] Capabilities { get; init; } = [];

    /// <summary>
    /// What XIV MCP's mascot acts out while the tool runs: one of <see cref="McpActivities"/>. Null: XIV MCP picks one. A call can
    /// change it as it goes (<see cref="McpCall.Status"/>).
    /// </summary>
    public string? Activity { get; init; }
}

/// <summary>The activities XIV MCP's mascot knows (a status or a tool names one; anything else is refused).</summary>
public static class McpActivities
{
    public const string Idle = "idle", Work = "work", Think = "think", Talk = "talk", Wait = "wait";
    public const string Travel = "travel", Walk = "travel.walk", Ride = "travel.ride", Teleport = "travel.teleport", Zone = "travel.zone";
    public const string Craft = "craft", Gather = "gather", Mine = "gather.mine", Log = "gather.log", Fish = "fish";
    public const string Fight = "fight", Shop = "shop", Deliver = "deliver";
}

/// <summary>Capability ids for <see cref="McpToolDefinition.Capabilities"/>. XivMcp.ListCapabilities returns the full catalog with descriptions.</summary>
public static class McpCapabilities
{
    public const string ReadGame = "read_game";            // low: reads game state (implied for every tool)
    public const string GameUi = "game_ui";                // medium: opens or clicks game windows, talks to NPCs
    public const string MoveCharacter = "move_character";  // medium: walks, teleports, changes zone, instance or world
    public const string Combat = "combat";                 // high: enters duties or fights
    public const string MoveItems = "move_items";          // medium: moves items between containers
    public const string SpendGil = "spend_gil";            // high
    public const string SpendCurrency = "spend_currency";  // high: tomestones, scrips, seals, MGP, item currencies
    public const string TradeItems = "trade_items";        // high: market board, vendors, player trades
    public const string DiscardItems = "discard_items";    // critical: discard or desynthesise; always asked
    public const string ChatSend = "chat_send";            // high: chat or commands other players can see
    public const string Login = "login";                   // high: log out, switch character
    public const string EditSettings = "edit_settings";    // high: game, plugin or file settings
    public const string Network = "network";               // medium: web requests
}

/// <summary>What the player set for a capability: run without asking, ask first, or blocked.</summary>
public enum McpPermission { Allow, Ask, Deny }

/// <summary>Where your plugin stands with the player in XIV MCP.</summary>
public enum McpPluginState
{
    /// <summary>XIV MCP isn't loaded (or speaks an older API).</summary>
    Unavailable,

    /// <summary>Registered; the player hasn't decided yet (they got a notification).</summary>
    Undecided,

    /// <summary>The player chose to keep you disabled; they aren't asked again until your registration changes.</summary>
    KeptDisabled,

    /// <summary>Enabled: your tools are offered and run under the player's capability policies.</summary>
    Enabled,

    /// <summary>You were enabled, but your registration grew (new tool or capability): all your tools are paused until the player consents.</summary>
    AwaitingConsent,

    /// <summary>A call did something it didn't declare; every call is refused until the player lifts the suspension.</summary>
    Suspended,
}

/// <summary>Your plugin's status and the player's setting for each capability you declared.</summary>
/// <remarks><see cref="Tools"/>: what each of your tools is set to as a whole (the player can set a tool on its own; otherwise its strictest capability).</remarks>
public sealed record McpStatus(McpPluginState State, string? SuspendReason, IReadOnlyDictionary<string, McpPermission> Capabilities,
                               IReadOnlyDictionary<string, McpPermission> Tools)
{
    public bool CanRun => State == McpPluginState.Enabled;

    /// <summary>Where each tool you declared with <see cref="XivMcpClient.UsesTools"/> stands right now.</summary>
    public IReadOnlyList<McpDependencyStatus> Dependencies { get; init; } = [];
}

/// <summary>
/// A tool your jobs use, declared with <see cref="XivMcpClient.UsesTools"/>. XIV MCP checks it and shows the player what is missing,
/// with a way to install it. Use <see cref="BuiltIn"/> for XIV MCP's own tools (it knows which plugins they need) and
/// <see cref="FromPlugin"/> for another plugin's tool.
/// </summary>
public sealed record McpDependency(string Tool)
{
    /// <summary>The other plugin's internal name (its manifest's InternalName).</summary>
    public string? Plugin { get; init; }

    /// <summary>The other plugin's name as players see it in the plugin installer.</summary>
    public string? PluginName { get; init; }

    /// <summary>The https URL of the repo.json the other plugin is installed from, or "official" for Dalamud's main repository.</summary>
    public string? Repo { get; init; }

    /// <summary>The oldest version of the other plugin that has the tool as you use it, e.g. "1.2.0".</summary>
    public string? MinVersion { get; init; }

    /// <summary>One of XIV MCP's own tools (core or integration), e.g. "navigate_to".</summary>
    public static McpDependency BuiltIn(string tool) => new(tool);

    /// <summary>Another plugin's tool, with where to install that plugin and the version it needs.</summary>
    public static McpDependency FromPlugin(string tool, string plugin, string pluginName, string repo, string minVersion) =>
        new(tool) { Plugin = plugin, PluginName = pluginName, Repo = repo, MinVersion = minVersion };
}

/// <summary>
/// Where a declared tool stands: <see cref="State"/> is "ok", "needs_plugin" (an integration tool's plugin is missing),
/// "plugin_missing", "plugin_not_loaded", "plugin_outdated", "tool_missing" or "not_enabled" (the player hasn't enabled that
/// plugin in XIV MCP). Anything but "ok" means StartJob refuses jobs with that tool, or its step fails when it runs.
/// </summary>
public sealed record McpDependencyStatus(string Tool, string State, string Message)
{
    public bool Ok => State == "ok";
}

/// <summary>A tool error the assistant should see as-is ("Not at a summoning bell."). Other exceptions are reported with their type.</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>A running long-running call: its arguments, cancellation and progress reporting.</summary>
public sealed class McpCall
{
    private readonly XivMcpClient client;

    internal McpCall(XivMcpClient client, string id, string tool, JsonObject args, CancellationToken cancellation)
    {
        this.client = client;
        Id = id;
        Tool = tool;
        Args = args;
        Cancellation = cancellation;
    }

    public string Id { get; }
    public string Tool { get; }
    public JsonObject Args { get; }

    /// <summary>Signalled when the call is cancelled (pause_job / cancel_job / the client gave up). Stop cleanly, then return or throw.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>
    /// What the call is doing right now, as one line ("Farming Wild Boars"), with a count when it has one (31 of 40 kills) and the
    /// activity XIV MCP's mascot acts out. The player sees it on XIV MCP's overlay, the assistant reads it in the job. It replaces
    /// the previous line and writes nothing to disk: update it as often as it changes. Any thread; cut at 300 characters.
    /// </summary>
    public void Status(string text, int? done = null, int? total = null, string? unit = null, string? activity = null) =>
        Report(new JsonObject { ["text"] = text, ["done"] = done, ["total"] = total, ["unit"] = unit, ["activity"] = activity });

    /// <summary>Changes the count of the current line ("32 of 40"), keeping its text.</summary>
    public void Count(int done, int? total = null) => Report(new JsonObject { ["done"] = done, ["total"] = total });

    /// <summary>A problem the call lives with ("No Wild Boars in sight"), shown in amber with how long it has lasted, until <see cref="ClearWarning"/>.</summary>
    public void Warn(string text) => Report(new JsonObject { ["warning"] = text });

    public void ClearWarning() => Report(new JsonObject { ["warning"] = "" });

    /// <summary>Something worth keeping in the job's log ("Bags full: moved to the retainer"). Use it for milestones, not every change.</summary>
    public void Milestone(string text) => Report(new JsonObject { ["milestone"] = text });

    /// <summary>Same as <see cref="Status"/> with just the text (API 3 kept the old name).</summary>
    public void Progress(string text) => Status(text);

    private void Report(JsonObject status) => client.Call(XivMcpClient.Prefix + "ReportStatus", Id, status.ToJsonString());

    /// <summary>
    /// Asks whether this call may do something it declared right now, with a question the player decides on ("Buy 3 Hi-Potions for
    /// 1,200 gil?"). Allowed capabilities return true at once and denied ones false; "ask" shows XIV MCP's approval window and waits
    /// for the player (declined after two minutes without an answer). Asking for a capability the tool didn't declare is refused and
    /// flagged. Call it right before the risky step, with the real numbers.
    /// </summary>
    public Task<bool> RequestApprovalAsync(string capability, string title) => RequestApprovalAsync(capability, new McpApproval(title));

    /// <summary>The same, with more of the window: why now, the numbers, what is involved, what each answer does (see <see cref="McpApproval"/>).</summary>
    public async Task<bool> RequestApprovalAsync(string capability, McpApproval approval)
    {
        var request = approval.ToJson();
        request["capability"] = capability;
        var reply = client.Call(XivMcpClient.Prefix + "RequestApproval", Id, request.ToJsonString());
        var id = reply["approvalId"]!.GetValue<string>();
        var state = reply["state"]!.GetValue<string>();
        while (state == "pending")
        {
            await Task.Delay(250, Cancellation);
            state = client.Call(XivMcpClient.Prefix + "GetApproval", id)["state"]!.GetValue<string>();
        }
        return state == "approved";
    }
}

/// <summary>
/// What XIV MCP's approval window shows for <see cref="McpCall.RequestApprovalAsync(string, McpApproval)"/>. The window draws the
/// parts in a fixed order and skips the empty ones: the question (<see cref="Title"/>), why it comes now (<see cref="Context"/>), the
/// numbers (<see cref="Facts"/>, label and value), what is involved (<see cref="List"/> and <see cref="Table"/>), then what approving
/// and declining do. XIV MCP adds your plugin's name before the title and the tool and capability after your context (your facts
/// follow under your plugin's name); the buttons are XIV MCP's own. Limits: title 120 characters, context 600 in at most 5 lines,
/// 8 facts, 30 list items, 6 columns and 30 rows; a request over a limit is refused with the limit named.
/// </summary>
public sealed record McpApproval(string Title)
{
    public string? Context { get; init; }
    public IReadOnlyList<(string Label, string Value)> Facts { get; init; } = [];
    public string? ListHeading { get; init; }
    public IReadOnlyList<McpCell> List { get; init; } = [];
    public McpApprovalTable? Table { get; init; }
    public string? IfApproved { get; init; }
    public string? IfDeclined { get; init; }

    internal JsonObject ToJson()
    {
        var json = new JsonObject { ["title"] = Title };
        if (Context is not null) json["context"] = Context;
        if (Facts.Count > 0) json["facts"] = new JsonArray(Facts.Select(f => (JsonNode)new JsonObject { ["label"] = f.Label, ["value"] = f.Value }).ToArray());
        if (List.Count > 0) json["list"] = new JsonObject { ["heading"] = ListHeading, ["items"] = new JsonArray(List.Select(i => i.ToJson()).ToArray()) };
        if (Table is { } t)
        {
            static JsonArray Cells(IEnumerable<McpCell> cells) => new(cells.Select(c => c.ToJson()).ToArray());
            json["table"] = new JsonObject
            {
                ["heading"] = t.Heading,
                ["columns"] = new JsonArray(t.Columns.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["align"] = c.AlignRight ? "right" : "left" }).ToArray()),
                ["rows"] = new JsonArray(t.Rows.Select(r => (JsonNode)Cells(r)).ToArray()),
                ["total"] = t.Total is null ? null : Cells(t.Total),
                ["note"] = t.Note,
            };
        }
        if (IfApproved is not null) json["ifApproved"] = IfApproved;
        if (IfDeclined is not null) json["ifDeclined"] = IfDeclined;
        return json;
    }
}

/// <summary>
/// A table in the approval window. Right-align numbers; <paramref name="Total"/> is a last row set apart by a line, and
/// <paramref name="Note"/> a muted line under the table (where its numbers come from, say).
/// </summary>
public sealed record McpApprovalTable(IReadOnlyList<(string Name, bool AlignRight)> Columns, IReadOnlyList<IReadOnlyList<McpCell>> Rows,
                                      string? Heading = null, IReadOnlyList<McpCell>? Total = null, string? Note = null);

/// <summary>
/// A table cell or list item in the approval window: its text, optionally the item whose game icon goes before it (gil is item 1;
/// <paramref name="Hq"/> for the HQ icon), and how many, shown before the icon ("5x", the icon, the name). Plain strings convert to
/// cells by themselves.
/// </summary>
public sealed record McpCell(string Text, uint? Item = null, bool Hq = false, long? Count = null)
{
    public static implicit operator McpCell(string text) => new(text);

    internal JsonNode ToJson() => Item is null && Count is null ? JsonValue.Create(Text)
        : new JsonObject { ["text"] = Text, ["item"] = Item, ["hq"] = Hq, ["count"] = Count };
}

/// <summary>
/// A step of a job: a tool (built-in or any plugin's) and its arguments. Arguments may use "{{stepId.path}}" placeholders. Declare
/// the tools your jobs use with <see cref="XivMcpClient.UsesTools"/>, so the player sees what they need. A <paramref name="Finally"/> step
/// runs after the others, and also when the job is cancelled, to put back what the job changed. A step that does only part of its
/// work (outcome partial) makes the job wait as pending, unless <paramref name="AcceptPartial"/>; with <paramref name="BestEffort"/> the
/// job goes on whatever the step does (a failure is logged and the step skipped), for a later step or your plugin to check.
/// </summary>
public sealed record McpJobStep(string Tool, object? Args = null, string? Id = null, string? Note = null, bool Finally = false,
                                bool AcceptPartial = false, bool BestEffort = false);

public sealed class XivMcpClient : IDisposable
{
    internal const string Prefix = "XivMcp.";
    public const int ApiVersion = 3;

    private readonly IDalamudPluginInterface pi;
    private readonly string owner;
    private readonly Dictionary<string, (McpToolDefinition Def, Func<JsonObject, object?>? Sync, Func<McpCall, Task<object?>>? Long)> tools = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> running = new();
    private readonly ICallGateProvider<string, string, string, string> invokeGate;
    private readonly ICallGateProvider<string, object> cancelGate;
    private readonly ICallGateSubscriber<object> readySub;
    private readonly ICallGateSubscriber<object> disposingSub;
    private McpDependency[]? declared;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public XivMcpClient(IDalamudPluginInterface pluginInterface)
    {
        pi = pluginInterface;
        owner = pi.InternalName;

        invokeGate = pi.GetIpcProvider<string, string, string, string>($"{owner}.XivMcp.Invoke");
        invokeGate.RegisterFunc(OnInvoke);
        cancelGate = pi.GetIpcProvider<string, object>($"{owner}.XivMcp.Cancel");
        cancelGate.RegisterAction(OnCancel);

        readySub = pi.GetIpcSubscriber<object>(Prefix + "Ready");
        readySub.Subscribe(RegisterAll);
        disposingSub = pi.GetIpcSubscriber<object>(Prefix + "Disposing");
        disposingSub.Subscribe(OnXivMcpDisposing);
    }

    /// <summary>True while XIV MCP is loaded and speaks this API version (it only goes up for breaking changes, so a newer one is not this one).</summary>
    public bool IsAvailable
    {
        get
        {
            try { return pi.GetIpcSubscriber<int>(Prefix + "ApiVersion").InvokeFunc() == ApiVersion; }
            catch { return false; }
        }
    }

    /// <summary>Raised with a message when XIV MCP rejects a registration (bad name, schema, …). Log it.</summary>
    public event Action<string>? RegistrationFailed;

    /// <summary>
    /// A tool that answers right away. XIV MCP calls <paramref name="handler"/> on the framework thread, so it may read game state
    /// directly; keep it short (no waiting). Return any JSON-serializable value (an anonymous object is ideal) or throw McpToolException.
    /// </summary>
    public void AddTool(McpToolDefinition definition, Func<JsonObject, object?> handler)
    {
        tools[definition.Name] = (definition, handler, null);
        Register(definition);
    }

    /// <summary>
    /// A tool that takes a while (seconds to hours), typically used as a job step. <paramref name="handler"/> starts on the framework
    /// thread; after its first await it continues on the thread pool, so use IFramework.RunOnFrameworkThread for game access there.
    /// Watch <see cref="McpCall.Cancellation"/> and stop cleanly (never mid-fight, never with a window half-filled).
    /// </summary>
    public void AddLongRunningTool(McpToolDefinition definition, Func<McpCall, Task<object?>> handler)
    {
        tools[definition.Name] = (definition, null, handler);
        Register(definition);
    }

    /// <summary>What the player set for one of your capabilities right now (Deny while your plugin is off, paused or suspended).</summary>
    public McpPermission CheckPermission(string capability) => Permission(Call(Prefix + "CheckPermission", owner, capability)["mode"]!.GetValue<string>());

    /// <summary>
    /// Where your plugin stands with the player (e.g. to show "Waiting for your approval in /xivmcp" in your own UI), and the setting of
    /// each capability you declared. Cheap; fine to call when your window opens, not every frame.
    /// </summary>
    public McpStatus GetStatus()
    {
        if (!IsAvailable) return new McpStatus(McpPluginState.Unavailable, null, new Dictionary<string, McpPermission>(), new Dictionary<string, McpPermission>());
        var reply = Call(Prefix + "GetStatus", owner);
        var state = reply["state"]?.GetValue<string>() switch
        {
            "undecided" => McpPluginState.Undecided,
            "kept_disabled" => McpPluginState.KeptDisabled,
            "enabled" => McpPluginState.Enabled,
            "awaiting_consent" => McpPluginState.AwaitingConsent,
            "suspended" => McpPluginState.Suspended,
            _ => McpPluginState.Unavailable,
        };
        var caps = new Dictionary<string, McpPermission>();
        foreach (var c in reply["capabilities"]?.AsArray() ?? [])
            if (c?["id"]?.GetValue<string>() is { } id) caps[id] = Permission(c["mode"]?.GetValue<string>());
        var toolModes = new Dictionary<string, McpPermission>();
        foreach (var t in reply["tools"]?.AsArray() ?? [])
            if (t?["name"]?.GetValue<string>() is { } name) toolModes[name] = Permission(t["mode"]?.GetValue<string>());
        var dependencies = new List<McpDependencyStatus>();
        foreach (var d in reply["dependencies"]?.AsArray() ?? [])
            if (d?["tool"]?.GetValue<string>() is { } tool)
                dependencies.Add(new McpDependencyStatus(tool, d["state"]?.GetValue<string>() ?? "", d["message"]?.GetValue<string>() ?? ""));
        return new McpStatus(state, reply["suspendReason"]?.GetValue<string>(), caps, toolModes) { Dependencies = dependencies };
    }

    /// <summary>
    /// Declares the tools your jobs use: XIV MCP's own (<see cref="McpDependency.BuiltIn"/>) and other plugins'
    /// (<see cref="McpDependency.FromPlugin"/>). The player sees each one on your plugin's page, with an error and an install button
    /// when something is missing. Call it once at startup, like AddTool; calling it again replaces the list. It is sent again whenever
    /// XIV MCP loads. A rejected declaration raises <see cref="RegistrationFailed"/>.
    /// </summary>
    public void UsesTools(params McpDependency[] dependencies)
    {
        declared = dependencies;
        DeclareDependencies();
    }

    private void DeclareDependencies()
    {
        if (declared is null || !IsAvailable) return;
        var json = new JsonObject
        {
            ["tools"] = new JsonArray(Array.ConvertAll(declared, d => (JsonNode)new JsonObject
            {
                ["tool"] = d.Tool, ["plugin"] = d.Plugin, ["name"] = d.PluginName, ["repo"] = d.Repo, ["minVersion"] = d.MinVersion,
            })),
        };
        // A built-in tool is sent with "tool" alone.
        foreach (var node in json["tools"]!.AsArray())
            foreach (var key in new[] { "plugin", "name", "repo", "minVersion" })
                if (node![key] is null) node.AsObject().Remove(key);
        try { Call(Prefix + "DeclareDependencies", owner, json.ToJsonString()); }
        catch (McpToolException ex) { RegistrationFailed?.Invoke($"dependencies: {ex.Message}"); }
    }

    private static McpPermission Permission(string? mode) => mode switch
    {
        "allow" => McpPermission.Allow,
        "ask" => McpPermission.Ask,
        _ => McpPermission.Deny,
    };

    public void RemoveTool(string name)
    {
        if (tools.Remove(name)) Call(Prefix + "UnregisterTool", owner, name);
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>
    /// Starts a background job in XIV MCP: steps run one after another, each as long as it takes. Needs the player to have allowed this
    /// plugin in /xivmcp. Returns the job as JSON (id, state, …).
    /// </summary>
    public JsonObject StartJob(string name, params McpJobStep[] steps)
    {
        var job = new JsonObject
        {
            ["name"] = name,
            ["steps"] = new JsonArray(Array.ConvertAll(steps, s => (JsonNode)new JsonObject
            {
                ["id"] = s.Id, ["tool"] = s.Tool, ["note"] = s.Note, ["finally"] = s.Finally ? true : null,
                ["accept_partial"] = s.AcceptPartial ? true : null, ["best_effort"] = s.BestEffort ? true : null,
                ["args"] = s.Args is null ? new JsonObject() : JsonSerializer.SerializeToNode(s.Args, Json),
            })),
        };
        return Call(Prefix + "StartJob", owner, job.ToJsonString())["job"]!.AsObject();
    }

    /// <summary>One of your jobs, with "steps": each step's id, tool, state, outcome ("partial" when it fell short), result and error.</summary>
    public JsonObject GetJob(string id) => Call(Prefix + "GetJob", id)["job"]!.AsObject();

    /// <summary>Jobs this plugin started.</summary>
    public JsonArray ListJobs() => Call(Prefix + "ListJobs", owner)["jobs"]!.AsArray();

    public void PauseJob(string id) => Call(Prefix + "PauseJob", id);
    public void ResumeJob(string id) => Call(Prefix + "ResumeJob", id);
    public void CancelJob(string id) => Call(Prefix + "CancelJob", id);

    // ------------------------------------------------------------------ IPC plumbing

    private void Register(McpToolDefinition d)
    {
        if (!IsAvailable) return; // registered when XIV MCP sends Ready
        var def = new JsonObject
        {
            ["name"] = d.Name, ["description"] = d.Description, ["readOnly"] = d.ReadOnly, ["destructive"] = d.Destructive, ["activity"] = d.Activity,
            ["capabilities"] = new JsonArray(Array.ConvertAll(d.Capabilities, c => (JsonNode)JsonValue.Create(c))),
            ["inputSchema"] = d.InputSchema is null ? null : JsonNode.Parse(d.InputSchema),
        };
        try { Call(Prefix + "RegisterTool", owner, def.ToJsonString()); }
        catch (McpToolException ex) { RegistrationFailed?.Invoke($"{d.Name}: {ex.Message}"); }
    }

    private void RegisterAll()
    {
        foreach (var (def, _, _) in tools.Values) Register(def);
        DeclareDependencies();
    }

    private void OnXivMcpDisposing()
    {
        foreach (var cts in running.Values) cts.Cancel();
    }

    /// <summary>XIV MCP calls this on the framework thread. Replies {"result": …}, {"error": "…"} or {"pending": true}.</summary>
    private string OnInvoke(string callId, string tool, string argsJson)
    {
        try
        {
            if (!tools.TryGetValue(tool, out var t)) return Error($"{owner} has no tool '{tool}'.");
            var args = JsonNode.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson) as JsonObject ?? new JsonObject();
            if (t.Sync is not null) return new JsonObject { ["result"] = JsonSerializer.SerializeToNode(t.Sync(args), Json) }.ToJsonString();

            var cts = new CancellationTokenSource();
            running[callId] = cts;
            _ = RunLong(t.Long!, new McpCall(this, callId, tool, args, cts.Token), cts);
            return """{"pending":true}""";
        }
        catch (McpToolException ex) { return Error(ex.Message); }
        catch (Exception ex) { return Error($"{ex.GetType().Name}: {ex.Message}"); }
    }

    private async Task RunLong(Func<McpCall, Task<object?>> handler, McpCall call, CancellationTokenSource cts)
    {
        try
        {
            // Runs on the framework thread up to the handler's first await. Finishing before OnInvoke has replied is fine:
            // XIV MCP registers the call before invoking us.
            var result = await handler(call);
            Call(Prefix + "CompleteCall", call.Id, JsonSerializer.Serialize(result, Json));
        }
        catch (OperationCanceledException) { TryFail(call.Id, "Cancelled."); }
        catch (McpToolException ex) { TryFail(call.Id, ex.Message); }
        catch (Exception ex) { TryFail(call.Id, $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            running.TryRemove(call.Id, out _);
            cts.Dispose();
        }
    }

    private void TryFail(string callId, string message)
    {
        try { Call(Prefix + "FailCall", callId, message); } catch { /* XIV MCP is gone or forgot the call */ }
    }

    private void OnCancel(string callId)
    {
        if (running.TryGetValue(callId, out var cts)) cts.Cancel();
    }

    private static string Error(string message) => new JsonObject { ["error"] = message }.ToJsonString();

    /// <summary>Calls one of XIV MCP's gates and unwraps its {"ok": …} reply; throws McpToolException with XIV MCP's message on errors.</summary>
    internal JsonObject Call(string gate, string a) => Unwrap(pi.GetIpcSubscriber<string, string>(gate).InvokeFunc(a));

    internal JsonObject Call(string gate, string a, string b) => Unwrap(pi.GetIpcSubscriber<string, string, string>(gate).InvokeFunc(a, b));

    private static JsonObject Unwrap(string reply)
    {
        var o = JsonNode.Parse(reply)?.AsObject() ?? throw new McpToolException("XIV MCP sent an empty reply.");
        return o["ok"]?.GetValue<bool>() == true ? o : throw new McpToolException(o["error"]?.ToString() ?? "XIV MCP reported an error.");
    }

    public void Dispose()
    {
        foreach (var cts in running.Values) cts.Cancel();
        try { if (IsAvailable) Call(Prefix + "UnregisterAll", owner); } catch { /* XIV MCP unloading too */ }
        readySub.Unsubscribe(RegisterAll);
        disposingSub.Unsubscribe(OnXivMcpDisposing);
        invokeGate.UnregisterFunc();
        cancelGate.UnregisterAction();
    }
}

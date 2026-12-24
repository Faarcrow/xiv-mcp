using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace XivMcp.Mcp;

/// <summary>
/// Minimal MCP server implementing the Streamable HTTP transport (JSON responses only, no server-initiated SSE).
/// Dalamud does not ship ASP.NET Core, so this sits directly on <see cref="HttpListener"/>.
/// </summary>
public sealed partial class McpServer : IDisposable
{
    public const string ServerName = "xiv-mcp";
    private static readonly string[] SupportedProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly ToolRegistry tools;
    private readonly Configuration config;
    private readonly string version;
    private HttpListener? listener;
    private CancellationTokenSource? cts;

    public bool IsRunning => listener?.IsListening == true;
    public string? LastError { get; private set; }
    public long RequestCount => Interlocked.Read(ref requestCount);
    public DateTime? LastRequestUtc { get; private set; }
    public string? LastClient { get; private set; }

    /// <summary>Largest request body accepted, and most messages in one batch (requests are small; this keeps the game's memory safe).</summary>
    private const int MaxBodyBytes = 1024 * 1024, MaxBatch = 25;
    public DateTime? StartedUtc { get; private set; }
    private long requestCount;

    private readonly XivMcp.Permissions.ToolGate gate;

    /// <summary>The tool calls running right now, for the activity overlay.</summary>
    internal XivMcp.Ui.ActivityTracker Activity { get; } = new();

    /// <summary>The game account of this client, once known (each account has its own port; see <see cref="XivMcp.Connect.PortPlan"/>).</summary>
    private readonly Func<string?> account;

    internal McpServer(ToolRegistry tools, XivMcp.Permissions.ToolGate gate, Configuration config, Util.CacheRegistry caches, Func<string?> account)
    {
        this.tools = tools;
        this.config = config;
        this.account = account;
        this.caches = caches;
        this.gate = gate;
        caches.Updated += OnCacheUpdated;
        availableTools = AvailableToolNames();
        Svc.PluginInterface.ActivePluginsChanged += OnPluginsChanged;
        tools.Changed += NotifyIfToolsChanged;
        version = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public IReadOnlyCollection<McpTool> Tools => tools.All;

    /// <summary>The activity a tool declared when it was registered (a third-party tool's), for the mascot.</summary>
    internal string? ToolActivity(string name) => tools.TryGet(name, out var tool) ? tool.Activity : null;

    /// <summary>The port the server listens on: the account's (several clients on one PC each have one), else the first free one.</summary>
    public int Port { get; private set; }

    public string Endpoint => $"http://localhost:{(Port > 0 ? Port : config.Port)}/mcp";

    /// <summary>The port this client should use now (ports.json is read and, for a new account, extended).</summary>
    private int WantedPort()
    {
        bool Free(int p) => p == Port && IsRunning || Util.PortStore.IsFree(p);
        return account() is { } key ? Util.PortStore.ForAccount(key, config.Port, Free) : XivMcp.Connect.PortPlan.BeforeLogin(config.Port, Free);
    }

    /// <summary>The account became known (or changed): move to its port if that differs. MCP apps reconnect on their own.</summary>
    public void OnAccountChanged()
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var wanted = WantedPort();
                if (wanted == Port && IsRunning) return;
                Svc.Log.Information($"MCP server moves to port {wanted} for this game account.");
                Start();
            }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not move the server to the account's port: {ex.Message}"); }
        });
    }

    public void Start()
    {
        Stop();
        try
        {
            Port = WantedPort();
            listener = new HttpListener();
            // "localhost" prefixes do not require a URL ACL / admin rights and never bind external interfaces.
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(listener, cts.Token));
            LastError = null;
            StartedUtc = DateTime.UtcNow;
            Svc.Log.Information($"MCP server listening on {Endpoint}");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Svc.Log.Error(ex, "Failed to start MCP server");
            listener = null;
        }
    }

    public void Stop()
    {
        foreach (var id in sessions.Keys.ToList()) EndSession(id);
        EndListeners();
        cts?.Cancel();
        try { listener?.Close(); } catch { /* already closed */ }
        listener = null;
        cts?.Dispose();
        cts = null;
    }

    public void Dispose()
    {
        caches.Updated -= OnCacheUpdated;
        Svc.PluginInterface.ActivePluginsChanged -= OnPluginsChanged;
        tools.Changed -= NotifyIfToolsChanged;
        Stop();
    }

    private string availableTools;
    private readonly Lock toolListLock = new();

    /// <summary>The tools clients see, in name order (the same list for every client).</summary>
    private JsonObject ToolList() =>
        new() { ["tools"] = new JsonArray(tools.All.Where(t => t.IsAvailable && gate.IsListed(t)).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => (JsonNode)t.ToListEntry()).ToArray()) };

    /// <summary>Whether a tool is in the list clients see now.</summary>
    private bool Listed(string name) => tools.TryGet(name, out var t) && t.IsAvailable && gate.IsListed(t);

    private string AvailableToolNames() => string.Join(",", tools.All.Where(t => t.IsAvailable && gate.IsListed(t)).Select(t => t.Name).Order());

    /// <summary>Some tools only exist while the plugin they drive is loaded: tell clients when the tool list changes.</summary>
    private void OnPluginsChanged(Dalamud.Plugin.IActivePluginsChangedEventArgs args) => NotifyIfToolsChanged();

    /// <summary>Sends notifications/tools/list_changed when the set of available tools differs from what clients last saw.</summary>
    public void NotifyIfToolsChanged()
    {
        var now = AvailableToolNames();
        lock (toolListLock)
        {
            if (now == availableTools) return;
            availableTools = now;
        }
        var frame = $"event: message\ndata: {new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" }.ToJsonString(JsonOptions)}\n\n";
        foreach (var session in sessions.Values)
        {
            EventStream[] streams;
            lock (session.Streams) streams = [.. session.Streams];
            foreach (var s in streams) _ = s.Write(frame);
        }
        NotifyListeners(l => l.Filter.ToolsListChanged, "notifications/tools/list_changed", () => new JsonObject());
    }

    private async Task AcceptLoop(HttpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await l.GetContextAsync().ConfigureAwait(false); }
            catch when (ct.IsCancellationRequested || !l.IsListening) { break; }
            catch (Exception ex) { Svc.Log.Warning(ex, "MCP accept failed"); continue; }

            _ = Task.Run(async () =>
            {
                try { await HandleHttp(ctx, ct).ConfigureAwait(false); }
                catch (HttpListenerException ex) when (ex.ErrorCode is 1229 or 64 or 995)
                {
                    // The client gave up on the request (its own timeout) before the answer was written: nothing to report.
                    Svc.Log.Debug($"MCP client closed the connection before the answer: {ex.Message}");
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    // The plugin is being unloaded (an update or a restart) while a request was answered.
                }
                catch (Exception ex)
                {
                    Svc.Log.Error(ex, "Unhandled MCP request error");
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { /* ignored */ }
                }
            }, ct);
        }
    }

    private async Task HandleHttp(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Cache-Control"] = "no-store";

        var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";
        if (path is not ("/mcp" or ""))
        {
            await WriteText(res, 404, "Not found. The MCP endpoint is /mcp").ConfigureAwait(false);
            return;
        }

        // DNS rebinding protection: browsers always send Origin; only allow local origins.
        var origin = req.Headers["Origin"];
        if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
        {
            await WriteText(res, 403, "Forbidden origin").ConfigureAwait(false);
            return;
        }

        if (config.RequireToken)
        {
            var auth = req.Headers["Authorization"] ?? "";
            if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                !CryptoEquals(auth["Bearer ".Length..].Trim(), config.Token))
            {
                res.Headers["WWW-Authenticate"] = "Bearer";
                await WriteText(res, 401, "Missing or invalid bearer token. See the XIV MCP settings window (/xivmcp).").ConfigureAwait(false);
                return;
            }
        }

        if (req.HttpMethod is not ("POST" or "GET" or "DELETE"))
        {
            res.Headers["Allow"] = "GET, POST, DELETE";
            await WriteText(res, 405, "Method not allowed").ConfigureAwait(false);
            return;
        }

        JsonNode? message = null;
        if (req.HttpMethod == "POST")
        {
            Interlocked.Increment(ref requestCount);
            LastRequestUtc = DateTime.UtcNow;
            // A request is a few kilobytes; anything far larger is refused before it is read into the game's memory.
            if (req.ContentLength64 > MaxBodyBytes)
            {
                await WriteJson(res, 413, Error(null, -32600, $"Request too large (over {MaxBodyBytes / 1024} KB).")).ConfigureAwait(false);
                return;
            }
            string body;
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                var buffer = new char[MaxBodyBytes + 1];
                var read = 0;
                int n;
                while (read < buffer.Length && (n = await reader.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false)) > 0) read += n;
                if (read > MaxBodyBytes)
                {
                    await WriteJson(res, 413, Error(null, -32600, $"Request too large (over {MaxBodyBytes / 1024} KB).")).ConfigureAwait(false);
                    return;
                }
                body = new string(buffer, 0, read);
            }

            try { message = JsonNode.Parse(body); }
            catch (JsonException ex)
            {
                await WriteJson(res, 400, Error(null, -32700, "Parse error: " + ex.Message)).ConfigureAwait(false);
                return;
            }

            // 2026-07-28 requests carry their version and capabilities themselves: no session, no initialize.
            if (message is JsonObject single && ModernProtocol.IsModern(single, req.Headers["MCP-Protocol-Version"]))
            {
                await HandleModern(single, req, res, ct).ConfigureAwait(false);
                return;
            }
        }

        // Sessions are optional (clients that ignore Mcp-Session-Id work statelessly), but an unknown id means the
        // server restarted — 404 tells the client to initialize again.
        var sessionId = req.Headers["Mcp-Session-Id"];
        Session? session = null;
        if (!string.IsNullOrEmpty(sessionId) && !sessions.TryGetValue(sessionId, out session))
        {
            await WriteText(res, 404, "Unknown session; initialize again.").ConfigureAwait(false);
            return;
        }

        switch (req.HttpMethod)
        {
            case "GET": // server -> client event stream for resource update notifications
                await OpenEventStream(req, res, session, ct).ConfigureAwait(false);
                return;
            case "DELETE":
                if (sessionId is not null) EndSession(sessionId);
                res.StatusCode = 200;
                res.Close();
                return;
        }

        if (session is not null)
        {
            session.LastSeenUtc = DateTime.UtcNow;
            session.Place ??= PlaceOf(req);
        }
        else lastStatelessRequestUtc = DateTime.UtcNow;

        JsonNode? reply;
        if (message is JsonArray batch)
        {
            if (batch.Count > MaxBatch)
            {
                await WriteJson(res, 400, Error(null, -32600, $"At most {MaxBatch} messages per batch.")).ConfigureAwait(false);
                return;
            }
            var replies = new JsonArray();
            foreach (var item in batch)
                if (await HandleMessage(item as JsonObject, res, session, ct).ConfigureAwait(false) is { } r)
                    replies.Add(r);
            reply = replies.Count > 0 ? replies : null;
        }
        else
        {
            reply = await HandleMessage(message as JsonObject, res, session, ct).ConfigureAwait(false);
        }

        if (reply is null)
        {
            res.StatusCode = 202; // only notifications / responses were received
            res.Close();
            return;
        }

        await WriteJson(res, 200, reply).ConfigureAwait(false);
    }

    /// <summary>Handles one JSON-RPC message. Returns null for notifications.</summary>
    private async Task<JsonNode?> HandleMessage(JsonObject? msg, HttpListenerResponse res, Session? session, CancellationToken ct)
    {
        if (msg is null) return Error(null, -32600, "Invalid request");

        var id = msg["id"]?.DeepClone();
        var method = msg["method"]?.GetValue<string>();
        if (method is null) return null; // a response to something we never sent; ignore
        var isNotification = !msg.ContainsKey("id");
        var @params = msg["params"] as JsonObject;
        if (method == "tools/call" && (@params?["task"] is not null || @params?["_meta"]?.ToJsonString().Contains("tasks") == true))
            Svc.Log.Information($"[MCP] Task-related tools/call params: task={@params?["task"]?.ToJsonString()} _meta={@params?["_meta"]?.ToJsonString()}");

        try
        {
            JsonNode? result = method switch
            {
                "initialize" => Initialize(@params, res),
                "ping" => new JsonObject(),
                "tools/list" => ToolList(),
                "tools/call" => await CallTool(@params, session?.ClientName ?? LastClient, ct).ConfigureAwait(false),
                "resources/list" => ListResources(),
                "resources/templates/list" => new JsonObject { ["resourceTemplates"] = new JsonArray() },
                "resources/read" => ReadResource(@params),
                "resources/subscribe" => Subscribe(@params, session, true),
                "resources/unsubscribe" => Subscribe(@params, session, false),
                "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
                _ => throw new RpcException(-32601, $"Method not found: {method}"),
            };

            if (isNotification) return null;
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (RpcException ex)
        {
            return isNotification ? null : Error(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"MCP method {method} failed");
            return isNotification ? null : Error(id, -32603, ex.Message);
        }
    }

    private JsonObject Initialize(JsonObject? p, HttpListenerResponse res)
    {
        var requested = p?["protocolVersion"]?.GetValue<string>();
        var negotiated = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];
        var clientName = p?["clientInfo"]?["name"]?.GetValue<string>();
        var clientVersion = p?["clientInfo"]?["version"]?.GetValue<string>();
        LastClient = clientName;
        Svc.Log.Information($"[MCP] Client connected: {clientName} {clientVersion}, protocol {requested} (using {negotiated}), capabilities {p?["capabilities"]?.ToJsonString() ?? "{}"}");
        res.Headers["Mcp-Session-Id"] = StartSession(clientName is null ? null : clientVersion is null ? clientName : $"{clientName} {clientVersion}");

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = true },
                ["resources"] = new JsonObject { ["subscribe"] = true, ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["title"] = "Final Fantasy XIV (Dalamud)", ["version"] = version },
            // Built per session from the guide: it names only the tools this session lists, and its advice on waiting fits the app.
            ["instructions"] = XivMcp.Guide.ServerInstructions.Build(Listed, XivMcp.Guide.ClientApps.FromName(clientName)),
        };
    }

    private async Task<JsonObject> CallTool(JsonObject? p, string? client, CancellationToken ct, bool asTask = false)
    {
        var name = p?["name"]?.GetValue<string>() ?? throw new RpcException(-32602, "Missing tool name");
        if (!tools.TryGet(name, out var tool)) throw new RpcException(-32602, $"Unknown tool: {name}");
        // Third-party tools go to the gate even when hidden, so the refusal says why (not enabled, suspended).
        if (!tool.IsAvailable && tool.Provider.Trust != ProviderTrust.ThirdParty)
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"'{name}' is not available right now: the plugin it needs is not installed or not loaded." }),
                ["isError"] = true,
            };
        // A background job step owns the character: other state-changing calls would collide with it. log_back_in only starts its job, or
        // names the one already at it.
        if (!tool.ReadOnly && !XivMcp.Util.JobManager.ControlTools.Contains(name) && !XivMcp.Util.JobManager.StopTools.Contains(name) &&
            name != XivMcp.Util.JobManager.LogBackInTool && XivMcp.Util.JobManager.Instance is { ActingStepRunning: true } jm)
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"The background job '{jm.RunningJobName}' is running a step; pause_job it first (reading tools still work)." }),
                ["isError"] = true,
            };

        string text;
        var isError = false;
        IReadOnlyList<ToolImage> images = [];
        var started = DateTime.UtcNow;
        var status = new XivMcp.Jobs.StatusSink();
        var callArgs = p?["arguments"] as JsonObject;
        var activity = Activity.Begin(name, client, started, XivMcp.Jobs.JobTimeline.WaitEnds(name, callArgs, started), status,
                                      XivMcp.Util.JobManager.TitleOf(name, callArgs));
        try
        {
            var caller = XivMcp.Permissions.Caller.Assistant(client);
            var result = await gate.InvokeAsync(tool, new ToolArgs(p?["arguments"] as JsonObject) { AsTask = asTask }, ct, caller: caller, status: status)
                                   .ConfigureAwait(false);
            if (result is ToolTask task)
            {
                Activity.End(activity, false, DateTime.UtcNow);
                Svc.Log.Information($"[MCP] Tool call: {name} by {client ?? "unknown client"}, as a task for job {task.JobId}");
                return StartTask(task, client);
            }
            if (result is ToolResultWithImages withImages)
            {
                images = withImages.Images;
                result = withImages.Data;
            }
            text = UntrustedText.Result(tool.Provider, result as string ?? JsonSerializer.Serialize(result, JsonOptions));
        }
        catch (ToolException ex)
        {
            // One line, then what the call did and found before it failed, as data.
            text = ex.Text(JsonOptions);
            isError = true;
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"Tool {name} failed");
            text = $"Tool '{name}' failed: {ex.GetType().Name}: {ex.Message}";
            isError = true;
        }
        // The game logged out while the call ran: that, not the tool, is why it failed.
        if (isError && XivMcp.Util.ConnectionWatch.Since(started) is { Kind: not XivMcp.Jobs.ConnectionLoss.Kind.Deliberate } logout)
            text = XivMcp.Jobs.ConnectionLoss.DuringCall(logout.Kind, logout.Code, text);
        // The game's own symbols (the gil sign in a window title) read as nothing outside its font.
        text = PlainText.OfJson(text);

        var ended = DateTime.UtcNow;
        Activity.End(activity, isError, ended);
        // One line per call, so how assistants use the tools can be measured from dalamud.log (which tool, how slow, how big).
        Svc.Log.Information($"[MCP] Tool call: {name} by {client ?? "unknown client"}, {(ended - started).TotalMilliseconds:0} ms, " +
                            $"{text.Length} chars{(images.Count > 0 ? $", {images.Count} image(s)" : "")}{(isError ? ", error" : "")}");
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var image in images)
        {
            if (image.Caption is not null) content.Add(new JsonObject { ["type"] = "text", ["text"] = image.Caption });
            content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(image.Png), ["mimeType"] = "image/png" });
        }
        return new JsonObject { ["content"] = content, ["isError"] = isError };
    }

    private static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data.DeepClone();
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error };
    }

    private static bool IsLocalOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static bool CryptoEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static async Task WriteJson(HttpListenerResponse res, int status, JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    private static async Task WriteText(HttpListenerResponse res, int status, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.StatusCode = status;
        res.ContentType = "text/plain; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    private sealed class RpcException(int code, string message, JsonNode? data = null) : Exception(message)
    {
        public int Code { get; } = code;
        public JsonNode? Data { get; } = data;
    }
}

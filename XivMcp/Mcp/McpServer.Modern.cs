using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Util;

namespace XivMcp.Mcp;

/// <summary>
/// MCP 2026-07-28, next to the initialize-and-session protocol on the same endpoint (see <see cref="ModernProtocol"/>): each request
/// is answered on its own, with the client's name and capabilities taken from the request itself.
/// </summary>
public sealed partial class McpServer
{
    /// <summary>Clients seen on the modern protocol ("name version"), with their last request.</summary>
    /// <summary>2026-07-28 clients by name and place (two OpenCodes in different folders are two clients): when last seen.</summary>
    private readonly ConcurrentDictionary<(string Name, Connect.ClientPlace? Place), DateTime> modernClients = new();

    /// <summary>What was logged per client, so a connecting client is logged once and again only when its capabilities change.</summary>
    private readonly ConcurrentDictionary<string, string> loggedClients = new();

    /// <summary>A subscriptions/listen stream: notifications go out on it until the client closes it.</summary>
    private sealed record Listener(JsonNode SubscriptionId, ModernProtocol.ListenFilter Filter, EventStream Stream, string? Client);

    private readonly List<Listener> listeners = [];

    private JsonObject ServerInfo => new() { ["name"] = ServerName, ["title"] = "Final Fantasy XIV (Dalamud)", ["version"] = version };

    private bool Listening(string client)
    {
        lock (listeners) return listeners.Any(l => l.Client == client);
    }

    private async Task HandleModern(JsonObject message, HttpListenerRequest req, HttpListenerResponse res, CancellationToken ct)
    {
        var id = message["id"]?.DeepClone();
        var (request, failure) = ModernProtocol.Parse(message, name => req.Headers[name]);
        if (failure is not null)
        {
            if (!message.ContainsKey("id")) { res.StatusCode = 202; res.Close(); return; }
            await WriteJson(res, failure.HttpStatus, Error(id, failure.Code, failure.Message, failure.Data)).ConfigureAwait(false);
            return;
        }
        // This revision defines no client notifications over HTTP (cancelling is closing the request's stream).
        if (request!.IsNotification) { res.StatusCode = 202; res.Close(); return; }
        var place = PlaceOf(req);
        SeeClient(request, place);

        if (request.Method == "subscriptions/listen")
        {
            await Listen(request, place, res, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            var result = request.Method switch
            {
                "server/discover" => ModernProtocol.Complete(Discover(request), ServerInfo, 60_000, "private"),
                "tools/list" => ModernProtocol.Complete(ToolList(), ServerInfo, 60_000, "private"),
                "tools/call" => ModernProtocol.Complete(await CallTool(request.Params, request.Client, ct, request.Has(ModernProtocol.TasksExtension)).ConfigureAwait(false), ServerInfo),
                "tasks/get" or "tasks/update" or "tasks/cancel" => ModernProtocol.Complete(TaskMethod(request), ServerInfo),
                "resources/list" => ModernProtocol.Complete(ListResources(), ServerInfo, 300_000, "private"),
                "resources/templates/list" => ModernProtocol.Complete(new JsonObject { ["resourceTemplates"] = new JsonArray() }, ServerInfo, 3_600_000, "public"),
                "resources/read" when SkillUri(request.Params) is { } uri => ModernProtocol.Complete(ReadSkillFile(uri, request), ServerInfo, 3_600_000, "public"),
                "resources/read" => ModernProtocol.Complete(ReadResourceModern(request.Params), ServerInfo, 0, "private"),
                "skills/list" => ModernProtocol.Complete(ListSkills(request), ServerInfo, 3_600_000, "public"),
                "skills/get" => ModernProtocol.Complete(GetSkill(request), ServerInfo, 3_600_000, "public"),
                _ => throw new RpcException(ModernProtocol.MethodNotFound, $"Method not found: {request.Method}"),
            };
            await WriteJson(res, 200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }).ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            await WriteJson(res, ModernProtocol.HttpStatusFor(ex.Code), Error(id, ex.Code, ex.Message, ex.Data)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"MCP method {request.Method} failed");
            await WriteJson(res, 200, Error(id, -32603, ex.Message)).ConfigureAwait(false);
        }
    }

    /// <summary>Remembers the client for the Connect tab and logs it once (and again when what it declares changes).</summary>
    private void SeeClient(ModernProtocol.Request request, Connect.ClientPlace? place)
    {
        var client = request.Client ?? "unnamed client (2026-07-28)";
        modernClients[(client, place)] = DateTime.UtcNow;
        foreach (var (old, at) in modernClients)
            if (DateTime.UtcNow - at > TimeSpan.FromDays(1)) modernClients.TryRemove(old, out _);
        LastClient = request.ClientName ?? LastClient;
        var declared = request.Capabilities.ToJsonString();
        var key = place is null ? client : $"{client} {place.Host} {place.Folder}";
        if (loggedClients.TryGetValue(key, out var seen) && seen == declared) return;
        loggedClients[key] = declared;
        var where = place is null ? "" : $", from {place.Host}{(place.Folder is null ? "" : " " + place.Folder)}";
        Svc.Log.Information($"[MCP] Client connected: {client}, protocol {request.ProtocolVersion} (stateless){where}, capabilities {declared}");
    }

    private JsonObject Discover(ModernProtocol.Request request) => new()
    {
        ["supportedVersions"] = new JsonArray([.. ModernProtocol.Versions.Select(v => (JsonNode)v)]),
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject { ["listChanged"] = true },
            ["resources"] = new JsonObject { ["subscribe"] = true, ["listChanged"] = false },
            ["extensions"] = new JsonObject { [ModernProtocol.TasksExtension] = new JsonObject(), [ModernProtocol.SkillsExtension] = new JsonObject() },
        },
        // Built per request from the guide, like initialize's: only tools the client can call now, waiting advice for its app.
        ["instructions"] = XivMcp.Guide.ServerInstructions.Build(Listed, XivMcp.Guide.ClientApps.FromName(request.ClientName),
            tasks: request.Has(ModernProtocol.TasksExtension)),
    };

    private static string? SkillUri(JsonObject p) =>
        p["uri"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && p["uri"]!.GetValue<string>() is { } u && u.StartsWith(XivMcp.Guide.SkillCatalog.Scheme, StringComparison.Ordinal) ? u : null;

    /// <summary>skills/list: the one skill XIV MCP serves. An app listing it shows it to the model (Claude Code as /ffxiv:xiv-mcp).</summary>
    private JsonObject ListSkills(ModernProtocol.Request request)
    {
        SkillRead(request);
        return new JsonObject { ["skills"] = new JsonArray(XivMcp.Guide.SkillCatalog.Current.Skill()) };
    }

    /// <summary>skills/get: the one skill XIV MCP serves.</summary>
    private JsonObject GetSkill(ModernProtocol.Request request)
    {
        var catalog = XivMcp.Guide.SkillCatalog.Current;
        if (request.Params["uri"]?.ToString() != catalog.SkillUri) throw new RpcException(ModernProtocol.InvalidParams, $"No skill at {request.Params["uri"]}.");
        SkillRead(request);
        return new JsonObject { ["skill"] = catalog.Skill() };
    }

    private JsonObject ReadSkillFile(string uri, ModernProtocol.Request request)
    {
        var entry = XivMcp.Guide.SkillCatalog.Current.Resource(uri) ?? throw new RpcException(ModernProtocol.InvalidParams, $"Resource not found: {uri}");
        if (uri == XivMcp.Guide.SkillCatalog.Current.SkillUri) SkillRead(request);
        return new JsonObject { ["contents"] = new JsonArray(entry) };
    }

    /// <summary>An app got the skill over MCP: Claude Code then needs no copy in its skills folder (it would list the skill twice).</summary>
    private void SkillRead(ModernProtocol.Request request)
    {
        if (XivMcp.Guide.ClientApps.FromName(request.ClientName) == XivMcp.Guide.ClientApp.ClaudeCode && !config.SkillAppsOverMcp.Contains("claude"))
            _ = Task.Run(() => SkillInstaller.ServedOverMcp("claude", config));
    }

    /// <summary>resources/read with 2026-07-28's error for an unknown resource (-32602 instead of -32002).</summary>
    private JsonObject ReadResourceModern(JsonObject p)
    {
        try { return ReadResource(p); }
        catch (RpcException ex) when (ex.Code == -32002) { throw new RpcException(ModernProtocol.InvalidParams, ex.Message); }
    }

    /// <summary>
    /// subscriptions/listen: an event stream answering this one request. The acknowledgment comes first, then the notifications the
    /// client asked for, each tagged with its id; comment lines keep it open. It ends when the client closes it or the server stops.
    /// </summary>
    private async Task Listen(ModernProtocol.Request request, Connect.ClientPlace? place, HttpListenerResponse res, CancellationToken ct)
    {
        var subscriptionId = request.Id!;
        // Task updates are not pushed: apps poll tasks/get (Claude Code does), so taskIds are left out of what is honoured.
        var (filter, failure) = ModernProtocol.ParseListen(request, CanonicalResource, _ => false);
        if (failure is not null)
        {
            await WriteJson(res, failure.HttpStatus, Error(subscriptionId, failure.Code, failure.Message, failure.Data)).ConfigureAwait(false);
            return;
        }
        res.StatusCode = 200;
        res.ContentType = "text/event-stream";
        res.Headers["Cache-Control"] = "no-cache";
        res.Headers["X-Accel-Buffering"] = "no";
        res.SendChunked = true;
        var stream = new EventStream(res);
        var listener = new Listener(subscriptionId, filter!, stream, request.Client);
        await stream.Write(Frame(ModernProtocol.Tagged("notifications/subscriptions/acknowledged", subscriptionId,
            new JsonObject { ["notifications"] = filter!.Honoured() }))).ConfigureAwait(false);
        lock (listeners) listeners.Add(listener);
        try
        {
            while (!stream.Closed && !ct.IsCancellationRequested)
            {
                await Task.Delay(KeepAliveInterval, ct).ConfigureAwait(false);
                await stream.Write(":\n\n").ConfigureAwait(false);
                if (request.Client is { } c) modernClients[(c, place)] = DateTime.UtcNow;
            }
        }
        catch (OperationCanceledException) { /* server stopping */ }
        finally
        {
            lock (listeners) listeners.Remove(listener);
            stream.Close();
        }
    }

    private string? CanonicalResource(string uri)
    {
        try { return CacheRegistry.Uri(caches.Get(uri)); }
        catch (ToolException) { return null; }
    }

    private static string Frame(JsonObject message) => $"event: message\ndata: {message.ToJsonString(JsonOptions)}\n\n";

    /// <summary>Sends a notification to every listen stream whose filter takes it.</summary>
    private void NotifyListeners(Func<Listener, bool> wants, string method, Func<JsonObject> parameters)
    {
        Listener[] all;
        lock (listeners) all = [.. listeners.Where(wants)];
        foreach (var l in all) _ = l.Stream.Write(Frame(ModernProtocol.Tagged(method, l.SubscriptionId, parameters())));
    }

    /// <summary>On stop: ends every listen stream with its completion result, as the protocol asks of a server closing one.</summary>
    private void EndListeners()
    {
        Listener[] all;
        lock (listeners) { all = [.. listeners]; listeners.Clear(); }
        foreach (var l in all)
        {
            var done = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = l.SubscriptionId.DeepClone(),
                ["result"] = new JsonObject { ["resultType"] = "complete", ["_meta"] = new JsonObject { [ModernProtocol.MetaSubscription] = l.SubscriptionId.DeepClone() } },
            };
            _ = l.Stream.Write(Frame(done)).ContinueWith(_ => l.Stream.Close(), TaskScheduler.Default);
        }
    }
}

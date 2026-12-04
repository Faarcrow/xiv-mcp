using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace XivMcp.Mcp;

/// <summary>
/// MCP 2026-07-28 ("modern"): no initialize and no sessions; every request carries its protocol version and the client's
/// capabilities in params._meta, and HTTP requests repeat the version, the method and the target in headers. XIV MCP serves it
/// next to 2025-11-25 on the same endpoint, choosing per request: a request with the modern _meta is answered statelessly here,
/// everything else takes the initialize-and-session path as before. Never decided from initialize: some clients announce 2026
/// extensions in a legacy initialize.
/// </summary>
public static class ModernProtocol
{
    public const string Version = "2026-07-28";
    public static IReadOnlyList<string> Versions { get; } = [Version];

    public const string MetaVersion = "io.modelcontextprotocol/protocolVersion";
    public const string MetaCapabilities = "io.modelcontextprotocol/clientCapabilities";
    public const string MetaClientInfo = "io.modelcontextprotocol/clientInfo";
    public const string MetaServerInfo = "io.modelcontextprotocol/serverInfo";
    public const string MetaSubscription = "io.modelcontextprotocol/subscriptionId";

    public const string TasksExtension = "io.modelcontextprotocol/tasks";
    public const string SkillsExtension = "io.modelcontextprotocol/skills";

    // Error codes of 2026-07-28 (2025-11-25's resource-not-found -32002 is -32602 there).
    public const int InvalidParams = -32602, MethodNotFound = -32601, HeaderMismatch = -32020, MissingCapability = -32021, UnsupportedVersion = -32022,
                     InvalidRequest = -32600, ParseError = -32700;

    /// <summary>One modern request, checked.</summary>
    public sealed record Request(string Method, JsonNode? Id, JsonObject Params, string ProtocolVersion, JsonObject Capabilities,
                                 string? ClientName, string? ClientVersion)
    {
        public bool IsNotification => Id is null;

        /// <summary>The client declared the extension on this request (capabilities are never carried over between requests).</summary>
        public bool Has(string extension) => Capabilities["extensions"] is JsonObject e && e.ContainsKey(extension);

        /// <summary>"name version", as sessions name their client.</summary>
        public string? Client => ClientName is null ? null : ClientVersion is null ? ClientName : $"{ClientName} {ClientVersion}";
    }

    /// <summary>A refused request: the JSON-RPC error and the HTTP status that goes with it.</summary>
    public sealed record Failure(int Code, string Message, JsonNode? Data = null)
    {
        public int HttpStatus => HttpStatusFor(Code);
    }

    /// <summary>The request takes the modern path: its params carry the modern _meta, or its version header names a modern revision.</summary>
    public static bool IsModern(JsonObject message, string? versionHeader) =>
        message["params"] is JsonObject { } p && p["_meta"] is JsonObject meta && meta.ContainsKey(MetaVersion)
        || versionHeader is { Length: > 0 } v && string.CompareOrdinal(v.Trim(), Version) >= 0;

    /// <summary>
    /// Checks a modern message: required _meta, a version this server speaks, and (on HTTP, where <paramref name="header"/> is
    /// given) the MCP-Protocol-Version, Mcp-Method and Mcp-Name headers matching the body.
    /// </summary>
    public static (Request? Request, Failure? Failure) Parse(JsonObject message, Func<string, string?>? header)
    {
        if (message["method"]?.GetValueKind() is not System.Text.Json.JsonValueKind.String) return (null, new Failure(InvalidRequest, "Invalid request: no method."));
        var method = message["method"]!.GetValue<string>();
        var id = message.ContainsKey("id") ? message["id"]?.DeepClone() : null;
        var p = message["params"] as JsonObject;
        if (p?["_meta"] is not JsonObject meta || meta[MetaVersion]?.GetValueKind() is not System.Text.Json.JsonValueKind.String)
            return (null, new Failure(InvalidParams, $"params._meta[\"{MetaVersion}\"] is required."));
        var version = meta[MetaVersion]!.GetValue<string>();
        if (!Versions.Contains(version))
            return (null, new Failure(UnsupportedVersion, "Unsupported protocol version",
                new JsonObject { ["supported"] = new JsonArray([.. Versions.Select(v => (JsonNode)v)]), ["requested"] = version }));
        if (meta[MetaCapabilities] is not JsonObject capabilities)
            return (null, new Failure(InvalidParams, $"params._meta[\"{MetaCapabilities}\"] is required."));

        if (header is not null)
        {
            if (Mismatch("MCP-Protocol-Version", header("MCP-Protocol-Version"), version) is { } a) return (null, a);
            if (Mismatch("Mcp-Method", header("Mcp-Method"), method) is { } b) return (null, b);
            if (NameOf(method, p) is { } name && Mismatch("Mcp-Name", header("Mcp-Name"), name) is { } c) return (null, c);
        }

        var info = meta[MetaClientInfo] as JsonObject;
        return (new Request(method, id, p, version, (JsonObject)capabilities.DeepClone(), Text(info?["name"]), Text(info?["version"])), null);
    }

    /// <summary>What the Mcp-Name header must repeat for a method: the tool, resource or task the request is about.</summary>
    public static string? NameOf(string method, JsonObject? p) => method switch
    {
        "tools/call" or "prompts/get" => Text(p?["name"]) ?? "",
        "resources/read" => Text(p?["uri"]) ?? "",
        "tasks/get" or "tasks/update" or "tasks/cancel" => Text(p?["taskId"]) ?? "",
        _ => null,
    };

    /// <summary>A header value as sent: plain, or =?base64?...?= for values that aren't plain ASCII.</summary>
    public static string? DecodeHeader(string? value)
    {
        if (value is null) return null;
        var v = value.Trim();
        if (!v.StartsWith("=?base64?", StringComparison.OrdinalIgnoreCase) || !v.EndsWith("?=", StringComparison.Ordinal)) return v;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(v["=?base64?".Length..^2])); }
        catch (FormatException) { return v; }
    }

    private static Failure? Mismatch(string name, string? header, string body)
    {
        var value = DecodeHeader(header);
        if (value is null) return new Failure(HeaderMismatch, $"Header mismatch: the {name} header is missing (the body says '{body}').");
        return value == body ? null : new Failure(HeaderMismatch, $"Header mismatch: {name} header value '{value}' does not match body value '{body}'.");
    }

    private static string? Text(JsonNode? node) =>
        node?.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : null;

    public static int HttpStatusFor(int code) => code switch
    {
        InvalidParams or HeaderMismatch or MissingCapability or UnsupportedVersion or InvalidRequest or ParseError => 400,
        MethodNotFound => 404,
        _ => 200,
    };

    /// <summary>
    /// A finished result: resultType "complete", the server's identity, and for lists, reads and discovery how long the client may
    /// keep it (<paramref name="ttlMs"/>, <paramref name="cacheScope"/> "public" or "private").
    /// </summary>
    public static JsonObject Complete(JsonObject result, JsonObject serverInfo, int? ttlMs = null, string? cacheScope = null)
    {
        result["resultType"] ??= "complete"; // a task keeps its own
        var meta = result["_meta"] as JsonObject ?? new JsonObject();
        meta[MetaServerInfo] = serverInfo.DeepClone();
        result["_meta"] = meta;
        if (ttlMs is { } ttl)
        {
            result["ttlMs"] = ttl;
            result["cacheScope"] = cacheScope ?? "private";
        }
        return result;
    }

    /// <summary>What a subscriptions/listen request asked for, reduced to what this server sends.</summary>
    public sealed record ListenFilter(bool ToolsListChanged, IReadOnlyList<string> ResourceSubscriptions, IReadOnlyList<string> TaskIds)
    {
        /// <summary>The acknowledgment's "notifications": the subset that will be honoured.</summary>
        public JsonObject Honoured()
        {
            var o = new JsonObject();
            if (ToolsListChanged) o["toolsListChanged"] = true;
            if (ResourceSubscriptions.Count > 0) o["resourceSubscriptions"] = new JsonArray([.. ResourceSubscriptions.Select(u => (JsonNode)u)]);
            if (TaskIds.Count > 0) o["taskIds"] = new JsonArray([.. TaskIds.Select(t => (JsonNode)t)]);
            return o;
        }
    }

    /// <summary>
    /// Reads a listen request's notifications filter. <paramref name="resource"/> gives the canonical URI of a subscribable
    /// resource (null for unknown ones, which are left out); prompt and resource-list changes are never sent (not offered).
    /// Task ids need the tasks extension on the same request.
    /// </summary>
    public static (ListenFilter? Filter, Failure? Failure) ParseListen(Request request, Func<string, string?> resource, Func<string, bool> knownTask)
    {
        var n = request.Params["notifications"] as JsonObject ?? new JsonObject();
        var uris = (n["resourceSubscriptions"] as JsonArray ?? []).Select(x => Text(x)).OfType<string>().Select(resource).OfType<string>().Distinct().ToList();
        var tasks = (n["taskIds"] as JsonArray ?? []).Select(x => Text(x)).OfType<string>().ToList();
        if (tasks.Count > 0 && !request.Has(TasksExtension))
            return (null, new Failure(MissingCapability, "taskIds need the tasks extension declared on this request.",
                new JsonObject { ["requiredCapabilities"] = new JsonObject { ["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() } } }));
        var tools = n["toolsListChanged"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        return (new ListenFilter(tools, uris, tasks.Where(knownTask).Distinct().ToList()), null);
    }

    /// <summary>A notification on a listen stream, tagged with the stream's subscription id (the listen request's id).</summary>
    public static JsonObject Tagged(string method, JsonNode subscriptionId, JsonObject? parameters = null)
    {
        var p = parameters ?? new JsonObject();
        var meta = p["_meta"] as JsonObject ?? new JsonObject();
        meta[MetaSubscription] = subscriptionId.DeepClone();
        p["_meta"] = meta;
        return new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p };
    }
}

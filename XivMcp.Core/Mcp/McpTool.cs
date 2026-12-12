using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace XivMcp.Mcp;

/// <summary>A single MCP tool: metadata plus the handler that produces its (JSON-serializable) result.</summary>
public sealed class McpTool
{
    public required string Name { get; init; }
    public required string Description { get; init; }

    /// <summary>JSON schema of the arguments, as raw JSON. Defaults to an empty object schema.</summary>
    public string InputSchema { get; init; } = """{ "type": "object", "properties": {} }""";

    public required Func<ToolArgs, CancellationToken, Task<object?>> Handler { get; init; }

    /// <summary>False for tools that change state (plugin management).</summary>
    public bool ReadOnly { get; init; } = true;

    /// <summary>True for tools whose changes may be hard to undo (e.g. overwriting config files).</summary>
    public bool Destructive { get; init; }

    /// <summary>Who provides the tool: XIV MCP's core, an integration XIV MCP maintains, or a third-party plugin.</summary>
    public ToolProvider Provider { get; init; } = ToolProvider.Core;

    /// <summary>What the tool may do (ids from <see cref="XivMcp.Permissions.Capabilities"/>). Third-party tools are gated on these.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>
    /// The tool asks the player in game itself, with everything it is about to do (buy_item's one window for a whole list). When the
    /// player set the tool to Ask, the gate leaves the question to the tool (<see cref="ToolArgs.MustAsk"/>) instead of asking first and
    /// letting the tool ask again.
    /// </summary>
    public bool AsksInCall { get; init; }

    /// <summary>
    /// What the mascot acts out while the tool runs (<see cref="XivMcp.Jobs.Activities"/>), when its status line doesn't say. None: its
    /// module's default.
    /// </summary>
    public string? Activity { get; init; }

    /// <summary>When set, the tool is only listed (and callable) while this returns true, e.g. while the plugin it drives is loaded.</summary>
    public Func<bool>? Available { get; init; }

    public bool IsAvailable
    {
        get
        {
            try { return Available?.Invoke() ?? true; }
            catch { return false; }
        }
    }

    /// <summary>The same tool under another provider (and capabilities); <paramref name="available"/> is combined with the tool's own availability.</summary>
    public McpTool WithProvider(ToolProvider provider, IReadOnlyList<string> capabilities, Func<bool>? available = null)
    {
        var own = Available;
        return new McpTool
        {
            Name = Name, Description = Description, InputSchema = InputSchema, Handler = Handler, ReadOnly = ReadOnly, Destructive = Destructive,
            AsksInCall = AsksInCall, Activity = Activity, Provider = provider, Capabilities = capabilities,
            Available = available is null ? own : own is null ? available : () => available() && own(),
        };
    }

    /// <summary>The same tool with its handler wrapped, e.g. to prepare what it needs first.</summary>
    public McpTool WithHandler(Func<Func<ToolArgs, CancellationToken, Task<object?>>, Func<ToolArgs, CancellationToken, Task<object?>>> wrap) => new()
    {
        Name = Name, Description = Description, InputSchema = InputSchema, Handler = wrap(Handler), ReadOnly = ReadOnly, Destructive = Destructive,
        AsksInCall = AsksInCall, Activity = Activity, Provider = Provider, Capabilities = Capabilities, Available = Available,
    };

    /// <summary>The input schema; a broken one is logged and replaced by an empty schema, so one tool can't break tools/list for all.</summary>
    public JsonNode ParsedSchema()
    {
        try { return JsonNode.Parse(InputSchema) ?? new JsonObject { ["type"] = "object" }; }
        catch (System.Text.Json.JsonException ex)
        {
            CoreLog.Error?.Invoke($"[MCP] Tool {Name} has an invalid input schema: {ex.Message}");
            return new JsonObject { ["type"] = "object" };
        }
    }

    /// <summary>
    /// Tools apps should keep loaded although they search the rest: how to start, the guide, and starting and waiting for a job.
    /// Claude Code reads _meta["anthropic/alwaysLoad"]; other apps ignore it.
    /// </summary>
    public static IReadOnlySet<string> AlwaysLoaded { get; } = new HashSet<string> { "get_game_status", "get_guide", "start_job", "wait_for_job" };

    public JsonObject ToListEntry()
    {
        var entry = new JsonObject
        {
            ["name"] = Name,
            ["description"] = UntrustedText.Description(Provider, Description),
            ["inputSchema"] = ParsedSchema(),
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = ReadOnly,
                ["destructiveHint"] = Destructive,
                ["openWorldHint"] = false,
            },
        };
        if (Provider.Trust == ProviderTrust.Core && AlwaysLoaded.Contains(Name)) entry["_meta"] = new JsonObject { ["anthropic/alwaysLoad"] = true };
        return entry;
    }
}

/// <summary>A PNG returned as an MCP image content block, optionally preceded by a caption text block.</summary>
public sealed record ToolImage(byte[] Png, string? Caption = null);

/// <summary>Tool result that carries images besides its JSON data.</summary>
public sealed record ToolResultWithImages(object? Data, IReadOnlyList<ToolImage> Images);

/// <summary>
/// Thrown by tool handlers for user-facing errors (reported as an MCP tool error, not a protocol error). The message is one line for the
/// assistant and the job's log; <see cref="Details"/> carries the data (a job keeps it as the failed step's result), <see cref="Cause"/>
/// what kind of failure it is (<see cref="FailureCauses"/> recognises the common ones when it isn't given).
/// </summary>
public sealed class ToolException(string message) : Exception(message)
{
    public FailureCause Cause { get; init; }

    /// <summary>What the call did and found before it failed, as data (serialized like a result).</summary>
    public object? Details { get; init; }

    /// <summary>The message, then the details as compact JSON: what a direct call's answer and a plugin read.</summary>
    public string Text(System.Text.Json.JsonSerializerOptions options) =>
        Details is null ? Message : $"{Message}\nDetails: {System.Text.Json.JsonSerializer.Serialize(Details, options)}";
}

/// <summary>Typed access to the "arguments" object of a tools/call request.</summary>
public sealed class ToolArgs(JsonObject? args)
{
    private readonly JsonObject args = args ?? [];

    /// <summary>The arguments as sent by the client.</summary>
    public JsonObject Raw => args;

    /// <summary>Who asked for the call (set by the permission gate): tools that hand out or use approvals check it.</summary>
    public XivMcp.Permissions.Caller? Caller { get; set; }

    /// <summary>
    /// Whether the call runs as a background job step (set by the permission gate). A direct call has to answer before the AI app
    /// gives up on it (about a minute); a job step may wait for as long as its work takes.
    /// </summary>
    public bool InJob { get; set; }

    /// <summary>
    /// When the call came in (set by the permission gate, before any approval window): the AI app's time limit runs from here, also
    /// while the player reads the window.
    /// </summary>
    public DateTime? CalledUtc { get; set; }

    /// <summary>
    /// The player set this tool to Ask and the gate left the question to it (<see cref="McpTool.AsksInCall"/>): it must ask in game
    /// before acting, even where it otherwise would not (a gil purchase under the limit).
    /// </summary>
    public bool MustAsk { get; set; }

    /// <summary>
    /// The spending approval the calling tool's own window approved, for a tool it calls inside its call (deliver_to_grand_company
    /// buying what the player picked for the seals past the cap): it answers this tool's Ask. Set by code only; no argument sets it.
    /// </summary>
    public string? ApprovedIn { get; set; }

    /// <summary>
    /// Called by a tool inside its own call (deliver_to_grand_company's buy_item): it runs in that call's turn of the action lane, which
    /// the caller holds until this returns, instead of waiting for the lane (forever). Set by code only; no argument sets it.
    /// </summary>
    public bool InsideCall { get; set; }

    /// <summary>
    /// The app declared MCP tasks on this call (2026-07-28): a tool that would wait long may return a <see cref="ToolTask"/> instead
    /// of waiting, and the app polls it in the background.
    /// </summary>
    public bool AsTask { get; set; }

    public JsonNode? Node(string name) => args[name];

    /// <summary>An array argument; also one sent as a JSON string (clients whose copy of the schema predates the parameter do that).</summary>
    public JsonArray? Array(string name)
    {
        var node = args[name];
        if (node is JsonArray array) return array;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var text) || !text.TrimStart().StartsWith("[")) return null;
        try { return JsonNode.Parse(text) as JsonArray; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public string? String(string name)
    {
        var node = args[name];
        if (node is null) return null;
        var s = node is JsonValue v && v.TryGetValue<string>(out var str) ? str : node.ToJsonString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public int Int(string name, int fallback, int min = int.MinValue, int max = int.MaxValue)
    {
        var node = args[name];
        int value = fallback;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) value = i;
            else if (v.TryGetValue<double>(out var d)) value = (int)d;
            else if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) value = p;
        }
        return Math.Clamp(value, min, max);
    }

    public uint? UInt(string name)
    {
        var node = args[name];
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<uint>(out var u)) return u;
        if (v.TryGetValue<long>(out var l) && l >= 0) return (uint)l;
        if (v.TryGetValue<double>(out var d) && d >= 0) return (uint)d;
        if (v.TryGetValue<string>(out var s) && uint.TryParse(s, out var p)) return p;
        return null;
    }

    public float? Float(string name)
    {
        var node = args[name];
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return (float)d;
        if (v.TryGetValue<string>(out var s) && float.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }

    public bool Bool(string name, bool fallback)
    {
        var node = args[name];
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var p)) return p;
        }
        return fallback;
    }

    /// <summary>Accepts either a JSON array of strings or a comma separated string.</summary>
    public List<string> StringList(string name)
    {
        var node = args[name];
        if (node is JsonArray arr)
            return arr.Select(n => n?.ToString().Trim() ?? "").Where(s => s.Length > 0).ToList();
        var single = String(name);
        return single is null ? [] : single.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    /// <summary>A JSON array of strings exactly as given (no trimming, empty entries kept, no comma splitting) — e.g. macro lines.</summary>
    public List<string> StringListRaw(string name)
    {
        if (args[name] is not JsonArray arr) throw new ToolException($"'{name}' must be an array of strings.");
        return arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToString() ?? "").ToList();
    }

    /// <summary>Accepts either a JSON array of numbers or a comma separated string.</summary>
    public List<uint> UIntList(string name)
    {
        var node = args[name];
        if (node is JsonArray arr)
            return arr.Select(n => n is JsonValue v && v.TryGetValue<long>(out var l) ? (uint?)l : uint.TryParse(n?.ToString(), out var p) ? p : null)
                      .Where(u => u.HasValue).Select(u => u!.Value).ToList();
        if (node is JsonValue single && single.TryGetValue<long>(out var one)) return [(uint)one];
        return StringList(name).Select(s => uint.TryParse(s, out var p) ? (uint?)p : null).Where(u => u.HasValue).Select(u => u!.Value).ToList();
    }
}

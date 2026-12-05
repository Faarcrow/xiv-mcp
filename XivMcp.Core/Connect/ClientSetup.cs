using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Connect;

/// <summary>
/// What the apps that are not set up through a config file need (<see cref="AppSetups"/> has those): the Claude Desktop extension
/// (.mcpb), install links for VS Code, Cursor and LM Studio, and LM Studio's server lists. The server is always added under the name
/// <see cref="ServerName"/>.
/// </summary>
public static class ClientSetup
{
    public const string ServerName = "ffxiv";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---------------------------------------------------------------- Claude Desktop

    /// <summary>
    /// The manifest of the Claude Desktop extension. Extensions run a local program over stdio, so the bundle carries a small bridge
    /// (<c>server/index.js</c>, run by the Node.js that ships with Claude Desktop) that forwards to the server's address.
    /// </summary>
    public static string McpbManifest(string version, string endpoint, string? token, bool icon = true)
    {
        var env = new JsonObject { ["XIVMCP_URL"] = endpoint };
        if (token is not null) env["XIVMCP_TOKEN"] = token;
        var manifest = new JsonObject
        {
            ["manifest_version"] = "0.3",
            ["name"] = "xiv-mcp",
            ["display_name"] = "Final Fantasy XIV (XIV MCP)",
            ["version"] = version,
            ["description"] = "Your character, inventory, retainers and the game world, live from Final Fantasy XIV.",
            ["long_description"] = "Connects Claude to the XIV MCP plugin running in Final Fantasy XIV (Dalamud). Claude can read your character, " +
                                   "inventory, retainers, quests and game data, and, if you allow it in /xivmcp in game, act for you. The game must be " +
                                   "running; while it is not, the extension stays connected without tools and picks the game up when it starts.",
            ["author"] = new JsonObject { ["name"] = "IndividualGather" },
            ["server"] = new JsonObject
            {
                ["type"] = "node",
                ["entry_point"] = "server/index.js",
                ["mcp_config"] = new JsonObject
                {
                    ["command"] = "node",
                    ["args"] = new JsonArray("${__dirname}/server/index.js"),
                    ["env"] = env,
                },
            },
            // The tools come from the game and depend on its settings, so none are listed here.
            ["tools_generated"] = true,
            ["keywords"] = new JsonArray("ffxiv", "final fantasy xiv", "dalamud", "game"),
            ["compatibility"] = new JsonObject
            {
                ["platforms"] = new JsonArray("win32", "darwin"),
                ["runtimes"] = new JsonObject { ["node"] = ">=16.0.0" },
            },
        };
        if (icon) manifest["icon"] = "icon.png";
        return manifest.ToJsonString(Indented);
    }

    /// <summary>Writes the .mcpb bundle (a zip): manifest.json, server/index.js and, if given, icon.png.</summary>
    public static void WriteMcpb(Stream output, string version, string endpoint, string? token, byte[]? icon)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, "manifest.json", Encoding.UTF8.GetBytes(McpbManifest(version, endpoint, token, icon is not null)));
        Add(zip, "server/index.js", Encoding.UTF8.GetBytes(Bridge));
        if (icon is not null) Add(zip, "icon.png", icon);
    }

    private static void Add(ZipArchive zip, string name, byte[] content)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        entry.Write(content);
    }

    /// <summary>The stdio-to-HTTP bridge script (embedded in this assembly).</summary>
    public static string Bridge { get; } = ReadResource("bridge.js");

    private static string ReadResource(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("." + name, StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
        return reader.ReadToEnd();
    }

    // ---------------------------------------------------------------- install links

    private static JsonObject HttpServer(string endpoint, string? token)
    {
        var server = new JsonObject { ["url"] = endpoint };
        if (token is not null) server["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" };
        return server;
    }

    /// <summary>VS Code (GitHub Copilot): opens VS Code, which asks to add the server to the user's MCP configuration.</summary>
    public static string VsCodeLink(string endpoint, string? token)
    {
        var config = new JsonObject { ["name"] = ServerName, ["type"] = "http" };
        foreach (var (k, v) in HttpServer(endpoint, token)) config[k] = v?.DeepClone();
        return "vscode:mcp/install?" + Uri.EscapeDataString(config.ToJsonString());
    }

    /// <summary>Cursor: opens Cursor's install prompt.</summary>
    public static string CursorLink(string endpoint, string? token) =>
        $"cursor://anysphere.cursor-deeplink/mcp/install?name={ServerName}&config={Base64(HttpServer(endpoint, token))}";

    /// <summary>LM Studio: opens LM Studio's install prompt.</summary>
    public static string LmStudioLink(string endpoint, string? token) =>
        $"lmstudio://add_mcp?name={ServerName}&config={Base64(HttpServer(endpoint, token))}";

    private static string Base64(JsonObject json) => Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString())));

    // ---------------------------------------------------------------- JSON configs

    /// <summary>
    /// A JSON MCP config (e.g. LM Studio's mcp.json) with XIV MCP added or replaced under <paramref name="key"/>; everything else is
    /// kept. An empty file counts as an empty config; a file that isn't JSON throws <see cref="FormatException"/> instead of being lost.
    /// </summary>
    public static string MergeJsonServer(string existing, string key, string endpoint, string? token)
    {
        var root = ParseConfig(existing);
        if (root[key] is not JsonObject servers) root[key] = servers = new JsonObject();
        servers[ServerName] = HttpServer(endpoint, token);
        return root.ToJsonString(Indented);
    }

    /// <summary>
    /// LM Studio's Bionic app keeps its servers in ~/.lmstudio/apps/bionic/.internal/ng-mcp.json: { "servers": [ { id (uuid), name,
    /// enabled, connection } ] }. XIV MCP's entry is found by its name and updated in place (keeping its id); a new one gets
    /// <paramref name="newId"/>. Bionic picks the change up while it runs.
    /// </summary>
    public static string MergeBionicConfig(string existing, string endpoint, string? token, string newId)
    {
        var root = ParseConfig(existing);
        if (root["servers"] is not JsonArray servers) root["servers"] = servers = new JsonArray();
        var mine = servers.OfType<JsonObject>().FirstOrDefault(s => s["name"]?.GetValue<string>() == ServerName);
        var entry = new JsonObject
        {
            ["id"] = mine?["id"]?.GetValue<string>() ?? newId,
            ["name"] = ServerName,
            ["description"] = "Final Fantasy XIV, live through XIV MCP",
            ["enabled"] = true,
            ["connection"] = new JsonObject
            {
                ["type"] = "streamableHttp",
                ["url"] = endpoint,
                ["headers"] = new JsonObject(),
                ["auth"] = token is null ? new JsonObject { ["type"] = "none" } : new JsonObject { ["type"] = "bearerToken", ["token"] = token },
            },
        };
        if (mine is null) servers.Add(entry);
        else servers[servers.IndexOf(mine)] = entry;
        return root.ToJsonString(Indented);
    }

    /// <summary>Bionic's config without XIV MCP's entry; every other server is kept.</summary>
    public static string RemoveBionicServer(string existing)
    {
        var root = ParseConfig(existing);
        if (root["servers"] is JsonArray servers)
            foreach (var s in servers.OfType<JsonObject>().Where(s => s["name"]?.GetValue<string>() == ServerName).ToList()) servers.Remove(s);
        return root.ToJsonString(Indented);
    }

    /// <summary>The JSON config without XIV MCP; unchanged (but reformatted) when it wasn't there.</summary>
    public static string RemoveJsonServer(string existing, string key)
    {
        var root = ParseConfig(existing);
        if (root[key] is JsonObject servers) servers.Remove(ServerName);
        return root.ToJsonString(existing.Trim() == "{}" ? new JsonSerializerOptions() : Indented);
    }

    private static JsonObject ParseConfig(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                   ?? throw new FormatException("The config is not a JSON object.");
        }
        catch (JsonException ex) { throw new FormatException($"The config is not valid JSON: {ex.Message}", ex); }
    }
}

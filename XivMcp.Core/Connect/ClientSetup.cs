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
/// The Claude Desktop extension (.mcpb), the one app not set up through a config file (<see cref="AppSetups"/> has those), and the
/// stdio bridge it and apps in WSL start. The server is always added under the name <see cref="ServerName"/>.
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
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Connect;

/// <summary>
/// Whether the Claude Desktop extension is installed, read from Claude Desktop's own folders (apps set up through a config file:
/// <see cref="AppSetups.StateOf"/>). Forgiving: a file that can't be read counts as not set up.
/// </summary>
public static class SetupStatus
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static JsonObject? Parse(string json)
    {
        try { return JsonNode.Parse(json, documentOptions: Lenient) as JsonObject; }
        catch { return null; }
    }

    /// <summary>The extension's folder name ends in its manifest name (Claude Desktop names it local.mcpb.&lt;author&gt;.&lt;name&gt;).</summary>
    public const string ExtensionSuffix = ".xiv-mcp";

    /// <summary>
    /// Claude Desktop: the XIV MCP extension is among the installed extension folders and isn't switched off in its settings
    /// (<paramref name="settingsJson"/>, if there is a settings file).
    /// </summary>
    public static bool ClaudeExtensionEnabled(IEnumerable<string> extensionFolders, string? settingsJson)
    {
        if (!extensionFolders.Any(f => Path.GetFileName(f).EndsWith(ExtensionSuffix, StringComparison.OrdinalIgnoreCase))) return false;
        return settingsJson is null || Parse(settingsJson)?["isEnabled"]?.GetValue<bool>() != false;
    }
}

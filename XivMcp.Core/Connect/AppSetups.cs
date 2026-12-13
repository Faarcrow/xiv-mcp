using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace XivMcp.Connect;

public enum AppScope { Project, Global }

/// <summary>What an app's entry says about reaching XIV MCP.</summary>
public abstract record ServerEntry;

/// <summary>The server's address, with the access token as a bearer header (no header when the plugin asks for none).</summary>
public sealed record HttpEntry(string Url, string? Token) : ServerEntry;

/// <summary>A program the app starts and talks to over stdio: the bridge, for apps that cannot reach the address (WSL).</summary>
public sealed record CommandEntry(string Command, IReadOnlyList<string> Args) : ServerEntry;

/// <summary>An app's entry compared with the one XIV MCP would write: none, the same, XIV MCP's but older, or someone else's.</summary>
public enum EntryState { None, Current, Outdated, ByHand }

/// <summary>How XIV MCP sets an app up: by writing its config file, or the app's own way.</summary>
public enum AppKind { ConfigFile, ClaudeDesktop, Other }

/// <param name="Oses">The systems the app runs on, as a host of the game's Wine or as Windows itself.</param>
/// <param name="Wsl">The app also runs in WSL (a terminal app).</param>
/// <param name="TrustNote">Said after a project setup when the app reads a project's settings only once the folder is trusted.</param>
/// <param name="NextStep">What to do once it is set up, when that isn't starting a new session.</param>
public sealed record AppDefinition(
    string Id, string Name, AppKind Kind, bool Project, bool Global, bool Skill, IReadOnlyList<HostOs> Oses, bool Wsl, string? TrustNote = null,
    string? NextStep = null)
{
    public bool RunsOn(AppHost host) => host.IsWsl ? Wsl : Oses.Contains(host.Os);

    public IEnumerable<AppScope> Scopes => (Project ? [AppScope.Project] : Array.Empty<AppScope>()).Concat(Global ? [AppScope.Global] : []);
}

/// <summary>
/// The AI apps the Connect tab sets up, and where and how each keeps its MCP servers and skills, per project or for all projects.
/// The paths and shapes follow each app's own documentation, checked against two tools that do this for many apps:
/// neon-solutions/add-mcp (src/agents.ts) and vercel-labs/skills (src/agents/definitions.ts), as of 2026-12. Config files are edited
/// in place (<see cref="JsoncEdit"/>, or line by line for TOML), so everything else in them stays as the player wrote it.
/// </summary>
public static class AppSetups
{
    public const string ServerName = ClientSetup.ServerName;

    /// <summary>
    /// How long an app may wait for one tool call. Logging in, walking somewhere or AutoRetainer at the bell take minutes, and 30 minutes
    /// is the longest any tool waits; without it Claude Code gives an HTTP server 60 seconds, Codex 60 and Copilot CLI 30.
    /// </summary>
    public const int ClaudeCodeTimeoutMs = 30 * 60 * 1000;

    private static readonly HostOs[] AllOses = [HostOs.Windows, HostOs.Linux, HostOs.MacOs];

    public static IReadOnlyList<AppDefinition> Apps { get; } =
    [
        new("claude", "Claude Code", AppKind.ConfigFile, true, true, true, AllOses, true,
            "Claude Code asks once whether to use the servers in this folder's .mcp.json: say yes."),
        new("claude-desktop", "Claude Desktop", AppKind.ClaudeDesktop, false, true, false, [HostOs.Windows, HostOs.MacOs], false),
        new("codex", "ChatGPT (Codex)", AppKind.ConfigFile, true, true, true, AllOses, true,
            "Codex reads a project's settings only once you trust the folder: open it in Codex and allow it when asked."),
        new("copilot", "GitHub Copilot CLI", AppKind.ConfigFile, true, true, true, AllOses, true,
            "Copilot reads a project's servers only once you trust the folder: start copilot there and allow it when asked."),
        // Cursor's desktop app became the Grok Build app on 2026-11-30 and still reads Cursor's files; the grok terminal app has its own.
        new("cursor", "Cursor / Grok Build app", AppKind.ConfigFile, true, true, true, AllOses, true),
        new("grok", "Grok Build CLI", AppKind.ConfigFile, true, true, true, AllOses, true,
            "Grok Build reads a project's servers only once you trust the folder: start grok there with --trust once."),
        new("lmstudio", "LM Studio", AppKind.ConfigFile, false, true, false, [HostOs.Windows], false,
            NextStep: "Load a model that supports tool use and ask about your character. LM Studio lists ffxiv under Integrations → MCP."),
        new("opencode", "OpenCode", AppKind.ConfigFile, true, true, true, AllOses, true),
        new("vscode", "VS Code", AppKind.ConfigFile, true, true, true, AllOses, false),
        new("other", "Other app", AppKind.Other, false, false, false, AllOses, true),
    ];

    public static AppDefinition App(string id) => Apps.First(a => a.Id == id);

    // ---------------------------------------------------------------- where

    /// <summary>
    /// The app's MCP config file, native to the host: in <paramref name="project"/> or for all projects. <paramref name="exists"/>
    /// answers for native paths, files or folders (for apps that use whichever of several files is already there).
    /// </summary>
    public static string ConfigFile(string app, AppScope scope, AppHost host, string? project, Func<string, bool> exists)
    {
        if (scope == AppScope.Project && project is null) throw new ArgumentNullException(nameof(project));
        string In(params string[] parts) => host.Join(project!, parts);
        string First(string folder, params string[] names) => names.Select(n => host.Join(folder, n)).FirstOrDefault(exists) ?? host.Join(folder, names[0]);
        return (app, scope) switch
        {
            ("claude", AppScope.Project) => In(".mcp.json"),
            ("claude", _) => host.Join(host.EnvPath("CLAUDE_CONFIG_DIR") ?? host.Home, ".claude.json"),
            // OpenCode's own `opencode mcp add` looks in this order and writes opencode.json when there is none.
            ("opencode", AppScope.Project) => First(project!, "opencode.json", "opencode.jsonc", ".opencode/opencode.json", ".opencode/opencode.jsonc"),
            ("opencode", _) => First(OpencodeConfigDir(host), "opencode.json", "opencode.jsonc"),
            ("codex", AppScope.Project) => In(".codex", "config.toml"),
            ("codex", _) => host.Join(host.EnvPath("CODEX_HOME") ?? host.Join(host.Home, ".codex"), "config.toml"),
            ("vscode", AppScope.Project) => In(".vscode", "mcp.json"),
            ("vscode", _) => host.Join(VsCodeUser(host), "mcp.json"),
            // Copilot CLI reads .mcp.json, or .github/mcp.json when that is the only one (a new .mcp.json would hide it).
            ("copilot", AppScope.Project) => !exists(In(".mcp.json")) && exists(In(".github", "mcp.json")) ? In(".github", "mcp.json") : In(".mcp.json"),
            ("copilot", _) => host.Join(CopilotHome(host), "mcp-config.json"),
            ("cursor", AppScope.Project) => In(".cursor", "mcp.json"),
            ("cursor", _) => host.Join(host.Home, ".cursor", "mcp.json"),
            ("grok", AppScope.Project) => In(".grok", "config.toml"),
            ("grok", _) => host.Join(GrokHome(host), "config.toml"),
            ("lmstudio", AppScope.Global) => LmStudioFile(host, exists),
            _ => throw new ArgumentException($"{app} is not set up through a config file{(scope == AppScope.Project ? " for one project" : "")}.", nameof(app)),
        };
    }

    /// <summary>
    /// LM Studio's current desktop app, Bionic, keeps its servers in its own list (~/.lmstudio/apps/bionic/.internal/ng-mcp.json, what its
    /// Settings → Integrations → MCP edits, picked up while it runs); the older LM Studio app reads ~/.lmstudio/mcp.json. Bionic's file
    /// unless only the older app's is there.
    /// </summary>
    private static string LmStudioFile(AppHost host, Func<string, bool> exists)
    {
        var root = host.Join(host.Home, ".lmstudio");
        var older = host.Join(root, "mcp.json");
        return exists(host.Join(root, "apps", "bionic")) || !exists(older) ? host.Join(root, "apps", "bionic", ".internal", "ng-mcp.json") : older;
    }

    /// <summary>The folder the how-to skill goes in (…/xiv-mcp), native to the host, or null for apps without skills.</summary>
    public static string? SkillFolder(string app, AppScope scope, AppHost host, string? project)
    {
        if (scope == AppScope.Project && project is null) throw new ArgumentNullException(nameof(project));
        string? root = (app, scope) switch
        {
            ("claude", AppScope.Project) => host.Join(project!, ".claude", "skills"),
            ("claude", _) => host.Join(host.EnvPath("CLAUDE_CONFIG_DIR") ?? host.Join(host.Home, ".claude"), "skills"),
            ("grok", AppScope.Project) => host.Join(project!, ".grok", "skills"),
            ("grok", _) => host.Join(GrokHome(host), "skills"),
            // VS Code's Copilot documents .github/skills for a workspace (it reads .agents/skills only in its older Local mode).
            ("vscode", AppScope.Project) => host.Join(project!, ".github", "skills"),
            ("codex" or "copilot" or "cursor" or "opencode", AppScope.Project) => host.Join(project!, ".agents", "skills"),
            ("codex", _) => host.Join(host.Home, ".agents", "skills"),
            ("opencode", _) => host.Join(OpencodeConfigDir(host), "skills"),
            ("copilot" or "vscode", _) => host.Join(CopilotHome(host), "skills"),
            ("cursor", _) => host.Join(host.Home, ".cursor", "skills"),
            _ => null,
        };
        return root is null ? null : host.Join(root, Guide.SkillFiles.Name);
    }

    /// <summary>
    /// The major version in what `opencode --version` printed ("opencode v2.4.4" is 2, "1.14.33" is 1), or null. OpenCode 1 reads the
    /// same files but stops starting over OpenCode 2's mcp.servers, so XIV MCP leaves them alone when the command is OpenCode 1.
    /// </summary>
    public static int? OpencodeMajorVersion(string output) =>
        Regex.Match(output, @"(\d+)\.\d+\.\d+") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var major) ? major : null;

    private static string OpencodeConfigDir(AppHost host) => host.EnvPath("OPENCODE_CONFIG_DIR") ?? host.Join(host.XdgConfig, "opencode");

    private static string CopilotHome(AppHost host) => host.EnvPath("COPILOT_HOME") ?? host.Join(host.Home, ".copilot");

    private static string GrokHome(AppHost host) => host.EnvPath("GROK_HOME") ?? host.Join(host.Home, ".grok");

    private static string VsCodeUser(AppHost host) => host.Os switch
    {
        HostOs.Windows => host.Join(host.EnvPath("APPDATA") ?? host.Join(host.Home, "AppData", "Roaming"), "Code", "User"),
        HostOs.MacOs => host.Join(host.Home, "Library", "Application Support", "Code", "User"),
        _ => host.Join(host.XdgConfig, "Code", "User"),
    };

    // ---------------------------------------------------------------- what

    private enum Format { Claude, Opencode, VsCode, Cursor, Copilot, Codex, Grok, Bionic }

    /// <summary>
    /// The shape of the app's file. LM Studio has two (<see cref="LmStudioFile"/>): Bionic's server list, or the older app's mcp.json
    /// in Cursor's shape; <paramref name="file"/> tells them apart (the older one when not given).
    /// </summary>
    private static Format FormatOf(string app, string? file) => app switch
    {
        "claude" => Format.Claude,
        "opencode" => Format.Opencode,
        "vscode" => Format.VsCode,
        "cursor" => Format.Cursor,
        "copilot" => Format.Copilot,
        "codex" => Format.Codex,
        "grok" => Format.Grok,
        "lmstudio" => file is not null && file.EndsWith("ng-mcp.json", StringComparison.OrdinalIgnoreCase) ? Format.Bionic : Format.Cursor,
        _ => throw new ArgumentException($"{app} is not set up through a config file.", nameof(app)),
    };

    private static bool IsToml(Format f) => f is Format.Codex or Format.Grok;

    private static string[] JsonPath(Format f) => f switch
    {
        Format.Opencode => ["mcp", "servers", ServerName],
        Format.VsCode => ["servers", ServerName],
        _ => ["mcpServers", ServerName],
    };

    /// <summary>The entry as the app's JSON config holds it.</summary>
    private static JsonObject JsonEntry(Format f, AppScope scope, ServerEntry entry)
    {
        var o = new JsonObject();
        switch (entry, f)
        {
            case (HttpEntry h, Format.Opencode):
                o["type"] = "remote";
                o["url"] = h.Url;
                AddHeader(o, h);
                break;
            case (CommandEntry c, Format.Opencode):
                o["type"] = "local";
                o["command"] = new JsonArray([JsonValue.Create(c.Command), .. c.Args.Select(a => (JsonNode)JsonValue.Create(a))]);
                break;
            case (HttpEntry h, _):
                if (f != Format.Cursor) o["type"] = "http";
                o["url"] = h.Url;
                AddHeader(o, h);
                break;
            case (CommandEntry c, _):
                if (f != Format.Cursor) o["type"] = "stdio";
                o["command"] = c.Command;
                o["args"] = new JsonArray([.. c.Args.Select(a => (JsonNode)JsonValue.Create(a))]);
                break;
        }
        if (f is Format.Claude or Format.Copilot) o["timeout"] = ClaudeCodeTimeoutMs;
        // Copilot's own file lists the tools to enable; a project's .mcp.json (shared with Claude Code) does without.
        if (f == Format.Copilot && scope == AppScope.Global) o["tools"] = new JsonArray("*");
        return o;
    }

    private static void AddHeader(JsonObject o, HttpEntry h)
    {
        if (h.Token is not null) o["headers"] = new JsonObject { ["Authorization"] = $"Bearer {h.Token}" };
    }

    /// <summary>The entry as TOML lines (Codex and Grok Build: [mcp_servers.ffxiv]; Codex calls the headers table http_headers).</summary>
    private static List<string> TomlEntry(Format f, ServerEntry entry)
    {
        var lines = new List<string> { $"[mcp_servers.{ServerName}]" };
        switch (entry)
        {
            case HttpEntry h:
                lines.Add($"url = {Quote(h.Url)}");
                if (h.Token is not null) lines.Add($"{(f == Format.Codex ? "http_headers" : "headers")} = {{ \"Authorization\" = {Quote("Bearer " + h.Token)} }}");
                break;
            case CommandEntry c:
                lines.Add($"command = {Quote(c.Command)}");
                lines.Add($"args = [{string.Join(", ", c.Args.Select(Quote))}]");
                break;
        }
        // Codex gives a tool call 60 seconds unless told otherwise (Grok Build: 6,000).
        if (f == Format.Codex) lines.Add($"tool_timeout_sec = {ClaudeCodeTimeoutMs / 1000}");
        return lines;
    }

    /// <summary>The entry on its own, as it goes into the app's file <paramref name="file"/>: for "Do it yourself".</summary>
    public static string EntryText(string app, AppScope scope, ServerEntry entry, string? file = null)
    {
        var f = FormatOf(app, file);
        if (IsToml(f)) return string.Join("\n", TomlEntry(f, entry)) + "\n";
        if (f == Format.Bionic) return MergeBionic("", entry);
        return JsoncEdit.Set("", JsonPath(f), JsonEntry(f, scope, entry));
    }

    // ---------------------------------------------------------------- editing

    /// <summary>
    /// The config (the app's file <paramref name="file"/>) with XIV MCP's entry added or replaced; everything else stays as written
    /// (Copilot: as strict JSON).
    /// </summary>
    public static string Merge(string app, AppScope scope, string existing, ServerEntry entry, string? file = null)
    {
        var f = FormatOf(app, file);
        var (bom, text) = SplitBom(existing);
        string result;
        if (IsToml(f)) result = MergeToml(text, TomlEntry(f, entry));
        else if (f == Format.Bionic) result = MergeBionic(text, entry);
        else
        {
            var path = JsonPath(f);
            if (f == Format.Opencode)
            {
                // OpenCode 2 reads mcp.servers.<name> and OpenCode 1's mcp.<name>. In a file whose "servers" is itself an OpenCode 1
                // server of that name, ours goes beside it instead of inside it.
                if (JsoncEdit.Get(text, ["mcp", "servers"]) is JsonObject s && (s.ContainsKey("type") || s.ContainsKey("url") || s.ContainsKey("command")))
                    path = ["mcp", ServerName];
                else text = RemoveAll(text, ["mcp", ServerName]);
            }
            result = JsoncEdit.Set(text, path, JsonEntry(f, scope, entry));
            if (f == Format.Copilot) result = Strict(result);
        }
        return result == text ? existing : bom + result;
    }

    /// <summary>
    /// The config without XIV MCP's entry; the object that held it goes too once nothing else is in it, so taking out what
    /// <see cref="Merge"/> put in gives back the file as it was. Without an entry, the text is returned unchanged.
    /// </summary>
    public static string Remove(string app, AppScope scope, string existing, string? file = null)
    {
        var f = FormatOf(app, file);
        var (bom, text) = SplitBom(existing);
        string result;
        if (IsToml(f)) result = RemoveToml(text);
        else if (f == Format.Bionic) result = RemoveBionic(text);
        else
        {
            var path = JsonPath(f);
            result = RemoveAll(text, path);
            if (f == Format.Opencode) result = RemoveAll(result, ["mcp", ServerName]);
            for (var depth = path.Length - 1; depth > 0; depth--)
                if (JsoncEdit.IsEmptyObject(result, path[..depth])) result = JsoncEdit.Remove(result, path[..depth]);
            if (f == Format.Copilot && result != text) result = Strict(result);
        }
        return result == text ? existing : bom + result;
    }

    /// <summary>Nothing left in the file but empty braces, blank lines or comments: a file XIV MCP made can then be deleted.</summary>
    public static bool IsEmptyConfig(string app, string text, string? file = null)
    {
        var (_, t) = SplitBom(text);
        var f = FormatOf(app, file);
        if (IsToml(f)) return t.Replace("\r\n", "\n").Split('\n').All(l => l.Trim().Length == 0 || l.TrimStart().StartsWith('#'));
        if (f == Format.Bionic && !JsoncEdit.IsBlank(t))
            return BionicRoot(t) is var root && root.All(m => m.Key == "servers" && m.Value is JsonArray { Count: 0 });
        return JsoncEdit.IsBlank(t) || JsoncEdit.IsEmptyObject(t, []);
    }

    /// <summary>The entry named like XIV MCP's, read back from the app's config (its file <paramref name="file"/>): null when there is none.</summary>
    public static ServerEntry? Read(string app, string text, out bool unreadable, string? file = null)
    {
        var f = FormatOf(app, file);
        var (_, t) = SplitBom(text);
        unreadable = false;
        try
        {
            if (IsToml(f)) return ReadToml(t, out unreadable);
            if (f == Format.Bionic) return ReadBionic(t, out unreadable);
            var node = JsoncEdit.Get(t, JsonPath(f));
            if (node is null && f == Format.Opencode) node = JsoncEdit.Get(t, ["mcp", ServerName]);
            if (node is null) return null;
            var entry = FromJson(node);
            unreadable = entry is null;
            return entry;
        }
        catch (FormatException) { unreadable = true; return null; }
    }

    /// <summary>The app's entry (in its file <paramref name="file"/>) compared with <paramref name="expected"/>, the one XIV MCP would write now.</summary>
    public static EntryState StateOf(string app, string text, ServerEntry expected, string? file = null)
    {
        var found = Read(app, text, out var unreadable, file);
        if (found is null) return unreadable ? EntryState.ByHand : EntryState.None;
        if (Same(found, expected)) return EntryState.Current;
        return IsOurs(found) ? EntryState.Outdated : EntryState.ByHand;
    }

    private static bool Same(ServerEntry a, ServerEntry b) => (a, b) switch
    {
        (HttpEntry x, HttpEntry y) => SameUrl(x.Url, y.Url) && x.Token == y.Token,
        (CommandEntry x, CommandEntry y) => x.Command == y.Command && x.Args.SequenceEqual(y.Args),
        _ => false,
    };

    private static bool SameUrl(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static readonly Regex OurUrl = new(@"^https?://(localhost|127\.0\.0\.1|\[::1\])(:\d+)?/mcp/?$", RegexOptions.IgnoreCase);

    /// <summary>An entry XIV MCP wrote, from an earlier setup: an address on this PC ending in /mcp, or XIV MCP's own bridge.</summary>
    public static bool IsOurs(ServerEntry entry) => entry switch
    {
        HttpEntry h => OurUrl.IsMatch(h.Url),
        CommandEntry c => c.Args.Any(a => a.EndsWith("bridge.js", StringComparison.OrdinalIgnoreCase) && a.Contains("XivMcp", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    private static ServerEntry? FromJson(JsonNode node)
    {
        if (node is not JsonObject o) return null;
        if (o["url"]?.GetValueKind() == JsonValueKind.String)
        {
            var auth = o["headers"]?["Authorization"]?.GetValueKind() == JsonValueKind.String ? o["headers"]!["Authorization"]!.GetValue<string>() : null;
            return new HttpEntry(o["url"]!.GetValue<string>(), auth is not null && auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null);
        }
        // OpenCode: "command": ["program", "arg", ...]; the others: "command": "program", "args": [...].
        if (o["command"] is JsonArray parts && parts.Count > 0 && parts.All(p => p?.GetValueKind() == JsonValueKind.String))
            return new CommandEntry(parts[0]!.GetValue<string>(), [.. parts.Skip(1).Select(p => p!.GetValue<string>())]);
        if (o["command"]?.GetValueKind() == JsonValueKind.String)
        {
            var args = o["args"] is JsonArray a ? a.Where(x => x?.GetValueKind() == JsonValueKind.String).Select(x => x!.GetValue<string>()).ToList() : [];
            return new CommandEntry(o["command"]!.GetValue<string>(), args);
        }
        return null;
    }

    private static string RemoveAll(string text, string[] path)
    {
        // A name written twice: JSON readers take the last copy, so the earlier one would come back once the last is gone.
        for (var i = 0; i < 10; i++)
        {
            var next = JsoncEdit.Remove(text, path);
            if (next == text) break;
            text = next;
        }
        return text;
    }

    /// <summary>Copilot CLI refuses comments and trailing commas: its file is written back as plain JSON, with the file's line endings.</summary>
    private static string Strict(string text)
    {
        if (JsoncEdit.IsBlank(text)) return text;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = newline, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!
                   .ToJsonString(options) + newline;
    }

    private static (string Bom, string Text) SplitBom(string text) => text.StartsWith('\uFEFF') ? ("\uFEFF", text[1..]) : ("", text);

    // ---------------------------------------------------------------- LM Studio's Bionic app

    // Bionic's server list (ng-mcp.json): { "servers": [ { "id" (a uuid), "name", "description", "enabled", "connection": { "type":
    // "streamableHttp", "url", "headers", "auth" } } ] }. A list, so it is read and written whole (Bionic writes the file itself, without
    // comments). XIV MCP's entry is found by its name; what else Bionic keeps on it (its id, enabled) stays.

    private static JsonObject BionicRoot(string text)
    {
        if (JsoncEdit.IsBlank(text)) return new JsonObject();
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                   ?? throw new FormatException("The config is not a JSON object.");
        }
        catch (JsonException ex) { throw new FormatException($"The config is not valid JSON: {ex.Message}", ex); }
    }

    private static bool IsOurBionicServer(JsonNode? node) =>
        node is JsonObject o && o["name"] is JsonValue name && name.GetValueKind() == JsonValueKind.String && name.GetValue<string>() == ServerName;

    private static string MergeBionic(string text, ServerEntry entry)
    {
        if (entry is not HttpEntry h) throw new ArgumentException("LM Studio reaches XIV MCP by its address.", nameof(entry));
        var root = BionicRoot(text);
        if (root["servers"] is not JsonArray servers) root["servers"] = servers = new JsonArray();
        var mine = servers.LastOrDefault(IsOurBionicServer) as JsonObject;
        var updated = mine?.DeepClone().AsObject() ?? new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(), ["name"] = ServerName, ["description"] = "Final Fantasy XIV, live through XIV MCP", ["enabled"] = true,
        };
        updated["connection"] = new JsonObject
        {
            ["type"] = "streamableHttp",
            ["url"] = h.Url,
            ["headers"] = new JsonObject(),
            ["auth"] = h.Token is null ? new JsonObject { ["type"] = "none" } : new JsonObject { ["type"] = "bearerToken", ["token"] = h.Token },
        };
        if (mine is not null && JsonNode.DeepEquals(mine, updated)) return text;
        if (mine is null) servers.Add(updated);
        else servers[servers.IndexOf(mine)] = updated;
        return WriteBionic(root, text);
    }

    private static string RemoveBionic(string text)
    {
        if (JsoncEdit.IsBlank(text) || BionicRoot(text) is not { } root || root["servers"] is not JsonArray servers) return text;
        var mine = servers.Where(IsOurBionicServer).ToList();
        if (mine.Count == 0) return text;
        foreach (var server in mine) servers.Remove(server);
        return WriteBionic(root, text);
    }

    private static ServerEntry? ReadBionic(string text, out bool unreadable)
    {
        unreadable = false;
        if (JsoncEdit.IsBlank(text) || BionicRoot(text)["servers"] is not JsonArray servers || servers.LastOrDefault(IsOurBionicServer) is not JsonObject mine) return null;
        if (mine["connection"] is JsonObject c && c["url"] is JsonValue url && url.GetValueKind() == JsonValueKind.String)
        {
            var token = c["auth"] is JsonObject auth && auth["type"]?.ToString() == "bearerToken" && auth["token"] is JsonValue t && t.GetValueKind() == JsonValueKind.String
                ? t.GetValue<string>()
                : null;
            return new HttpEntry(url.GetValue<string>(), token);
        }
        unreadable = true;
        return null;
    }

    private static string WriteBionic(JsonObject root, string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = newline, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + newline;
    }

    // ---------------------------------------------------------------- TOML (Codex, Grok Build)

    /// <summary>The section header of the entry, and of its sub-tables (e.g. [mcp_servers.ffxiv.env]).</summary>
    private static readonly Regex OwnHeader = new($@"^\s*\[\s*mcp_servers\.(""{ServerName}""|{ServerName})\s*(\.[^\]]*)?\]\s*(#.*)?$");
    private static readonly Regex AnyHeader = new(@"^\s*\[");

    private static string MergeToml(string existing, List<string> entryLines)
    {
        var newline = existing.Contains("\r\n") ? "\r\n" : "\n";
        var entry = string.Concat(entryLines.Select(l => l + newline));
        var lines = SplitLines(existing);
        var start = lines.FindIndex(l => OwnHeader.IsMatch(l));
        if (start < 0)
        {
            var text = existing.Length == 0 || existing.EndsWith('\n') ? existing : existing + newline;
            if (text.Length > 0 && !text.EndsWith(newline + newline)) text += newline;
            return text + entry;
        }
        // Replace from the entry's header up to the next table that is not one of its own sub-tables.
        var end = start + 1;
        while (end < lines.Count && !(AnyHeader.IsMatch(lines[end]) && !OwnHeader.IsMatch(lines[end]))) end++;
        var before = string.Concat(lines.Take(start).Select(l => l + newline));
        var after = string.Concat(lines.Skip(end).Select(l => l + newline));
        if (after.Length > 0) entry += newline;
        var merged = before + entry + after;
        return existing.EndsWith('\n') || merged.Length == 0 ? merged : merged.TrimEnd('\r', '\n');
    }

    private static string RemoveToml(string existing)
    {
        var lines = SplitLines(existing);
        var start = lines.FindIndex(l => OwnHeader.IsMatch(l));
        if (start < 0) return existing;
        var newline = existing.Contains("\r\n") ? "\r\n" : "\n";
        var end = start + 1;
        while (end < lines.Count && !(AnyHeader.IsMatch(lines[end]) && !OwnHeader.IsMatch(lines[end]))) end++;
        // At the end of the file, the blank lines before the entry belonged to it too.
        if (end == lines.Count) while (start > 0 && lines[start - 1].Trim().Length == 0) start--;
        var kept = lines.Take(start).Concat(lines.Skip(end)).ToList();
        return string.Concat(kept.Select(l => l + newline));
    }

    /// <summary>The entry's url, header token, command and args, from the simple shapes apps and XIV MCP write.</summary>
    private static ServerEntry? ReadToml(string text, out bool unreadable)
    {
        unreadable = false;
        var lines = SplitLines(text);
        var start = lines.FindIndex(l => OwnHeader.IsMatch(l));
        if (start < 0) return null;
        string? url = null, auth = null, command = null;
        List<string>? args = null;
        for (var i = start + 1; i < lines.Count && !AnyHeader.IsMatch(lines[i]); i++)
        {
            var m = Regex.Match(lines[i], @"^\s*([A-Za-z_]+)\s*=\s*(.+?)\s*$");
            if (!m.Success) continue;
            var value = m.Groups[2].Value;
            switch (m.Groups[1].Value)
            {
                case "url": url = TomlString(value); break;
                case "command": command = TomlString(value); break;
                case "args": args = Regex.Matches(value, "\"((?:[^\"\\\\]|\\\\.)*)\"").Select(x => Unescape(x.Groups[1].Value)).ToList(); break;
                case "headers" or "http_headers":
                    var h = Regex.Match(value, "\"?Authorization\"?\\s*=\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                    if (h.Success) auth = Unescape(h.Groups[1].Value);
                    break;
            }
        }
        if (url is not null) return new HttpEntry(url, auth is not null && auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null);
        if (command is not null) return new CommandEntry(command, args ?? []);
        unreadable = true;
        return null;
    }

    private static string? TomlString(string value)
    {
        var m = Regex.Match(value, "^\"((?:[^\"\\\\]|\\\\.)*)\"");
        if (m.Success) return Unescape(m.Groups[1].Value);
        var literal = Regex.Match(value, "^'([^']*)'");
        return literal.Success ? literal.Groups[1].Value : null;
    }

    private static string Unescape(string s) => Regex.Replace(s, @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "t" => "\t", var c => c });

    private static List<string> SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}

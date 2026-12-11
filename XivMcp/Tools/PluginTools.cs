using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>Managing other Dalamud plugins: list, enable/disable/reload, read and edit their configuration files.</summary>
internal static class PluginTools
{
    private const int MaxBackupsPerFile = 10;
    private static readonly string[] TextExtensions = [".json", ".yaml", ".yml", ".txt", ".ini", ".toml", ".xml", ".cfg", ".conf", ".csv"];

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Serializes enable/disable/reload/config writes so two requests can't interleave unload/load of the same plugin.</summary>
    private static readonly System.Threading.SemaphoreSlim Gate = new(1, 1);

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        void RequireEnabled()
        {
            if (!config.AllowPluginManagement)
                throw new ToolException("Plugin management is disabled. Enable \"Plugin management\" in the XIV MCP settings window (/xivmcp) in game.");
        }

        yield return new McpTool
        {
            Name = "list_plugins",
            Description = "Lists installed Dalamud plugins: name, internal name, version and load state (Loaded, Unloaded, LoadError...).\n" +
                          "Flags: dev, testing, outdated, banned, in the default collection. The other plugin tools take the internal name.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Case-insensitive filter on name or internal name." },
                    "loaded_only": { "type": "boolean", "description": "Only list loaded plugins (default false)." }
                  }
                }
                """,
            Handler = (args, _) => Task.Run<object?>(() =>
            {
                var query = args.String("query");
                var loadedOnly = args.Bool("loaded_only", false);
                var plugins = DalamudInternals.InstalledPlugins()
                    .Where(p => query is null || Game.Matches(DalamudInternals.Name(p), query) || Game.Matches(DalamudInternals.InternalName(p), query))
                    .Where(p => !loadedOnly || DalamudInternals.IsLoaded(p))
                    .Select(DalamudInternals.Describe)
                    .OrderBy(d => (string)d["name"]!, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return new { managementEnabled = config.AllowPluginManagement, count = plugins.Count, plugins };
            }),
        };

        yield return new McpTool
        {
            Name = "set_plugin_enabled",
            Description = "Enables (loads) or disables (unloads) a Dalamud plugin, like its toggle in the plugin installer.\n" +
                          "Kept across restarts. Asks in game unless the player allows toggling plugins without asking. " +
                          "Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "plugin": { "type": "string", "description": "Internal name (preferred) or display name of the plugin." },
                    "enabled": { "type": "boolean", "description": "true = enable/load, false = disable/unload." }
                  },
                  "required": ["plugin", "enabled"]
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var enabled = args.Bool("enabled", true);
                var plugin = DalamudInternals.Find(XivMcp.Api.PluginNames.Clean(args.String("plugin") ?? throw new ToolException("'plugin' is required.")));
                DalamudInternals.EnsureNotSelf(plugin);
                // Turning plugins on or off can switch off protections of their own: the player decides each time, unless they allowed it for good.
                if (args.MustAsk || !config.TogglePluginsWithoutAsking)
                    (await Consent.Ask(new Permissions.ApprovalPrompt
                    {
                        Title = Permissions.PromptParagraph.Of($"{(enabled ? "Enable" : "Disable")} the plugin ", Shown(plugin), "?"),
                        Source = args.Caller?.Name,
                    }, ct).ConfigureAwait(false)).OrThrow();

                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var before = DalamudInternals.State(plugin);
                    bool persisted;
                    if (enabled)
                    {
                        persisted = await DalamudInternals.PersistWantState(plugin, true).ConfigureAwait(false);
                        await DalamudInternals.Load(plugin).ConfigureAwait(false);
                    }
                    else
                    {
                        await DalamudInternals.Unload(plugin).ConfigureAwait(false);
                        persisted = await DalamudInternals.PersistWantState(plugin, false).ConfigureAwait(false);
                    }
                    Svc.Log.Information($"[MCP] {(enabled ? "Enabled" : "Disabled")} plugin {DalamudInternals.InternalName(plugin)}");
                    return new
                    {
                        plugin = DalamudInternals.InternalName(plugin),
                        stateBefore = before,
                        stateAfter = DalamudInternals.State(plugin),
                        persisted,
                        note = persisted ? null : "The plugin is only managed by a non-default collection; the change applies now but the collection decides its state on the next start.",
                    };
                }
                finally { Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "reload_plugin",
            Description = "Reloads a Dalamud plugin (unload, then load), e.g. to pick up a changed config file or recover from a bad state.\n" +
                          "Loads it if it isn't loaded. Always asks the player in game first. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": { "plugin": { "type": "string", "description": "Internal name (preferred) or display name of the plugin." } },
                  "required": ["plugin"]
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var plugin = DalamudInternals.Find(XivMcp.Api.PluginNames.Clean(args.String("plugin") ?? throw new ToolException("'plugin' is required.")));
                DalamudInternals.EnsureNotSelf(plugin);
                (await Consent.Ask(new Permissions.ApprovalPrompt
                {
                    Title = Permissions.PromptParagraph.Of("Reload the plugin ", Shown(plugin), "?"),
                    Source = args.Caller?.Name,
                }, ct).ConfigureAwait(false)).OrThrow();

                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var before = DalamudInternals.State(plugin);
                    await DalamudInternals.Unload(plugin).ConfigureAwait(false);
                    await DalamudInternals.Load(plugin).ConfigureAwait(false);
                    Svc.Log.Information($"[MCP] Reloaded plugin {DalamudInternals.InternalName(plugin)}");
                    return new { plugin = DalamudInternals.InternalName(plugin), stateBefore = before, stateAfter = DalamudInternals.State(plugin) };
                }
                finally { Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "update_plugins",
            Description = "Updates installed Dalamud plugins like the plugin installer's Update button, or lists available updates.\n" +
                          "Fetches the plugin repositories again, then updates each plugin with a newer version (all, or those named); " +
                          "check_only=true only lists them. XIV MCP updates itself last, a few seconds after answering: the connection drops " +
                          "while it reloads (reconnect), and background jobs come back paused. Refused while a job step acts in game. Asks in " +
                          "game first unless the player allows toggling and updating plugins without asking. A plugin Dalamud didn't update makes the " +
                          "outcome partial. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "plugins": { "type": "array", "items": { "type": "string" }, "description": "Only these plugins (internal or display names); default all." },
                    "check_only": { "type": "boolean", "description": "Only list the available updates (default false)." }
                  }
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var checkOnly = args.Bool("check_only", false);
                if (!checkOnly && JobManager.Instance?.ActingStepRunning == true)
                    throw new ToolException("A background job step is acting in game right now; updating its plugins mid-step would break it. Pause the job first.");
                await DalamudInternals.RefreshRepositories().ConfigureAwait(false);
                var wanted = args.StringList("plugins").Select(XivMcp.Api.PluginNames.Clean).ToList();
                var updates = DalamudInternals.AvailableUpdates()
                    .Where(u => wanted.Count == 0 || wanted.Any(w =>
                    {
                        var p = DalamudInternals.UpdatedPlugin(u);
                        return DalamudInternals.InternalName(p).Equals(w, StringComparison.OrdinalIgnoreCase) || DalamudInternals.Name(p).Equals(w, StringComparison.OrdinalIgnoreCase);
                    }))
                    .ToList();
                var available = updates.Select(u =>
                {
                    var p = DalamudInternals.UpdatedPlugin(u);
                    return new { plugin = DalamudInternals.InternalName(p), name = DalamudInternals.Name(p), installed = DalamudInternals.Prop(p, "EffectiveVersion")?.ToString(), update = DalamudInternals.UpdateVersion(u) };
                }).ToList();
                if (checkOnly || updates.Count == 0)
                    return new { available, updated = Array.Empty<object>(), note = updates.Count == 0 ? "Everything is up to date." : null };

                if (args.MustAsk || !config.TogglePluginsWithoutAsking)
                    (await Consent.Ask(new Permissions.ApprovalPrompt
                    {
                        Title = updates.Count == 1 ? Permissions.PromptParagraph.Of("Update ", Permissions.PromptCell.OfPlugin(available[0].name, available[0].plugin), "?")
                                                   : $"Update {updates.Count} plugins?",
                        // One plugin is named in the title, so its versions are facts; several are a table.
                        Facts = updates.Count == 1 ? [new("Installed", available[0].installed ?? "?"), new("New", available[0].update?.ToString() ?? "?")] : [],
                        Sections = updates.Count == 1 ? [] :
                        [
                            new Permissions.PromptTable([new("Plugin"), new("Installed"), new("New")],
                                available.Select(a => (IReadOnlyList<Permissions.PromptCell>)[Permissions.PromptCell.OfPlugin(a.name, a.plugin), a.installed ?? "?", a.update?.ToString() ?? "?"]).ToList()),
                        ],
                        IfApproved = updates.Count(u => DalamudInternals.InternalName(DalamudInternals.UpdatedPlugin(u)).Equals(Svc.PluginInterface.InternalName, StringComparison.OrdinalIgnoreCase)) switch
                        {
                            0 => null,
                            _ when updates.Count == 1 => "XIV MCP updates itself in a few seconds; running jobs come back paused.",
                            _ => "The others update now, XIV MCP itself a few seconds later; running jobs come back paused.",
                        },
                        Source = args.Caller?.Name,
                    }, ct).ConfigureAwait(false)).OrThrow();

                bool IsSelf(object u) => DalamudInternals.InternalName(DalamudInternals.UpdatedPlugin(u)).Equals(Svc.PluginInterface.InternalName, StringComparison.OrdinalIgnoreCase);
                var self = updates.Where(IsSelf).ToList();
                var others = updates.Where(u => !IsSelf(u)).ToList();

                List<(string Plugin, string Status, string? Version)> results;
                await Gate.WaitAsync().ConfigureAwait(false);
                try { results = await DalamudInternals.Update(others).ConfigureAwait(false); }
                finally { Gate.Release(); }
                Svc.Log.Information($"[MCP] Updated plugins: {string.Join(", ", results.Select(r => $"{r.Plugin} {r.Status}"))}");

                // Updating XIV MCP unloads the plugin that is answering: do it once this answer is out.
                if (self.Count > 0)
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                        try { await DalamudInternals.Update(self).ConfigureAwait(false); }
                        catch (Exception ex) { Svc.Log.Warning(ex, "[MCP] Updating XIV MCP itself failed"); }
                    });

                // Dalamud's status per plugin: anything but Success left that plugin as it was.
                var failed = results.Where(r => !r.Status.StartsWith("Success", StringComparison.OrdinalIgnoreCase))
                    .Select(r => new LeftOut(r.Plugin, $"Dalamud's update status: {r.Status}", LeftOutCodes.Failed)).ToList();
                return ToolOutcome.Of(new
                {
                    available,
                    updated = results.Select(r => new { plugin = r.Plugin, status = r.Status, version = r.Version }).ToList(),
                    selfUpdate = self.Count > 0
                        ? $"XIV MCP updates itself to {DalamudInternals.UpdateVersion(self[0])} in a few seconds: the connection drops while it reloads; reconnect afterwards. Running jobs come back paused."
                        : null,
                }, failed, () => $"Not updated: {ToolOutcome.List(failed)}.");
            },
        };

        yield return new McpTool
        {
            Name = "list_plugin_collections",
            Description = "Lists the Dalamud plugin collections from the plugin installer: name, whether each is on, the plugins it turns on.\n" +
                          "The default collection is always on. Requires 'Plugin management' in /xivmcp.",
            Handler = (_, _) => Task.Run<object?>(() =>
            {
                RequireEnabled();
                var collections = DalamudInternals.Collections().Select(c => new
                {
                    name = c.Info.Name,
                    enabled = c.Info.Enabled,
                    isDefault = c.Info.IsDefault ? true : (bool?)null,
                    plugins = c.Info.Plugins,
                }).ToList();
                return new { count = collections.Count, collections };
            }),
        };

        yield return new McpTool
        {
            Name = "set_plugin_collection_enabled",
            Description = "Turns a Dalamud plugin collection on or off, like its switch in the plugin installer.\n" +
                          "Dalamud then loads the plugins it wants and unloads those no enabled collection wants. Asks the player in game " +
                          "unless they allow toggling plugins without asking. The default collection is always on. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "collection": { "type": "string", "description": "The collection's name (from list_plugin_collections)." },
                    "enabled": { "type": "boolean", "description": "true = turn on, false = turn off." }
                  },
                  "required": ["collection", "enabled"]
                }
                """,
            ReadOnly = false,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var enabled = args.Bool("enabled", true);
                var name = args.String("collection") ?? throw new ToolException("'collection' is required.");
                var all = DalamudInternals.Collections();
                XivMcp.Integrations.PluginCollection target;
                try { target = XivMcp.Integrations.PluginCollection.Find(all.Select(c => c.Info).ToList(), name); }
                catch (ArgumentException ex) { throw new ToolException(ex.Message); }
                if (target.Enabled == enabled) return new { collection = target.Name, enabled, changed = false };
                // Exactly what would load and unload, worked out as Dalamud will apply it.
                var (states, installed) = DalamudInternals.CollectionWants();
                var change = XivMcp.Integrations.CollectionChange.Of(states, installed, target.Name, enabled);
                if (XivMcp.Integrations.PluginCollection.Refusal(target, enabled, change, Svc.PluginInterface.InternalName) is { } refusal)
                    throw new ToolException(refusal);

                // A collection turns many plugins on or off at once, automation among them: the player decides each time, unless allowed for good.
                if (args.MustAsk || !config.TogglePluginsWithoutAsking)
                {
                    static List<Permissions.PromptCell> Cells(IEnumerable<XivMcp.Integrations.CollectionPlugin> plugins) =>
                        plugins.Select(p => Permissions.PromptCell.OfPlugin(p.Name, p.InternalName)).ToList();
                    var keptBy = change.KeptBy.Count == 1 ? change.KeptBy[0] : string.Join(", ", change.KeptBy.SkipLast(1)) + " and " + change.KeptBy.LastOrDefault();
                    var sections = new List<Permissions.PromptSection>();
                    if (change.Loads.Count > 0) sections.Add(new Permissions.PromptList(Cells(change.Loads), "Loads"));
                    if (change.Unloads.Count > 0) sections.Add(new Permissions.PromptList(Cells(change.Unloads), "Unloads"));
                    if (change.WontLoad.Count > 0) sections.Add(new Permissions.PromptList(Cells(change.WontLoad), "Dalamud won't load these by itself"));
                    (await Consent.Ask(new Permissions.ApprovalPrompt
                    {
                        Title = $"Turn {(enabled ? "on" : "off")} the plugin collection {target.Name}?",
                        Context = !change.ForThisCharacter ? "It's limited to other characters: nothing changes on this one."
                                : change.Kept > 0 ? $"{keptBy} {(change.KeptBy.Count == 1 ? "keeps" : "keep")} {change.Kept} of its plugins loaded."
                                : change.Nothing && change.WontLoad.Count == 0 ? (enabled ? "Its plugins are loaded already." : "None of its plugins are loaded.")
                                : null,
                        Sections = sections,
                        Source = args.Caller?.Name,
                    }, ct).ConfigureAwait(false)).OrThrow();
                }

                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var profile = all.First(c => c.Info == target).Profile;
                    var before = DalamudInternals.InstalledPlugins().Where(DalamudInternals.IsLoaded).Select(DalamudInternals.InternalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await DalamudInternals.SetCollectionEnabled(profile, enabled).ConfigureAwait(false);
                    var after = DalamudInternals.InstalledPlugins().Where(DalamudInternals.IsLoaded).Select(DalamudInternals.InternalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    Svc.Log.Information($"[MCP] Turned {(enabled ? "on" : "off")} the plugin collection {target.Name}");
                    return new
                    {
                        collection = target.Name,
                        enabled,
                        changed = true,
                        loaded = after.Except(before).OrderBy(n => n).ToList(),
                        unloaded = before.Except(after).OrderBy(n => n).ToList(),
                    };
                }
                finally { Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "list_plugin_config_files",
            Description = "Lists a Dalamud plugin's settings (config) files: its main <InternalName>.json and everything in its config folder.\n" +
                          "With relative path, size and last change. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": { "plugin": { "type": "string", "description": "Internal name of the plugin (it does not need to be installed or loaded)." } },
                  "required": ["plugin"]
                }
                """,
            Handler = (args, _) => Task.Run<object?>(() =>
            {
                RequireEnabled();
                var internalName = ResolveInternalName(args.String("plugin"));
                var root = ConfigRoot();
                var files = new List<object>();
                var main = new FileInfo(Path.Combine(root, internalName + ".json"));
                if (main.Exists) files.Add(FileEntry(main, main.Name, isMain: true));
                var dir = new DirectoryInfo(Path.Combine(root, internalName));
                if (dir.Exists)
                    foreach (var f in dir.EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName).Take(300))
                        files.Add(FileEntry(f, Path.GetRelativePath(root, f.FullName).Replace('\\', '/'), isMain: false));
                return new { plugin = internalName, configRoot = root, files };
            }),
        };

        yield return new McpTool
        {
            Name = "get_plugin_config",
            Description = "Reads a Dalamud plugin's settings from its config file (default: its main <InternalName>.json).\n" +
                          "For JSON, 'path' picks a sub-tree (e.g. \"Profiles[0].Name\" or [\"key.with.dots\"]) and 'depth' limits nesting in " +
                          "large configs. It is the saved file: a loaded plugin may hold unsaved changes in memory. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "plugin": { "type": "string", "description": "Internal name of the plugin." },
                    "file": { "type": "string", "description": "Relative file path from list_plugin_config_files (default: the main <InternalName>.json)." },
                    "path": { "type": "string", "description": "JSON path inside the file, e.g. Settings.Enabled or Items[3]." },
                    "depth": { "type": "integer", "description": "Collapse objects/arrays below this depth (default: unlimited)." },
                    "max_chars": { "type": "integer", "description": "Truncate the output to this many characters (default 30000, max 200000)." }
                  },
                  "required": ["plugin"]
                }
                """,
            Handler = (args, _) => Task.Run<object?>(async () =>
            {
                RequireEnabled();
                var internalName = ResolveInternalName(args.String("plugin"));
                var file = ResolveConfigFile(internalName, args.String("file"));
                var maxChars = args.Int("max_chars", 30000, 200, 200000);
                var text = await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false);

                if (!file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TextExtensions.Contains(file.Extension.ToLowerInvariant()))
                        throw new ToolException($"'{file.Name}' does not look like a text file.");
                    return Truncate(text, maxChars);
                }

                var root = ParseJson(text, file.Name);
                var segments = JsonPath.Parse(args.String("path"));
                var node = JsonPath.Get(root, segments);
                var depth = args.Int("depth", -1, -1, 50);
                if (depth >= 0) node = JsonPath.Summarize(node, depth);
                var json = node?.ToJsonString(WriteOptions) ?? "null";
                return $"// {RelativeName(file)}  path: {JsonPath.Format(segments)}  type: {JsonPath.Kind(node)}\n" + Truncate(json, maxChars);
            }),
        };

        yield return new McpTool
        {
            Name = "set_plugin_config",
            Description = "Changes settings in a Dalamud plugin's JSON config file, each change a { path, value } with any JSON value.\n" +
                          "Always asks the player in game first (not with dry_run), showing the changes. Plugins keep their config in memory (and often save it on " +
                          "shutdown), so a loaded plugin is unloaded, the file written and the plugin loaded again (reload, default true). " +
                          "Existing keys keep their JSON type unless allow_type_change; new keys need create_missing. A backup of the previous " +
                          "file is kept. Requires 'Plugin management' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "plugin": { "type": "string", "description": "Internal name of the plugin." },
                    "file": { "type": "string", "description": "Relative JSON file path (default: the main <InternalName>.json)." },
                    "changes": {
                      "type": "array",
                      "description": "Values to set.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "path": { "type": "string", "description": "JSON path, e.g. Settings.Volume or Items[2].Enabled." },
                          "value": { "description": "New JSON value (string, number, boolean, null, object or array)." }
                        },
                        "required": ["path", "value"]
                      }
                    },
                    "reload": { "type": "boolean", "description": "Unload the plugin before writing and load it again afterwards (default true). Ignored if the plugin is not loaded." },
                    "create_missing": { "type": "boolean", "description": "Allow adding keys / appending array items that do not exist yet (default false)." },
                    "allow_type_change": { "type": "boolean", "description": "Allow replacing a value with a different JSON type (default false)." },
                    "dry_run": { "type": "boolean", "description": "Validate and show the before/after values without writing anything (default false)." }
                  },
                  "required": ["plugin", "changes"]
                }
                """,
            ReadOnly = false,
            Destructive = true,
            AsksInCall = true,
            Handler = async (args, ct) =>
            {
                RequireEnabled();
                var internalName = ResolveInternalName(args.String("plugin"));
                var file = ResolveConfigFile(internalName, args.String("file"));
                if (!file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                    throw new ToolException("Only JSON config files can be edited.");
                if (args.Node("changes") is not JsonArray changes || changes.Count == 0)
                    throw new ToolException("'changes' must be a non-empty array of { path, value }.");

                var createMissing = args.Bool("create_missing", false);
                var allowTypeChange = args.Bool("allow_type_change", false);
                var dryRun = args.Bool("dry_run", false);
                var reload = args.Bool("reload", true);

                var plugin = DalamudInternals.InstalledPlugins().FirstOrDefault(p => DalamudInternals.InternalName(p).Equals(internalName, StringComparison.OrdinalIgnoreCase));
                if (plugin is not null) DalamudInternals.EnsureNotSelf(plugin);
                var wasLoaded = plugin is not null && DalamudInternals.IsLoaded(plugin);

                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // Validate against the current file before touching the plugin, so a bad request never unloads anything.
                    var applied = ApplyChanges(ParseJson(await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false), file.Name),
                                               changes, createMissing, allowTypeChange, out var _validated);
                    // Other plugins' settings can turn on automation or commands: the player sees each change and decides.
                    static string Value(JsonNode? v, bool missing)
                    {
                        if (missing) return "(not set)";
                        var t = v?.ToJsonString() ?? "null";
                        return t.Length > 80 ? t[..77] + "..." : t;
                    }
                    var name = Permissions.PromptParagraph.Of($"{applied.Count} setting{(applied.Count == 1 ? "" : "s")} of ", plugin is null ? internalName : Shown(plugin), "?");
                    // The plugin's own settings file goes without saying; another of its files is named.
                    IReadOnlyList<Permissions.PromptFact> where = file.FullName.Equals(Path.Combine(Path.GetFullPath(ConfigRoot()), internalName + ".json"), StringComparison.OrdinalIgnoreCase)
                        ? [] : [new("File", RelativeName(file))];
                    Permissions.PromptSection table = new Permissions.PromptTable([new("Setting"), new("Now"), new("New")],
                        applied.Select(c => (IReadOnlyList<Permissions.PromptCell>)[c.path, Value(c.before, c.added), Value(c.after, false)]).ToList());
                    if (dryRun)
                    {
                        // A dry run returns the settings' values, which can hold secrets: with the tool on Ask the player still decides.
                        if (args.MustAsk)
                            (await Consent.Ask(new Permissions.ApprovalPrompt
                            {
                                Title = new Permissions.PromptParagraph([new("Show the values of "), .. name.Runs]),
                                Facts = where,
                                Sections = [table],
                                IfApproved = "Nothing is changed; the assistant sees what they are now.",
                                Source = args.Caller?.Name,
                            }, ct).ConfigureAwait(false)).OrThrow();
                        return new { dryRun = true, file = RelativeName(file), pluginLoaded = wasLoaded, changes = applied };
                    }
                    (await Consent.Ask(new Permissions.ApprovalPrompt
                    {
                        Title = new Permissions.PromptParagraph([new("Change "), .. name.Runs]),
                        Facts = where,
                        Sections = [table],
                        IfApproved = wasLoaded && reload ? "The plugin reloads to read them." : null,
                        Warning = wasLoaded && !reload ? "The plugin is running: it may write its own settings over these." : null,
                        Source = args.Caller?.Name,
                    }, ct).ConfigureAwait(false)).OrThrow();

                    var unloaded = false;
                    if (wasLoaded && reload)
                    {
                        await DalamudInternals.Unload(plugin!).ConfigureAwait(false);
                        unloaded = true;
                    }

                    string backup;
                    try
                    {
                        // Re-read after unloading: the plugin may have saved its config while shutting down.
                        var original = await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false);
                        var root = ParseJson(original, file.Name);
                        applied = ApplyChanges(root, changes, createMissing, allowTypeChange, out var serialized);
                        backup = Backup(internalName, file, original);
                        var workingId = plugin is not null ? DalamudInternals.WorkingId(plugin) : Guid.Empty;
                        await DalamudInternals.WriteConfigFile(file.FullName, serialized, workingId).ConfigureAwait(false);
                        Svc.Log.Information($"[MCP] Wrote {applied.Count} change(s) to {RelativeName(file)} (backup: {backup})");
                    }
                    catch
                    {
                        if (unloaded) await DalamudInternals.Load(plugin!).ConfigureAwait(false); // restore the previous state
                        throw;
                    }

                    string? reloadError = null;
                    if (unloaded)
                    {
                        try { await DalamudInternals.Load(plugin!).ConfigureAwait(false); }
                        catch (Exception ex) { reloadError = $"The config was written, but loading the plugin again failed: {ex.GetBaseException().Message}. Restore the backup if the new values broke it."; }
                    }

                    return new
                    {
                        file = RelativeName(file),
                        changes = applied,
                        backup,
                        pluginWasLoaded = wasLoaded,
                        reloaded = unloaded && reloadError is null,
                        stateAfter = plugin is not null ? DalamudInternals.State(plugin) : null,
                        warning = reloadError ?? (wasLoaded && !reload
                            ? "The plugin is loaded and was not reloaded: it will not see these changes and may overwrite them when it next saves. Use reload_plugin."
                            : null),
                    };
                }
                finally { Gate.Release(); }
            },
        };
    }

    /// <summary>
    /// Safely changes another plugin's JSON file (used by the Artisan integration, which has no IPC for its lists):
    /// unloads the plugin if loaded (it would overwrite the file from memory), re-reads the file, applies <paramref name="modify"/>,
    /// backs up the old version, writes the new one and loads the plugin again.
    /// </summary>
    internal static async Task<string> ModifyPluginJson(string internalName, string? relativeFile, Func<JsonNode, JsonNode> modify)
    {
        var file = ResolveConfigFile(internalName, relativeFile);
        var plugin = DalamudInternals.InstalledPlugins().FirstOrDefault(p => DalamudInternals.InternalName(p).Equals(internalName, StringComparison.OrdinalIgnoreCase));
        var wasLoaded = plugin is not null && DalamudInternals.IsLoaded(plugin);

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (wasLoaded) await DalamudInternals.Unload(plugin!).ConfigureAwait(false);
            string backup;
            try
            {
                var original = await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false);
                var updated = modify(ParseJson(original, file.Name));
                backup = Backup(internalName, file, original);
                await DalamudInternals.WriteConfigFile(file.FullName, updated.ToJsonString(WriteOptions), plugin is null ? Guid.Empty : DalamudInternals.WorkingId(plugin))
                    .ConfigureAwait(false);
                Svc.Log.Information($"[MCP] Updated {RelativeName(file)} (backup: {backup})");
            }
            finally
            {
                if (wasLoaded) await DalamudInternals.Load(plugin!).ConfigureAwait(false);
            }
            return backup;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Reads another plugin's JSON file (relative to pluginConfigs).</summary>
    internal static JsonNode ReadPluginJson(string internalName, string? relativeFile)
    {
        var file = ResolveConfigFile(internalName, relativeFile);
        return ParseJson(File.ReadAllText(file.FullName), file.Name);
    }

    /// <summary>A plugin as the approval windows name it: its shown name, with its icon.</summary>
    private static Permissions.PromptCell Shown(object plugin) =>
        Permissions.PromptCell.OfPlugin(DalamudInternals.Name(plugin), DalamudInternals.InternalName(plugin));

    /// <summary>A setting changed by <see cref="ApplyChanges"/> (the property names are the tool's result).</summary>
    private sealed record SettingChange(string path, JsonNode? before, JsonNode? after, bool added);

    private static List<SettingChange> ApplyChanges(JsonNode root, JsonArray changes, bool createMissing, bool allowTypeChange, out string serialized)
    {
        var applied = new List<SettingChange>();
        foreach (var change in changes)
        {
            if (change is not JsonObject c || c["path"]?.GetValue<string>() is not { } path || !c.ContainsKey("value"))
                throw new ToolException("Each change must be an object with 'path' and 'value'.");
            var segments = JsonPath.Parse(path);
            var value = c["value"]?.DeepClone();

            JsonNode? existing = null;
            var exists = true;
            try { existing = JsonPath.Get(root, segments); }
            catch (ToolException) { exists = false; }

            if (exists && !allowTypeChange && existing is not null && value is not null && !SameKind(existing, value))
                throw new ToolException($"'{path}' is a {JsonPath.Kind(existing)} but the new value is a {JsonPath.Kind(value)}. Pass allow_type_change=true if this is intended.");

            var old = JsonPath.Set(root, segments, value, createMissing);
            applied.Add(new SettingChange(JsonPath.Format(segments), old, value, !exists));
        }
        serialized = root.ToJsonString(WriteOptions);
        return applied;
    }

    private static bool SameKind(JsonNode a, JsonNode b)
    {
        static string Norm(JsonValueKind k) => k is JsonValueKind.True or JsonValueKind.False ? "bool" : k.ToString();
        return Norm(a.GetValueKind()) == Norm(b.GetValueKind());
    }

    private static JsonNode ParseJson(string text, string name)
    {
        try { return JsonNode.Parse(text, documentOptions: ReadOptions) ?? throw new ToolException($"'{name}' is empty."); }
        catch (JsonException ex) { throw new ToolException($"'{name}' is not valid JSON: {ex.Message}"); }
    }

    private static string ConfigRoot() =>
        Svc.PluginInterface.ConfigFile.Directory?.FullName ?? throw new ToolException("Could not determine the pluginConfigs directory.");

    /// <summary>Accepts an installed plugin's name/internal name, or any internal name that has config files.</summary>
    private static string ResolveInternalName(string? plugin)
    {
        var name = ResolveInternalNameUnchecked(plugin);
        if (XivMcp.Api.PluginNames.Same(name, Svc.PluginInterface.InternalName))
            throw new ToolException("XIV MCP's own configuration (which holds the access token) is not available through these tools. Use /xivmcp in game.");
        return name;
    }

    private static string ResolveInternalNameUnchecked(string? plugin)
    {
        if (plugin is null) throw new ToolException("'plugin' is required.");
        plugin = XivMcp.Api.PluginNames.Clean(plugin);
        if (plugin.Length == 0) throw new ToolException("'plugin' is required.");
        try { return DalamudInternals.InternalName(DalamudInternals.Find(plugin)); }
        catch (ToolException)
        {
            var root = ConfigRoot();
            if (plugin.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                (File.Exists(Path.Combine(root, plugin + ".json")) || Directory.Exists(Path.Combine(root, plugin))))
                return plugin;
            throw;
        }
    }

    /// <summary>Resolves a config file and makes sure it stays inside the plugin's own config area.</summary>
    private static FileInfo ResolveConfigFile(string internalName, string? relative)
    {
        var root = Path.GetFullPath(ConfigRoot());
        var mainFile = Path.Combine(root, internalName + ".json");
        var pluginDir = Path.GetFullPath(Path.Combine(root, internalName)) + Path.DirectorySeparatorChar;

        string full;
        if (relative is null || relative.Equals(internalName + ".json", StringComparison.OrdinalIgnoreCase))
            full = mainFile;
        else
        {
            var rel = relative.Replace('/', Path.DirectorySeparatorChar);
            full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(pluginDir, StringComparison.OrdinalIgnoreCase))
                full = Path.GetFullPath(Path.Combine(pluginDir, rel)); // allow paths relative to the plugin's own folder
            if (!full.StartsWith(pluginDir, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"'{relative}' is outside of {internalName}'s config files.");
        }

        var info = new FileInfo(full);
        if (!info.Exists) throw new ToolException($"Config file '{Path.GetRelativePath(root, full)}' does not exist. Use list_plugin_config_files.");
        return info;
    }

    private static string Backup(string internalName, FileInfo file, string contents)
    {
        var dir = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "backups", internalName);
        Directory.CreateDirectory(dir);
        var safeName = RelativeName(file).Replace('/', '_').Replace('\\', '_');
        var path = Path.Combine(dir, $"{safeName}.{DateTime.Now:yyyyMMdd-HHmmss}.bak");
        File.WriteAllText(path, contents);
        foreach (var old in new DirectoryInfo(dir).GetFiles(safeName + ".*.bak").OrderByDescending(f => f.Name).Skip(MaxBackupsPerFile))
            old.Delete();
        return path;
    }

    private static string RelativeName(FileInfo file) => Path.GetRelativePath(ConfigRoot(), file.FullName).Replace('\\', '/');

    private static object FileEntry(FileInfo f, string relative, bool isMain) => new
    {
        file = relative,
        main = isMain,
        sizeBytes = f.Length,
        modified = f.LastWriteTime,
        editable = f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase),
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + $"\n... [truncated, {s.Length - max} more characters — use 'path' or 'depth']";
}

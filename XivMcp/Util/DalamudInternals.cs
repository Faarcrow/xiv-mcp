using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// Reflection access to Dalamud's internal plugin manager, mirroring what the plugin installer does.
/// Dalamud has no public API to load/unload other plugins, so this may break on Dalamud updates.
/// </summary>
internal static class DalamudInternals
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Assembly DalamudAssembly = typeof(IDalamudPlugin).Assembly;

    private static Type T(string name) =>
        DalamudAssembly.GetType(name) ?? throw new ToolException($"Dalamud internal type '{name}' not found — this Dalamud version is not supported for plugin management.");

    private static object GetService(string typeName) =>
        T("Dalamud.Service`1").MakeGenericType(T(typeName)).GetMethod("Get", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)
        ?? throw new ToolException($"Dalamud service {typeName} is not available.");

    private static object PluginManager => GetService("Dalamud.Plugin.Internal.PluginManager");
    private static object ProfileManager => GetService("Dalamud.Plugin.Internal.Profiles.ProfileManager");

    public static object? Prop(object target, string name) => target.GetType().GetProperty(name, Any)?.GetValue(target);

    /// <summary>
    /// The custom plugin repositories the player added in Dalamud's settings (URL and whether it is enabled), or null when this
    /// Dalamud version keeps them elsewhere. Only read: XIV MCP never adds a repository itself.
    /// </summary>
    public static IReadOnlyList<(string Url, bool Enabled)>? CustomRepositories()
    {
        try
        {
            var config = GetService("Dalamud.Configuration.Internal.DalamudConfiguration");
            if (Prop(config, "ThirdRepoList") is not IEnumerable list) return null;
            return list.Cast<object>().Select(r => (Url: Prop(r, "Url") as string ?? "", Enabled: Prop(r, "IsEnabled") is true))
                       .Where(r => r.Url.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[MCP] Could not read Dalamud's custom repositories: {ex.Message}");
            return null;
        }
    }

    /// <summary>All installed plugins as Dalamud LocalPlugin instances.</summary>
    public static List<object> InstalledPlugins() =>
        ((IEnumerable)Prop(PluginManager, "InstalledPlugins")!).Cast<object>().ToList();

    public static string InternalName(object plugin) => (string)Prop(plugin, "InternalName")!;

    /// <summary>
    /// A plugin's icon as the plugin installer shows it: Dalamud's cache downloads it once (from the manifest's IconUrl, or a dev plugin's
    /// images folder) and keeps it; Dalamud's default icon while it loads or when the plugin has none. Null when the plugin isn't
    /// installed or this Dalamud keeps icons elsewhere (logged once, then no more tries). Framework thread; asked every frame, as the
    /// installer does, so the cache, its method and each plugin's arguments are looked up once (a plugin again after a few seconds,
    /// as it may be reinstalled).
    /// </summary>
    public static IDalamudTextureWrap? PluginIcon(string internalName)
    {
        if (iconsBroken) return null;
        try
        {
            iconCache ??= GetService("Dalamud.Interface.Internal.Windows.PluginImageCache");
            tryGetIcon ??= iconCache.GetType().GetMethod("TryGetIcon", Any) ?? throw new MissingMethodException("PluginImageCache.TryGetIcon");
            var now = Environment.TickCount64;
            if (!iconArgs.TryGetValue(internalName, out var known) || now - known.At > 5_000)
            {
                var plugin = InstalledPlugins().FirstOrDefault(p => InternalName(p).Equals(internalName, StringComparison.OrdinalIgnoreCase));
                iconArgs[internalName] = known = (plugin is null ? null : [plugin, Prop(plugin, "Manifest"), Prop(plugin, "IsThirdParty") is true], now);
            }
            if (known.Args is not { } args) return null;
            object?[] call = [args[0], args[1], args[2], null, null];
            tryGetIcon.Invoke(iconCache, call);
            return call[3] as IDalamudTextureWrap ?? (defaultIcon ??= Prop(iconCache, "DefaultIcon") as IDalamudTextureWrap);
        }
        catch (Exception ex)
        {
            // Drawn every frame: a Dalamud that changed this only loses the icons.
            iconsBroken = true;
            Svc.Log.Warning($"[MCP] Plugin icons are unavailable with this Dalamud: {ex.GetBaseException().Message}");
            return null;
        }
    }

    private static object? iconCache;
    private static MethodInfo? tryGetIcon;
    private static IDalamudTextureWrap? defaultIcon;
    private static bool iconsBroken;
    private static readonly Dictionary<string, (object?[]? Args, long At)> iconArgs = new(StringComparer.OrdinalIgnoreCase);

    public static string Name(object plugin) => (string)Prop(plugin, "Name")!;
    public static string State(object plugin) => Prop(plugin, "State")?.ToString() ?? "Unknown";
    public static bool IsLoaded(object plugin) => Prop(plugin, "IsLoaded") is true;

    public static object Find(string nameOrInternalName)
    {
        // Several installs can share an internal name (a dev build next to the released one): the loaded one first, then a released one.
        var plugins = InstalledPlugins().OrderByDescending(IsLoaded).ThenBy(p => Prop(p, "IsDev") is true).ToList();
        var match = plugins.FirstOrDefault(p => InternalName(p).Equals(nameOrInternalName, StringComparison.OrdinalIgnoreCase))
                    ?? plugins.FirstOrDefault(p => Name(p).Equals(nameOrInternalName, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        var fuzzy = plugins.Where(p => Game.Matches(Name(p), nameOrInternalName) || Game.Matches(InternalName(p), nameOrInternalName)).ToList();
        if (fuzzy.Count == 1) return fuzzy[0];
        throw new ToolException(fuzzy.Count == 0
            ? $"No installed plugin named '{nameOrInternalName}'. Use list_plugins."
            : $"'{nameOrInternalName}' is ambiguous: {string.Join(", ", fuzzy.Select(InternalName))}");
    }

    public static Dictionary<string, object?> Describe(object p) => new()
    {
        ["name"] = Name(p),
        ["internalName"] = InternalName(p),
        ["version"] = Prop(p, "EffectiveVersion")?.ToString(),
        ["state"] = State(p),
        ["loaded"] = IsLoaded(p),
        ["dev"] = Prop(p, "IsDev") is true,
        ["thirdParty"] = Prop(p, "IsThirdParty") is true,
        ["testing"] = Prop(p, "IsTesting") is true,
        ["outdated"] = Prop(p, "IsOutdated") is true,
        ["banned"] = Prop(p, "IsBanned") is true,
        ["orphaned"] = Prop(p, "IsOrphaned") is true,
        ["decommissioned"] = Prop(p, "IsDecommissioned") is true,
        ["inDefaultCollection"] = Prop(p, "IsInDefaultProfile") is true,
        ["wantedByAnyCollection"] = Prop(p, "IsWantedByAnyProfile") is true,
    };

    public static void EnsureNotSelf(object plugin)
    {
        if (InternalName(plugin).Equals(Svc.PluginInterface.InternalName, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("XIV MCP cannot manage itself (that would stop the MCP server mid-request).");
    }

    private static void EnsureStable(object plugin)
    {
        var state = State(plugin);
        if (state is "Loading" or "Unloading")
            throw new ToolException($"Plugin is currently {state.ToLowerInvariant()}; try again in a moment.");
    }

    public static async Task Unload(object plugin)
    {
        EnsureStable(plugin);
        if (!IsLoaded(plugin)) return;
        var mode = Enum.Parse(T("Dalamud.Plugin.Internal.Types.PluginLoaderDisposalMode"), "WaitBeforeDispose");
        await (Task)plugin.GetType().GetMethod("UnloadAsync", Any)!.Invoke(plugin, [mode])!;
    }

    public static async Task Load(object plugin)
    {
        EnsureStable(plugin);
        if (IsLoaded(plugin)) return;
        var reason = Enum.Parse(typeof(PluginLoadReason), nameof(PluginLoadReason.Installer));
        await (Task)plugin.GetType().GetMethod("LoadAsync", Any)!.Invoke(plugin, [reason, false, CancellationToken.None])!;
    }

    /// <summary>Persists the enabled state in the default collection, like the installer's toggle. Returns false if not applicable.</summary>
    public static async Task<bool> PersistWantState(object plugin, bool enabled)
    {
        if (Prop(plugin, "IsInDefaultProfile") is not true) return false;
        var profile = Prop(ProfileManager, "DefaultProfile")!;
        var id = (Guid)Prop(plugin, "EffectiveWorkingPluginId")!;
        var manifest = Prop(plugin, "Manifest")!;
        var internalName = (string)Prop(manifest, "InternalName")!;
        await (Task)profile.GetType().GetMethod("AddOrUpdateAsync", Any)!.Invoke(profile, [id, internalName, enabled, false])!;
        return true;
    }

    public static Guid WorkingId(object plugin) => (Guid)Prop(plugin, "EffectiveWorkingPluginId")!;

    private static object? Member(object target, string name) =>
        Prop(target, name) ?? target.GetType().GetField(name, Any)?.GetValue(target);

    /// <summary>Fetches every plugin repository again, like opening the plugin installer, so the update list is current.</summary>
    public static async Task RefreshRepositories()
    {
        var pm = PluginManager;
        var methods = pm.GetType().GetMethods(Any);
        // Current Dalamud: ReloadAllReposAsync(); older ones: ReloadPluginMastersAsync(bool notify).
        if (methods.FirstOrDefault(m => m.Name == "ReloadAllReposAsync" && m.GetParameters().Length == 0) is { } reloadAll)
            await ((Task)reloadAll.Invoke(pm, [])!).ConfigureAwait(false);
        else if (methods.FirstOrDefault(m => m.Name == "ReloadPluginMastersAsync" && m.GetParameters().Length == 1) is { } reload)
            await ((Task)reload.Invoke(pm, [true])!).ConfigureAwait(false);
        else
            throw new ToolException("Dalamud's repository reload was not found — this Dalamud version is not supported for updating plugins.");
    }

    /// <summary>The updates Dalamud found for installed plugins (its AvailablePluginUpdate records).</summary>
    public static List<object> AvailableUpdates() =>
        ((IEnumerable)(Prop(PluginManager, "UpdatablePlugins") ?? throw new ToolException("Dalamud's update list was not found.")))
        .Cast<object>().ToList();

    public static object UpdatedPlugin(object update) => Member(update, "InstalledPlugin") ?? throw new ToolException("Dalamud's update record has no plugin.");

    /// <summary>The version an update installs (the testing version when the player uses testing builds of that plugin).</summary>
    public static string? UpdateVersion(object update) =>
        Member(update, "UpdateManifest") is { } manifest
            ? Member(manifest, Member(update, "UseTesting") is true ? "TestingAssemblyVersion" : "AssemblyVersion")?.ToString()
            : null;

    /// <summary>Installs these updates like the installer's "Update" button: each plugin is unloaded, replaced and loaded again.</summary>
    public static async Task<List<(string Plugin, string Status, string? Version)>> Update(IReadOnlyList<object> updates)
    {
        if (updates.Count == 0) return [];
        var pm = PluginManager;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(updates[0].GetType()))!;
        foreach (var u in updates) list.Add(u);
        var update = pm.GetType().GetMethods(Any).FirstOrDefault(m => m.Name == "UpdatePluginsAsync")
                     ?? throw new ToolException("Dalamud's UpdatePluginsAsync was not found — this Dalamud version is not supported for updating plugins.");
        object?[] args = update.GetParameters().Length switch
        {
            4 => [list, false, false, null],
            3 => [list, false, false],
            _ => [list, false],
        };
        var task = (Task)update.Invoke(pm, args)!;
        await task.ConfigureAwait(false);
        var results = (IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!;
        return results.Cast<object>().Select(s => (
            Plugin: (Member(s, "Name") ?? Member(s, "InternalName"))?.ToString() ?? "?",
            Status: Member(s, "Status")?.ToString() ?? "?",
            Version: Member(s, "Version")?.ToString())).ToList();
    }

    /// <summary>The plugin collections (Dalamud's profiles), each with the plugins it turns on.</summary>
    public static List<(object Profile, XivMcp.Integrations.PluginCollection Info)> Collections() =>
        ((IEnumerable)Prop(ProfileManager, "Profiles")!).Cast<object>()
        .Select(p => (p, new XivMcp.Integrations.PluginCollection(
            Prop(p, "Name") as string ?? "", Prop(p, "IsEnabled") is true, Prop(p, "IsDefaultProfile") is true,
            ((IEnumerable)Prop(p, "Plugins")!).Cast<object>().Where(e => Prop(e, "IsEnabled") is true).Select(e => Prop(e, "InternalName") as string ?? "")
                .Where(n => n.Length > 0).ToList())))
        .ToList();

    /// <summary>
    /// The collections and installed plugins as Dalamud weighs them when it applies collections (ProfileManager.ApplyAllWantStatesAsync):
    /// each collection on or off and whether it applies to this character, each install by its working id with the collections that
    /// want it. For <see cref="XivMcp.Integrations.CollectionChange"/>.
    /// </summary>
    public static (List<XivMcp.Integrations.CollectionState> Collections, List<XivMcp.Integrations.CollectionPlugin> Plugins) CollectionWants()
    {
        var manager = ProfileManager;
        var character = manager.GetType().GetMethod("FindApplicableContentIdFromGameState", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                            ?.Invoke(null, null) as ulong? ?? 0;
        var profiles = ((IEnumerable)Prop(manager, "Profiles")!).Cast<object>().ToList();
        var collections = new List<XivMcp.Integrations.CollectionState>();
        var wants = new List<(string Name, HashSet<Guid> Ids)>();
        foreach (var p in profiles)
        {
            var name = Prop(p, "Name") as string ?? "";
            var forCharacter = p.GetType().GetMethod("CheckWantsActiveFromGameState", Any)?.Invoke(p, [character]) is not false;
            collections.Add(new(name, Prop(p, "IsEnabled") is true, forCharacter));
            var wantsPlugin = p.GetType().GetMethod("WantsPlugin", Any)!;
            wants.Add((name, ((IEnumerable)Prop(p, "Plugins")!).Cast<object>().Select(e => (Guid)Prop(e, "WorkingPluginId")!)
                                .Where(id => wantsPlugin.Invoke(p, [id]) is true).ToHashSet()));
        }
        var plugins = InstalledPlugins().Select(plugin =>
        {
            var id = (Guid)Prop(plugin, "EffectiveWorkingPluginId")!;
            return new XivMcp.Integrations.CollectionPlugin(id.ToString(), Name(plugin), InternalName(plugin), IsLoaded(plugin),
                Prop(plugin, "ApplicableForAutomaticLoads") is not false, wants.Where(w => w.Ids.Contains(id)).Select(w => w.Name).ToList());
        }).ToList();
        return (collections, plugins);
    }

    /// <summary>Turns a collection on or off and applies it, like its switch in the plugin installer: its plugins load or unload.</summary>
    public static async Task SetCollectionEnabled(object profile, bool enabled)
    {
        if (Prop(ProfileManager, "IsBusy") is true) throw new ToolException("Dalamud is applying plugin collections right now; try again in a moment.");
        await (Task)profile.GetType().GetMethod("SetStateAsync", Any)!.Invoke(profile, [enabled, true])!;
    }

    /// <summary>Writes a config file through Dalamud's ReliableFileStorage so its backup DB stays in sync; falls back to a plain atomic write.</summary>
    public static async Task WriteConfigFile(string path, string contents, Guid workingPluginId)
    {
        try
        {
            var storage = GetService("Dalamud.Storage.ReliableFileStorage");
            var method = storage.GetType().GetMethod("WriteAllTextAsync", Any, [typeof(string), typeof(string), typeof(Guid)]);
            if (method is not null)
            {
                await (Task)method.Invoke(storage, [path, contents, workingPluginId])!;
                return;
            }
        }
        catch (Exception ex) when (ex is not ToolException)
        {
            Svc.Log.Warning(ex, "ReliableFileStorage write failed, falling back to a direct write");
        }

        var tmp = path + ".xivmcp.tmp";
        await System.IO.File.WriteAllTextAsync(tmp, contents);
        System.IO.File.Move(tmp, path, overwrite: true);
    }
}

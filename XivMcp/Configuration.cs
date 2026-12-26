using System;
using System.Security.Cryptography;
using Dalamud.Configuration;

namespace XivMcp;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 4;

    /// <summary>Whether the MCP server should be running.</summary>
    public bool ServerEnabled { get; set; } = true;

    /// <summary>Local TCP port the server listens on (localhost only).</summary>
    public int Port { get; set; } = 37521;

    /// <summary>When true, clients must send "Authorization: Bearer &lt;token&gt;".</summary>
    public bool RequireToken { get; set; } = true;

    public string Token { get; set; } = NewToken();

    /// <summary>The app chosen in the Connect tab's form (an <see cref="Connect.AppSetups"/> id).</summary>
    public string ConnectClient { get; set; } = "claude";

    /// <summary>The Connect tab's form: where the app runs (<see cref="Connect.AppHost.Id"/>; null = the first), project or all projects,
    /// the project folder as typed, and whether to add the how-to skill.</summary>
    public string? ConnectHost { get; set; }

    public bool ConnectGlobal { get; set; }

    public string ConnectProject { get; set; } = "";

    public bool ConnectSkill { get; set; } = true;

    /// <summary>What the Connect tab set up, per app, host and project (so it can be listed, updated, removed and kept current).</summary>
    public System.Collections.Generic.List<Connect.AppSetupRecord> Setups { get; set; } = new();

    /// <summary>Apps seen reading the how-to skill from XIV MCP itself (skills over MCP): they need no copy in their skills folder.</summary>
    public System.Collections.Generic.HashSet<string> SkillAppsOverMcp { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Allow / Ask / Deny per permission group (core areas and maintained integrations) and access (read / write) for XIV MCP's own
    /// tools. Enforced by the permission gate before a tool runs; unset entries use the group's defaults.
    /// </summary>
    public XivMcp.Permissions.CorePolicy CorePolicy { get; set; } = new();

    // ---- The switches of settings version 3 and before. Reading them gives the matching group's current setting (for the checks some
    // tools still make, e.g. whether turning in collectables may travel); setting them only happens when an old settings file is read.
    private bool legacyPluginManagement, legacyGameNavigation, legacyUiEditing, legacyItemsRetainers, legacyMarketPurchases, legacyCraftingGathering, legacyOnlineData;

    private bool NotDenied(string group, XivMcp.Permissions.Access access) => CorePolicy.ModeFor(group, access) != XivMcp.Permissions.PolicyMode.Deny;

    public bool AllowPluginManagement { get => NotDenied("plugin_management", XivMcp.Permissions.Access.Read) || NotDenied("plugin_management", XivMcp.Permissions.Access.Write); set => legacyPluginManagement = value; }
    public bool AllowGameNavigation { get => NotDenied("game_navigation", XivMcp.Permissions.Access.Write); set => legacyGameNavigation = value; }
    public bool AllowUiEditing { get => NotDenied("ui_editing", XivMcp.Permissions.Access.Write); set => legacyUiEditing = value; }
    public bool AllowItemsRetainers { get => NotDenied("items_retainers", XivMcp.Permissions.Access.Write); set => legacyItemsRetainers = value; }
    public bool AllowMarketPurchases { get => NotDenied("market", XivMcp.Permissions.Access.Write); set => legacyMarketPurchases = value; }
    public bool AllowCraftingGathering { get => NotDenied("artisan", XivMcp.Permissions.Access.Write) || NotDenied("gatherchill", XivMcp.Permissions.Access.Write); set => legacyCraftingGathering = value; }
    public bool AllowOnlineData { get => NotDenied("online", XivMcp.Permissions.Access.Read); set => legacyOnlineData = value; }
    public bool ShouldSerializeAllowPluginManagement() => false;
    public bool ShouldSerializeAllowGameNavigation() => false;
    public bool ShouldSerializeAllowUiEditing() => false;
    public bool ShouldSerializeAllowItemsRetainers() => false;
    public bool ShouldSerializeAllowMarketPurchases() => false;
    public bool ShouldSerializeAllowCraftingGathering() => false;
    public bool ShouldSerializeAllowOnlineData() => false;

    /// <summary>
    /// What each third-party plugin (by internal name) may do through the plugin API: enabled, suspended, and Allow / Ask / Deny per
    /// capability. A plugin is off until the player enables it.
    /// </summary>
    public System.Collections.Generic.Dictionary<string, XivMcp.Permissions.PluginPolicy> ThirdPartyPolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Before version 3: the plugins whose tools were allowed. Read once and moved into <see cref="ThirdPartyPolicies"/>.</summary>
    public System.Collections.Generic.HashSet<string> AllowedToolPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ShouldSerializeAllowedToolPlugins() => false;

    /// <summary>Optional: gil purchases costing more than this in one buy_item call also ask in game first (0 = gil never asks).</summary>
    public int AskAboveGil { get; set; }

    /// <summary>
    /// buy_from_market_board adds another world to a trip only when it saves more than this many gil over the whole list, compared with
    /// the same trip without it; once a world is visited, everything cheaper there is bought there. 0 = always the cheapest.
    /// </summary>
    public int MarketTravelSavingGil { get; set; } = 1000;

    /// <summary>
    /// Currency or item id → how much of it buy_item always leaves the player (set only in /xivmcp; none by default). The gil amount also
    /// holds for buy_from_market_board and for MappingTheRealm's teleports, except a World Visit's to its aetheryte.
    /// </summary>
    public System.Collections.Generic.Dictionary<uint, long> ShopReserves { get; set; } = new();

    /// <summary>
    /// Before XIV MCP closes a merchant's shop or dismisses a retainer while what it sold there can still be bought back, it asks in
    /// game when their market value is above this (or unknown). 0 = never ask. Older settings files get the default.
    /// </summary>
    public int AskBeforeLosingBuybackAboveGil { get; set; } = DefaultBuybackLimit;

    public const int DefaultBuybackLimit = 15_000;

    /// <summary>Use a Gold Saucer VIP Card right before presenting at the Fashion Report (it raises the MGP reward).</summary>
    public bool FashionReportVipCard { get; set; } = true;

    /// <summary>Use a Gold Saucer VIP Card right before the Jumbo Cactpot Cashier pays out last week's prizes.</summary>
    public bool JumboCactpotVipCard { get; set; } = true;

    /// <summary>After presenting, throw away the pieces the Fashion Report job bought that are worth at most <see cref="FashionReportDiscardMaxValue"/>.</summary>
    public bool FashionReportDiscard { get; set; } = true;

    public int FashionReportDiscardMaxValue { get; set; } = 5000;

    /// <summary>The glamour plate (1-20) XIV MCP may write looks to; 0 = an empty one (the last, counting down from 20), or the one it wrote before.</summary>
    public int GlamourPlateForXivMcp { get; set; }

    /// <summary>
    /// When a task needs a plugin that is installed but turned off, XIV MCP turns it on for the task and off again afterwards (only
    /// while Plugin management isn't denied).
    /// </summary>
    public bool TurnOnNeededPlugins { get; set; }

    /// <summary>
    /// Turning plugins and plugin collections on or off (set_plugin_enabled, set_plugin_collection_enabled) goes ahead without asking
    /// each time. Off by default: switching it on is the player's approval for all of them.
    /// </summary>
    public bool TogglePluginsWithoutAsking { get; set; }

    /// <summary>
    /// Developer tools (press_xivmcp_control, capture_ui_events, rehearse_buy_item, preview_approval): only in dev builds, and only when turned on here. Off by default, as
    /// capture_ui_events records what is clicked in game windows.
    /// </summary>
    public bool EnableDevTools { get; set; }

    /// <summary>When a lost connection pauses a job, XIV MCP logs the character back in by itself, so the job goes on.</summary>
    public bool LogBackIn { get; set; }

    // ---- Permissions before version 2 (merged above). Read once from older settings files, never written again.
    public bool AllowInventoryActions { get; set; }
    public bool AllowGameInteraction { get; set; }
    public bool AllowMacroEditing { get; set; }
    public bool AllowWaymarkEditing { get; set; }
    public bool AllowNavigation { get; set; }
    public bool AllowPurchasing { get; set; }
    public bool AllowMarket { get; set; }
    public bool AllowVentures { get; set; }
    public bool ShouldSerializeAllowInventoryActions() => false;
    public bool ShouldSerializeAllowGameInteraction() => false;
    public bool ShouldSerializeAllowMacroEditing() => false;
    public bool ShouldSerializeAllowWaymarkEditing() => false;
    public bool ShouldSerializeAllowNavigation() => false;
    public bool ShouldSerializeAllowPurchasing() => false;
    public bool ShouldSerializeAllowMarket() => false;
    public bool ShouldSerializeAllowVentures() => false;

    /// <summary>
    /// Version 1 → 2: the eleven permissions were merged into seven. A merged permission starts on only if every permission it replaces
    /// was on (so nothing becomes allowed that wasn't before). Returns true if something changed and should be saved.
    /// </summary>
    public bool Migrate()
    {
        // Tools renamed on v4: per-tool settings move to the new name (any settings version, every load).
        var renamed = XivMcp.Mcp.ToolRenames.Migrate(CorePolicy.Tools);
        if (Version >= 4) return renamed;
        if (Version < 2)
        {
            legacyGameNavigation = AllowGameInteraction && AllowNavigation;
            legacyUiEditing = AllowMacroEditing && AllowWaymarkEditing;
            legacyItemsRetainers = AllowInventoryActions && AllowVentures;
            legacyMarketPurchases = AllowPurchasing && AllowMarket;
        }
        // Version 3 → 4: on/off switches become Allow / Ask / Deny per group, read and write (a switch that was on allows its writes).
        if (CorePolicy.Modes.Count == 0)
            CorePolicy = XivMcp.Permissions.CorePolicy.FromLegacy(new XivMcp.Permissions.LegacySwitches(legacyGameNavigation, legacyItemsRetainers,
                legacyMarketPurchases, legacyCraftingGathering, legacyUiEditing, legacyOnlineData, legacyPluginManagement));
        foreach (var plugin in AllowedToolPlugins)
        {
            if (!ThirdPartyPolicies.TryGetValue(plugin, out var p)) ThirdPartyPolicies[plugin] = p = new XivMcp.Permissions.PluginPolicy();
            p.Enabled = true;
        }
        AllowedToolPlugins.Clear();
        Version = 4;
        return true;
    }

    /// <summary>
    /// Where navigate_to goes for a summoning bell when asked for the player's place (bell=preferred), or without MappingTheRealm when
    /// none is nearby: lifestream (its property priority), inn, fc, home, apartment.
    /// </summary>
    public string PreferredBellLocation { get; set; } = "lifestream";

    /// <summary>Pause between two item moves, so the server can confirm each one.</summary>
    public int MoveDelayMs { get; set; } = 700;

    /// <summary>When true, the pause between moves is random between <see cref="MoveDelayMinMs"/> and <see cref="MoveDelayMaxMs"/>;
    /// otherwise it is exactly <see cref="MoveDelayMs"/>.</summary>
    public bool MoveDelayRandom { get; set; } = true;

    public int MoveDelayMinMs { get; set; } = 500;
    public int MoveDelayMaxMs { get; set; } = 800;

    public const int MoveDelayLimitMin = 200;
    public const int MoveDelayLimitMax = 5000;

    /// <summary>The pause to wait after one item move before the next one.</summary>
    public TimeSpan NextMoveDelay()
    {
        if (!MoveDelayRandom) return TimeSpan.FromMilliseconds(Math.Clamp(MoveDelayMs, MoveDelayLimitMin, MoveDelayLimitMax));
        var min = Math.Clamp(Math.Min(MoveDelayMinMs, MoveDelayMaxMs), MoveDelayLimitMin, MoveDelayLimitMax);
        var max = Math.Clamp(Math.Max(MoveDelayMinMs, MoveDelayMaxMs), MoveDelayLimitMin, MoveDelayLimitMax);
        return TimeSpan.FromMilliseconds(Random.Shared.Next(min, max + 1));
    }

    public string MoveDelayDescription => MoveDelayRandom ? $"random {MoveDelayMinMs}-{MoveDelayMaxMs} ms" : $"exactly {MoveDelayMs} ms";

    /// <summary>Cached snapshots (submersibles, retainers) older than this are reported as stale with a refresh suggestion.</summary>
    public int CacheStaleHours { get; set; } = 12;

    /// <summary>The activity overlay: shown while a tool call or job runs (/xivmcp → Overlay).</summary>
    public XivMcp.Ui.OverlaySettings Overlay { get; set; } = new();

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public void Save() => Svc.PluginInterface.SavePluginConfig(this);
}

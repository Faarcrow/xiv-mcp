using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using XivMcp.Util;

namespace XivMcp.Windows;

internal sealed partial class ConfigWindow : Window
{
    /// <summary>XIV MCP's accent: the middle of the icon's teal-to-blue gradient, a little brighter so it reads as text.</summary>
    internal static readonly Vector4 Accent = new(0.33f, 0.78f, 0.95f, 1);
    internal static readonly Vector4 Green = new(0.42f, 0.84f, 0.42f, 1);
    internal static readonly Vector4 Red = new(0.88f, 0.42f, 0.42f, 1);
    internal static readonly Vector4 Amber = new(0.91f, 0.70f, 0.29f, 1);
    internal static readonly Vector4 Cyan = new(0.50f, 0.91f, 1.00f, 1);
    internal static readonly Vector4 Muted = new(0.62f, 0.64f, 0.70f, 1);

    private readonly Plugin plugin;
    private readonly string iconPath;
    private int portInput;
    private bool showToken;
    private string toolFilter = "";

    // Snapshots refreshed once per second (they involve IPC / file data).
    private DateTime nextRefresh = DateTime.MinValue;
    private PluginCompat.Info? compat;
    private List<(string Cache, string Character, string Entry, DateTime? Captured, bool Live)> cacheRows = [];

    public ConfigWindow(Plugin plugin) : base("XIV MCP###XivMcpConfig")
    {
        this.plugin = plugin;
        portInput = plugin.Config.Port;
        iconPath = Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName ?? "", "images", "icon.png");
        Size = new Vector2(880, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 440), MaximumSize = new Vector2(1600, 1400) };
    }

    /// <summary>Presses of this window's controls requested by press_xivmcp_control (dev builds); see <see cref="XivMcp.Ui.UiControlQueue"/>.</summary>
    public XivMcp.Ui.UiControlQueue Controls { get; } = new();

    /// <summary>Where the window was drawn last, in game client pixels (for take_screenshot); null until it was open.</summary>
    public (Vector2 Position, Vector2 Size)? Bounds { get; private set; }

    /// <summary>The job to open and scroll to on the Jobs tab (show_xivmcp_window), once it is drawn.</summary>
    private string? focusJob;


    /// <summary>Opens the window on a tab ("Connect", "Modules", "Plugins", "Third-party", "Jobs", "Info"), focusing a job or a third-party plugin.</summary>
    public void Show(string tab, string? jobId = null, string? pluginId = null)
    {
        IsOpen = true;
        BringToFront();
        selectTab = tab;
        if (jobId is not null) focusJob = jobId;
        if (pluginId is not null) ThirdParty.Focus(pluginId);
    }

    public override void Draw()
    {
        Bounds = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
        Refresh();
        DrawHeader();
        ImGui.Spacing();

        // Tabs in XIV MCP's accent rather than Dalamud's theme colour (which is close to the violet of third-party cards).
        using var tabColors = ImRaii.PushColor(ImGuiCol.Tab, Accent with { W = 0.16f })
                                    .Push(ImGuiCol.TabHovered, Accent with { W = 0.55f })
                                    .Push(ImGuiCol.TabActive, Accent with { W = 0.42f });
        using var tabs = ImRaii.TabBar("##xivmcp-tabs");
        if (!tabs) return;
        Tab(FontAwesomeIcon.Plug, "Connect", DrawConnect);
        Tab(FontAwesomeIcon.Cubes, "Modules", DrawPermissions);
        Tab(FontAwesomeIcon.PuzzlePiece, "Plugins", DrawPlugins);
        Tab(FontAwesomeIcon.UserShield, ThirdPartyTabLabel(), DrawThirdParty);
        var activeJobs = plugin.Jobs?.AllForUi().Count(j => !j.Finished) ?? 0;
        Tab(FontAwesomeIcon.Tasks, activeJobs > 0 ? $"Jobs ({activeJobs})" : "Jobs", DrawJobs);
        Tab(FontAwesomeIcon.LayerGroup, "Overlay", DrawOverlaySettings);
        Tab(FontAwesomeIcon.InfoCircle, "Info", DrawInfo);
    }

    /// <summary>A tab to bring to the front on the next frame (its first label word, e.g. "Third-party").</summary>
    private string? selectTab;

    private string? currentTab;

    // Dev builds reload on every build: remember whether the window was open and on which tab, and come back the same way.
    private static string ReopenFile => System.IO.Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "dev-window.txt");

    /// <summary>Dev plugin only: after a hot reload, reopen on the tab that was showing.</summary>
    public void RestoreAfterReload()
    {
        try
        {
            if (!Svc.PluginInterface.IsDev || !File.Exists(ReopenFile)) return;
            selectTab = File.ReadAllText(ReopenFile).Trim();
            IsOpen = true;
        }
        catch { /* only a convenience */ }
    }

    /// <summary>Dev plugin only: called on unload, remembers the open tab (or that the window was closed).</summary>
    public void RememberForReload()
    {
        try
        {
            if (!Svc.PluginInterface.IsDev) return;
            if (IsOpen && currentTab is not null) File.WriteAllText(ReopenFile, currentTab);
            else if (File.Exists(ReopenFile)) File.Delete(ReopenFile);
        }
        catch { /* only a convenience */ }
    }

    private void Tab(FontAwesomeIcon icon, string label, Action draw)
    {
        var key = label.Split(' ')[0];
        var pressed = Controls.Consume($"tab:{key}");
        var flags = selectTab == key || pressed ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (flags != ImGuiTabItemFlags.None) selectTab = null;
        using var tab = ImRaii.TabItem($"{icon.ToIconString()}  {label}###{key}", flags);
        if (!tab) return;
        currentTab = key;
        ImGui.Spacing();
        using var child = ImRaii.Child($"##{key}", new Vector2(-1, -1), false);
        draw();
    }

    /// <summary>Opens the window on the Third-party plugins tab with that plugin expanded (e.g. from the "new plugin" notification).</summary>
    public void ShowThirdParty(string pluginId)
    {
        IsOpen = true;
        BringToFront();
        selectTab = "Third-party";
        ThirdParty.Focus(pluginId);
    }

    // ---------------------------------------------------------------- header

    private void DrawHeader()
    {
        var server = plugin.Server;
        var config = plugin.Config;
        var iconSize = 64 * Ui.Scale;

        if (File.Exists(iconPath))
        {
            ImGui.Image(Svc.Textures.GetFromFile(iconPath).GetWrapOrEmpty().Handle, new Vector2(iconSize));
            ImGui.SameLine(0, 12 * Ui.Scale);
        }

        using (ImRaii.Group())
        {
            ImGui.TextColored(Accent, "XIV MCP");
            ImGui.SameLine();
            ImGui.TextColored(Muted, $"v{typeof(Plugin).Assembly.GetName().Version?.ToString(3)}  ·  Model Context Protocol server");

            var (color, text) = server.IsRunning
                ? (Green, $"Running  ·  {server.Endpoint}")
                : config.ServerEnabled ? (Red, "Not running" + (server.LastError is { } e ? $": {e}" : "")) : (Muted, "Stopped");
            IconText(FontAwesomeIcon.Circle, color);
            ImGui.SameLine();
            ImGui.TextColored(color, text);

            // Clients are tracked since the server (re)started — e.g. after a plugin reload clients show up again on their next request.
            var clients = server.Clients();
            var since = server.StartedUtc is { } s ? s.ToLocalTime().ToString("t") : "-";
            if (clients.Count == 0)
            {
                ImGui.TextColored(Muted, $"No requests since the server started at {since}");
            }
            else
            {
                var recent = clients.Where(c => DateTime.UtcNow - c.LastSeenUtc < TimeSpan.FromMinutes(10)).ToList();
                var shown = recent.Count > 0 ? recent : clients.Take(1).ToList();
                var clientText = string.Join(", ", shown.Take(2).Select(c => $"{c.Name} ({Ago(c.LastSeenUtc)})")) + (shown.Count > 2 ? $" +{shown.Count - 2}" : "");
                IconText(FontAwesomeIcon.Link, recent.Count > 0 ? Cyan : Muted);
                ImGui.SameLine();
                ImGui.TextColored(recent.Count > 0 ? Cyan : Muted, clientText);
                Tooltip($"{server.RequestCount} requests since {since}\n\n" +
                        string.Join("\n", clients.Select(c => $"{c.Name}: last request {c.LastSeenUtc.ToLocalTime():T}" + (c.EventStream ? ", listening for notifications" : ""))));
            }
        }

        // Server switch, right-aligned
        var toggleWidth = ImGui.CalcTextSize("Server").X + 50 * Ui.Scale;
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - toggleWidth);
        using (ImRaii.Group())
        {
            ImGui.TextColored(Muted, "Server");
            ImGui.SameLine();
            var enabled = config.ServerEnabled;
            if (ImGuiComponents.ToggleButton("##server", ref enabled))
            {
                config.ServerEnabled = enabled;
                config.Save();
                if (enabled) server.Start(); else server.Stop();
            }
        }
        ImGui.Separator();
    }

    // ---------------------------------------------------------------- permissions

    private void DrawPermissions() => Permissions.Draw();

    // ---------------------------------------------------------------- info

    /// <summary>The Info tab: recent activity, compatibility with other plugins, the tool list and the caches, each as a sub-tab.</summary>
    private void DrawInfo()
    {
        using var tabs = ImRaii.TabBar("##info-tabs");
        if (!tabs) return;
        SubTab(FontAwesomeIcon.History, "Recent activity", DrawActivity);
        SubTab(FontAwesomeIcon.Robot, "Compatibility", DrawCompatibility);
        SubTab(FontAwesomeIcon.Wrench, $"Tools ({plugin.Server.Tools.Count})", () => { DrawDevToolsSwitch(); DrawTools(); });
        SubTab(FontAwesomeIcon.Database, "Caches", DrawCaches);
    }

    /// <summary>Dev builds only: the switch for the developer tools (off by default; they are never offered in normal builds).</summary>
    private void DrawDevToolsSwitch()
    {
        if (!Svc.PluginInterface.IsDev) return;
        var on = plugin.Config.EnableDevTools;
        if (ImGui.Checkbox("Developer tools##dev-tools", ref on))
        {
            plugin.Config.EnableDevTools = on;
            plugin.Config.Save();
            plugin.Server.NotifyIfToolsChanged();
        }
        Tooltip("Offers press_xivmcp_control (presses XIV MCP's own buttons), capture_ui_events (records what is clicked in game " +
                "windows), rehearse_buy_item and preview_approval (shows made-up approval windows; nothing happens whatever you answer) " +
                "to your assistant. For developing XIV MCP; leave off otherwise.");
        ImGui.Separator();
    }

    private void SubTab(FontAwesomeIcon icon, string label, Action draw)
    {
        var key = label.Split(' ')[0];
        var flags = Controls.Consume($"info:{key}") ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        using var tab = ImRaii.TabItem($"{icon.ToIconString()}  {label}###info-{key}", flags);
        if (!tab) return;
        ImGui.Spacing();
        using var child = ImRaii.Child($"##info-{label.Split(' ')[0]}", new Vector2(-1, -1), false);
        draw();
    }

    /// <summary>What XIV MCP's own tools changed recently, and every call that was asked or blocked.</summary>
    private void DrawActivity()
    {
        var activity = plugin.Gate.Audit.Recent(max: 500).Where(e => e.BuiltIn).Take(50).ToList();
        if (activity.Count == 0) ImGui.TextColored(Muted, "No changes or approvals yet. Reading that's allowed isn't listed.");
        else ThirdPartyPanel.DrawAuditTable(activity, showSource: true);
        ImGui.Spacing();
        ImGui.TextColored(Muted, "Full log: pluginConfigs/XivMcp/audit.jsonl. Third-party plugins' activity is on their cards in Third-party plugins.");
    }

    /// <summary>How XIV MCP makes way for the other plugins installed (pauses, waits). Plugins that aren't installed aren't mentioned.</summary>
    private void DrawCompatibility()
    {
        if (compat is not { } c || !(c.AutoRetainer || c.YesAlready || c.TextAdvance || c.Fcch || c.WaymarkPresetPlugin))
        {
            ImGui.TextColored(Muted, "None of the plugins XIV MCP makes way for are installed. The plugins it drives are on the Plugins tab.");
            return;
        }
        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, "How XIV MCP makes way for the other plugins you have installed. The plugins it drives are on the Plugins tab.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        if (c.AutoRetainer)
            CompatRow("AutoRetainer",
                c.SuppressedByUs ? "paused while XIV MCP uses the summoning bell"
                : c.AutoRetainerBusy == true ? "busy, XIV MCP waits for it"
                : "paused automatically when XIV MCP uses the summoning bell");
        if (c.YesAlready)
            CompatRow("YesAlready", c.ClickersPausedByUs ? "paused by XIV MCP right now" : "paused automatically while XIV MCP uses retainer windows");
        if (c.TextAdvance)
            CompatRow("TextAdvance", c.ClickersPausedByUs ? "paused by XIV MCP right now" : "paused automatically while XIV MCP uses retainer windows");
        if (c.Fcch)
            CompatRow("FCCH", c.FcchBusy == true ? "busy, XIV MCP waits with item moves" : "used for free company chest transfers; item moves wait while it works");
        if (c.WaymarkPresetPlugin)
            CompatRow("WaymarkPresetPlugin", "its preset library is available, library presets are placed through it");
    }

    private static readonly (string Id, string Label)[] BellLocations =
    [
        ("lifestream", "Lifestream's preferred property"), ("inn", "Inn room"), ("fc", "Free company house"), ("home", "Private house"), ("apartment", "Apartment"),
    ];

    /// <summary>Where navigate_to goes for a summoning bell when your own place is asked for (otherwise the nearest bell).</summary>
    private void DrawBellPreference()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.Bell, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Summoning bell location");
        Tooltip("Your assistant goes to the nearest bell for quick errands. When it asks for your own place (or MappingTheRealm is not " +
                "installed and no bell is nearby), it goes here.");
        if (FitsBeside(160 * Ui.Scale)) ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(230 * Ui.Scale, PermissionsPanel.OptionsRight - ImGui.GetCursorScreenPos().X));
        var current = BellLocations.FirstOrDefault(b => b.Id == config.PreferredBellLocation).Label ?? BellLocations[0].Label;
        using var combo = ImRaii.Combo("##bell-location", current);
        if (!combo) return;
        // Without the travel plugin its "preferred property" means the inn, so it isn't offered.
        foreach (var (id, label) in BellLocations.Where(b => b.Id != "lifestream" || XivMcp.Util.Navigation.LifestreamLoaded))
            if (ImGui.Selectable(label, id == config.PreferredBellLocation))
            {
                config.PreferredBellLocation = id;
                config.Save();
            }
    }

    /// <summary>Whether XIV MCP logs the character back in by itself when a lost connection paused a job.</summary>
    private void DrawLogBackIn()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        var on = config.LogBackIn;
        if (!OptionCheckbox("Log back in when a job loses the connection", "log-back-in", ref on,
                "When the connection is lost while a job runs or waits its turn, XIV MCP logs the same character back in once the login server " +
                "answers again, and the job goes on. Not after you log out yourself. You can cancel it on the overlay or in Jobs. It needs " +
                "changes in this module on Allow: on Ask it asks first, on Deny it does nothing."))
            return;
        config.LogBackIn = on;
        config.Save();
    }

    /// <summary>Whether XIV MCP turns on the plugins a task needs (installed but off) for the task, and off again afterwards.</summary>
    private void DrawTurnOnNeededPlugins()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        var on = config.TurnOnNeededPlugins;
        if (OptionCheckbox("Turn on plugins a task needs", "turn-on-needed", ref on,
                "When a task needs a plugin you have installed but turned off (custom deliveries need Satisfier, retainers AutoRetainer, " +
                "quests Questionable, travel MappingTheRealm), XIV MCP turns it on for the task and off again a minute after the task is done. " +
                "Your plugin collections are not changed. Chat says which plugin it turned on and off."))
        {
            config.TurnOnNeededPlugins = on;
            config.Save();
        }

        var toggle = config.TogglePluginsWithoutAsking;
        if (OptionCheckbox("Turn plugins on or off and update them without asking", "toggle-without-asking", ref toggle,
                "Your AI assistant can enable and disable plugins and plugin collections, and install plugin updates (XIV MCP's own " +
                "included), without a prompt each time. Turning a plugin off can also turn off what it protects you from, so only " +
                "switch this on if you are fine with that. Reloading a plugin and changing its settings still ask."))
        {
            config.TogglePluginsWithoutAsking = toggle;
            config.Save();
        }
    }

    /// <summary>Optional gil limit above which a gil purchase asks too.</summary>
    private void DrawGilLimit()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.Coins, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Ask for gil purchases above");
        GilInputPlacement();
        var limit = config.AskAboveGil;
        if (ImGui.InputInt("gil##ask-gil", ref limit, 1000, 10000))
        {
            config.AskAboveGil = Math.Clamp(limit, 0, 999_999_999);
            config.Save();
        }
        ImGui.TextColored(Muted, config.AskAboveGil == 0 ? "0: gil purchases never ask." : $"Gil purchases above {config.AskAboveGil:N0} gil ask first.");
    }

    /// <summary>The saving that makes another world worth a market board trip.</summary>
    private void DrawMarketTravel()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.Globe, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Travel to another world's market board when it saves more than");
        GilInputPlacement();
        var gil = config.MarketTravelSavingGil;
        if (ImGui.InputInt("gil##market-travel", ref gil, 100, 1000))
        {
            config.MarketTravelSavingGil = Math.Clamp(gil, 0, 999_999_999);
            config.Save();
        }
        Tooltip("buy_from_market_board adds a world to the trip only when buying there saves more than this, over the whole list (whole " +
                "stacks, tax included), compared with the same trip without it. Once a world is on the trip, everything cheaper there is " +
                "bought there. 0 always takes the cheapest. When there are several plans you still pick one in game.");
        ImGui.TextColored(Muted, config.MarketTravelSavingGil == 0 ? "0: any saving is worth a trip."
                                                                   : $"Another world only when it saves more than {config.MarketTravelSavingGil:N0} gil.");
    }

    private uint reserveCurrency;
    private int reserveAmount;
    private string reserveFilter = "";
    private List<Shops.ReserveChoice>? reserveChoices; // read when the picker opens

    /// <summary>How much of a currency buy_item always leaves you (per currency, set only here).</summary>
    private void DrawReserves()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.PiggyBank, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Always keep");
        Tooltip("buy_item never spends these below the amount: an item that would is left out of the list. A gil amount also holds for " +
                "the market board (a plan that would go below it is not offered, and buying stops there) and for MappingTheRealm's " +
                "teleports when your assistant travels: it takes a way without them instead (the aethernet, free warps, riding), which " +
                "can be a long way around. The teleport to the World Visit aetheryte and company credit purchases do not check it.");
        // One table for the kept currencies and the row that adds one, so currency, amount and button line up in every row.
        var avail = ImGui.GetContentRegionAvail().X;
        var buttons = Math.Max(ImGui.CalcTextSize("Remove").X, ImGui.CalcTextSize("Keep it").X) + 2 * ImGui.GetStyle().FramePadding.X;
        using var table = ImRaii.Table("##reserves", 3, ImGuiTableFlags.SizingFixedFit);
        if (!table) return;
        ImGui.TableSetupColumn("Currency", ImGuiTableColumnFlags.WidthFixed, Math.Min(220 * Ui.Scale, avail * 0.5f));
        ImGui.TableSetupColumn("Keep", ImGuiTableColumnFlags.WidthFixed, Math.Min(140 * Ui.Scale, avail * 0.3f));
        ImGui.TableSetupColumn("Button", ImGuiTableColumnFlags.WidthFixed, buttons);
        foreach (var (id, amount) in config.ShopReserves.OrderBy(r => Items.Name(r.Key)).ToList())
        {
            using var rowId = ImRaii.PushId((int)id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Items.Name(id));
            ImGui.TableNextColumn();
            var keep = (int)Math.Min(amount, int.MaxValue);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputInt("##keep", ref keep, 100, 1000))
            {
                config.ShopReserves[id] = Math.Max(0, keep);
                config.Save();
            }
            ImGui.TableNextColumn();
            if (ImGui.Button("Remove", new Vector2(-1, 0)))
            {
                config.ShopReserves.Remove(id);
                config.Save();
            }
        }
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1);
        using (var combo = ImRaii.Combo("##reserve-currency", reserveCurrency == 0 ? "Pick a currency you hold" : Items.Name(reserveCurrency)))
        {
            if (combo) DrawReserveChoices(config);
            else
            {
                reserveChoices = null; // held amounts change: read them again next time
                reserveFilter = "";
            }
        }
        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputInt("##reserve-amount", ref reserveAmount, 100, 1000);
        ImGui.TableNextColumn();
        using (ImRaii.Disabled(reserveCurrency == 0))
        {
            if (ImGui.Button("Keep it", new Vector2(-1, 0)))
            {
                config.ShopReserves[reserveCurrency] = Math.Max(0, reserveAmount);
                config.Save();
                reserveCurrency = 0;
                reserveAmount = 0;
            }
        }
    }

    /// <summary>The picker's list: what shops take as payment that you hold now, filtered by what you type.</summary>
    private void DrawReserveChoices(Configuration config)
    {
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##reserve-filter", "Type to filter", ref reserveFilter, 64);
        if (reserveChoices is null)
        {
            var built = ItemUseData.Get(System.Threading.CancellationToken.None);
            if (!built.IsCompletedSuccessfully)
            {
                ImGui.TextColored(Muted, "Reading the shops…");
                return;
            }
            reserveChoices = Svc.ClientState.IsLoggedIn ? Shopping.ShopOffers.Payments(built.Result) : [];
        }
        var shown = Shops.ReserveChoices.Filter(reserveChoices, reserveFilter, config.ShopReserves.Keys);
        if (shown.Count == 0)
            ImGui.TextColored(Muted, !Svc.ClientState.IsLoggedIn ? "Log in to see what you hold." : reserveFilter.Trim().Length > 0 ? "No currency you hold matches." : "Nothing left to pick.");
        foreach (var choice in shown)
            if (ImGui.Selectable($"{choice.Name}  ({choice.Held:N0})##{choice.Id}", choice.Id == reserveCurrency))
                reserveCurrency = choice.Id;
    }

    /// <summary>A gil limit's input (140 wide, then "gil"): beside its label when it fits, else on the next line.</summary>
    private static void GilInputPlacement()
    {
        var width = 140 * Ui.Scale;
        if (FitsBeside(width + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("gil").X)) ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(width, PermissionsPanel.OptionsRight - ImGui.GetCursorScreenPos().X - ImGui.CalcTextSize("gil").X));
    }

    /// <summary>
    /// An option's checkbox whose label wraps inside the card instead of running past its edge (an ImGui checkbox label never
    /// wraps). Clicking the label toggles it too, and both show <paramref name="tooltip"/>.
    /// </summary>
    internal static bool OptionCheckbox(string label, string id, ref bool value, string tooltip)
    {
        var changed = ImGui.Checkbox($"##{id}", ref value);
        Tooltip(tooltip);
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.TextUnformatted(label);
        if (ImGui.IsItemClicked())
        {
            value = !value;
            changed = true;
        }
        Tooltip(tooltip);
        return changed;
    }

    /// <summary>Where an option's row goes on under an <see cref="OptionCheckbox"/>: in line with its label.</summary>
    internal static float OptionIndent => ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;

    /// <summary>Whether something <paramref name="width"/> wide still fits beside the last item, before the edge of a card's options.</summary>
    internal static bool FitsBeside(float width) =>
        ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= PermissionsPanel.OptionsRight;

    /// <summary>The market value of sold items above which XIV MCP asks before it closes the shop or dismisses the retainer holding their buyback.</summary>
    private void DrawBuybackLimit()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.Undo, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Ask before losing buyback worth more than");
        GilInputPlacement();
        var limit = config.AskBeforeLosingBuybackAboveGil;
        if (ImGui.InputInt("gil##ask-buyback", ref limit, 1000, 10000))
        {
            config.AskBeforeLosingBuybackAboveGil = Math.Clamp(limit, 0, 999_999_999);
            config.Save();
        }
        Tooltip("Items sold to a merchant can be bought back until the shop closes; items a retainer sold, until the retainer is dismissed. " +
                "Before XIV MCP closes the shop or dismisses the retainer, it asks you when what it sold there is worth more than this on " +
                "the market board, or when the value is unknown. Closing a shop yourself never asks.");
        ImGui.TextColored(Muted, config.AskBeforeLosingBuybackAboveGil == 0
            ? "0: never asks, buyback is given up without a question."
            : $"Asks when sold items worth more than {config.AskBeforeLosingBuybackAboveGil:N0} gil (or of unknown value) would be lost.");
    }

    /// <summary>Gold Saucer options: whether the Fashion Report and the Jumbo Cactpot use a Gold Saucer VIP Card first.</summary>
    private void DrawGoldSaucerOptions()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        var vip = config.FashionReportVipCard;
        if (OptionCheckbox("Use a Gold Saucer VIP Card for the Fashion Report", "fr-vip", ref vip,
                "Right before presenting to the Masked Rose, XIV MCP uses a Gold Saucer VIP Card from your bags, unless its bonus is already active. " +
                "The card raises the MGP the Fashion Report pays."))
        {
            config.FashionReportVipCard = vip;
            config.Save();
        }

        var jumboVip = config.JumboCactpotVipCard;
        if (OptionCheckbox("Use a Gold Saucer VIP Card for the Jumbo Cactpot", "jc-vip", ref jumboVip,
                "Right before talking to the Jumbo Cactpot Cashier, who pays out last week's prizes, XIV MCP uses a Gold Saucer VIP Card from " +
                "your bags, unless its bonus is already active. The card raises the MGP the prizes pay."))
        {
            config.JumboCactpotVipCard = jumboVip;
            config.Save();
        }

        var discard = config.FashionReportDiscard;
        if (OptionCheckbox("Discard cheap pieces bought for the Fashion Report", "fr-discard", ref discard,
                "After the Masked Rose judged, XIV MCP puts your gearset back on and throws away the pieces the Fashion Report job bought " +
                "(from a vendor or the market board) that are worth at most this much: the vendor price, otherwise the market price. " +
                "Pieces you had before, or took from a retainer, the glamour dresser or the armoire, are never discarded."))
        {
            config.FashionReportDiscard = discard;
            config.Save();
        }
        if (!discard) return;
        // The amount goes under the checkbox's label: beside a label that can wrap, it would sit at the label's top right.
        using var indent = ImRaii.PushIndent(OptionIndent, false);
        ImGui.SetNextItemWidth(110 * Ui.Scale);
        var max = config.FashionReportDiscardMaxValue;
        if (ImGui.InputInt("gil at most##fr-discard-max", ref max, 500, 5000))
        {
            config.FashionReportDiscardMaxValue = Math.Clamp(max, 0, 10_000_000);
            config.Save();
        }
    }

    /// <summary>Pause between item moves: random within a range (default 500-800 ms) or an exact value.</summary>
    private void DrawMoveDelay()
    {
        var config = plugin.Config;
        ImGui.Spacing();
        IconText(FontAwesomeIcon.Hourglass, Muted);
        ImGui.SameLine();
        ImGui.TextUnformatted("Pause between moves");
        ImGui.SameLine();
        var random = config.MoveDelayRandom;
        if (ImGuiComponents.ToggleButton("##delay-random", ref random))
        {
            config.MoveDelayRandom = random;
            config.Save();
        }
        ImGui.SameLine();
        ImGui.TextColored(Muted, random ? "random" : "fixed");
        Tooltip("Random: every pause is picked anew between the two values, so moves don't follow a fixed rhythm.\nFixed: always exactly the same pause.");

        ImGui.SetNextItemWidth(Math.Min(260 * Ui.Scale, PermissionsPanel.OptionsRight - ImGui.GetCursorScreenPos().X - ImGui.CalcTextSize("ms").X));
        if (random)
        {
            int min = config.MoveDelayMinMs, max = config.MoveDelayMaxMs;
            if (ImGui.DragIntRange2("ms##delay-range", ref min, ref max, 5f, Configuration.MoveDelayLimitMin, Configuration.MoveDelayLimitMax, "min %d", "max %d"))
            {
                config.MoveDelayMinMs = Math.Clamp(Math.Min(min, max), Configuration.MoveDelayLimitMin, Configuration.MoveDelayLimitMax);
                config.MoveDelayMaxMs = Math.Clamp(Math.Max(min, max), Configuration.MoveDelayLimitMin, Configuration.MoveDelayLimitMax);
                config.Save();
            }
        }
        else
        {
            var exact = config.MoveDelayMs;
            if (ImGui.InputInt("ms##delay-exact", ref exact, 10, 100))
            {
                config.MoveDelayMs = Math.Clamp(exact, Configuration.MoveDelayLimitMin, Configuration.MoveDelayLimitMax);
                config.Save();
            }
        }
        if (FitsBeside(ImGui.CalcTextSize("Default").X + 2 * ImGui.GetStyle().FramePadding.X)) ImGui.SameLine();
        if (ImGui.SmallButton("Default")) { config.MoveDelayRandom = true; config.MoveDelayMinMs = 500; config.MoveDelayMaxMs = 800; config.Save(); }
        Tooltip("Random between 500 and 800 ms");
        ImGui.TextColored(Muted, $"Drag or Ctrl+click to type exact values ({Configuration.MoveDelayLimitMin}-{Configuration.MoveDelayLimitMax} ms).");
    }

    /// <summary>The glamour plate XIV MCP may write looks to (edit_glamour_plate).</summary>
    private void DrawGlamourPlateChoice()
    {
        var config = plugin.Config;
        static string Label(int plate) => plate == 0 ? "An empty one" : $"Plate {plate}";
        ImGui.TextUnformatted("Glamour plate XIV MCP may use");
        if (FitsBeside(120 * Ui.Scale)) ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(160 * Ui.Scale, PermissionsPanel.OptionsRight - ImGui.GetCursorScreenPos().X));
        using (var combo = ImRaii.Combo("##glamour-plate", Label(config.GlamourPlateForXivMcp)))
        {
            if (combo)
                for (var plate = 0; plate <= XivMcp.Fashion.GlamourPlates.Count; plate++)
                    if (ImGui.Selectable(Label(plate), plate == config.GlamourPlateForXivMcp))
                    {
                        config.GlamourPlateForXivMcp = plate;
                        config.Save();
                    }
        }
        Tooltip("Where XIV MCP puts looks from your glamour dresser or armoire (edit_glamour_plate), for example for the Fashion Report. " +
                "\"An empty one\" takes the plate XIV MCP wrote before while it still holds what XIV MCP put there, else the last empty plate, " +
                "counting down from 20. When no plate is empty, XIV MCP asks you in game before it overwrites plate 20. A plate you choose here " +
                "is written without asking.");
    }

    private static void CompatRow(string name, string state)
    {
        IconText(FontAwesomeIcon.Check, Green);
        ImGui.SameLine();
        ImGui.TextUnformatted(name);
        ImGui.SameLine(150 * Ui.Scale);
        ImGui.TextColored(Muted, state);
    }

    // ---------------------------------------------------------------- caches

    private void DrawCaches()
    {
        var config = plugin.Config;
        ImGui.PushTextWrapPos();
        ImGui.TextColored(Muted, "Some data is only sent by the game in certain places. XIV MCP remembers it so assistants can use it anywhere, " +
                                 "and tells them how old it is and how to refresh it.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        var hours = config.CacheStaleHours;
        ImGui.SetNextItemWidth(220 * Ui.Scale);
        if (ImGui.SliderInt("Suggest refresh after (hours)", ref hours, 1, 168))
        {
            config.CacheStaleHours = hours;
            config.Save();
        }
        ImGui.Spacing();

        if (cacheRows.Count == 0)
        {
            ImGui.TextColored(Muted, "Nothing cached yet. Open the voyage control panel in your FC workshop, or a retainer at a summoning bell.");
            return;
        }

        using var table = ImRaii.Table("##caches", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        ImGui.TableSetupColumn("Data", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch, 1.6f);
        ImGui.TableSetupColumn("Age", ImGuiTableColumnFlags.WidthStretch, 0.9f);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch, 0.9f);
        ImGui.TableHeadersRow();
        foreach (var row in cacheRows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            IconText(row.Cache switch { "submersibles" => FontAwesomeIcon.Ship, "retainers" => FontAwesomeIcon.Bell, "glamour" => FontAwesomeIcon.Tshirt, "progress" => FontAwesomeIcon.Trophy, _ => FontAwesomeIcon.Archive }, Muted);
            ImGui.SameLine();
            ImGui.TextUnformatted(row.Entry);
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, row.Character);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Live ? "—" : row.Captured is { } t ? CacheFreshness.FormatAge(DateTime.UtcNow - t) : "—");
            ImGui.TableNextColumn();
            var stale = row.Captured is not { } c || DateTime.UtcNow - c > CacheFreshness.StaleAfter;
            if (row.Live) ImGui.TextColored(Cyan, "live from game");
            else ImGui.TextColored(row.Captured is null ? Muted : stale ? Amber : Green, row.Captured is null ? "not captured" : stale ? "stale" : "snapshot");
        }
    }

    // ---------------------------------------------------------------- tools

    private void DrawTools()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter", "Filter tools…", ref toolFilter, 64);
        ImGui.Spacing();

        using var table = ImRaii.Table("##tools", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        ImGui.TableSetupColumn("Tool", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn("Access", ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthStretch, 1.0f);
        ImGui.TableSetupColumn("What it does", ImGuiTableColumnFlags.WidthStretch, 3.2f);
        ImGui.TableHeadersRow();

        foreach (var tool in plugin.Server.Tools.OrderBy(t => t.ReadOnly ? 0 : 1).ThenBy(t => t.Name))
        {
            if (toolFilter.Length > 0 && !tool.Name.Contains(toolFilter, StringComparison.OrdinalIgnoreCase) &&
                !tool.Description.Contains(toolFilter, StringComparison.OrdinalIgnoreCase)) continue;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (Ui.MonoFont()) ImGui.TextUnformatted(tool.Name);
            ImGui.TableNextColumn();
            if (tool.ReadOnly) ImGui.TextColored(Green, "read");
            else ImGui.TextColored(tool.Destructive ? Red : Amber, tool.Destructive ? "writes files" : "acts in game");
            ImGui.TableNextColumn();
            ImGui.TextColored(tool.Provider.Trust == XivMcp.Mcp.ProviderTrust.ThirdParty ? Amber : Muted, SourceOf(tool));
            ImGui.TableNextColumn();
            var summary = XivMcp.Mcp.ToolSummaries.For(tool.Name) ?? XivMcp.Mcp.ToolText.FirstSentence(tool.Description);
            ImGui.PushTextWrapPos();
            ImGui.TextColored(Muted, summary);
            ImGui.PopTextWrapPos();
            DescriptionTooltip(tool.Description);
        }
    }

    // ---------------------------------------------------------------- helpers

    private void Refresh()
    {
        if (DateTime.UtcNow < nextRefresh) return;
        nextRefresh = DateTime.UtcNow.AddSeconds(1);
        try { compat = plugin.Compat.GetInfo(); } catch { compat = null; }
        cacheRows = plugin.Caches.All
            .SelectMany(c => c.Entries().Select(e => (c.Id, e.Character, e.Entry ?? c.Title, e.CapturedUtc, e.Live)))
            .OrderBy(r => r.Character).ThenBy(r => r.Item3)
            .ToList();
    }

    private static string Ago(DateTime utc)
    {
        var age = DateTime.UtcNow - utc;
        return age.TotalSeconds < 60 ? "just now" : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min ago" : $"{(int)age.TotalHours} h ago";
    }

    internal static void Section(FontAwesomeIcon icon, string title)
    {
        IconText(icon, Accent);
        ImGui.SameLine();
        ImGui.TextColored(Accent, title);
    }

    internal static void IconText(FontAwesomeIcon icon, Vector4 color)
    {
        using var font = Ui.IconFont();
        ImGui.TextColored(color, icon.ToIconString());
    }

    /// <summary>
    /// A tool description as a formatted tooltip: the summary first, then the details, bullets, and requirements set apart in muted
    /// text (see <see cref="XivMcp.Mcp.ToolText.Paragraphs"/>). <paramref name="footer"/> is added as a last muted paragraph.
    /// </summary>
    internal static void DescriptionTooltip(string description, string? footer = null, string? intro = null)
    {
        if (!ImGui.IsItemHovered()) return;
        using var tt = ImRaii.Tooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 30);
        var previous = (XivMcp.Mcp.ToolText.BlockKind?)null;
        if (intro is not null)
        {
            ImGui.TextColored(Muted, intro);
            ImGui.Dummy(new Vector2(0, ImGui.GetFontSize() * 0.2f));
        }
        foreach (var block in XivMcp.Mcp.ToolText.Paragraphs(description))
        {
            // A gap between paragraphs; bullets that follow each other stay together.
            if (previous is not null && !(previous == XivMcp.Mcp.ToolText.BlockKind.Bullet && block.Kind == XivMcp.Mcp.ToolText.BlockKind.Bullet))
                ImGui.Dummy(new Vector2(0, ImGui.GetFontSize() * 0.35f));
            switch (block.Kind)
            {
                case XivMcp.Mcp.ToolText.BlockKind.Summary:
                    ImGui.TextColored(Accent, block.Text);
                    break;
                case XivMcp.Mcp.ToolText.BlockKind.Bullet:
                    ImGui.Bullet();
                    ImGui.SameLine();
                    ImGui.TextUnformatted(block.Text);
                    break;
                case XivMcp.Mcp.ToolText.BlockKind.Requirement:
                    ImGui.TextColored(Muted, block.Text);
                    break;
                default:
                    ImGui.TextUnformatted(block.Text);
                    break;
            }
            previous = block.Kind;
        }
        if (footer is not null)
        {
            ImGui.Dummy(new Vector2(0, ImGui.GetFontSize() * 0.35f));
            ImGui.TextColored(Muted, footer);
        }
        ImGui.PopTextWrapPos();
    }

    internal static void Tooltip(string text)
    {
        if (!ImGui.IsItemHovered()) return;
        using var tt = ImRaii.Tooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 32);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

}

using System;
using System.Threading.Tasks;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using XivMcp.Mcp;
using XivMcp.Tools;
using XivMcp.Util;
using XivMcp.Windows;

namespace XivMcp;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/xivmcp";

    private readonly WindowSystem windows = new("XivMcp");
    private readonly ConfigWindow configWindow;
    private readonly OverlayWindow overlayWindow;
    internal OverlayWindow Overlay => overlayWindow;
    private readonly ConsentWindow consentWindow;
    private readonly WorkshopTracker workshop;
    private readonly RetainerTracker retainers;
    private readonly GlamourTracker glamour;
    private readonly ProgressTracker progress;
    private readonly StorageTracker storage;
    private readonly SalesTracker sales;
    private readonly GameLocaleReader locale;
    private readonly ConnectionWatch connection;
    private readonly CharacterRoster roster;
    private JobManager? jobs;
    internal JobManager? Jobs => jobs;
    private readonly PluginWakeUp wakeUp;
    private readonly PluginCompat compat;
    private readonly IDisposable setAside;
    private readonly CacheRegistry caches;
    private readonly XivMcp.Api.PluginApi pluginApi;
    internal XivMcp.Api.PluginApi PluginApi => pluginApi;
    private readonly ConfigPolicyStore policyStore;
    private readonly GameProbe probe;
    private readonly ChatSecurityNotifier notifier;
    private readonly XivMcp.Permissions.ToolGate gate;
    internal XivMcp.Permissions.ToolGate Gate => gate;
    internal XivMcp.Permissions.IPolicyStore Policies => policyStore;
    internal GameProbe Probe => probe;
    private readonly PluginDecisions decisions;
    internal PluginDecisions Decisions => decisions;

    internal static Plugin? Instance { get; private set; }

    public Configuration Config { get; }
    public McpServer Server { get; }
    internal CacheRegistry Caches => caches;
    internal PluginCompat Compat => compat;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        Instance = this;
        pluginInterface.Create<Svc>();
        CoreLog.Information = m => Svc.Log.Information(m);
        CoreLog.Warning = m => Svc.Log.Warning(m);
        CoreLog.Error = m => Svc.Log.Error(m);
        if (pluginInterface.GetPluginConfig() is Configuration saved)
        {
            Config = saved;
            if (Config.Migrate()) Config.Save();
            Config.Overlay.Normalize();
        }
        else
        {
            // First start: persist right away so the generated access token stays the same across game restarts.
            Config = new Configuration();
            Config.Save();
        }

        workshop = new WorkshopTracker();
        retainers = new RetainerTracker();
        glamour = new GlamourTracker();
        progress = new ProgressTracker();
        storage = new StorageTracker();
        sales = new SalesTracker();
        locale = new GameLocaleReader();
        connection = new ConnectionWatch();
        roster = new CharacterRoster();
        compat = new PluginCompat();
        setAside = XivMcp.Tools.QuestionableTools.WatchSetAside();
        caches = new CacheRegistry();
        caches.Add(workshop);
        caches.Add(retainers);
        caches.Add(glamour);
        caches.Add(progress);
        caches.Add(storage);

        var tools = CharacterTools.Create()
            .Concat(InventoryTools.Create(retainers))
            .Concat(UnlockTools.Create())
            .Concat(WorldTools.Create(retainers))
            .Concat(GameDataTools.Create())
            .Concat(PluginTools.Create(Config))
            .Concat(VoyageTools.Create(workshop))
            .Concat(InventoryActionTools.Create(Config))
            .Concat(RetainerTools.Create(Config, retainers, compat))
            .Concat(InteractionTools.Create(Config, compat))
            .Concat(ActionMacroTools.Create(Config))
            .Concat(WaymarkTools.Create(Config))
            .Concat(CollectionTools.Create(glamour))
            .Concat(FcChestTools.Create(Config))
            .Concat(GilTools.Create(Config, compat))
            .Concat(SubmarineTools.Create(Config))
            .Concat(TradeTools.Create())
            .Concat(NavigationTools.Create(Config))
            .Concat(CraftGatherTools.Create(Config))
            .Concat(ItemSourceTools.Create(Config))
            .Concat(ItemUseTools.Create(Config))
            .Concat(FishingTools.Create(Config))
            .Concat(ShopTools.Create(Config, compat))
            .Concat(VendorTools.Create(Config, compat))
            .Concat(ShopTools.ApprovalTools(Config))
            .Concat(VentureTools.Create(Config, retainers, compat))
            .Concat(CollectableTools.Create(Config, compat, () => jobs!))
            .Concat(GrandCompanyTools.Create(Config, () => jobs!))
            .Concat(TimerTools.Create())
            .Concat(ChallengeLogTools.Create())
            .Append(VentureTools.RecallTool(Config, compat, retainers))
            .Append(VentureTools.CollectTool(Config, compat))
            .Concat(CraftPlanTools.Create(Config, retainers))
            .Concat(LongRunningTools.Create(Config))
            .Concat(DutyTools.Create(Config, () => jobs!, CallingClient))
            .Concat(GearsetTools.Create(Config))
            .Append(HuntingTools.FarmMonsterDropsTool(Config))
            .Concat(MarketTools.Create(Config, retainers, sales, compat))
            .Concat(LoginTools.Create(Config, roster, () => jobs!, CallingClient))
            .Concat(WindowInspectTools.Create())
            .Concat(CacheTools.Create(caches))
            .Append(SelfTest.Tool())
            .Concat(JobTools.Create(() => jobs!, CallingClient))
            .Concat(MapTools.Create(() => jobs!, CallingClient))
            .Concat(DyeTools.Create())
            .Concat(MeldTools.Create())
            .Concat(DesynthTools.Create())
            .Concat(ReductionTools.Create(Config))
            .Concat(DiscardTools.Create(Config))
            .Concat(MarketBoardTools.Create(Config))
            .Concat(FashionTools.Create(Config, retainers, glamour, () => jobs!, CallingClient))
            .Concat(SaucyTools.Create(Config, () => jobs!, CallingClient))
            .Concat(FeeshTools.Create(() => jobs!, CallingClient))
            .Concat(ObtainTools.Create(Config, retainers, () => jobs!, CallingClient))
            .Concat(QuestionableTools.Create(() => jobs!, CallingClient))
            .Concat(OceanFishingTools.Create(() => jobs!, CallingClient))
            .Concat(CustomDeliveryTools.Create(Config, () => jobs!, CallingClient))
            .Concat(XivMcpWindowTools.Create(() => configWindow, () => overlayWindow, () => jobs, pluginInterface.IsDev, () => Config.EnableDevTools))
            .ToList();
        // Tools that drive one other plugin belong to that plugin's integration (same provider + capability contract as third-party tools).
        // With "Turn on plugins a task needs", a plugin that is installed but off counts too: it is turned on when its tool runs.
        wakeUp = new PluginWakeUp(Config, () => jobs?.AnyActive == true);
        tools = XivMcp.Integrations.IntegrationCatalog.Apply(tools, wakeUp.Usable).Select(wakeUp.Wrap).ToList();
        var registry = new ToolRegistry(tools);

        // Third-party tools: policy per capability, in-game approval, side-effect checks and an audit log.
        policyStore = new ConfigPolicyStore(Config);
        probe = new GameProbe();
        notifier = new ChatSecurityNotifier();
        var audit = new XivMcp.Permissions.AuditLog(500, AuditFile.Append);
        foreach (var e in AuditFile.ReadRecent(500)) audit.AddRestored(e);
        gate = new XivMcp.Permissions.ToolGate(policyStore, new ConsentApprovalGate(), probe, audit, notifier);
        Consent.Gate = gate; // questions during a call keep their session answers with the gate's, cleared with them
        registry.AddOrReplace(GuideTools.Create(() => registry, () => gate));
        Buyback.Start(Config);
        MappingTheRealmBridge.GilReserve = () => Config.ShopReserves.TryGetValue(1, out var gil) && gil > 0 ? (int)Math.Min(gil, int.MaxValue) : null;

        CharacterState.Instance = new CharacterState(Config, compat);
        jobs = new JobManager(registry, gate, () => roster.CurrentAccount, compat, connection, CharacterState.Instance, () => Config.LogBackIn);
        caches.Add(jobs);
        Items.Warm();
        _ = GatheringData.Warm();
        _ = CraftPlanner.Warm();
        System.Threading.Tasks.Task.Run(() =>
        {
            SkillInstaller.RefreshAll(Config); // the how-to skill folders follow this version's guide
            AppInstaller.WriteBridge(); // the copy apps in WSL start
        });
        Approvals.AbandonWaiting(); // questions from before a crash are gone and can't be answered any more
        // A crash during a quest job the player watched can leave XIV MCP's Questionable profile on and in its list.
        Svc.Framework.RunOnFrameworkThread(XivMcp.Tools.QuestionableTools.EndStory);
        foreach (var t in tools) t.ParsedSchema(); // logs any tool whose input schema is not valid JSON, right at startup
        Server = new McpServer(registry, gate, Config, caches, () => roster.CurrentAccount);
        // Several game clients on one PC: each account has its own port and its own jobs. The roster raises these under its lock,
        // so the handlers run on the thread pool (the job manager reads the account under its own lock).
        roster.AccountChanged += _ => { if (Config.ServerEnabled) Server.OnAccountChanged(); };
        roster.AccountsMerged += (from, to) => System.Threading.Tasks.Task.Run(() =>
        {
            PortStore.Rename(from, to);
            jobs.RenameOwner(from, to);
        });
        pluginApi = new XivMcp.Api.PluginApi(registry, policyStore, gate, () => jobs);
        decisions = new PluginDecisions(registry, policyStore, gate, () => Server.NotifyIfToolsChanged());
        var announcer = new RegistrationNotifier(decisions, policyStore, id => configWindow?.ShowThirdParty(id));
        decisions.ChangedSinceShown = announcer.Registered;
        pluginApi.Registered += announcer.Registered;

        configWindow = new ConfigWindow(this);
        windows.AddWindow(configWindow);
        configWindow.RestoreAfterReload();
        consentWindow = new ConsentWindow();
        windows.AddWindow(consentWindow);
        // After the settings window: both press controls through its queue, whose frame starts in the overlay's Update.
        overlayWindow = new OverlayWindow(this, configWindow);
        windows.AddWindow(overlayWindow);
        pluginInterface.UiBuilder.Draw += DrawWindows;
        pluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;
        pluginInterface.UiBuilder.OpenMainUi += configWindow.Toggle;

        Svc.Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the XIV MCP settings · /xivmcp selftest → run the live self-test and print the results in chat.",
        });

        if (Config.ServerEnabled) Server.Start();
        pluginApi.AnnounceReady(); // plugins that loaded before us register their tools now
    }

    /// <summary>
    /// The client a job started by the tool call running now belongs to: with several clients connected, the last one to connect is
    /// not necessarily the caller, and a plugin's job keeps its jobs.
    /// </summary>
    private string? CallingClient() => XivMcp.Permissions.CallScope.JobClient(Server?.LastClient);

    private void OnCommand(string command, string arguments)
    {
        if (!arguments.Trim().Equals("selftest", StringComparison.OrdinalIgnoreCase))
        {
            configWindow.Toggle();
            return;
        }
        if (SelfTest.Running) return;
        Svc.Chat.Print("[XIV MCP] Running the self-test…");
        _ = Task.Run(async () =>
        {
            var results = await SelfTest.RunAsync(this).ConfigureAwait(false);
            await Svc.Framework.RunOnFrameworkThread(() => SelfTest.PrintToChat(results)).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// XIV MCP's windows write numbers, dates and times as the game does (<see cref="Locale.GameLocale"/>), not as Windows' regional
    /// settings would: .NET's own formatting in them follows it too. Restored after, so the game and other plugins keep theirs.
    /// </summary>
    private void DrawWindows()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = Locale.GameLocale.Current.Culture;
        try { windows.Draw(); }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    public void Dispose()
    {
        UiEventRecorder.Dispose();
        Svc.Commands.RemoveHandler(Command);
        Svc.PluginInterface.UiBuilder.Draw -= DrawWindows;
        Svc.PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        Svc.PluginInterface.UiBuilder.OpenMainUi -= configWindow.Toggle;
        Approvals.AbandonWaiting(); // their questions close now unanswered, not declined by the player
        Consent.DeclineAll(XivMcp.Permissions.PromptEnd.Stopped);
        Consent.Gate = null;
        Buyback.Stop();
        configWindow.RememberForReload();
        windows.RemoveAllWindows();
        XivMcp.Windows.LumiArt.Dispose();
        pluginApi.Dispose();
        probe.Dispose();
        // Before the jobs stop: a delivery's own cleanup runs on the framework, which may not run again now.
        SatisfierBridge.RestoreTurnInLimits();
        jobs?.Dispose();
        // After the jobs: a story the player watches puts Questionable back on their own profile and lets TextAdvance go on.
        XivMcp.Tools.QuestionableTools.EndStory();
        wakeUp.Dispose();
        Server.Dispose();
        workshop.Dispose();
        retainers.Dispose();
        glamour.Dispose();
        progress.Dispose();
        storage.Dispose();
        sales.Dispose();
        locale.Dispose();
        connection.Dispose();
        roster.Dispose();
        compat.Dispose();
        setAside.Dispose();
        CharacterState.Instance = null;
        Instance = null;
    }
}

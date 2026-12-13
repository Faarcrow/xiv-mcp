using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using XivMcp.Connect;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Windows;

/// <summary>
/// The Connect tab: one form sets an AI app up (which app, where it runs, one project or all projects, the how-to skill), then the
/// list of what is set up, how to do it by hand, and the server's address and access token.
/// </summary>
internal sealed partial class ConfigWindow
{
    private const string CostsPage = "https://individualgather.github.io/xiv-mcp/docs/user/costs/";

    /// <summary>The app behind a live session's name (clientInfo), for display only: never for permissions.</summary>
    private static string? AppOfClient(string name)
    {
        bool Has(string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has("claude-code")) return "claude";
        if (Has("claude")) return "claude-desktop";
        if (Has("codex")) return "codex";
        if (Has("visual studio code") || Has("vscode")) return "vscode";
        if (Has("copilot")) return "copilot";
        if (Has("cursor")) return "cursor";
        if (Has("grok")) return "grok";
        if (Has("opencode")) return "opencode";
        if (Has("lm studio") || Has("lmstudio") || Has("bionic")) return "lmstudio";
        return null;
    }

    /// <summary>Outcomes of the buttons, by key ("setup", "row:&lt;n&gt;", "claude-desktop", "lmstudio", "skill", "folder").</summary>
    private readonly ConcurrentDictionary<string, AppInstaller.Outcome> outcomes = new();

    private readonly ConcurrentDictionary<string, bool> busy = new();
    private readonly FileDialogManager folderDialog = new();

    /// <summary>
    /// What the tab shows about this PC: the apps installed on Windows, setups found in all-projects files, each setup's state, the
    /// Claude Desktop extension, LM Studio, Node.js. Gathered off the framework thread every few seconds while the tab shows
    /// (<see cref="Gather"/>), since it reads the registry and the apps' files; Draw only reads this.
    /// </summary>
    private sealed record ConnectFacts(
        bool Ready, IReadOnlyDictionary<string, bool?> Found, IReadOnlyList<AppSetupRecord> Discovered,
        IReadOnlyDictionary<AppSetupRecord, EntryState> States, bool ClaudeDesktopSetUp, bool OpensInstallScreen,
        bool LmStudioSetUp, bool IsBionic, string LmStudioTarget, string? WindowsNode)
    {
        public static readonly ConnectFacts None = new(false, new Dictionary<string, bool?>(), [], new Dictionary<AppSetupRecord, EntryState>(),
                                                        false, false, false, false, "", null);
    }

    private volatile ConnectFacts facts = ConnectFacts.None;
    private Task? gathering;
    private DateTime nextGather = DateTime.MinValue;

    /// <summary>Set by a button's work when it is done: the facts are gathered again on the next frame.</summary>
    private volatile bool gatherSoon;

    /// <summary>The by-hand panel's config file for the form's app, place and folder (finding it reads the folder).</summary>
    private sealed record ByHandFile(string Key, string? File);

    private volatile ByHandFile? byHandFile;
    private Task? byHandLookup;

    private float textLeft, textWidth;

    /// <summary>"Prefer to do it yourself?" is open: closed again whenever the tab opens or the form changes.</summary>
    private bool byHandOpen;
    private int lastConnectFrame = -10;

    private void DrawConnect()
    {
        var frame = ImGui.GetFrameCount();
        if (frame - lastConnectFrame > 1) byHandOpen = false; // the tab was not showing last frame
        lastConnectFrame = frame;
        var config = plugin.Config;
        var server = plugin.Server;
        var endpoint = server.Endpoint;
        var token = config.RequireToken ? config.Token : null;
        textLeft = ImGui.GetCursorPosX();
        textWidth = Math.Min(ImGui.GetContentRegionAvail().X, 660 * Ui.Scale);
        if ((gatherSoon || DateTime.UtcNow >= nextGather) && gathering is not { IsCompleted: false })
        {
            gatherSoon = false;
            nextGather = DateTime.UtcNow.AddSeconds(5);
            var setups = config.Setups.ToList(); // the settings are read on the framework thread
            gathering = Task.Run(() => Gather(setups, endpoint, token));
        }
        folderDialog.Draw();

        Heading("Set up an AI app");
        DrawForm(config, endpoint, token);
        Gap(10);
        ImGui.Separator();
        Gap(6);
        Heading("Your setups");
        DrawSetups(config, server, endpoint, token);
        Gap(10);
        DrawServerAndToken(endpoint);
        Gap(6);
        ImGui.TextColored(Muted, "AI apps use your plan's tokens for every request.");
        ImGui.SameLine();
        if (ImGui.SmallButton("About costs") | Controls.Consume("connect:costs")) Dalamud.Utility.Util.OpenLink(CostsPage);
    }

    /// <summary>
    /// Gathers <see cref="ConnectFacts"/> off the framework thread. WSL distros are asked whether they run first: a running distro with
    /// setups is looked into (that starts nothing), a stopped one is never touched and its setups stay unchecked.
    /// </summary>
    private async Task Gather(List<AppSetupRecord> setups, string endpoint, string? token)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await WslState.Check();
            var hosts = AppInstaller.Hosts;
            foreach (var choice in hosts.Where(h => h.IsWsl && h.Running && setups.Any(s => s.Host == h.Id)))
                await AppInstaller.Read(choice);
            var onWindows = hosts[0].Id == AppHost.WindowsId;
            var node = onWindows ? AppInstaller.FindWindowsNode() : null;
            var discovered = AppInstaller.Discover(setups);
            var states = new Dictionary<AppSetupRecord, EntryState>(ReferenceEqualityComparer.Instance);
            foreach (var setup in setups.Concat(discovered))
            {
                if (AppInstaller.HostById(setup.Host) is not { } choice || AppInstaller.EntryFor(choice, endpoint, token, node, out _) is not { } expected) continue;
                if (AppInstaller.StateOf(setup, expected) is { } state) states[setup] = state;
            }
            var bionic = onWindows && ClientInstaller.IsBionic;
            facts = new ConnectFacts(true, AppSetups.Apps.ToDictionary(a => a.Id, a => onWindows ? ClientInstaller.Found(a.Id) : null), discovered, states,
                                     onWindows && ClientInstaller.IsConnected("claude-desktop", endpoint), onWindows && ClientInstaller.OpensInstallScreen,
                                     onWindows && ClientInstaller.IsConnected("lmstudio", endpoint), bionic,
                                     bionic ? ClientInstaller.BionicConfigPath : ClientInstaller.LmStudioConfigPath, node);
        }
        catch (Exception ex) { Svc.Log.Warning(ex, "[MCP] The Connect tab could not check the setups."); }
        if (watch.ElapsedMilliseconds > 2000) Svc.Log.Debug($"[MCP] The Connect tab's checks took {watch.ElapsedMilliseconds} ms.");
    }

    /// <summary>
    /// Runs a button's work off the framework thread (it reads and writes files); its outcome shows under the button, and the facts are
    /// gathered again after it. A press while it runs does nothing.
    /// </summary>
    private void Act(string key, Func<Task<AppInstaller.Outcome>> work)
    {
        if (!busy.TryAdd(key, true)) return;
        outcomes.TryRemove(key, out _);
        _ = Task.Run(async () =>
        {
            try { outcomes[key] = await work(); }
            catch (Exception ex) { outcomes[key] = new(false, ex.Message); }
            finally { busy.TryRemove(key, out _); gatherSoon = true; }
        });
    }

    private void Act(string key, Func<ClientInstaller.Result> work) => Act(key, () => Task.FromResult(Out(work())));

    // ---------------------------------------------------------------- the form

    private float LabelWidth => 130 * Ui.Scale;

    private void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        ImGui.SameLine(textLeft + LabelWidth);
    }

    /// <summary>The form changed: the outcomes under it were about what it said before.</summary>
    private void ClearOutcomes()
    {
        foreach (var key in new[] { "setup", "folder", "gitignore" }) outcomes.TryRemove(key, out _);
    }

    /// <summary>Saves a change to the form, and clears what was shown about what it said before.</summary>
    private void FormChanged(Configuration config)
    {
        config.Save();
        ClearOutcomes();
        byHandOpen = false;
    }

    private void DrawForm(Configuration config, string endpoint, string? token)
    {
        // App: every app can be picked by the dev tool (app:<id>), drawn or not.
        foreach (var a in AppSetups.Apps)
            if (Controls.Consume($"app:{a.Id}") && config.ConnectClient != a.Id) { config.ConnectClient = a.Id; FormChanged(config); }
        var app = AppSetups.Apps.FirstOrDefault(a => a.Id == config.ConnectClient) ?? AppSetups.App("claude");

        Label("App");
        DrawAppCombo(config, app);
        var facts = this.facts;
        if (facts.Found.GetValueOrDefault(app.Id) is { } isThere)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, isThere ? "Found on Windows" : "Not found on Windows");
        }
        Gap(2);

        // Runs on: a WSL distro only while it runs (XIV MCP never starts one); a stopped one shows up once it runs.
        var hosts = AppInstaller.Hosts.Where(h => h.IsWsl ? app.Wsl && h.Running : h.Host is null || app.RunsOn(h.Host)).ToList();
        foreach (var h in hosts)
            if (Controls.Consume($"host:{h.Id}") && config.ConnectHost != h.Id) { config.ConnectHost = h.Id; FormChanged(config); }
        var choice = hosts.FirstOrDefault(h => h.Id == config.ConnectHost) ?? hosts.FirstOrDefault();
        if (app.Kind is AppKind.ConfigFile)
        {
            if (choice is null)
            {
                ImGui.SetCursorPosX(textLeft + LabelWidth);
                ImGui.TextColored(Amber, $"{app.Name} does not run where this game runs.");
                return;
            }
            // Only a choice when there is one: with a single place (no WSL, or a game under Wine) the setup simply goes there.
            if (hosts.Count > 1)
            {
                Label("Runs on");
                var picked = hosts.Count <= 3 ? Segmented("host", hosts.Select(h => h.Label).ToArray(), hosts.IndexOf(choice)) : HostCombo(hosts, choice);
                if (picked >= 0 && hosts[picked].Id != choice.Id) { choice = hosts[picked]; config.ConnectHost = choice.Id; FormChanged(config); }
            }
            if (choice.IsWsl) _ = AppInstaller.Read(choice);
            if (choice.Warning is { } warning) { ImGui.SetCursorPosX(textLeft + LabelWidth); Status(FontAwesomeIcon.ExclamationTriangle, Amber, warning); }
            Gap(2);
        }

        if (app.Kind is AppKind.ClaudeDesktop or AppKind.LmStudio && AppInstaller.Hosts[0].Id != AppHost.WindowsId)
        {
            ImGui.SetCursorPosX(textLeft + LabelWidth);
            Hint($"XIV MCP cannot set {app.Name} up from a game running under Wine yet. Add the server in {app.Name}'s settings by hand: " +
                 "the address and token are under Server & access token, below.");
            return;
        }
        switch (app.Kind)
        {
            case AppKind.ClaudeDesktop: DrawClaudeDesktop(endpoint, token, facts); return;
            case AppKind.LmStudio: DrawLmStudio(endpoint, token, facts); return;
            case AppKind.Other: DrawOtherApp(endpoint, token); return;
        }

        // Install for.
        if (Controls.Consume("scope:project") && app.Project && config.ConnectGlobal) { config.ConnectGlobal = false; FormChanged(config); }
        if (Controls.Consume("scope:global") && app.Global && !config.ConnectGlobal) { config.ConnectGlobal = true; FormChanged(config); }
        var scope = app.Project && (!config.ConnectGlobal || !app.Global) ? AppScope.Project : AppScope.Global;
        Label("Install for");
        var scopes = app.Scopes.ToList();
        var s = Segmented("scope", scopes.Select(x => x == AppScope.Project ? "One project" : "All projects").ToArray(), scopes.IndexOf(scope));
        if (s >= 0 && scopes[s] != scope) { scope = scopes[s]; config.ConnectGlobal = scope == AppScope.Global; FormChanged(config); }
        if (scope == AppScope.Global)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Amber, "Every session gets close to 200 more tools.");
        }
        Gap(2);

        var host = choice!.Host;
        if (scope == AppScope.Project) DrawFolderRow(config, choice);

        if (app.Skill)
        {
            Label("Skill");
            var skill = config.ConnectSkill;
            if (ImGui.Checkbox("Also add the how-to skill##skill", ref skill) | Controls.Consume("connect:skill"))
            {
                config.ConnectSkill = skill == config.ConnectSkill ? !skill : skill;
                config.Save();
            }
            Tooltip("A short guide your assistant reads before a task: which tools to start with, and how to wait for long jobs.");
            Gap(4);
        }

        // The button.
        ImGui.SetCursorPosX(textLeft + LabelWidth);
        if (host is null)
        {
            if (choice.Problem is { } problem)
            {
                Status(FontAwesomeIcon.ExclamationTriangle, Amber, problem);
                ImGui.SetCursorPosX(textLeft + LabelWidth);
                if (ImGui.SmallButton("Try again") | Controls.Consume("connect:read-again")) _ = AppInstaller.Read(choice, retry: true);
            }
            else Status(FontAwesomeIcon.Hourglass, Muted, $"Looking into {choice.Label}...");
            return;
        }
        if (!facts.Ready)
        {
            Status(FontAwesomeIcon.Hourglass, Muted, "Checking this PC...");
            return;
        }
        var entry = AppInstaller.EntryFor(choice, endpoint, token, facts.WindowsNode, out var entryProblem);
        var running = busy.ContainsKey("setup");
        using (ImRaii.Disabled(running || entry is null))
            if ((PrimaryButton(FontAwesomeIcon.Plus, running ? "Setting up…" : $"Set up {app.Name}") | Controls.Consume("connect:setup")) && !running && entry is not null)
            {
                var (appId, folder, skill) = (app.Id, config.ConnectProject, config.ConnectSkill);
                Act("setup", () => AppInstaller.SetUp(appId, choice, scope, folder, skill, entry, config));
            }
        if (entryProblem is not null)
        {
            Gap(4);
            ImGui.SetCursorPosX(textLeft + LabelWidth);
            Status(FontAwesomeIcon.ExclamationTriangle, Amber, entryProblem);
            ImGui.SetCursorPosX(textLeft + LabelWidth);
            if (ImGui.SmallButton("Get Node.js")) Dalamud.Utility.Util.OpenLink("https://nodejs.org/");
        }
        else if (choice.IsWsl && !choice.DirectNetwork)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, "Through the bridge, with Node.js on Windows.");
        }
        DrawOutcome("setup", indent: true);
        if (outcomes.TryGetValue("setup", out var done) && done.Ok && done.Setup is { } made)
        {
            if (done.Note is { } note) { ImGui.SetCursorPosX(textLeft + LabelWidth); Hint(note); }
            ImGui.SetCursorPosX(textLeft + LabelWidth);
            Hint($"Start a new {app.Name} session there and ask about your character.");
            if (done.InGitRepo)
            {
                ImGui.SetCursorPosX(textLeft + LabelWidth);
                ImGui.TextColored(Amber, "This folder is a git repository, and the file holds your access token.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Add it to .gitignore") | Controls.Consume("connect:gitignore")) Act("gitignore", () => AppInstaller.IgnoreInGit(made));
                DrawOutcome("gitignore", indent: true);
            }
        }
        DrawByHandToggle(config, endpoint, token, choice);
    }

    private void DrawAppCombo(Configuration config, AppDefinition app)
    {
        var size = ImGui.GetFrameHeight();
        Logo(app.Id, size);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(280 * Ui.Scale, ImGui.GetContentRegionAvail().X));
        using var combo = ImRaii.Combo("##app", app.Name, ImGuiComboFlags.HeightLarge);
        if (!combo) return;
        foreach (var a in AppSetups.Apps)
        {
            Logo(a.Id, ImGui.GetTextLineHeight());
            ImGui.SameLine();
            if (ImGui.Selectable($"{a.Name}##{a.Id}", a.Id == app.Id) && a.Id != config.ConnectClient)
            {
                config.ConnectClient = a.Id;
                FormChanged(config);
            }
        }
    }

    private static void Logo(string appId, float size)
    {
        if (AppIcons.Get(appId) is { } logo) ImGui.Image(logo.Handle, new Vector2(size));
        else ImGui.Dummy(new Vector2(size));
    }

    /// <summary>The project folder: typed (~ allowed), picked in a folder dialog, or made new.</summary>
    private void DrawFolderRow(Configuration config, HostChoice choice)
    {
        var host = choice.Host;
        if (Controls.ConsumeValue("connect:folder=") is { } typed) { config.ConnectProject = typed; config.Save(); ClearOutcomes(); }
        Label("Project folder");
        var text = config.ConnectProject;
        var buttons = ImGui.CalcTextSize("Browse...New folder").X + ImGui.GetStyle().FramePadding.X * 4 + ImGui.GetStyle().ItemSpacing.X * 2;
        ImGui.SetNextItemWidth(Math.Max(160 * Ui.Scale, Math.Min(360 * Ui.Scale, textLeft + textWidth - ImGui.GetCursorPosX() - buttons)));
        if (ImGui.InputTextWithHint("##folder", host?.Os == HostOs.Windows ? @"C:\Users\you\ffxiv" : "~/ffxiv", ref text, 400))
        {
            config.ConnectProject = text;
            ClearOutcomes();
        }
        if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        using (ImRaii.Disabled(host is null))
        {
            ImGui.SameLine();
            if ((ImGui.Button("Browse...") | Controls.Consume("connect:browse")) && host is not null)
            {
                var start = host.Access(string.IsNullOrWhiteSpace(config.ConnectProject) ? host.Home : host.Expand(config.ConnectProject));
                if (!Directory.Exists(start)) start = host.Access(host.Home);
                folderDialog.OpenFolderDialog("Choose the project folder", (ok, path) =>
                {
                    if (!ok) return;
                    if (host.FromAccess(path) is { } native) { config.ConnectProject = host.Display(native); config.Save(); }
                    else outcomes["folder"] = new(false, $"{path} is not in {choice.Label}.");
                }, start, true);
            }
            ImGui.SameLine();
            if ((ImGui.Button("New folder") | Controls.Consume("connect:new-folder")) && host is not null)
            {
                var asked = config.ConnectProject;
                Act("folder", async () =>
                {
                    var (outcome, folder) = await AppInstaller.NewFolder(choice, asked);
                    if (folder is not null)
                        await Svc.Framework.RunOnFrameworkThread(() =>
                        {
                            config.ConnectProject = folder;
                            config.Save();
                        });
                    return outcome;
                });
            }
        }
        DrawOutcome("folder", indent: true);
        Gap(2);
    }

    /// <summary>Where the app runs, as a dropdown when there are more places than fit side by side; returns the index picked, or -1.</summary>
    private static int HostCombo(List<HostChoice> hosts, HostChoice choice)
    {
        var picked = -1;
        ImGui.SetNextItemWidth(Math.Min(280 * Ui.Scale, ImGui.GetContentRegionAvail().X));
        using var combo = ImRaii.Combo("##host", choice.Label);
        if (!combo) return -1;
        for (var i = 0; i < hosts.Count; i++)
            if (ImGui.Selectable($"{hosts[i].Label}##{hosts[i].Id}", hosts[i] == choice)) picked = i;
        return picked;
    }

    /// <summary>Buttons side by side, the chosen one in the accent colour; returns the index clicked, or -1.</summary>
    private static int Segmented(string id, string[] labels, int selected)
    {
        var clicked = -1;
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(1, ImGui.GetStyle().ItemSpacing.Y));
        for (var i = 0; i < labels.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            using var colors = i == selected
                ? ImRaii.PushColor(ImGuiCol.Button, Accent with { W = 0.85f }).Push(ImGuiCol.ButtonHovered, Accent).Push(ImGuiCol.ButtonActive, Accent)
                    .Push(ImGuiCol.Text, new Vector4(0.04f, 0.08f, 0.10f, 1))
                : ImRaii.PushColor(ImGuiCol.Button, new Vector4(1, 1, 1, 0.06f));
            if (ImGui.Button($"  {labels[i]}  ##{id}{i}")) clicked = i;
        }
        return clicked;
    }

    // ---------------------------------------------------------------- apps set up their own way

    private void DrawClaudeDesktop(string endpoint, string? token, ConnectFacts facts)
    {
        using var indent = ImRaii.PushIndent(LabelWidth, false);
        Hint("Installs XIV MCP as a Claude Desktop extension, for all your chats.");
        if (PrimaryButton(FontAwesomeIcon.Download, facts.ClaudeDesktopSetUp ? "Install again in Claude Desktop" : "Install in Claude Desktop")
            | Controls.Consume("connect:claude-desktop:install"))
            Act("claude-desktop", () => ClientInstaller.InstallClaudeDesktop(endpoint, token, iconPath));
        ImGui.SameLine();
        if (SecondaryButton(FontAwesomeIcon.FolderOpen, "Show file")) Act("claude-desktop", () => ClientInstaller.ShowMcpb(endpoint, token, iconPath));
        Tooltip("The extension file (xiv-mcp.mcpb). You can also install it in Claude Desktop under Settings → Extensions → Install Extension.");
        DrawOutcome("claude-desktop");
        Steps(facts.OpensInstallScreen
            ? ["Switch to Claude Desktop, which shows the extension, and click Install.", "Start a new chat and ask about your character."]
            : ["Drag xiv-mcp.mcpb from the folder that opens into the Claude Desktop window.", "Click Install.", "Start a new chat and ask about your character."]);
        Hint("Claude stays connected while the game is closed. The game's tools appear as soon as you start it.");
        if (token is not null) Hint("The extension contains your access token. If you generate a new token, install it again.");
        Gap(6);
        Hint("Claude Desktop's chat does not read the tips XIV MCP sends when it connects. A short skill tells Claude to look up how to do a " +
             "task before it starts:");
        if (SecondaryButton(FontAwesomeIcon.FileArchive, "Save the skill") | Controls.Consume("connect:claude-desktop:skill"))
            Act("skill", SkillInstaller.SaveDesktopZip);
        DrawOutcome("skill");
        Steps(["In Claude Desktop, open Settings → Capabilities and turn on code execution if it is off (skills need it).",
               "Under Skills, upload xiv-mcp-skill.zip from the folder that opens."]);
    }

    /// <summary>
    /// LM Studio. Its current desktop app, Bionic, keeps MCP servers in its own settings, which XIV MCP edits; the old LM Studio app
    /// reads mcp.json.
    /// </summary>
    private void DrawLmStudio(string endpoint, string? token, ConnectFacts facts)
    {
        using var indent = ImRaii.PushIndent(LabelWidth, false);
        Hint("Adds XIV MCP to LM Studio, for models running on your PC.");
        if (PrimaryButton(FontAwesomeIcon.Plus, facts.LmStudioSetUp ? "Update in LM Studio" : "Add to LM Studio") | Controls.Consume("connect:lmstudio:add"))
            Act("lmstudio", () => ClientInstaller.AddToLmStudio(endpoint, token));
        Tooltip($"Writes the entry to {facts.LmStudioTarget}. Everything else in the file is kept, and the old file is backed up.");
        DrawOutcome("lmstudio");
        Steps(facts.IsBionic
            ? ["Load a model that supports tool use and ask about your character. No restart needed."]
            : ["In LM Studio, check that ffxiv is listed under Integrations → MCP.", "Load a model that supports tool use and ask about your character."]);
        DrawByHandToggle(plugin.Config, endpoint, token, null);
        Gap(4);
        Hint("Local models cost nothing per request but take a lot of graphics memory, shared with the game. Two that handle XIV MCP's tools " +
             "well: GPT-OSS 20B (16 GB graphics card) and Qwen3.6 35B A3B (more memory, faster).");
    }

    private void DrawOtherApp(string endpoint, string? token)
    {
        using var indent = ImRaii.PushIndent(LabelWidth, false);
        Hint("Any app that supports MCP servers over HTTP can connect: add this to its MCP server settings, then restart it.");
        CommandBox("json", JsonConfig(endpoint, token is null ? null : Masked), JsonConfig(endpoint, token), "Copy JSON");
        Hint("Apps that read Agent Skills (SKILL.md files) can also take the how-to skill: copy the folder into the app's skills folder.");
        if (SecondaryButton(FontAwesomeIcon.FolderOpen, "Save the skill folder") | Controls.Consume("connect:other:skill"))
            Act("skill", SkillInstaller.SaveFolder);
        DrawOutcome("skill");
    }

    private static AppInstaller.Outcome Out(ClientInstaller.Result r) => new(r.Ok, r.Message);

    // ---------------------------------------------------------------- your setups

    private void DrawSetups(Configuration config, McpServer server, string endpoint, string? token)
    {
        // Live: talking to the server now (an open event stream, or a request in the last ten minutes).
        var clients = server.Clients().Where(c => c.EventStream || DateTime.UtcNow - c.LastSeenUtc < TimeSpan.FromMinutes(10)).ToList();
        var facts = this.facts;
        var rows = config.Setups.Concat(facts.Discovered).ToList();
        var localHost = AppInstaller.Hosts[0].Id;
        var several = AppInstaller.Hosts.Count > 1;

        // Each live session goes to the setup it belongs to (by app, place and folder); the others are apps set up elsewhere.
        var live = new Dictionary<AppSetupRecord, McpServer.ClientInfo>(ReferenceEqualityComparer.Instance);
        var elsewhere = new List<(McpServer.ClientInfo Client, string? App)>();
        McpServer.ClientInfo? claudeDesktopLive = null, lmStudioLive = null;
        foreach (var client in clients.OrderBy(c => c.LastSeenUtc))
        {
            var appId = AppOfClient(client.Name);
            if (appId == "claude-desktop" && facts.ClaudeDesktopSetUp) { claudeDesktopLive = client; continue; }
            if (appId == "lmstudio" && facts.LmStudioSetUp) { lmStudioLive = client; continue; }
            var owners = appId is null ? [] : ClientPlace.SetupsOf(appId, client.Place, rows, localHost);
            if (owners.Count == 0) elsewhere.Add((client, appId));
            foreach (var owner in owners) live[owner] = client; // ordered by time: the latest wins
        }
        // One row per app and place for the apps set up elsewhere (an app reconnecting shows up once).
        elsewhere = elsewhere.GroupBy(e => (e.App ?? e.Client.Name, e.Client.Place)).Select(g => g.OrderByDescending(e => e.Client.LastSeenUtc).First()).ToList();

        if (rows.Count == 0 && !facts.ClaudeDesktopSetUp && !facts.LmStudioSetUp && elsewhere.Count == 0)
        {
            Hint(server.IsRunning ? "Nothing set up yet. Once an app is set up, it shows here." : "The server is switched off (top right), so no app can connect.");
            return;
        }
        using var table = ImRaii.Table("##setups", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX,
            new Vector2(Math.Min(ImGui.GetContentRegionAvail().X, 900 * Ui.Scale), 0));
        if (!table) return;
        ImGui.TableSetupColumn("App", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 140 * Ui.Scale);
        ImGui.TableHeadersRow();

        for (var i = 0; i < rows.Count; i++)
        {
            var setup = rows[i];
            var choice = AppInstaller.HostById(setup.Host);
            using var id = ImRaii.PushId($"row{i}");
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            AppCell(setup.App);
            ImGui.TableNextColumn();
            WhereCell(setup.Global ? "All projects" : choice?.Known?.Display(setup.Folder!) ?? setup.Folder!, choice, several,
                choice?.Known?.Display(setup.ConfigFile) ?? setup.ConfigFile);
            ImGui.TableNextColumn();
            var state = facts.States.TryGetValue(setup, out var st) ? st : (EntryState?)null;
            // A stopped WSL distro is never touched (that would start it): its setups wait, unchecked, until it runs.
            var stopped = choice is { IsWsl: true, Running: false };
            if (stopped)
            {
                Dot(Muted, "Not checked: not running");
                if (ImGui.IsItemHovered()) Tooltip($"{choice!.Distro} is not running. XIV MCP never starts it, so this setup is checked once {choice.Distro} runs.");
            }
            else if (live.TryGetValue(setup, out var client) && state is EntryState.Current or null) Dot(Green, $"Live · {Ago(client.LastSeenUtc)}");
            else Dot(state switch
            {
                EntryState.Outdated or EntryState.None => Amber,
                _ => Muted,
            }, state switch
            {
                EntryState.Current => "Set up",
                EntryState.Outdated => "Needs an update",
                EntryState.None => "Entry missing",
                EntryState.ByHand => "Changed by hand",
                _ when choice is null => "Not on this PC",
                _ => "Not checked yet",
            });
            ImGui.TableNextColumn();
            var key = $"row:{setup.App}:{setup.Host}:{setup.Folder}";
            var running = busy.ContainsKey(key);
            using (ImRaii.Disabled(running || stopped))
            {
                if (state == EntryState.Outdated && (ImGui.SmallButton("Update") | Controls.Consume($"setup:{i}:update")) && !running && choice is not null)
                {
                    Act(key, async () =>
                    {
                        await AppInstaller.Read(choice, retry: true);
                        return AppInstaller.EntryFor(choice, endpoint, token, AppInstaller.FindWindowsNode(), out var problem) is { } entry
                            ? await AppInstaller.SetUp(setup.App, choice, setup.ToScope(), setup.Folder, setup.SkillFolder is not null, entry, config)
                            : new(false, problem!);
                    });
                }
                if (state == EntryState.Outdated) ImGui.SameLine();
                if (!stopped && state != EntryState.ByHand && (ImGui.SmallButton(state is EntryState.None || choice is null ? "Forget" : "Remove") | Controls.Consume($"setup:{i}:remove")) && !running)
                    Act(key, () => AppInstaller.Remove(setup, config));
            }
            if (outcomes.TryGetValue(key, out var o) && !o.Ok)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, Red)) ImGui.TextWrapped(o.Message);
            }
        }

        var windows = AppInstaller.HostById(AppHost.WindowsId);
        if (facts.ClaudeDesktopSetUp)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            AppCell("claude-desktop");
            ImGui.TableNextColumn();
            WhereCell("All chats", windows, several, null);
            ImGui.TableNextColumn();
            if (claudeDesktopLive is { } c) Dot(Green, $"Live · {Ago(c.LastSeenUtc)}"); else Dot(Muted, "Set up");
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, "Remove in the app");
            if (ImGui.IsItemHovered()) Tooltip("In Claude Desktop, open Settings → Extensions, select Final Fantasy XIV (XIV MCP) and click Uninstall.");
        }
        if (facts.LmStudioSetUp)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            AppCell("lmstudio");
            ImGui.TableNextColumn();
            WhereCell("All chats", windows, several, facts.LmStudioTarget);
            ImGui.TableNextColumn();
            if (lmStudioLive is { } c) Dot(Green, $"Live · {Ago(c.LastSeenUtc)}"); else Dot(Muted, "Set up");
            ImGui.TableNextColumn();
            if (ImGui.SmallButton("Remove##lmstudio") | Controls.Consume("connect:lmstudio:remove"))
                Act("lmstudio", ClientInstaller.RemoveFromLmStudio);
        }
        // Apps talking to the server that XIV MCP did not set up: shown with what their session tells, never changed from here.
        foreach (var (client, appId) in elsewhere)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (appId is not null) AppCell(appId);
            else { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(client.Name); }
            ImGui.TableNextColumn();
            var place = client.Place;
            var host = AppInstaller.HostById(place?.Host ?? localHost);
            var folder = place?.Folder is { } f ? host?.Known?.Display(f) ?? f : null;
            ImGui.BeginGroup();
            ImGui.AlignTextToFramePadding();
            if (folder is not null) WhereText(folder, host, several);
            else if (several && place is not null) WhereText(host?.Label ?? place.Host, null, false);
            else ImGui.TextColored(Muted, "Not known");
            ImGui.EndGroup();
            if (ImGui.IsItemHovered())
                Tooltip(folder is null
                    ? "This app's connection does not say where it runs. Apps in WSL say so through XIV MCP's bridge."
                    : "Where this app's connection says it runs.");
            ImGui.TableNextColumn();
            Dot(Green, $"Live · {Ago(client.LastSeenUtc)}");
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, "Set up by hand");
            if (ImGui.IsItemHovered()) Tooltip("XIV MCP did not set this app up, so it is never changed from here.");
        }
    }

    /// <summary>A setup's place: the folder (or "All projects"), then where the app runs when this PC has more than one place.</summary>
    private static void WhereCell(string what, HostChoice? choice, bool several, string? file)
    {
        ImGui.BeginGroup();
        ImGui.AlignTextToFramePadding();
        WhereText(what, choice, several);
        ImGui.EndGroup();
        if (file is not null && ImGui.IsItemHovered()) Tooltip(file);
    }

    private static void WhereText(string what, HostChoice? choice, bool several)
    {
        if (!several || choice is null) { ImGui.TextUnformatted(what); return; }
        ImGui.TextUnformatted(what);
        ImGui.SameLine(0, ImGui.CalcTextSize(" ").X);
        ImGui.TextColored(Muted, $"· {(choice.IsWsl ? $"WSL ({choice.Id[AppHost.WslPrefix.Length..]})" : choice.Label)}");
    }

    private static void AppCell(string appId)
    {
        Logo(appId, ImGui.GetFrameHeight() * 0.8f);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(AppSetups.Apps.FirstOrDefault(a => a.Id == appId)?.Name ?? appId);
    }

    private static void Dot(Vector4 color, string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(color, "●");
        ImGui.SameLine();
        ImGui.TextColored(color == Muted ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] : color, text);
    }

    // ---------------------------------------------------------------- by hand

    /// <summary>"Prefer to do it yourself?": a small toggle under the Set up button, closed until clicked.</summary>
    private void DrawByHandToggle(Configuration config, string endpoint, string? token, HostChoice? choice)
    {
        Gap(4);
        // Lined up with the form's controls, whether or not the caller is indented already (LM Studio's panel is).
        using var indent = ImRaii.PushIndent(Math.Max(0, textLeft + LabelWidth - ImGui.GetCursorPosX()), false);
        using (ImRaii.PushColor(ImGuiCol.Text, Muted))
        using (Ui.IconFont())
            ImGui.TextUnformatted((byHandOpen ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight).ToIconString());
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, Muted))
            if (ImGui.Selectable("Prefer to do it yourself?##by-hand", false, ImGuiSelectableFlags.None, ImGui.CalcTextSize("Prefer to do it yourself?")) |
                Controls.Consume("connect:by-hand"))
                byHandOpen = !byHandOpen;
        if (!byHandOpen) return;
        Gap(4);
        DrawByHand(config, endpoint, token, choice);
    }

    /// <summary>The entry for the app, place and folder in the form, with the file it goes in; LM Studio: the address to paste.</summary>
    private void DrawByHand(Configuration config, string endpoint, string? token, HostChoice? choice)
    {
        var app = AppSetups.Apps.FirstOrDefault(a => a.Id == config.ConnectClient) ?? AppSetups.App("claude");
        if (app.Kind == AppKind.LmStudio)
        {
            Hint("In LM Studio, add an MCP server with this address and, under authorization, a bearer token (under Server & access token, below):");
            CommandBox("lmstudio", endpoint, endpoint, "Copy address");
            return;
        }
        if (choice?.Host is not { } host)
        {
            Hint(choice?.Problem ?? $"Looking into {choice?.Label}...");
            return;
        }
        if (AppInstaller.EntryFor(choice, endpoint, token, facts.WindowsNode, out var problem) is not { } entry)
        {
            Hint(problem ?? "");
            return;
        }
        var scope = app.Project && (!config.ConnectGlobal || !app.Global) ? AppScope.Project : AppScope.Global;
        var project = scope == AppScope.Project ? (string.IsNullOrWhiteSpace(config.ConnectProject) ? host.Join(host.Home, "ffxiv") : host.Expand(config.ConnectProject)) : null;
        Hint(ConfigFileFor(app.Id, scope, host, project) is { } file ? $"Add this to {host.Display(file)}, next to anything already in it:" : "Add this to the app's settings file:");
        var masked = entry is HttpEntry h && h.Token is not null ? h with { Token = Masked } : entry;
        CommandBox($"diy-{app.Id}", AppSetups.EntryText(app.Id, scope, masked), AppSetups.EntryText(app.Id, scope, entry), "Copy");
        if (AppSetups.SkillFolder(app.Id, scope, host, project) is { } skill)
        {
            Hint($"The how-to skill goes in {host.Display(skill)}:");
            if (SecondaryButton(FontAwesomeIcon.FolderOpen, "Save the skill folder")) Act("skill-diy", SkillInstaller.SaveFolder);
            DrawOutcome("skill-diy");
        }
    }

    /// <summary>
    /// The app's config file for the form as it is, found off the framework thread (some apps use whichever of several files is there,
    /// which means looking in the folder); null until known.
    /// </summary>
    private string? ConfigFileFor(string appId, AppScope scope, AppHost host, string? project)
    {
        var key = $"{appId}|{scope}|{host.Id}|{project}";
        if (byHandFile is { } known && known.Key == key) return known.File;
        if (byHandLookup is not { IsCompleted: false })
            byHandLookup = Task.Run(() =>
            {
                try { byHandFile = new ByHandFile(key, AppSetups.ConfigFile(appId, scope, host, project, p => File.Exists(host.Access(p)))); }
                catch (Exception ex)
                {
                    Svc.Log.Debug($"[MCP] Could not find {appId}'s settings file: {ex.Message}");
                    byHandFile = new ByHandFile(key, null);
                }
            });
        return null;
    }

    // ---------------------------------------------------------------- server and token

    private void DrawServerAndToken(string endpoint)
    {
        var config = plugin.Config;
        var server = plugin.Server;
        if (Controls.Consume("connect:server")) ImGui.SetNextItemOpen(true);
        if (!ImGui.CollapsingHeader($"{FontAwesomeIcon.Key.ToIconString()}  Server & access token")) return;
        ImGui.Indent();
        ImGui.SetNextItemWidth(120 * Ui.Scale);
        ImGui.InputInt("Port", ref portInput);
        portInput = Math.Clamp(portInput, 1024, 65535);
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Redo, portInput == config.Port ? "Restart server" : "Apply & restart"))
        {
            if (portInput != config.Port) PortStore.Reset(); // accounts get their ports afresh from the new first port
            config.Port = portInput;
            config.Save();
            if (config.ServerEnabled) server.Start();
        }
        ImGui.TextColored(Muted, $"Address: {endpoint}  ·  only reachable from this PC.");
        if (server.Port > 0 && server.Port != config.Port)
            ImGui.TextColored(Muted, $"Another game client on this PC uses port {config.Port}: this one's game account listens on {server.Port}.");
        if (portInput != config.Port) ImGui.TextColored(Amber, "Changing the port means setting up your apps again.");

        ImGui.Spacing();
        var requireToken = config.RequireToken;
        if (ImGuiComponents.ToggleButton("##token", ref requireToken))
        {
            config.RequireToken = requireToken;
            config.Save();
        }
        ImGui.SameLine();
        ImGui.TextUnformatted("Require access token");
        if (!config.RequireToken)
            ImGui.TextColored(Amber, "Without a token, any program on this PC can use the server.");
        else
        {
            using (Ui.MonoFont())
                ImGui.TextUnformatted(showToken ? config.Token : config.Token[..6] + new string('•', 18));
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(1, showToken ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye)) showToken = !showToken;
            Tooltip(showToken ? "Hide" : "Show");
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(2, FontAwesomeIcon.Copy)) ImGui.SetClipboardText(config.Token);
            Tooltip("Copy token");
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(3, FontAwesomeIcon.Sync))
            {
                config.Token = Configuration.NewToken();
                config.Save();
                gatherSoon = true;
            }
            Tooltip("Generate a new token. Setups that hold the token then need an update (Your setups, above); apps in WSL do not.");
            ImGui.TextColored(Muted, "The token stays the same across game restarts until you generate a new one.");
        }
        Gap(4);
        Hint("To cut off every app at once, switch off the server (top right) or generate a new access token.");
        ImGui.Unindent();
    }

    // ---------------------------------------------------------------- pieces

    private const string Masked = "••••••";

    /// <summary>Vertical space, in unscaled pixels.</summary>
    private static void Gap(float pixels) => ImGui.Dummy(new Vector2(0, pixels * Ui.Scale));

    private void Heading(string text)
    {
        ImGui.SetWindowFontScale(1.15f);
        ImGui.TextUnformatted(text);
        ImGui.SetWindowFontScale(1f);
        Gap(4);
    }

    /// <summary>Wraps at the reading width (see <see cref="textWidth"/>), counted from the left edge of the tab.</summary>
    private IDisposable Wrap()
    {
        ImGui.PushTextWrapPos(textLeft + textWidth);
        return new Ui.Popper(ImGui.PopTextWrapPos);
    }

    private void Hint(string text)
    {
        using (Wrap()) ImGui.TextColored(Muted, text);
        Gap(2);
    }

    /// <summary>An icon and a line of text; wrapped lines stay indented under the text.</summary>
    private void Status(FontAwesomeIcon icon, Vector4 color, string text)
    {
        IconText(icon, color);
        ImGui.SameLine();
        using (Wrap()) ImGui.TextColored(color, text);
    }

    /// <summary>The main action of a section: a larger button in the accent colour.</summary>
    private static bool PrimaryButton(FontAwesomeIcon icon, string label)
    {
        using var colors = ImRaii.PushColor(ImGuiCol.Button, Accent with { W = 0.85f })
                                 .Push(ImGuiCol.ButtonHovered, Accent)
                                 .Push(ImGuiCol.ButtonActive, Accent with { W = 0.7f })
                                 .Push(ImGuiCol.Text, new Vector4(0.04f, 0.08f, 0.10f, 1));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(14, 7) * Ui.Scale);
        return ImGuiComponents.IconButtonWithText(icon, label);
    }

    /// <summary>A button next to a <see cref="PrimaryButton"/>: same height, normal colours.</summary>
    private static bool SecondaryButton(FontAwesomeIcon icon, string label)
    {
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(14, 7) * Ui.Scale);
        return ImGuiComponents.IconButtonWithText(icon, label);
    }

    /// <summary>The outcome of a button, under it (indented to the form's controls when <paramref name="indent"/>).</summary>
    private void DrawOutcome(string key, bool indent = false)
    {
        if (!outcomes.TryGetValue(key, out var r)) return;
        Gap(4);
        if (indent) ImGui.SetCursorPosX(textLeft + LabelWidth);
        Status(r.Ok ? FontAwesomeIcon.Check : FontAwesomeIcon.ExclamationTriangle, r.Ok ? Green : Red, r.Message);
    }

    /// <summary>What to do next, numbered. Wrapped lines stay indented under their step.</summary>
    private void Steps(string[] steps)
    {
        Gap(6);
        for (var i = 0; i < steps.Length; i++)
        {
            if (i > 0) Gap(2);
            ImGui.TextColored(Accent, $"{i + 1}.");
            ImGui.SameLine();
            using (Wrap()) ImGui.TextUnformatted(steps[i]);
        }
        Gap(6);
    }

    private void CommandBox(string id, string preview, string copy, string buttonLabel)
    {
        var width = Math.Max(200 * Ui.Scale, textLeft + textWidth - ImGui.GetCursorPosX());
        var padding = new Vector2(10, 8) * Ui.Scale;
        // As tall as the text wrapped inside the box (in the font it is drawn with), plus the padding.
        float textHeight;
        using (Ui.MonoFont())
            textHeight = ImGui.CalcTextSize(preview, false, width - padding.X * 2 - ImGui.GetStyle().ScrollbarSize).Y;
        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0.25f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, padding))
        using (ImRaii.Child($"##cmd-{id}", new Vector2(width, textHeight + padding.Y * 2 + 2 * Ui.Scale), true))
        using (Ui.MonoFont())
        {
            ImGui.PushTextWrapPos();
            ImGui.TextColored(Cyan, preview);
            ImGui.PopTextWrapPos();
        }
        Gap(4);
        if (SecondaryButton(FontAwesomeIcon.Copy, $"{buttonLabel}##{id}")) ImGui.SetClipboardText(copy);
        if (preview != copy)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, "Your token is filled in when copying.");
        }
    }

    private static string JsonConfig(string endpoint, string? token)
    {
        var headers = token is null ? "" : $",\n      \"headers\": {{ \"Authorization\": \"Bearer {token}\" }}";
        return $$"""
            {
              "mcpServers": {
                "{{ClientSetup.ServerName}}": {
                  "type": "http",
                  "url": "{{endpoint}}"{{headers}}
                }
              }
            }
            """;
    }
}

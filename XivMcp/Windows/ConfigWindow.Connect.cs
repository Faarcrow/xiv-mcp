using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using XivMcp.Connect;
using XivMcp.Util;

namespace XivMcp.Windows;

/// <summary>
/// The Connect tab: pick your AI app, then one button installs XIV MCP in it (Claude Desktop extension, Codex config for ChatGPT, install links),
/// with copyable commands where there is no button. Below: whether it worked, and the server address and access token.
/// </summary>
internal sealed partial class ConfigWindow
{
    /// <summary>
    /// An AI app XIV MCP can connect to. <see cref="Detect"/> says whether it seems installed (null: can't tell). <see cref="Main"/> apps
    /// get the large tiles in the first row; <see cref="Paid"/> apps need a paid plan for regular use.
    /// </summary>
    /// <see cref="Untested"/> apps are shown dimmed and can't be picked yet: their setup hasn't been tried with the real app.
    private sealed record ClientApp(string Id, string Name, FontAwesomeIcon Icon, Func<bool?> Detect, Func<string, bool> Matches, bool Main = false, bool Paid = true, bool Untested = false);

    private static bool Has(string name, string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);

    private static readonly ClientApp[] Clients =
    [
        // Codex lives in the ChatGPT desktop app (since July 2026); the id stays "codex" for saved settings.
        new("codex", "ChatGPT", FontAwesomeIcon.Code, () => ClientInstaller.CodexInstalled || AppIcons.StorePackage("OpenAI.Codex_") is not null || AppIcons.StorePackage("OpenAI.ChatGPT") is not null,
            n => Has(n, "codex"), Main: true),
        new("claude-desktop", "Claude Desktop", FontAwesomeIcon.Desktop, () => ClientInstaller.ClaudeDesktopInstalled, n => Has(n, "claude") && !Has(n, "claude-code"), Main: true),
        new("lmstudio", "LM Studio", FontAwesomeIcon.Microchip, () => ClientInstaller.LmStudioInstalled,
            n => Has(n, "lm studio") || Has(n, "lmstudio") || Has(n, "bionic"), Main: true, Paid: false),
        new("claude", "Claude Code", FontAwesomeIcon.Terminal, () => ClientInstaller.FindClaudeCli() is not null, n => Has(n, "claude-code")),
        new("opencode", "OpenCode", FontAwesomeIcon.Terminal, () => ClientInstaller.OpencodeInstalled, n => Has(n, "opencode")),
        new("copilot", "GitHub Copilot", FontAwesomeIcon.Robot, () => ClientInstaller.CopilotInstalled, n => Has(n, "copilot") && !Has(n, "visual studio code"), Untested: true),
        new("vscode", "VS Code", FontAwesomeIcon.FileCode, () => ClientInstaller.IsRegistered("vscode"), n => Has(n, "visual studio code") || Has(n, "vscode")),
        new("cursor", "Cursor", FontAwesomeIcon.MousePointer, () => ClientInstaller.IsRegistered("cursor"), n => Has(n, "cursor"), Untested: true),
        new("grok", "Grok", FontAwesomeIcon.Terminal, () => ClientInstaller.GrokInstalled, n => Has(n, "grok"), Untested: true),
        new("other", "Other app", FontAwesomeIcon.EllipsisH, () => null, _ => false, Paid: false),
    ];

    /// <summary>Installed or not, per app; read when the tab opens and every few seconds (registry reads).</summary>
    private bool?[] detected = new bool?[Clients.Length];

    /// <summary>Per app: XIV MCP is set up in it (its config lists the server), refreshed with <see cref="detected"/>.</summary>
    private bool[] connected = new bool[Clients.Length];

    /// <summary>Per app: the how-to skill in the app's skills folder, refreshed with <see cref="detected"/> (file reads).</summary>
    private SkillInstaller.State[] skills = new SkillInstaller.State[Clients.Length];
    private DateTime nextDetect = DateTime.MinValue;

    /// <summary>The outcome of the last button press, per app id ("id" for setting the app up, "id-remove" for taking it out).</summary>
    private readonly ActionResults results = new();

    /// <summary>Button outcomes: setting an app up clears the outcome of taking it out, and the other way round, so no stale line stays.</summary>
    private sealed class ActionResults : System.Collections.Concurrent.ConcurrentDictionary<string, ClientInstaller.Result>
    {
        public new ClientInstaller.Result this[string key]
        {
            get => base[key];
            set
            {
                TryRemove(key.EndsWith("-remove", StringComparison.Ordinal) ? key[..^"-remove".Length] : key + "-remove", out _);
                base[key] = value;
            }
        }
    }

    /// <summary>An action running in the background (the claude CLI), by app id.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> busy = new();

    private void DrawConnect()
    {
        var config = plugin.Config;
        var server = plugin.Server;
        var endpoint = server.Endpoint;
        var token = config.RequireToken ? config.Token : null;
        if (DateTime.UtcNow >= nextDetect)
        {
            detected = Clients.Select(c => c.Detect()).ToArray();
            connected = Clients.Select(c => ClientInstaller.IsConnected(c.Id, endpoint)).ToArray();
            skills = Clients.Select(c => SkillInstaller.StateOf(c.Id)).ToArray();
            nextDetect = DateTime.UtcNow.AddSeconds(5);
        }
        var chosen = Array.FindIndex(Clients, c => c.Id == config.ConnectClient && !c.Untested);
        if (chosen < 0) chosen = Array.FindIndex(Clients, c => c.Id == "claude-desktop");

        // Text runs at most this wide (about 80 characters), so lines stay easy to follow on a wide window.
        textLeft = ImGui.GetCursorPosX();
        textWidth = Math.Min(ImGui.GetContentRegionAvail().X, 620 * Ui.Scale);

        // 1. Which app?
        ImGui.TextColored(Muted, "Which AI app do you use?");
        Gap(4);
        DrawClientTiles(chosen);
        Gap(14);

        // 2. Connect it: what it does in one line, the button, then what to do after clicking.
        var app = Clients[chosen];
        using (ImRaii.PushId(app.Id))
        {
            ImGui.SetWindowFontScale(1.25f);
            ImGui.TextColored(Accent, app.Name);
            ImGui.SetWindowFontScale(1f);
            Gap(2);
            switch (app.Id)
            {
                case "claude-desktop": DrawClaudeDesktop(endpoint, token, detected[chosen]); break;
                case "claude": DrawClaudeCode(endpoint, token, detected[chosen]); break;
                case "codex": DrawCodex(endpoint, token, detected[chosen]); break;
                case "opencode": DrawOpencode(endpoint, token, detected[chosen]); break;
                case "vscode":
                    DrawLinkApp(app, detected[chosen], ClientSetup.VsCodeLink(endpoint, token), "https://code.visualstudio.com/",
                        "Adds XIV MCP to GitHub Copilot in VS Code, for all your projects.",
                        ["When VS Code asks to install the server, click Install.", "Open Copilot Chat in Agent mode and ask about your character."],
                        "VS Code keeps the address and token in your user mcp.json.");
                    break;
                case "cursor":
                    DrawLinkApp(app, detected[chosen], ClientSetup.CursorLink(endpoint, token), "https://cursor.com/",
                        "Adds XIV MCP to Cursor.",
                        ["When Cursor asks to install the server, click Install.", "Ask the agent about your character."], null);
                    break;
                case "copilot":
                    DrawConfigApp("copilot", detected[chosen], "https://github.com/features/ai/github-app",
                        "Adds XIV MCP to the GitHub Copilot app and the Copilot CLI. They share one configuration.", "Add to GitHub Copilot",
                        () => ClientInstaller.AddToCopilot(endpoint, token), ClientInstaller.CopilotConfigPath,
                        ["Restart the GitHub Copilot app, or start a new Copilot CLI session.", "Ask about your character."]);
                    break;
                case "grok":
                    DrawConfigApp("grok", detected[chosen], "https://docs.x.ai/build",
                        "Adds XIV MCP to Grok Build, xAI's agent for your terminal. grok.com only connects to servers on the internet, so it cannot reach the game.",
                        "Add to Grok Build", () => ClientInstaller.AddToGrok(endpoint, token), ClientInstaller.GrokConfigPath,
                        ["Start a new grok session.", "Ask about your character."]);
                    break;
                case "lmstudio": DrawLmStudio(endpoint, token, detected[chosen]); break;
                default: DrawOtherApp(endpoint, token); break;
            }
        }

        // 3. Did it work?
        Gap(14);
        var client = server.Clients().FirstOrDefault(c => app.Id == "other"
            ? !Clients.Any(k => k.Matches(c.Name))
            : app.Matches(c.Name));
        if (!server.IsRunning)
            Status(FontAwesomeIcon.ExclamationTriangle, Amber, "The server is switched off (top right), so no app can connect.");
        else if (client is { } c)
            Status(FontAwesomeIcon.Check, Green, $"Connected: {c.Name}, last request {Ago(c.LastSeenUtc)}");
        else if (connected[chosen])
            Status(FontAwesomeIcon.Check, Green, $"Set up in {app.Name}. It connects whenever {app.Name} is running.");
        else
            Status(FontAwesomeIcon.Hourglass, Muted, "Not connected yet. Once it is set up, ask your assistant something about your character.");

        // 4. The how-to skill, taking it out again, and what using an AI app costs.
        Gap(10);
        using (ImRaii.PushId(app.Id)) DrawSkill(app);
        Gap(10);
        // Only for apps XIV MCP is set up in: there is nothing to remove otherwise.
        if (connected[chosen])
            using (ImRaii.PushId(app.Id)) DrawRemoval(app);
        else
            ResultLine($"{app.Id}-remove"); // the removal section closes with the removal: its outcome shows here
        Gap(14);
        DrawCosts(app);

        // 5. Rarely needed details.
        Gap(10);
        ImGui.Separator();
        DrawServerAndToken(endpoint);
    }

    private float textLeft, textWidth;

    private static int Index(string appId) => Array.FindIndex(Clients, c => c.Id == appId);

    /// <summary>
    /// The app tiles: the main apps large in the first row (sharing its width), the others smaller below, wrapping when a row is full.
    /// The chosen one is highlighted.
    /// </summary>
    private void DrawClientTiles(int chosen)
    {
        var scale = Ui.Scale;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var avail = ImGui.GetContentRegionAvail().X;
        var main = Enumerable.Range(0, Clients.Length).Where(i => Clients[i].Main).ToList();
        var mainSize = new Vector2(Math.Min(260 * scale, (avail - gap * (main.Count - 1)) / main.Count), 76 * scale);
        for (var k = 0; k < main.Count; k++)
        {
            if (k > 0) ImGui.SameLine(0, gap);
            DrawTile(main[k], chosen, mainSize, 34 * scale);
        }
        Gap(4);
        var small = new Vector2(150 * scale, 52 * scale);
        var x = 0f;
        foreach (var i in Enumerable.Range(0, Clients.Length).Where(i => !Clients[i].Main))
        {
            if (x > 0 && x + gap + small.X <= avail) ImGui.SameLine(0, gap);
            else x = 0;
            x += (x > 0 ? gap : 0) + small.X;
            DrawTile(i, chosen, small, 20 * scale);
        }
    }

    /// <summary>One app tile: its icon, name and state (Connected, Recommended, Installed, Not found), and a "Paid" label if it needs a plan.</summary>
    private void DrawTile(int i, int chosen, Vector2 size, float iconSize)
    {
        var app = Clients[i];
        var scale = Ui.Scale;
        using var id = ImRaii.PushId(app.Id);
        var start = ImGui.GetCursorScreenPos();
        var selected = i == chosen;
        // Untested apps are dimmed and can't be picked.
        var dim = app.Untested;
        var alpha = dim ? 0.4f : 1f;
        if ((ImGui.InvisibleButton("##tile", size) | Controls.Consume($"app:{app.Id}")) && !selected && !dim)
        {
            plugin.Config.ConnectClient = app.Id;
            plugin.Config.Save();
        }
        var hovered = ImGui.IsItemHovered();
        var hot = hovered && !dim;
        var dl = ImGui.GetWindowDrawList();
        var accent = selected ? Accent : hot ? Accent with { W = 0.6f } : new Vector4(1, 1, 1, dim ? 0.06f : 0.12f);
        dl.AddRectFilled(start, start + size, ImGui.GetColorU32(selected ? Accent with { W = 0.10f } : new Vector4(1, 1, 1, hot ? 0.06f : dim ? 0.015f : 0.03f)), 6 * scale);
        dl.AddRect(start, start + size, ImGui.GetColorU32(accent), 6 * scale, ImDrawFlags.None, selected ? 2 * scale : 1 * scale);

        var textColor = ImGui.GetColorU32((selected ? Accent : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]) with { W = alpha });
        var pad = (size.Y - iconSize) / 2;
        var left = Math.Min(pad, 12 * scale);
        // The app's own icon when it's installed; a generic symbol otherwise.
        if (AppIcons.Get(app.Id) is { } logo)
        {
            var at = start + new Vector2(left, pad);
            dl.AddImage(logo.Handle, at, at + new Vector2(iconSize), Vector2.Zero, Vector2.One, ImGui.GetColorU32(new Vector4(1, 1, 1, alpha)));
        }
        else
            using (Ui.IconFont())
            {
                var icon = app.Icon.ToIconString();
                var glyph = ImGui.CalcTextSize(icon);
                dl.AddText(start + new Vector2(left + (iconSize - glyph.X) / 2, (size.Y - glyph.Y) / 2), textColor, icon);
            }
        var textX = start.X + left + iconSize + 10 * scale;
        var line = ImGui.GetTextLineHeight();
        var top = start.Y + (size.Y - 2 * line) / 2;
        dl.AddText(new Vector2(textX, top), textColor, app.Name);
        // Connected: XIV MCP is set up in the app. Recommended only until any app is connected.
        var recommended = app.Id == "claude-desktop" && !connected.Any(c => c) && detected[i] != false;
        var (note, noteColor) = dim ? ("Coming soon", Muted) : connected[i] ? ("Connected", Green) : recommended ? ("Recommended", Accent)
            : detected[i] == false ? ("Not found", Muted) : detected[i] == true ? ("Installed", Muted) : ("", Muted);
        if (note.Length > 0) dl.AddText(new Vector2(textX, top + line), ImGui.GetColorU32(noteColor with { W = dim ? 0.8f : 1f }), note);

        // "Paid": a small amber label, top right on the large tiles, bottom right on the small ones (clear of long names).
        if (app.Paid)
        {
            ImGui.SetWindowFontScale(0.78f);
            var label = ImGui.CalcTextSize("Paid");
            var at = new Vector2(start.X + size.X - label.X - 10 * scale, app.Main ? start.Y + 6 * scale : start.Y + size.Y - label.Y - 7 * scale);
            dl.AddRect(at - new Vector2(4, 1) * scale, at + label + new Vector2(4, 1) * scale, ImGui.GetColorU32(Amber with { W = 0.6f * alpha }), 3 * scale);
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), at, ImGui.GetColorU32(Amber with { W = alpha }), "Paid");
            ImGui.SetWindowFontScale(1f);
        }

        if (hovered)
            Tooltip(dim ? $"{app.Name} is coming soon: its setup has not been tested with the app yet." :
                    (connected[i] ? $"XIV MCP is set up in {app.Name}." : detected[i] == false ? $"{app.Name} does not seem to be installed on this PC." : $"Connect {app.Name}") +
                    (app.Paid ? "\nNeeds a paid plan for regular use: the free plan's limits run out quickly with game control." : app.Id == "lmstudio" ? "\nFree: runs models on your own PC." : ""));
    }

    private void DrawClaudeDesktop(string endpoint, string? token, bool? installed)
    {
        Paragraph("Installs XIV MCP as a Claude Desktop extension.");
        if (installed == false) NotInstalled("Claude Desktop", "https://claude.ai/download");
        if (PrimaryButton(FontAwesomeIcon.Download, connected[Index("claude-desktop")] ? "Install again in Claude Desktop" : "Install in Claude Desktop"))
            results["claude-desktop"] = ClientInstaller.InstallClaudeDesktop(endpoint, token, iconPath);
        ImGui.SameLine();
        if (SecondaryButton(FontAwesomeIcon.FolderOpen, "Show file")) ClientInstaller.ShowMcpb(endpoint, token, iconPath);
        Tooltip("The extension file (xiv-mcp.mcpb). You can also install it in Claude Desktop under Settings → Extensions → Install Extension.");
        ResultLine("claude-desktop");
        Steps(installed != false && !ClientInstaller.OpensInstallScreen
            ? ["Drag xiv-mcp.mcpb from the folder that opens into the Claude Desktop window.", "Click Install.", "Start a new chat and ask about your character."]
            : ["Switch to Claude Desktop, which shows the extension, and click Install.", "Start a new chat and ask about your character."]);
        Hint("Claude stays connected while the game is closed. The game's tools appear as soon as you start it.");
        if (token is not null) Hint("The extension contains your access token. If you generate a new token, install it again.");
    }

    private void DrawClaudeCode(string endpoint, string? token, bool? installed)
    {
        Paragraph("Adds XIV MCP to Claude Code, for all your projects.");
        if (installed == false) NotInstalled("Claude Code", "https://claude.com/product/claude-code");
        var running = busy.ContainsKey("claude");
        using (ImRaii.Disabled(running))
            if (PrimaryButton(FontAwesomeIcon.Terminal, running ? "Adding…" : connected[Index("claude")] ? "Update in Claude Code" : "Add to Claude Code"))
            {
                busy["claude"] = true;
                results.TryRemove("claude", out _);
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try { results["claude"] = WithSkill("claude", await ClientInstaller.AddToClaudeCodeAsync(endpoint, token)); }
                    finally { busy.TryRemove("claude", out _); }
                });
            }
        Tooltip("Adds XIV MCP to Claude Code for you (claude mcp add-json), without a console window, with a 30-minute timeout for tools that take minutes. An earlier XIV MCP entry for all projects is replaced.");
        ResultLine("claude");
        Steps(["Start a new Claude Code session.", "Ask about your character."]);
        Gap(4);
        if (ImGui.TreeNode("Prefer to run the command yourself?"))
        {
            CommandBox("claude", ClaudeCommand(endpoint, token is null ? null : Masked), ClaudeCommand(endpoint, token), "Copy command");
            ImGui.TreePop();
        }
    }

    /// <summary>OpenCode 2, in the terminal and the desktop app: its settings file is written in place (see ClientInstaller.AddToOpencodeAsync).</summary>
    private void DrawOpencode(string endpoint, string? token, bool? installed)
    {
        Paragraph("Adds XIV MCP to OpenCode 2, in the terminal and the desktop app, for all your projects.");
        if (installed == false) NotInstalled("OpenCode", "https://opencode.ai/download");
        var running = busy.ContainsKey("opencode");
        using (ImRaii.Disabled(running))
            if ((PrimaryButton(FontAwesomeIcon.Plus, running ? "Adding…" : connected[Index("opencode")] ? "Update in OpenCode" : "Add to OpenCode")
                 | Controls.Consume("connect:opencode:add")) && !running)
            {
                busy["opencode"] = true;
                results.TryRemove("opencode", out _);
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try { results["opencode"] = WithSkill("opencode", await ClientInstaller.AddToOpencodeAsync(endpoint, token)); }
                    finally { busy.TryRemove("opencode", out _); }
                });
            }
        Tooltip($"Writes the entry to {ClientInstaller.OpencodeConfigPath}, OpenCode's settings for all your projects. Everything else in the " +
                "file stays as you wrote it, comments included, and the old file is backed up.");
        ResultLine("opencode");
        Steps(["Start OpenCode, or keep using it if it is open: it picks up the change by itself.", "Ask about your character."]);
        Hint("Needs OpenCode 2. OpenCode 1 reads the same settings but cannot read this entry, so if the opencode command is OpenCode 1, " +
             "XIV MCP leaves them alone and says so.");
    }

    private void DrawCodex(string endpoint, string? token, bool? installed)
    {
        Paragraph("Adds XIV MCP to Codex in the ChatGPT app, and to the Codex CLI and IDE extension. They share one configuration.");
        if (installed == false) NotInstalled("ChatGPT", "https://chatgpt.com/download");
        var added = ClientInstaller.CodexHasEntry();
        if (PrimaryButton(FontAwesomeIcon.Plus, added ? "Update in ChatGPT" : "Add to ChatGPT"))
            results["codex"] = WithSkill("codex", ClientInstaller.AddToCodex(endpoint, token));
        Tooltip($"Writes the entry to {ClientInstaller.CodexConfigPath}, Codex's configuration. Everything else in the file is kept, and the old file is backed up.");
        if (added && !results.ContainsKey("codex"))
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Green, "Already set up.");
        }
        ResultLine("codex");
        Steps(["Restart ChatGPT.", "Switch to Codex and ask about your character."]);
        Hint("XIV MCP shows up in Codex. ChatGPT's Chat mode only connects to servers on the internet, so it cannot reach the game.");
        Gap(4);
        if (ImGui.TreeNode("Prefer to do it by hand?"))
        {
            Hint("Run these in a terminal. The first line stores the token as an environment variable.");
            CommandBox("codex", CodexCommand(endpoint, token is null ? null : Masked), CodexCommand(endpoint, token), "Copy commands");
            if (ImGui.SmallButton("Copy config.toml entry")) ImGui.SetClipboardText(CodexToml(endpoint, token));
            ImGui.TreePop();
        }
    }

    /// <summary>
    /// LM Studio. Its current desktop app, Bionic, adds MCP servers in its own settings, so XIV MCP gives the values to paste there.
    /// The old LM Studio app reads mcp.json, which XIV MCP can write directly.
    /// </summary>
    private void DrawLmStudio(string endpoint, string? token, bool? installed)
    {
        Paragraph("Adds XIV MCP to LM Studio, for models running on your PC.");
        if (installed == false) NotInstalled("LM Studio", "https://lmstudio.ai/");
        if (PrimaryButton(FontAwesomeIcon.Plus, connected[Index("lmstudio")] ? "Update in LM Studio" : "Add to LM Studio"))
            results["lmstudio"] = ClientInstaller.AddToLmStudio(endpoint, token);
        Tooltip($"Writes the entry to {ClientInstaller.LmStudioTargetPath}. Everything else in the file is kept, and the old file is backed up.");
        ResultLine("lmstudio");
        Steps(ClientInstaller.IsBionic
            ? ["Load a model that supports tool use and ask about your character. No restart needed."]
            : ["In LM Studio, check that ffxiv is listed under Integrations → MCP.", "Load a model that supports tool use and ask about your character."]);
        Hint("Local models work fine. Costs, below, suggests two that handle XIV MCP's tools well.");
    }

    /// <summary>An app XIV MCP sets up by writing its config file: what it does, the button, then the steps after clicking.</summary>
    private void DrawConfigApp(string appId, bool? installed, string download, string what, string button, Func<ClientInstaller.Result> add, string file, string[] steps)
    {
        var app = Clients[Index(appId)];
        Paragraph(what);
        if (installed == false) NotInstalled(app.Name, download);
        if (PrimaryButton(FontAwesomeIcon.Plus, connected[Index(appId)] ? button.Replace("Add to", "Update in") : button)) results[appId] = WithSkill(appId, add());
        Tooltip($"Writes the entry to {file}. Everything else in the file is kept, and the old file is backed up.");
        ResultLine(appId);
        Steps(steps);
    }

    private void DrawLinkApp(ClientApp app, bool? installed, string link, string download, string what, string[] steps, string? note)
    {
        Paragraph(what);
        if (installed == false) NotInstalled(app.Name, download);
        var appName = app.Name.Split(' ')[0];
        if (PrimaryButton(FontAwesomeIcon.ExternalLinkAlt, $"Open in {appName}"))
            results[app.Id] = WithSkill(app.Id, ClientInstaller.OpenLink(link, appName));
        ImGui.SameLine();
        if (SecondaryButton(FontAwesomeIcon.Copy, "Copy link")) ImGui.SetClipboardText(link);
        Tooltip("The install link, with your token. Paste it into a browser if the button does nothing.");
        ResultLine(app.Id);
        Steps(steps);
        if (note is not null) Hint(note);
    }

    /// <summary>How to take XIV MCP out of the app again: a button where XIV MCP can do it safely, otherwise the app's own steps.</summary>
    private void DrawRemoval(ClientApp app)
    {
        if (Controls.Consume($"connect:{app.Id}:removal")) ImGui.SetNextItemOpen(true);
        if (!ImGui.TreeNode($"Remove XIV MCP from {app.Name}")) return;
        Gap(4);
        switch (app.Id)
        {
            case "claude-desktop":
                RemovalSteps(["In Claude Desktop, open Settings → Extensions.", "Select Final Fantasy XIV (XIV MCP) and click Uninstall. To keep it but stop using it, switch it off there instead."]);
                break;
            case "claude":
            {
                var running = busy.ContainsKey("claude-remove");
                using (ImRaii.Disabled(running))
                    if (SecondaryButton(FontAwesomeIcon.Trash, running ? "Removing…" : "Remove from Claude Code"))
                    {
                        busy["claude-remove"] = true;
                        results.TryRemove("claude-remove", out _);
                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            try { results["claude-remove"] = WithoutSkill("claude", await ClientInstaller.RemoveFromClaudeCodeAsync()); }
                            finally { busy.TryRemove("claude-remove", out _); }
                        });
                    }
                Tooltip("Runs claude mcp remove for the entry for all your projects, and for every project that has its own entry.");
                ResultLine("claude-remove");
                break;
            }
            case "codex":
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove from ChatGPT")) results["codex-remove"] = WithoutSkill("codex", ClientInstaller.RemoveFromCodex());
                Tooltip($"Deletes the XIV MCP entry from {ClientInstaller.CodexConfigPath}. Everything else in the file is kept, and the old file is backed up.");
                ResultLine("codex-remove");
                break;
            case "vscode":
                RemovalSteps(["In VS Code, open the Extensions view (the blocks icon on the left).", "Under MCP Servers – Installed, right-click ffxiv and choose Uninstall."]);
                break;
            case "cursor":
                RemovalSteps(["Open ~/.cursor/mcp.json in your user folder. Cursor's settings also list it under MCP.", "Delete the ffxiv entry and save the file."]);
                break;
            case "opencode":
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove from OpenCode") | Controls.Consume("connect:opencode:remove"))
                    results["opencode-remove"] = WithoutSkill("opencode", ClientInstaller.RemoveFromOpencode());
                Tooltip($"Deletes the XIV MCP entry from {ClientInstaller.OpencodeConfigPath}. Everything else in the file stays as you wrote it, " +
                        "and the old file is backed up.");
                ResultLine("opencode-remove");
                break;
            case "copilot":
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove from GitHub Copilot")) results["copilot-remove"] = WithoutSkill("copilot", ClientInstaller.RemoveFromCopilot());
                Tooltip($"Deletes the XIV MCP entry from {ClientInstaller.CopilotConfigPath}. Everything else in the file is kept, and the old file is backed up.");
                ResultLine("copilot-remove");
                break;
            case "grok":
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove from Grok Build")) results["grok-remove"] = WithoutSkill("grok", ClientInstaller.RemoveFromGrok());
                Tooltip($"Deletes the XIV MCP entry from {ClientInstaller.GrokConfigPath}. Everything else in the file is kept, and the old file is backed up.");
                ResultLine("grok-remove");
                break;
            case "lmstudio":
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove from LM Studio")) results["lmstudio-remove"] = ClientInstaller.RemoveFromLmStudio();
                Tooltip($"Deletes the XIV MCP entry from {ClientInstaller.LmStudioTargetPath}. Everything else in the file is kept, and the old file is backed up.");
                ResultLine("lmstudio-remove");
                break;
            default:
                RemovalSteps(["Delete the ffxiv entry from the app's MCP server settings."]);
                break;
        }
        Gap(6);
        Hint("To cut off every app at once, switch off the server (top right) or generate a new access token below.");
        ImGui.TreePop();
    }

    /// <summary>After an app was set up: adds the how-to skill to its skills folder, and says so under the button.</summary>
    private ClientInstaller.Result WithSkill(string appId, ClientInstaller.Result setUp)
    {
        if (!setUp.Ok || SkillInstaller.Root(appId) is null) return setUp;
        var skill = SkillInstaller.Install(appId, plugin.Config);
        nextDetect = DateTime.MinValue;
        return skill.Ok ? setUp with { Message = $"{setUp.Message} {skill.Message}" } : setUp with { Message = $"{setUp.Message} ({skill.Message})" };
    }

    /// <summary>After XIV MCP was taken out of an app: removes the how-to skill unless another app set up here reads the same folder.</summary>
    private ClientInstaller.Result WithoutSkill(string appId, ClientInstaller.Result removed)
    {
        if (!removed.Ok) return removed;
        var skill = SkillInstaller.Remove(appId, plugin.Config);
        nextDetect = DateTime.MinValue;
        return skill.Message.Length == 0 ? removed : removed with { Message = $"{removed.Message} {skill.Message}" };
    }

    /// <summary>
    /// The how-to skill: the guide (which tools to use for a task, how to watch a job) in the app's skills folder. Apps that read skills
    /// from a folder get it with the setup; Claude Desktop's chat takes an uploaded ZIP; other apps get the folder to copy.
    /// </summary>
    private void DrawSkill(ClientApp app)
    {
        if (app.Id == "lmstudio") return;
        Status(FontAwesomeIcon.BookOpen, Accent, "How-to skill");
        Gap(2);
        using var indent = ImRaii.PushIndent(ImGui.GetFrameHeight(), false);
        if (app.Id == "claude-desktop")
        {
            Hint("Claude Desktop's chat does not read the tips XIV MCP sends when it connects. A short skill tells Claude to look up how " +
                 "to do a task (get_guide) before it starts.");
            if (SecondaryButton(FontAwesomeIcon.FileArchive, "Save the skill")) results["skill"] = SkillInstaller.SaveDesktopZip();
            ResultLine("skill");
            Steps(["In Claude Desktop, open Settings → Capabilities and turn on code execution if it is off (skills need it).",
                   "Under Skills, upload xiv-mcp-skill.zip from the folder that opens."]);
            return;
        }
        if (SkillInstaller.Root(app.Id) is null)
        {
            Hint("If your app reads Agent Skills (SKILL.md files), this folder tells your assistant which tools to use for a task.");
            if (SecondaryButton(FontAwesomeIcon.FolderOpen, "Save the skill folder")) results["skill"] = SkillInstaller.SaveFolder();
            ResultLine("skill");
            return;
        }
        if (plugin.Config.SkillAppsOverMcp.Contains(app.Id))
        {
            Hint($"{app.Name} reads the how-to skill from XIV MCP itself, so it needs no folder. XIV MCP keeps it current.");
            return;
        }
        var state = skills[Index(app.Id)];
        Hint(state switch
        {
            SkillInstaller.State.Current => $"Installed and up to date: {app.Name} knows which tools to use for a task. XIV MCP keeps it current.",
            SkillInstaller.State.Outdated => "Installed from an older XIV MCP. It is updated the next time the plugin starts, or now with the button.",
            SkillInstaller.State.NotOurs => "A skill folder named xiv-mcp exists that XIV MCP did not make, so it is left alone.",
            _ => $"Tells {app.Name} which tools to use for a task and how to watch long jobs. Added when you set up XIV MCP above.",
        });
        if (state != SkillInstaller.State.NotOurs)
        {
            if (SecondaryButton(FontAwesomeIcon.BookOpen, state == SkillInstaller.State.None ? "Add the skill" : "Update the skill"))
            {
                results["skill"] = SkillInstaller.Install(app.Id, plugin.Config);
                nextDetect = DateTime.MinValue;
            }
            if (state != SkillInstaller.State.None)
            {
                ImGui.SameLine();
                if (SecondaryButton(FontAwesomeIcon.Trash, "Remove the skill"))
                {
                    var removed = SkillInstaller.Remove(app.Id, plugin.Config);
                    results["skill"] = removed.Message.Length == 0 ? removed with { Message = "Removed." } : removed;
                    nextDetect = DateTime.MinValue;
                }
            }
            Tooltip($"The skill lives in {SkillInstaller.Root(app.Id)}\\xiv-mcp.");
        }
        ResultLine("skill");
    }

    private void RemovalSteps(string[] steps)
    {
        for (var i = 0; i < steps.Length; i++)
        {
            if (i > 0) Gap(3);
            ImGui.TextColored(Accent, $"{i + 1}.");
            ImGui.SameLine();
            using (Wrap()) ImGui.TextUnformatted(steps[i]);
        }
    }

    /// <summary>
    /// What using the chosen app with XIV MCP costs: for LM Studio, the hardware the model runs on (and Bionic's cloud models); for the
    /// others, tokens, and with them the provider's plan or usage billing.
    /// </summary>
    private void DrawCosts(ClientApp app)
    {
        Status(FontAwesomeIcon.Coins, Amber, "Costs");
        Gap(4);
        using var indent = ImRaii.PushIndent(ImGui.GetFrameHeight(), false);
        if (app.Id == "lmstudio")
        {
            Hint("Models that run on your own PC work fine with XIV MCP and cost nothing per request. Pick one with tool support and a " +
                 "large context window. Two that handle this well, both in Bionic's staff picks:");
            Gap(2);
            Bullet("GPT-OSS 20B", "OpenAI's open model, built for tool use. Runs on a graphics card with 16 GB of memory.");
            Bullet("Qwen3.6 35B A3B", "Fast for its size and good with tools, but needs more memory.");
            Gap(4);
            Status(FontAwesomeIcon.ExclamationTriangle, Amber, "Running a model locally is a strain on your hardware. It takes a lot of graphics and " +
                   "system memory, and while you play it shares the graphics card with the game: expect a lower frame rate and a hotter, louder PC.");
            Gap(4);
            Hint("Bionic can also use models in the cloud. Those are paid by use: see Settings → Billing and Usage in Bionic.");
            Gap(4);
            Hint("XIV MCP itself is free.");
            return;
        }
        {
            Hint("Every time your assistant reads the game or acts in it, the AI model handles a request, and that uses tokens. Controlling " +
                 "the game uses many: each tool call is a request, and a job such as a dungeon run can make hundreds of them.");
            Gap(4);
            Hint("Claude, ChatGPT, GitHub Copilot and Cursor include a small amount of use on their free plans, and game control uses it up " +
                 "quickly. For regular use you need a paid plan. With an API key, every token is billed, with no limit unless you set one with the provider.");
            Gap(4);
            Hint("OpenCode works with the provider you sign in to (one of these plans, an API key, or OpenCode's own models), so the same applies.");
            Gap(4);
            Hint("LM Studio runs models on your own PC and costs nothing extra, but small models handle this many tools poorly.");
            Gap(4);
            Hint("XIV MCP itself is free. It cannot see how many tokens your assistant uses, so check the usage page of your plan.");
        }
    }

    /// <summary>A bulleted line: a bold-ish name, then a muted explanation; wrapped lines stay indented under the text.</summary>
    private void Bullet(string name, string text)
    {
        ImGui.TextColored(Accent, "•");
        ImGui.SameLine();
        ImGui.TextUnformatted(name);
        ImGui.SameLine();
        using (Wrap()) ImGui.TextColored(Muted, text);
    }

    private void DrawOtherApp(string endpoint, string? token)
    {
        Paragraph("Any app that supports MCP servers over HTTP can connect.");
        CommandBox("json", JsonConfig(endpoint, token is null ? null : Masked), JsonConfig(endpoint, token), "Copy JSON");
        Steps(["Add the JSON to the app's MCP server settings.", "Restart the app and ask about your character."]);
        Hint("Apps that can only start programs on your PC (stdio) cannot use this. Claude Desktop is one of them: use its button instead.");
    }

    private void DrawServerAndToken(string endpoint)
    {
        var config = plugin.Config;
        var server = plugin.Server;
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
            }
            Tooltip("Generate a new token. Connected apps must then be set up again.");
            ImGui.TextColored(Muted, "The token stays the same across game restarts until you generate a new one.");
        }
        ImGui.Unindent();
    }

    // ---------------------------------------------------------------- pieces

    private const string Masked = "••••••";

    /// <summary>Vertical space, in unscaled pixels.</summary>
    private static void Gap(float pixels) => ImGui.Dummy(new Vector2(0, pixels * Ui.Scale));

    /// <summary>Wraps at the reading width (see <see cref="textWidth"/>), counted from the left edge of the tab.</summary>
    private IDisposable Wrap()
    {
        ImGui.PushTextWrapPos(textLeft + textWidth);
        return new Ui.Popper(ImGui.PopTextWrapPos);
    }

    private void Paragraph(string text)
    {
        using (Wrap()) ImGui.TextUnformatted(text);
        Gap(8);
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

    private void NotInstalled(string app, string download)
    {
        Status(FontAwesomeIcon.ExclamationTriangle, Amber, $"{app} does not seem to be installed on this PC.");
        ImGui.SameLine();
        if (ImGui.SmallButton($"Get {app}")) Dalamud.Utility.Util.OpenLink(download);
        Gap(6);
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

    private void ResultLine(string id)
    {
        if (!results.TryGetValue(id, out var r)) return;
        Gap(4);
        Status(r.Ok ? FontAwesomeIcon.Check : FontAwesomeIcon.ExclamationTriangle, r.Ok ? Green : Red, r.Message);
    }

    /// <summary>What to do next, numbered, with room between the steps. Wrapped lines stay indented under their step.</summary>
    private void Steps(string[] steps)
    {
        Gap(12);
        ImGui.TextColored(Muted, "Then:");
        Gap(2);
        for (var i = 0; i < steps.Length; i++)
        {
            if (i > 0) Gap(3);
            ImGui.TextColored(Accent, $"{i + 1}.");
            ImGui.SameLine();
            using (Wrap()) ImGui.TextUnformatted(steps[i]);
        }
        Gap(10);
    }

    private void CommandBox(string id, string preview, string copy, string buttonLabel)
    {
        var lines = preview.Count(ch => ch == '\n') + 1;
        // Long commands wrap inside the box; leave room for that.
        using (Ui.MonoFont())
            lines = Math.Max(lines, (int)Math.Ceiling(ImGui.CalcTextSize(preview, false, textWidth - 20 * Ui.Scale).Y / ImGui.GetTextLineHeight()));
        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0.25f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 8) * Ui.Scale))
        using (ImRaii.Child($"##cmd-{id}", new Vector2(textWidth, ImGui.GetTextLineHeightWithSpacing() * lines + 18 * Ui.Scale), true))
        using (Ui.MonoFont())
        {
            ImGui.PushTextWrapPos();
            ImGui.TextColored(Cyan, preview);
            ImGui.PopTextWrapPos();
        }
        Gap(4);
        if (PrimaryButton(FontAwesomeIcon.Copy, $"{buttonLabel}##{id}")) ImGui.SetClipboardText(copy);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Muted, "Your token is filled in when copying.");
    }

    // By hand, the timeout goes in MCP_TOOL_TIMEOUT: a JSON argument (mcp add-json) loses its quotes in Windows PowerShell.
    private static string ClaudeCommand(string endpoint, string? token) =>
        $"setx MCP_TOOL_TIMEOUT {ClientSetup.ClaudeCodeTimeoutMs}\n" +
        $"claude mcp add --scope user --transport http {ClientSetup.ServerName} {endpoint}" + (token is null ? "" : $" --header \"Authorization: Bearer {token}\"");

    private static string CodexCommand(string endpoint, string? token) => token is null
        ? $"codex mcp add {ClientSetup.ServerName} --url {endpoint}"
        : $"setx XIVMCP_TOKEN \"{token}\"\ncodex mcp add {ClientSetup.ServerName} --url {endpoint} --bearer-token-env-var XIVMCP_TOKEN";

    private static string CodexToml(string endpoint, string? token) => ClientSetup.MergeCodexConfig("", endpoint, token);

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

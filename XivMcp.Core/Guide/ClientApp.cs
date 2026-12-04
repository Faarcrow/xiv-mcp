using System;

namespace XivMcp.Guide;

/// <summary>
/// The AI app on the other end of a session, from the name it sends when it connects (initialize's clientInfo.name). Apps report
/// it themselves: it fits texts and time limits to the app, never decides what is allowed.
/// </summary>
public enum ClientApp { Unknown, ClaudeCode, ClaudeDesktop, Codex, VsCode, CopilotCli, Cursor, Grok, Opencode }

/// <summary>How long one call may wait for a job in an app, and whether the app keeps the conversation free meanwhile.</summary>
/// <param name="Limit">Below the app's own time limit for one tool call.</param>
/// <param name="Backgrounds">The app moves a long call to the background and wakes the model when it ends, so the player can keep talking.</param>
public sealed record JobWaiting(TimeSpan Limit, bool Backgrounds);

public static class ClientApps
{
    /// <summary>The app behind a clientInfo.name; names checked against each app's source or logs (2026-12).</summary>
    public static ClientApp FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return ClientApp.Unknown;
        // Sessions keep "name version" (e.g. "opencode 2.4.3"): the version is not part of the name.
        var n = System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"\s+v?\d[\w.+-]*$", "");
        if (n.Equals("claude-code", StringComparison.OrdinalIgnoreCase)) return ClientApp.ClaudeCode;
        // Claude Desktop's chat, and its Code tab and Cowork for servers from the Desktop's own settings.
        if (n.Equals("claude-ai", StringComparison.OrdinalIgnoreCase) || n.StartsWith("local-agent-mode", StringComparison.OrdinalIgnoreCase))
            return ClientApp.ClaudeDesktop;
        if (n.Equals("codex-mcp-client", StringComparison.OrdinalIgnoreCase)) return ClientApp.Codex;
        if (n.StartsWith("Visual Studio Code", StringComparison.OrdinalIgnoreCase)) return ClientApp.VsCode;
        if (n.Equals("copilot-cli", StringComparison.OrdinalIgnoreCase) || n.Equals("github-copilot-developer", StringComparison.OrdinalIgnoreCase))
            return ClientApp.CopilotCli;
        if (n.StartsWith("cursor", StringComparison.OrdinalIgnoreCase)) return ClientApp.Cursor;
        if (n.StartsWith("grok", StringComparison.OrdinalIgnoreCase)) return ClientApp.Grok;
        if (n.Equals("opencode", StringComparison.OrdinalIgnoreCase)) return ClientApp.Opencode;
        return ClientApp.Unknown;
    }

    /// <summary>
    /// How wait_for_job behaves in an app. Claude Code moves a call that runs past two minutes to the background and wakes the model
    /// when it settles, so one wait may last long (below the 30-minute timeout the Connect tab sets). Elsewhere a waiting call holds
    /// the conversation and the app gives up after its limit for one call: Copilot CLI 30 s, Claude Desktop 240 s, Codex and the
    /// Cursor CLI 60 s; the rest get the same minute.
    /// </summary>
    public static JobWaiting Waiting(ClientApp app) => app switch
    {
        ClientApp.ClaudeCode => new(TimeSpan.FromMinutes(25), true),
        ClientApp.ClaudeDesktop => new(TimeSpan.FromSeconds(200), false),
        ClientApp.CopilotCli => new(TimeSpan.FromSeconds(25), false),
        _ => new(TimeSpan.FromSeconds(50), false),
    };
}

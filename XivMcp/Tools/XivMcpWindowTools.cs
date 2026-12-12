using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Util;
using XivMcp.Windows;

namespace XivMcp.Tools;

/// <summary>
/// XIV MCP's own window: showing it on a tab, screenshots of the game or of the window, and (dev builds only) pressing its controls,
/// so it can be tested without simulated mouse input.
/// </summary>
internal static class XivMcpWindowTools
{
    /// <summary>The tool's tab names and the window's tab keys.</summary>
    private static readonly Dictionary<string, string> Tabs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["connect"] = "Connect", ["modules"] = "Modules", ["plugins"] = "Plugins", ["third_party"] = "Third-party", ["jobs"] = "Jobs", ["overlay"] = "Overlay", ["info"] = "Info",
    };

    public static IEnumerable<McpTool> Create(Func<ConfigWindow> window, Func<OverlayWindow> overlay, Func<JobManager?> jobs, bool dev, Func<bool>? devEnabled = null)
    {
        yield return new McpTool
        {
            Name = "show_xivmcp_window",
            Description = "Opens XIV MCP's settings window (/xivmcp) in game on a tab, to show the player a job, a plugin or a setting.\n" +
                          "Tabs: 'jobs' (with 'job' to unfold and scroll to it), 'third_party' (with 'plugin': its permissions), 'plugins' (the " +
                          "plugins XIV MCP drives and what each needs, for setting them up), modules, connect, overlay, info. 'close' closes it. " +
                          "It only shows the window; nothing in it is changed. Requires 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "tab": { "type": "string", "enum": ["connect", "modules", "plugins", "third_party", "jobs", "overlay", "info"], "description": "The tab to show (default jobs)." },
                    "job": { "type": "string", "description": "A job id or name from list_jobs: opens the Jobs tab with that job unfolded." },
                    "plugin": { "type": "string", "description": "A third-party plugin's internal name: opens the Third-party tab with its card unfolded." },
                    "close": { "type": "boolean", "description": "Close the window instead (default false)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, _) =>
            {
                var w = window();
                if (args.Node("close")?.GetValue<bool>() == true)
                {
                    await Svc.Framework.RunOnFrameworkThread(() => w.IsOpen = false).ConfigureAwait(false);
                    return new { open = false };
                }
                var jobArg = args.String("job");
                var plugin = args.String("plugin");
                var tabArg = args.String("tab") ?? (plugin is not null ? "third_party" : "jobs");
                if (!Tabs.TryGetValue(tabArg, out var tab)) throw new ToolException($"Unknown tab '{tabArg}'. Use one of: {string.Join(", ", Tabs.Keys)}.");
                string? jobId = null;
                if (jobArg is not null)
                {
                    var manager = jobs() ?? throw new ToolException("Background jobs are not available.");
                    jobId = manager.Get(jobArg).Id; // throws for an unknown job
                    tab = "Jobs";
                }
                if (plugin is not null) tab = "Third-party";
                await Svc.Framework.RunOnFrameworkThread(() => w.Show(tab, jobId, plugin)).ConfigureAwait(false);
                return new { open = true, tab = Tabs.First(t => t.Value == tab).Key, job = jobId, plugin };
            },
        };

        yield return new McpTool
        {
            Name = "take_screenshot",
            Description = "Takes a screenshot of the game screen, plugin windows included, and returns it as an image.\n" +
                          "area: 'game' (the whole game window, default), 'xivmcp' (only XIV MCP's own window, which must be open) or 'overlay' " +
                          "(only the activity overlay, shown while a tool call or job runs). The screen can show chat, tells and other players' " +
                          "names, so only describe what the player asked about. Large screenshots are scaled down to 'max_width' pixels across. " +
                          "Follows the 'Screen' setting in /xivmcp, which asks the player by default.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "area": { "type": "string", "enum": ["game", "xivmcp", "overlay"], "description": "What to capture (default game)." },
                    "max_width": { "type": "integer", "minimum": 320, "maximum": 3840, "description": "Scale down to at most this width in pixels (default 1600)." }
                  }
                }
                """,
            ReadOnly = true,
            Handler = async (args, ct) =>
            {
                var area = args.String("area") ?? "game";
                if (area is not ("game" or "xivmcp" or "overlay")) throw new ToolException("area must be game, xivmcp or overlay.");
                var maxWidth = args.Int("max_width", 1600, 320, 3840);
                var w = window();
                (System.Numerics.Vector2 Position, System.Numerics.Vector2 Size)? bounds = null;
                if (area == "xivmcp")
                {
                    bounds = await Svc.Framework.RunOnFrameworkThread(() => w.IsOpen ? w.Bounds : null).ConfigureAwait(false);
                    if (bounds is null) throw new ToolException("The XIV MCP window is not open. Open it with show_xivmcp_window first.");
                }
                else if (area == "overlay")
                {
                    var o = overlay();
                    bounds = await Svc.Framework.RunOnFrameworkThread(() => o.Shown ? o.Bounds : null).ConfigureAwait(false);
                    if (bounds is null) throw new ToolException("The overlay is not shown: nothing is running (or it is turned off in /xivmcp → Overlay).");
                }
                // Let a closing approval window (the default 'Ask') disappear first.
                await Task.Delay(150, ct).ConfigureAwait(false);
                var shot = await ScreenCapture.GameWindow(ct).ConfigureAwait(false);
                var full = (shot.Width, shot.Height);
                if (bounds is { } b) shot = shot.Crop((int)b.Position.X, (int)b.Position.Y, (int)b.Size.X, (int)b.Size.Y);
                var scaled = shot.FitWidth(maxWidth);
                var png = new Canvas(scaled).ToPng();
                var data = new
                {
                    area,
                    captured = new { width = shot.Width, height = shot.Height },
                    image = new { width = scaled.Width, height = scaled.Height },
                    gameWindow = new { width = full.Width, height = full.Height },
                };
                return new ToolResultWithImages(data, [new ToolImage(png, area switch { "xivmcp" => "The XIV MCP window.", "overlay" => "The activity overlay.", _ => "The game screen." })]);
            },
        };

        if (!dev) yield break;

        yield return new McpTool
        {
            Available = () => devEnabled?.Invoke() ?? false,
            Name = "capture_ui_events",
            Description = "Development builds only: records the callbacks (with values) and component events that game windows send.\n" +
                          "From the player or any plugin; optionally only some windows (addon names, e.g. [\"ColorantColoring\", \"ContextMenu\", " +
                          "\"SelectYesno\"]). mode 'timed' (default) records for 'seconds' and returns them: ask the player to do the action by " +
                          "hand meanwhile. 'start' starts recording and returns at once, 'stop' ends it and returns everything since (to watch a " +
                          "job: start, run the job, stop). A recording left running stops itself after 10 minutes.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "mode": { "type": "string", "enum": ["timed", "start", "stop"], "description": "Default timed." },
                    "addons": { "type": "array", "items": { "type": "string" }, "description": "Window (addon) names to record; all when left out." },
                    "seconds": { "type": "integer", "minimum": 5, "maximum": 55, "description": "mode timed: how long to record (default 45; MCP clients stop waiting for an answer after about a minute)." }
                  }
                }
                """,
            // Only watches (a hook that records and passes everything on), so it may run while a job step drives the game.
            ReadOnly = true,
            Handler = async (args, ct) =>
            {
                var addons = args.Node("addons")?.AsArray().Select(n => n?.ToString() ?? "").Where(s => s.Length > 0).ToList() ?? [];
                switch (args.String("mode") ?? "timed")
                {
                    case "start":
                        var generation = await Svc.Framework.RunOnFrameworkThread(() => UiEventRecorder.Start(addons)).ConfigureAwait(false);
                        _ = Task.Delay(TimeSpan.FromMinutes(10)).ContinueWith(_ =>
                            Svc.Framework.RunOnFrameworkThread(() => { if (UiEventRecorder.Generation == generation) UiEventRecorder.Stop(); }));
                        return new { recording = true, stopsBy = DateTime.UtcNow.AddMinutes(10) };
                    case "stop":
                        var recorded = await Svc.Framework.RunOnFrameworkThread(UiEventRecorder.Stop).ConfigureAwait(false);
                        return new { count = recorded.Count, events = recorded };
                    case "timed":
                        break;
                    default:
                        throw new ToolException("mode must be timed, start or stop.");
                }
                var seconds = args.Int("seconds", 45, 5, 55);
                await Svc.Framework.RunOnFrameworkThread(() => UiEventRecorder.Start(addons)).ConfigureAwait(false);
                try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false); }
                finally
                {
                    // Also when the call is cancelled (a client that gave up waiting): the hook must not keep recording.
                    await Svc.Framework.RunOnFrameworkThread(() => UiEventRecorder.Stop()).ConfigureAwait(false);
                }
                var entries = await Svc.Framework.RunOnFrameworkThread(UiEventRecorder.Stop).ConfigureAwait(false);
                return new { seconds, count = entries.Count, events = entries };
            },
        };

        yield return new McpTool
        {
            Available = () => devEnabled?.Invoke() ?? false,
            Name = "press_xivmcp_control",
            Description = "Development builds only: presses a control in XIV MCP's own window as if it were clicked, to test the window.\n" +
                          "It runs the same code as a click. Without 'control' it lists the controls on screen now, by id: 'tab:<name>' (e.g. " +
                          "'tab:Plugins'), 'job:<id>:<pause|resume|retry|skip|cancel|fold|show-earlier|hide-earlier>', 'overlay:preview', " +
                          "'overlay:reset-position', 'overlay:layout:<minimal|full>', 'overlay:job:<id>:<pause|resume|retry|cancel|expand|open>', " +
                          "'overlay:lumi' (switches Full and Minimal), 'overlay:sample:<many|job|call>' (the preview's content), " +
                          "Connect tab: 'app:<id>', 'host:<id>', 'scope:<project|global>', 'connect:folder=<path>' (types the project folder), " +
                          "'connect:<setup|new-folder|skill|gitignore|by-hand|server>', 'setup:<row>:<update|remove>'. " +
                          "Cancel asks for a second press within 4 seconds, like a click. The approval window and the permission settings can't be " +
                          "pressed. Only controls on screen can be pressed.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "control": { "type": "string", "description": "The control id, e.g. \"tab:Jobs\" or \"job:41b72ca5:pause\". Leave out to list them." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, _) =>
            {
                var w = window();
                var control = args.String("control");
                if (control is null) return new { controls = w.Controls.Visible.Order().ToList() };
                if (!await w.Controls.Request(control, TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                    throw new ToolException($"'{control}' is not on screen right now (open the window with show_xivmcp_window). Shown: {string.Join(", ", w.Controls.Visible.Order())}.");
                await Task.Delay(100).ConfigureAwait(false); // a few frames, so the controls listed below reflect the press
                return new { pressed = control, controls = w.Controls.Visible.Order().ToList() };
            },
        };

        yield return new McpTool
        {
            Available = () => devEnabled?.Invoke() ?? false,
            Name = "preview_approval",
            Description = "Development builds only: shows a made-up approval window in game, to review how a window looks before a tool shows it.\n" +
                          "Nothing happens whatever the player answers; the answer (the button pressed, the options picked) comes back. 'window' " +
                          "has every part XIV MCP's own tools can set: title (required) and context (each a string, or runs: strings and cells), facts [{label, value}], sections (in order: " +
                          "{type:\"list\", heading?, items}, {type:\"table\", heading?, columns [{name, align: left|right}], rows, total?, note?}, " +
                          "{type:\"facts\", heading?, facts}, {type:\"picks\", heading?, columns, items [{lead, ways, question?, hints?}], total?, note?, pickAt? (the way cell with the dropdown, default 0)}: a table whose items with several ways are picked in a dropdown), choices [{label, options} or {label, columns, rows} for options as table rows, hints? (shown on hover, per option)], irreversible, warning, risk (low, medium, high, " +
                          "critical), ifApproved, ifDeclined, ifApprovedItems / ifDeclinedItems (bullets under those lines), approveLabel, declineLabel, offerSession, offerAlways, source, timeoutSeconds " +
                          "(5-600, default 120). A cell (in runs, items, rows) is a string or {text, item?, hq?, count?, plugin?, swatch?}: an item id or a plugin's internal " +
                          "name for its icon, or a color swatch (\"#RRGGBB\", a dye's), a count drawn before it (\"5x\"). It waits up to 50 s for the answer; if the window is still up, call again with its 'id' to wait more.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "window": { "type": "object", "description": "The window to show (see the description for its parts)." },
                    "id": { "type": "string", "description": "A preview shown before: wait for its answer instead of showing a new one." }
                  }
                }
                """,
            // Shows a window of XIV MCP's own and changes nothing, whatever the answer.
            ReadOnly = true,
            Handler = async (args, ct) =>
            {
                string id;
                if (args.Node("window") is { } node)
                {
                    if (args.String("id") is not null) throw new ToolException("Give 'window' to show a new preview, or 'id' to wait for one shown before, not both.");
                    var prompt = DeveloperApproval.Read(node as JsonObject ?? throw new ToolException("'window' is an object.")) with { Preview = true };
                    prompt = prompt with { Source = prompt.Source ?? args.Caller?.Name };
                    id = Guid.NewGuid().ToString("N")[..8];
                    // Not tied to this call: the window stays up for its own timeout even when the client stops waiting.
                    Previews[id] = (prompt, Consent.Ask(prompt, CancellationToken.None));
                }
                else id = args.String("id") ?? throw new ToolException("Give 'window' (the window to show) or 'id' (a preview shown before).");
                if (!Previews.TryGetValue(id, out var preview)) throw new ToolException($"No preview '{id}' is waiting (answered ones are only reported once).");
                await Task.WhenAny(preview.Answer, Task.Delay(TimeSpan.FromSeconds(50), ct)).ConfigureAwait(false);
                if (!preview.Answer.IsCompleted)
                    return new { id, state = "open", next = $"Still up in game. Call preview_approval with id \"{id}\" to wait for the answer." };
                Previews.TryRemove(id, out _);
                return Answered(id, preview.Prompt, await preview.Answer.ConfigureAwait(false));
            },
        };
    }

    /// <summary>Previews shown by preview_approval and not reported yet, by id.</summary>
    private static readonly ConcurrentDictionary<string, (ApprovalPrompt Prompt, Task<PromptAnswer> Answer)> Previews = new();

    private static object Answered(string id, ApprovalPrompt prompt, PromptAnswer answer) => new
    {
        id,
        state = "answered",
        answer = answer.How switch
        {
            PromptEnd.Approved => answer.Decision switch
            {
                ApprovalDecision.ApprovedForSession => "approved_for_session",
                ApprovalDecision.AlwaysAllow => "always_allow",
                _ => "approved_once",
            },
            PromptEnd.TimedOut => "no_answer",
            var how => PromptEnds.Code(how),
        },
        button = answer.How switch
        {
            PromptEnd.Approved => answer.Decision switch
            {
                ApprovalDecision.ApprovedForSession => "Approve for this session",
                ApprovalDecision.AlwaysAllow => "Always allow",
                _ => prompt.ApproveText,
            },
            PromptEnd.Declined => prompt.DeclineText,
            _ => null,
        },
        picks = prompt.Choices.Count == 0 ? null : prompt.Choices.Select((c, i) => new
        {
            choice = c.Label,
            picked = i < answer.Picks.Count && answer.Picks[i] >= 0 ? c.Options[answer.Picks[i]] : null,
        }).ToList(),
    };
}

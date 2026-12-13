using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;
using XivMcp.Voyages;

namespace XivMcp.Tools;

/// <summary>
/// Repairing and deploying the free company's submersibles at the voyage control panel in the FC workshop, through the panel's own
/// menus and windows: Submersible Management → the vessel → Repair (CompanyCraftSupply), View previous voyage log → Redeploy, or
/// Deploy on a subaquatic voyage → the sea (SubmarineExplorationMapSelect) → the points (AirShipExploration) → the voyage details
/// (AirShipExplorationDetail) → Deploy. The window steps follow what AutoRetainer's voyage automation does with the same windows.
/// </summary>
internal static class SubmarineTools
{
    private const uint RepairMaterials = 10373, Ceruleum = 10155;

    // The panel's menu entries, from the game's own texts in the client's language: the top menu's entry is the panel talk's main
    // option, the vessel menus' are lines of its dialogue sheet (by key), Quit and Cancel are Addon rows. Checked 2026-12-13: the same
    // words as the lists once written here by hand for English, German, French and Japanese, and Recall in every language now.
    private const uint PanelTalk = 721343;
    private const uint QuitText = 5, CancelText = 2;

    private sealed record PanelTexts(string? SubmersibleManagement, string? Repair, string? PreviousLog, string? DeployNew, string? Recall,
                                     string? Nothing, string? QuitVessel, string? Cancel);

    private static readonly Lazy<PanelTexts> Texts = new(() =>
    {
        var talk = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.CustomTalk>().GetRowOrDefault(PanelTalk);
        var sheet = talk is { } t ? $"custom/{(PanelTalk & 0xFFFF) / 100:D3}/{t.Name.ExtractText()}" : null;
        string? Line(string key) => sheet is null ? null : Excel.DialogueLine(sheet, key);
        string? Addon(uint row) => Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRowOrDefault(row)?.Text.ExtractText() is { Length: > 0 } text ? text : null;
        var texts = new PanelTexts(talk?.MainOption.ExtractText() is { Length: > 0 } main ? main : null, Line("_SUBMARINE_CMD_REPAIR_PARTS"),
                                   Line("_SUBMARINE_CMD_RESULT"), Line("_SUBMARINE_CMD_EXPEDITION"), Line("_SUBMARINE_VOY_CUR_COND"),
                                   Line("_SUBMARINE_SELECT_EXIT"), Addon(QuitText), Addon(CancelText));
        if (texts.SubmersibleManagement is null || texts.Repair is null || texts.PreviousLog is null || texts.DeployNew is null || texts.Recall is null)
            Svc.Log.Warning($"[MCP] The voyage control panel's menu texts are not all in the game data: {texts}");
        return texts;
    });

    private static readonly string[] Parts = ["hull", "stern", "bow", "bridge"];

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "recall_submersible",
            Description = "Recalls a submersible from its voyage at once, as the voyage panel's \"Recall submersible\" does: no loot.\n" +
                          "The voyage is cancelled and the Ceruleum Tanks used for it are not refunded. Its previous route for " +
                          "deploy_submersible is then the cancelled one. The character must stand at the voyage control panel in the FC " +
                          "workshop. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "submersible": { "type": "string", "description": "The submersible's name." }
                  },
                  "required": ["submersible"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled(config);
                var name = args.String("submersible") ?? throw new ToolException("'submersible' is required.");
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await LoadVessels(ct).ConfigureAwait(false);
                    var vessel = await Game.Run(() => FindVessel(name)).ConfigureAwait(false);
                    if (!vessel.OnVoyage) throw new ToolException($"{vessel.Name} is not out on a voyage.");
                    var log = new List<string>();
                    await RecallVessel(vessel, log, ct).ConfigureAwait(false);
                    return new { recalled = vessel.Name, log, next = "deploy_submersible with a route to send it out again" };
                }
                finally
                {
                    await Leave(ct).ConfigureAwait(false);
                    InventoryActionTools.Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "repair_submersible",
            Description = "Repairs a submersible's worn parts with Magitek Repair Materials from the bags.\n" +
                          "Every part below 'below_percent' (default 100: every worn part); get_submersibles shows each part's condition. Not " +
                          "while it is out on a voyage. The character must stand at the voyage control panel in the FC workshop. Requires " +
                          "'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "submersible": { "type": "string", "description": "The submersible's name." },
                    "below_percent": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Repair parts below this condition (default 100)." }
                  },
                  "required": ["submersible"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled(config);
                var name = args.String("submersible") ?? throw new ToolException("'submersible' is required.");
                var below = args.Int("below_percent", 100, 1, 100);
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await LoadVessels(ct).ConfigureAwait(false);
                    var vessel = await Game.Run(() => FindVessel(name)).ConfigureAwait(false);
                    if (vessel.OnVoyage) throw new ToolException($"{vessel.Name} is out on a voyage until {Locale.ResultText.Time(vessel.Returns)}; repair it when it is back.");
                    var log = new List<string>();
                    await OpenVessel(vessel, log, ct).ConfigureAwait(false);
                    var repaired = await RepairParts(vessel, below, log, ct).ConfigureAwait(false);
                    await Leave(ct).ConfigureAwait(false);
                    return new { submersible = vessel.Name, repaired, condition = Condition(vessel), log };
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "collect_submersible",
            Description = "Collects the loot of submersibles that are back from their voyage, without sending them out again.\n" +
                          "Only then does the game raise their rank and unlock the sectors they found. Returns the rank-ups, the sectors newly " +
                          "unlocked and explored, and per submersible its rank, range and the sectors it can visit now (unexplored ones first: " +
                          "exploring them unlocks more). The character must stand at the voyage control panel in the FC workshop. Requires " +
                          "'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "submersible": { "type": "string", "description": "The submersible's name (default: every one that is back)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled(config);
                var name = args.String("submersible");
                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await LoadVessels(ct).ConfigureAwait(false);
                    var vessels = await Game.Run(() => name is null ? Returned() : [FindVessel(name)]).ConfigureAwait(false);
                    if (vessels.Count == 0) throw await Game.Run(NoneReturned).ConfigureAwait(false);
                    var before = await Game.Run(Fleet).ConfigureAwait(false);
                    var log = new List<string>();
                    var collected = 0;
                    foreach (var vessel in vessels)
                    {
                        if (vessel.OnVoyage) throw new ToolException($"{vessel.Name} is still out on a voyage until {Locale.ResultText.Time(vessel.Returns)}.");
                        XivMcp.Jobs.CallStatus.Set($"Collecting {vessel.Name}", collected++, vessels.Count > 1 ? vessels.Count : null, vessels.Count > 1 ? "submersibles" : null, XivMcp.Jobs.Activities.Work);
                        await OpenVessel(vessel, log, ct).ConfigureAwait(false);
                        await Leave(ct).ConfigureAwait(false);
                        await Task.Delay(800, ct).ConfigureAwait(false);
                    }
                    return await Game.Run(() => new
                    {
                        collected = vessels.Select(v => v.Name),
                        progress = DescribeProgress(VoyageProgress.Between(before, Fleet())),
                        submersibles = vessels.Select(v => Options(FindVessel(v.Name))),
                        log,
                        next = "deploy_submersible with a route (or route \"previous\")",
                    }).ConfigureAwait(false);
                }
                catch
                {
                    await Leave(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };

        yield return new McpTool
        {
            Name = "deploy_submersible",
            Description = "Sends submersibles (subs) on voyages from the FC workshop, on their previous route or a new one.\n" +
                          "route: \"previous\" (the default: its last voyage's route) or up to 5 points in order, by name, map letter or id (one " +
                          "sea, unlocked and within its rank; get_submersibles lists the sectors). Every sea uses letters A, B, …: they are read " +
                          "on the sea of its last voyage, so name a point to change seas. A submersible that is back is finalized first (loot " +
                          "collected; the route is checked against the rank and sectors that brought, and the result lists rank-ups and new " +
                          "sectors), and parts below 'repair_below' percent are repaired (default 20; 0: never). Without 'submersible', every " +
                          "one that is back or was just collected goes out on its previous route; a new route needs 'submersible'. Uses Ceruleum " +
                          "Tanks as fuel. A submersible that didn't leave makes the outcome partial (none left: fails). The character must stand at " +
                          "the voyage control panel. Requires 'Items & retainers' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "submersible": { "type": "string", "description": "The submersible's name (default: every one that is back or was just collected)." },
                    "route": {
                      "description": "\"previous\", or the points of a new route.",
                      "oneOf": [ { "type": "string", "enum": ["previous"] }, { "type": "array", "items": { "type": "string" }, "minItems": 1, "maxItems": 5 } ]
                    },
                    "repair_below": { "type": "integer", "minimum": 0, "maximum": 100, "description": "Repair parts below this condition first (default 20, 0: never)." }
                  }
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                RequireEnabled(config);
                var repairBelow = args.Int("repair_below", 20, 0, 100);
                var points = (args.Node("route") as JsonArray)?.Select(n => n?.ToString() ?? "").ToList();
                var name = args.String("submersible");
                if (points is not null && name is null) throw new ToolException("A new route needs 'submersible': name the one to send.");

                await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await LoadVessels(ct).ConfigureAwait(false);
                    var vessels = await Game.Run(() => name is null ? Redeployable() : [FindVessel(name)]).ConfigureAwait(false);
                    if (vessels.Count == 0) throw await Game.Run(NoneReturned).ConfigureAwait(false);
                    var before = await Game.Run(Fleet).ConfigureAwait(false);
                    var results = new List<object>();
                    var notSent = new List<LeftOut>();
                    var deployed = 0;
                    string? lastError = null;
                    foreach (var vessel in vessels)
                    {
                        if (vessel.OnVoyage) throw new ToolException($"{vessel.Name} is still out on a voyage until {Locale.ResultText.Time(vessel.Returns)}.");
                        XivMcp.Jobs.CallStatus.Set($"Sending out {vessel.Name}", deployed, vessels.Count > 1 ? vessels.Count : null, vessels.Count > 1 ? "submersibles" : null, XivMcp.Jobs.Activities.Work);
                        var log = new List<string>();
                        await OpenVessel(vessel, log, ct).ConfigureAwait(false);
                        // Finishing the voyage can raise its rank and unlock sectors: check the route against what it has now.
                        var route = points is null ? null : await Game.Run(() => ResolveRoute(points, FindVessel(vessel.Name))).ConfigureAwait(false);
                        var repaired = repairBelow > 0 ? await RepairParts(vessel, repairBelow, log, ct).ConfigureAwait(false) : [];
                        if (route is null) await DeployPrevious(vessel, log, ct).ConfigureAwait(false);
                        else await DeployRoute(route, log, ct).ConfigureAwait(false);
                        var after = await Game.Run(() => FindVessel(vessel.Name)).ConfigureAwait(false);
                        // The game can refuse without a message (parts at 0%): only a voyage that started counts.
                        string? error = null;
                        if (!after.OnVoyage)
                        {
                            var worn = await Game.Run(() => Condition(after)).ConfigureAwait(false);
                            error = $"{vessel.Name} did not leave: the game did not start the voyage" +
                                    (worn.Any(c => c == 0) ? " (parts at 0% must be repaired first)." : ".");
                        }
                        else deployed++;
                        lastError = error ?? lastError;
                        if (error is not null) notSent.Add(new LeftOut(vessel.Name, error, LeftOutCodes.Failed));
                        results.Add(new
                        {
                            submersible = vessel.Name,
                            route = route is null ? "previous" : string.Join(" → ", route.Select(p => p.Name)),
                            repaired,
                            returns = after.OnVoyage ? Locale.ResultText.Time(after.Returns) : null,
                            error,
                            log,
                        });
                    }
                    await Leave(ct).ConfigureAwait(false);
                    if (deployed == 0 && lastError is not null) throw new ToolException(lastError);
                    var progress = await Game.Run(() => DescribeProgress(VoyageProgress.Between(before, Fleet()))).ConfigureAwait(false);
                    // Some left, some didn't: the ones that didn't fall short.
                    return ToolOutcome.Of(new { deployed, submersibles = results, progress, ceruleumLeft = await Game.Run(() => Items.CountInBags(Ceruleum)).ConfigureAwait(false) },
                                          notSent, () => $"Sent {deployed}; not sent: {ToolOutcome.List(notSent)}.");
                }
                catch
                {
                    await Leave(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                finally { InventoryActionTools.Gate.Release(); }
            },
        };
    }

    private static void RequireEnabled(Configuration config)
    {
        if (!config.AllowItemsRetainers)
            throw new ToolException("Submersible tools are disabled. Enable \"Items & retainers\" in the XIV MCP settings window (/xivmcp) in game.");
    }

    // ------------------------------------------------------------------ the vessels

    /// <summary>A submersible as the workshop holds it right now.</summary>
    private sealed record Vessel(int Index, string Name, int Rank, DateTime Returns, uint[] Points)
    {
        public bool OnVoyage => Returns > DateTime.Now;
    }

    private static unsafe List<Vessel> Vessels()
    {
        var ws = HousingManager.Instance()->WorkshopTerritory;
        if (ws == null) throw new ToolException("You are not in the free company workshop. Go there first (navigate_to destination workshop).");
        var list = new List<Vessel>();
        var i = -1;
        foreach (ref var s in ws->Submersible.Data)
        {
            i++;
            if (s.RankId == 0 || string.IsNullOrEmpty(s.NameString)) continue;
            var returns = s.ReturnTime == 0 ? DateTime.MinValue : DateTimeOffset.FromUnixTimeSeconds(s.ReturnTime).LocalDateTime;
            list.Add(new Vessel(i, s.NameString, s.RankId, returns, s.CurrentExplorationPoints.ToArray().Where(p => p != 0).Select(p => (uint)p).ToArray()));
        }
        return list;
    }

    /// <summary>
    /// Windows an earlier, interrupted attempt can leave open in front of the panel: a yes/no (answered No), the voyage details
    /// (Cancel) and the voyage map (closed). Clears them so the panel's menu can open.
    /// </summary>
    private static async Task ClearLeftovers(CancellationToken ct)
    {
        for (var i = 0; i < 6; i++)
        {
            var cleared = await Game.Run(() =>
            {
                if (GameWindows.Ready("SelectYesno")) return Fire("SelectYesno", 1);
                if (GameWindows.Ready("AirShipExplorationDetail")) return Fire("AirShipExplorationDetail", -1);
                if (GameWindows.Ready("AirShipExploration")) return Fire("AirShipExploration", -1);
                if (GameWindows.Ready("SubmarineExplorationMapSelect")) return Fire("SubmarineExplorationMapSelect", -1);
                return false;
            }).ConfigureAwait(false);
            if (!cleared) return;
            await Task.Delay(600, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The game fills the workshop's submersible list only once the voyage control panel was opened after logging in: open its menu
    /// when the list is still empty, and wait for it (the menu stays open for the next step).
    /// </summary>
    private static async Task LoadVessels(CancellationToken ct)
    {
        await ClearLeftovers(ct).ConfigureAwait(false);
        if (await Game.Run(() => Vessels().Count > 0).ConfigureAwait(false)) return;
        if (!await Game.Run(() => MenuHas(Texts.Value.SubmersibleManagement)).ConfigureAwait(false))
        {
            await Game.Run(InteractWithPanel).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.SubmersibleManagement), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
                throw new ToolException("The voyage control panel's menu did not open.");
        }
        // Choosing "Submersible management" makes the game load the list.
        await Game.Run(() => Pick(Texts.Value.SubmersibleManagement)).ConfigureAwait(false);
        var loaded = await GameWindows.WaitFor(() => Vessels().Count > 0, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        await Leave(ct).ConfigureAwait(false);
        if (!loaded) throw new ToolException("The voyage control panel shows no submersibles: the free company may have none registered yet.");
        await Task.Delay(800, ct).ConfigureAwait(false);
    }

    private static Vessel FindVessel(string name)
    {
        var all = Vessels();
        return all.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
               ?? (all.Where(v => v.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } one ? one[0] : null)
               ?? throw new ToolException($"No submersible named '{name}'. The free company has: {string.Join(", ", all.Select(v => v.Name))}.");
    }

    /// <summary>The submersibles that are back from a voyage that wasn't finished at the panel yet.</summary>
    private static List<Vessel> Returned() => Vessels().Where(v => VesselState.ToCollect(v.OnVoyage, v.Returns != DateTime.MinValue)).ToList();

    /// <summary>
    /// The submersibles to send out on their previous route: back, or collected already (finishing a voyage clears its return time);
    /// one that was never sent has no route and is left alone.
    /// </summary>
    private static List<Vessel> Redeployable() =>
        Vessels().Where(v => VesselState.ToRedeploy(v.OnVoyage, v.Returns != DateTime.MinValue, v.Points.Length)).ToList();

    /// <summary>Thrown when no submersible is back; names the idle ones (voyage finished already, or never sent), which only go out by name.</summary>
    private static ToolException NoneReturned()
    {
        var idle = Vessels().Where(v => v.Returns == DateTime.MinValue).Select(v => v.Name).ToList();
        return new ToolException("No submersible is back from its voyage." +
                                 (idle.Count > 0 ? $" Not on a voyage: {string.Join(", ", idle)}; name one with 'submersible' to send it." : ""));
    }

    private static int[] Condition(Vessel v) => WorkshopTracker.PartConditions(v.Index);

    /// <summary>The sectors submersibles can explore (the SubmarineExploration sheet), with whether the free company has unlocked each.</summary>
    private static List<SubmarinePoint> AllPoints() => Svc.Data.GetExcelSheet<SubmarineExploration>()
        .Where(r => r.RowId is > 0 and <= byte.MaxValue && !r.StartingPoint && r.Map.RowId != 0)
        .Select(r => new SubmarinePoint(r.RowId, r.Map.RowId, r.Destination.ExtractText().Trim(), r.Location.ExtractText().Trim(), r.RankReq,
                                        HousingManager.IsSubmarineExplorationUnlocked((byte)r.RowId)))
        .ToList();

    private static string? SeaName(uint map) =>
        Svc.Data.GetExcelSheet<SubmarineExploration>().FirstOrDefault(r => r.Map.RowId == map) is { RowId: > 0 } row ? Excel.Name(row.Map) : null;

    /// <summary>Every submersible's rank, and the sectors unlocked and explored. Workshop, framework thread.</summary>
    private static FleetState Fleet()
    {
        var points = AllPoints();
        return new FleetState(Vessels().ToDictionary(v => v.Name, v => v.Rank),
                              points.Where(p => p.Unlocked).Select(p => p.Id).ToHashSet(),
                              points.Where(p => HousingManager.IsSubmarineExplorationExplored((byte)p.Id)).Select(p => p.Id).ToHashSet());
    }

    private static object DescribeProgress(VoyageProgress progress)
    {
        var points = AllPoints().ToDictionary(p => p.Id);
        object Point(uint id) => points.TryGetValue(id, out var p)
            ? new { id, name = p.Name, letter = p.Code, sea = SeaName(p.Map), rankRequired = p.RankRequired }
            : new { id, name = id.ToString(), letter = "", sea = (string?)null, rankRequired = 0 };
        return new
        {
            rankUps = progress.RankUps.Select(r => new { submersible = r.Vessel, from = r.From, to = r.To }),
            newlyUnlocked = progress.NewlyUnlocked.Select(Point),
            newlyExplored = progress.NewlyExplored.Select(Point),
            summary = progress.Any ? null : "No rank-ups and no new sectors.",
        };
    }

    /// <summary>What a submersible can do next: its rank and the unlocked sectors within it, unexplored ones first, by sea.</summary>
    private static object Options(Vessel vessel)
    {
        var open = AllPoints().Where(p => p.Unlocked && p.RankRequired <= vessel.Rank)
                              .Select(p => (Point: p, Explored: HousingManager.IsSubmarineExplorationExplored((byte)p.Id)))
                              .OrderBy(x => x.Explored).ThenBy(x => x.Point.Map).ThenBy(x => x.Point.Code);
        return new
        {
            submersible = vessel.Name,
            rank = vessel.Rank,
            lastRoute = string.Join("", AllPoints().Where(p => vessel.Points.Contains(p.Id)).OrderBy(p => Array.IndexOf(vessel.Points, p.Id)).Select(p => p.Code)),
            sectors = open.Select(x => new { id = x.Point.Id, name = x.Point.Name, letter = x.Point.Code, sea = SeaName(x.Point.Map),
                                             rankRequired = x.Point.RankRequired, explored = x.Explored }),
        };
    }

    private static IReadOnlyList<SubmarinePoint> ResolveRoute(IReadOnlyList<string> points, Vessel vessel)
    {
        var all = AllPoints();
        // Letters are read on the sea of the submersible's last voyage.
        uint? sea = vessel.Points.Length > 0 ? all.FirstOrDefault(p => p.Id == vessel.Points[0])?.Map : null;
        try { return SubmarineRoutes.Resolve(points, all, vessel.Rank, sea); }
        catch (FormatException ex) { throw new ToolException(ex.Message); }
    }

    // ------------------------------------------------------------------ the panel's menus

    /// <summary>Picks the entry of the open menu that starts with <paramref name="text"/> (or contains <paramref name="name"/>).</summary>
    private static bool Pick(string? text, string? name = null)
    {
        var entries = RetainerUi.MenuEntries();
        if (entries is null || text is null && name is null) return false;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (text is not null && e.StartsWith(text, StringComparison.OrdinalIgnoreCase) || name is not null && e.Contains(name, StringComparison.Ordinal))
            {
                RetainerUi.SelectMenuIndex(i);
                return true;
            }
        }
        return false;
    }

    private static bool MenuHas(string? text) => text is not null && RetainerUi.MenuEntries()?.Any(e => e.StartsWith(text, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Interacts with the panel if needed, then opens Submersible Management and the vessel, stopping at its menu.</summary>
    private static async Task OpenVessel(Vessel vessel, List<string> log, CancellationToken ct)
    {
        await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
        // The list of submersibles may still be open (opened by hand, or by an earlier step): pick from it right away.
        var listOpen = await Game.Run(() => RetainerUi.MenuEntries()?.Any(e => e.Contains(vessel.Name, StringComparison.Ordinal)) == true).ConfigureAwait(false);
        if (!listOpen && !await Game.Run(() => MenuHas(Texts.Value.SubmersibleManagement)).ConfigureAwait(false))
        {
            await Game.Run(InteractWithPanel).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.SubmersibleManagement), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
                throw new ToolException("The voyage control panel's menu did not open.");
        }
        if (!listOpen) await Game.Run(() => Pick(Texts.Value.SubmersibleManagement)).ConfigureAwait(false);
        if (!await GameWindows.WaitFor(() => RetainerUi.MenuEntries()?.Any(e => e.Contains(vessel.Name, StringComparison.Ordinal)) == true, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException($"{vessel.Name} is not in the panel's list of submersibles.");
        await Game.Run(() => Pick(null, vessel.Name)).ConfigureAwait(false);

        // A submersible that is back shows its voyage log first: finalizing it collects the loot and opens its menu.
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("AirShipExplorationResult") || MenuHas(Texts.Value.Repair), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
            throw new ToolException($"{vessel.Name}'s menu did not open.");
        if (await Game.Run(() => GameWindows.Ready("AirShipExplorationResult")).ConfigureAwait(false))
        {
            await Game.Run(() => Fire("AirShipExplorationResult", 0)).ConfigureAwait(false);
            log.Add("Finalized the voyage and collected the loot.");
            if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.Repair), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
                throw new ToolException($"{vessel.Name}'s menu did not open after the voyage log.");
        }
    }

    /// <summary>Picks the vessel from the panel's list, chooses Recall and confirms, and waits until it is back.</summary>
    private static async Task RecallVessel(Vessel vessel, List<string> log, CancellationToken ct)
    {
        // The confirmation may still be open (an earlier attempt): go straight to it.
        if (!await Game.Run(() => GameWindows.Ready("AirShipExplorationDetail")).ConfigureAwait(false))
            await ChooseRecall(vessel, ct).ConfigureAwait(false);
        await ConfirmRecall(vessel, log, ct).ConfigureAwait(false);
    }

    private static async Task ChooseRecall(Vessel vessel, CancellationToken ct)
    {
        await Game.RunLoggedIn(() => { InventoryActionTools.EnsureNotBusy(); return true; }).ConfigureAwait(false);
        var inList = await Game.Run(() => RetainerUi.MenuEntries()?.Any(e => e.Contains(vessel.Name, StringComparison.Ordinal)) == true).ConfigureAwait(false);
        if (!inList)
        {
            if (!await Game.Run(() => MenuHas(Texts.Value.SubmersibleManagement)).ConfigureAwait(false))
            {
                await Game.Run(InteractWithPanel).ConfigureAwait(false);
                if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.SubmersibleManagement), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
                    throw new ToolException("The voyage control panel's menu did not open.");
            }
            await Game.Run(() => Pick(Texts.Value.SubmersibleManagement)).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => RetainerUi.MenuEntries()?.Any(e => e.Contains(vessel.Name, StringComparison.Ordinal)) == true, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                throw new ToolException($"{vessel.Name} is not in the panel's list of submersibles.");
        }
        await Game.Run(() => Pick(null, vessel.Name)).ConfigureAwait(false);
        if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.PreviousLog), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
            throw new ToolException($"{vessel.Name}'s menu did not open.");
        var picked = await Game.Run(() => Pick(Texts.Value.Recall)).ConfigureAwait(false);
        if (!picked) throw new ToolException($"{vessel.Name}'s menu has no Recall entry.");
    }

    /// <summary>
    /// The voyage details window asks "Recalling your vessel will cancel the current voyage… Proceed?" with Recall (its first button,
    /// as Deploy is when sending out) and Cancel; a yes/no may follow. Confirm until the vessel is back.
    /// </summary>
    private static async Task ConfirmRecall(Vessel vessel, List<string> log, CancellationToken ct)
    {
        // The yes/no ("Recall the voyage?") opens on top of the details window, which stays open behind it: answer it first, and
        // press Recall in the details window once.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var recallPressed = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var window = await Game.Run(() => GameWindows.Ready("SelectYesno") ? "SelectYesno"
                                            : !recallPressed && GameWindows.Ready("AirShipExplorationDetail") ? "AirShipExplorationDetail" : null).ConfigureAwait(false);
            if (window is not null)
            {
                await Game.Run(() => Fire(window, 0)).ConfigureAwait(false);
                if (window == "AirShipExplorationDetail") { recallPressed = true; await Task.Delay(800, ct).ConfigureAwait(false); continue; }
                // The yes/no was the last question: the game recalls on it (its return time only updates when the panel reloads).
                log.Add("Confirmed the recall.");
                await Task.Delay(1200, ct).ConfigureAwait(false);
                log.Add($"{vessel.Name} is back.");
                return;
            }
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        throw new ToolException($"{vessel.Name} was not recalled: the confirmation did not come, or the game refused.");
    }

    private static unsafe bool InteractWithPanel()
    {
        var panel = Game.NearestTargetable(o => NavigationTools.VoyagePanelIds.Value.Contains(o.BaseId));
        if (panel is null || Game.DistanceToPlayer(panel.Position) > 6)
            throw new ToolException("You are not at the voyage control panel. Go there first (navigate_to destination workshop).");
        TargetSystem.Instance()->InteractWithObject((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)panel.Address, InteractionTools.NoLineOfSightCheck);
        return true;
    }

    /// <summary>Repairs the parts below <paramref name="belowPercent"/> from the vessel's menu, and comes back to it.</summary>
    private static async Task<List<string>> RepairParts(Vessel vessel, int belowPercent, List<string> log, CancellationToken ct)
    {
        var before = await Game.Run(() => Condition(vessel)).ConfigureAwait(false);
        var slots = VesselRepair.SlotsToRepair(before, belowPercent);
        if (slots.Count == 0) return [];
        if (await Game.Run(() => Items.CountInBags(RepairMaterials)).ConfigureAwait(false) == 0)
            throw new ToolException($"{vessel.Name} needs repairs ({string.Join(", ", slots.Select(s => $"{Parts[s]} {before[s]}%"))}), but you have no Magitek Repair Materials. " +
                                    $"Its voyage is finished and its loot collected; to send it without repairs, name it with repair_below 0.");

        await Game.Run(() => Pick(Texts.Value.Repair)).ConfigureAwait(false);
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("CompanyCraftSupply"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The repair window did not open.");
        var repaired = new List<string>();
        foreach (var slot in slots)
        {
            await Game.Run(() => Fire("CompanyCraftSupply", 3, null, slot, null, null, null)).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => GameWindows.Ready("SelectYesno"), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
                throw new ToolException($"The game did not offer to repair the {Parts[slot]} (not enough Magitek Repair Materials?).");
            await Game.Run(() => Fire("SelectYesno", 0)).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => Condition(vessel)[slot] > before[slot], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false))
                throw new ToolException($"The {Parts[slot]} was not repaired.");
            repaired.Add(Parts[slot]);
            log.Add($"Repaired the {Parts[slot]} ({before[slot]}% → 100%).");
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        await Game.Run(() => Fire("CompanyCraftSupply", 5)).ConfigureAwait(false);
        if (!await GameWindows.WaitFor(() => MenuHas(Texts.Value.Repair), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException($"{vessel.Name}'s menu did not come back after repairing.");
        return repaired;
    }

    private static async Task DeployPrevious(Vessel vessel, List<string> log, CancellationToken ct)
    {
        if (!await Game.Run(() => Pick(Texts.Value.PreviousLog)).ConfigureAwait(false))
            throw new ToolException($"{vessel.Name} has no previous voyage to repeat; give a route.");
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("AirShipExplorationResult"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The previous voyage log did not open.");
        await Game.Run(() => Fire("AirShipExplorationResult", 1)).ConfigureAwait(false); // Redeploy
        await Deploy(log, ct).ConfigureAwait(false);
        log.Add("Redeployed on the previous route.");
    }

    private static async Task DeployRoute(IReadOnlyList<SubmarinePoint> route, List<string> log, CancellationToken ct)
    {
        await Game.Run(() => Pick(Texts.Value.DeployNew)).ConfigureAwait(false);
        // With more than one sea unlocked the game asks which sea first; with only one it opens that sea's map right away.
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("SubmarineExplorationMapSelect") || GameWindows.Ready("AirShipExploration"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("Neither the sea selection nor the voyage map opened.");
        if (await Game.Run(() => GameWindows.Ready("SubmarineExplorationMapSelect")).ConfigureAwait(false))
        {
            await Game.Run(() => Fire("SubmarineExplorationMapSelect", 2, null, route[0].Map)).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => GameWindows.Ready("AirShipExploration"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                throw new ToolException("The voyage map did not open.");
        }
        await Task.Delay(500, ct).ConfigureAwait(false);
        foreach (var point in route)
        {
            await Game.Run(() => SelectPoint(point)).ConfigureAwait(false);
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        await Game.Run(() => Fire("AirShipExploration", 0)).ConfigureAwait(false); // Deploy
        await Deploy(log, ct).ConfigureAwait(false);
        log.Add($"Deployed: {string.Join(" → ", route.Select(p => p.Name))}.");
    }

    /// <summary>The voyage details: checks fuel and distance, deploys, and waits through the departure scene.</summary>
    private static async Task Deploy(List<string> log, CancellationToken ct)
    {
        if (!await GameWindows.WaitFor(() => GameWindows.Ready("AirShipExplorationDetail"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The voyage details did not open.");
        var (fuel, distance) = await Game.Run(DetailNumbers).ConfigureAwait(false);
        if (fuel is { } f && f.Used > f.Available)
        {
            await Game.Run(() => Fire("AirShipExplorationDetail", -1)).ConfigureAwait(false);
            throw new ToolException($"Not enough Ceruleum Tanks: the voyage needs {f.Used}, you have {f.Available}. buy_item buys more with company credits.");
        }
        if (distance is { } d && d.Used > d.Available)
        {
            await Game.Run(() => Fire("AirShipExplorationDetail", -1)).ConfigureAwait(false);
            throw new ToolException($"The route is too long for this submersible ({d.Used} of {d.Available} distance).");
        }
        await Game.Run(() => Fire("AirShipExplorationDetail", 0)).ConfigureAwait(false);
        if (fuel is { } used) log.Add($"Used {used.Used} Ceruleum Tanks.");
        // The departure scene plays, then the panel's list of submersibles comes back.
        await GameWindows.WaitFor(() => Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Svc.Condition[ConditionFlag.WatchingCutscene78], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        await GameWindows.WaitFor(() => !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] && !Svc.Condition[ConditionFlag.WatchingCutscene78], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        await GameWindows.WaitFor(() => RetainerUi.MenuEntries() is not null, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
    }

    /// <summary>Fuel ("needed/have") and distance ("route/range") as the voyage details show them.</summary>
    private static unsafe ((int Used, int Available)? Fuel, (int Used, int Available)? Distance) DetailNumbers()
    {
        var addon = GameWindows.Addon("AirShipExplorationDetail");
        string? Text(int i) => addon != null && i < addon->AtkValuesCount && addon->AtkValues[i].Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8
            && addon->AtkValues[i].String.Value != null ? Dalamud.Memory.MemoryHelper.ReadStringNullTerminated((nint)addon->AtkValues[i].String.Value) : null;
        return (Text(1) is { } f ? VesselRepair.Fraction(f) : null, Text(2) is { } d ? VesselRepair.Fraction(d) : null);
    }

    /// <summary>
    /// Selects a point on the voyage map, by its place in the map's list (values from 13 on, seven per point: full name at +1,
    /// letter at +2, state at +6, where 0 and 1 can be selected). The map takes a click event (type 35) with the point's index.
    /// </summary>
    private static unsafe bool SelectPoint(SubmarinePoint point)
    {
        var addon = GameWindows.Addon("AirShipExploration");
        if (addon == null) throw new ToolException("The voyage map closed.");
        for (var i = 0; 13 + i * 7 + 6 < addon->AtkValuesCount && i < 74; i++)
        {
            var name = ReadValue(addon, 13 + i * 7 + 1);
            var code = ReadValue(addon, 13 + i * 7 + 2);
            if (!point.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && !point.Code.Equals(code, StringComparison.OrdinalIgnoreCase)) continue;
            var state = addon->AtkValues[13 + i * 7 + 6].UInt;
            if (state is not (0 or 1)) throw new ToolException($"{point.Name} cannot be selected on the voyage map.");
            ClickPoint(addon, i);
            return true;
        }
        throw new ToolException($"{point.Name} is not on the voyage map.");
    }

    private static unsafe string ReadValue(AtkUnitBase* addon, int index)
    {
        var v = addon->AtkValues[index];
        if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.String8) || v.String.Value == null) return "";
        return Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue.Trim();
    }

    /// <summary>The click on a map point: event data whose first pointer leads (at +168) to a block holding 0x0FFFFFFF at +172, the index at +16.</summary>
    private static unsafe void ClickPoint(AtkUnitBase* addon, int index)
    {
        var evt = stackalloc byte[sizeof(AtkEvent)];
        new Span<byte>(evt, sizeof(AtkEvent)).Clear();
        var inner = stackalloc byte[256];
        new Span<byte>(inner, 256).Clear();
        *(int*)(inner + 172) = 0x0FFFFFFF;
        var middle = stackalloc byte[256];
        new Span<byte>(middle, 256).Clear();
        *(byte**)(middle + 168) = inner;
        var data = stackalloc byte[64];
        new Span<byte>(data, 64).Clear();
        *(byte**)data = middle;
        *(int*)(data + 16) = index;
        addon->ReceiveEvent((AtkEventType)35, 0, (AtkEvent*)evt, (AtkEventData*)data);
    }

    private static unsafe bool Fire(string addon, params object?[] values)
    {
        var a = GameWindows.Addon(addon);
        if (a == null) throw new ToolException($"The {addon} window closed unexpectedly.");
        RetainerUi.Fire(a, true, values);
        return true;
    }

    /// <summary>Backs out of the panel's menus: "Quit" from a vessel, "Nothing." from the list, "Cancel" from the panel.</summary>
    /// <summary>
    /// Leaves the voyage control panel. The next menu shows a moment after a pick (the submersible list's "Quit" leads back to the
    /// panel's top menu), so a moment without a menu is checked again before giving up; whatever is still open after that goes to
    /// recovery. A panel left open holds the character: the job after it can't change gear or move.
    /// </summary>
    private static async Task Leave(CancellationToken ct)
    {
        var misses = 0;
        for (var i = 0; i < 8 && misses < 2; i++)
        {
            var picked = await Game.Run(() => Pick(Texts.Value.QuitVessel) || Pick(Texts.Value.Nothing) || Pick(Texts.Value.Cancel)).ConfigureAwait(false);
            misses = picked ? 0 : misses + 1;
            await Task.Delay(600, ct).ConfigureAwait(false);
        }
        await Recovery.Run(ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }
}

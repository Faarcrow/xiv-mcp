using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;
using static XivMcp.Util.Navigation;

namespace XivMcp.Tools;

/// <summary>
/// navigate_to and its destinations: summoning bell, FC chest, workshop, inn, properties, objects, NPCs and fishing spots. Moving is a
/// MappingTheRealm route (NavigationTools.Route); going into the inn room or a house is Lifestream's. Without them the player is shown
/// the way and XIV MCP waits (NavigationTools.Guided).
/// </summary>
internal static partial class NavigationTools
{
    private const float ArriveRange = 2.5f;

    private const float LocalSearchRange = 120f;

    /// <summary>The one running navigation (so stop_navigation and status can see it).</summary>
    private static CancellationTokenSource? running;
    private static string phase = "idle";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly string[] Destinations = ["summoning_bell", "company_chest", "workshop", "inn", "home", "fc_house", "apartment", "object", "npc", "fishing_spot"];

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "navigate_to",
            Description = "Gets the character to a destination. Every trip is a MappingTheRealm route when it is installed: it plans the way " +
                          "across and inside zones (aetherytes, the aethernet, zone doors, lifts) and mounts and flies by its own settings. Going " +
                          "into the inn room, a house, the apartment or the workshop uses Lifestream. Without them, XIV MCP shows the player the way " +
                          "and waits: it puts the flag on the map and asks them to go there, or to enter the inn room or house. Tell the player " +
                          "when that happens. Destinations: summoning_bell (a bell loaded nearby, else one the current zone places, else the nearest town or inn bell by travel cost; with " +
                          "bell=preferred, or without MappingTheRealm, the bell location the player set in /xivmcp, falling back to the inn), company_chest (FC house, or its workshop if the chest stands there), workshop (FC workshop, the voyage " +
                          "control panel), inn, home, fc_house, apartment, object (by name, loaded in the current zone), npc (an NPC anywhere in the " +
                          "world by name, from the game data), or fishing_spot (a fishing spot by name or id, as find_fish names it: travels to the " +
                          "ground near it; fish_until fishes). Waits until arrived and returns the steps taken; then use " +
                          "interact_with_object. Fails with the reason (MappingTheRealm's, when its route fails) and the steps so far when it cannot " +
                          "get there or times out (a job then waits). stop_navigation aborts. Teleports cost gil as usual. Requires 'Game & " +
                          "navigation' in /xivmcp.",
            InputSchema = $$"""
                {
                  "type": "object",
                  "properties": {
                    "destination": { "type": "string", "enum": [{{string.Join(", ", Destinations.Select(d => $"\"{d}\""))}}] },
                    "name": { "type": "string", "description": "For destination=object: the object's name (e.g. \"Material Supplier\"). For destination=npc: the NPC's name (e.g. \"Masked Rose\"). For destination=fishing_spot: the spot's name or id." },
                    "bell": { "type": "string", "enum": ["nearest", "preferred"], "description": "For destination=summoning_bell: nearest (default) for a quick errand; preferred for the place the player set in /xivmcp (their inn room, house, FC house or apartment), e.g. for a longer stay at the bell." },
                    "zone": { "type": "string", "description": "For destination=npc: part of the zone's or area's name (e.g. \"Pillars\" or \"Ishgard\"), when NPCs of the same name stand in several places. Without it the one that stands there for good and is nearest is picked." },
                    "timeout_seconds": { "type": "integer", "description": "Give up after this long (default 600, max 1800). The player may need a while when they walk or teleport themselves." }
                  },
                  "required": ["destination"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (!config.AllowGameNavigation)
                    throw new ToolException("Navigation is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
                var destination = args.String("destination")?.ToLowerInvariant() ?? throw new ToolException("'destination' is required.");
                if (!Destinations.Contains(destination)) throw new ToolException($"Unknown destination '{destination}'.");
                var name = args.String("name");
                if (destination is "object" or "npc" or "fishing_spot" && name is null) throw new ToolException($"destination={destination} needs 'name'.");
                var bell = args.String("bell")?.ToLowerInvariant() ?? "nearest";
                if (bell is not ("nearest" or "preferred")) throw new ToolException($"Unknown bell '{bell}': nearest or preferred.");

                if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new ToolException("A navigation is already running; use stop_navigation first.");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(args.Int("timeout_seconds", 600, 10, 1800)));
                running = cts;
                var steps = new List<string>();
                try
                {
                    await WaitUntilFreeToTravel(cts.Token).ConfigureAwait(false);
                    var result = await Navigate(destination, name, args.String("zone"), bell == "preferred", config, steps, cts.Token).ConfigureAwait(false);
                    return new { arrived = true, destination, at = result, steps };
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    StopAll();
                    throw new ToolException($"Didn't arrive: timed out.{StepsSoFar(steps)}");
                }
                catch (OperationCanceledException)
                {
                    StopAll();
                    throw;
                }
                catch (ToolException ex)
                {
                    // Failing (instead of reporting arrived: false) keeps a job from going on as if the character were there.
                    StopAll();
                    throw new ToolException($"Didn't arrive: {ex.Message}{StepsSoFar(steps)}");
                }
                finally
                {
                    running = null;
                    phase = "idle";
                    Gate.Release();
                }
            },
        };

        yield return new McpTool
        {
            Name = "get_navigation_status",
            Description = "Whether travel (MappingTheRealm) and entering homes (Lifestream) are automatic or done by the player following XIV " +
                          "MCP's directions, whether something is moving the character right now, and the phase of a running navigate_to (for " +
                          "example \"waiting for you to walk to Summoning Bell\"). Only the navigation plugins the player has installed are listed.",
            Handler = (_, _) => Game.Run<object?>(() =>
            {
                // Plugins that aren't installed are left out, so the assistant doesn't learn about (and suggest) them.
                var plugins = new Dictionary<string, object?>();
                if (MappingTheRealmBridge.Loaded)
                    plugins["MappingTheRealm"] = new { ready = MappingTheRealmBridge.Available, moving = MappingTheRealmBridge.IsPathing };
                if (VnavmeshLoaded) plugins["vnavmesh"] = new { meshReady = SafeBool(() => NavReady), moving = SafeBool(() => PathRunning) };
                if (LifestreamLoaded) plugins["Lifestream"] = new { busy = SafeBool(() => LifestreamBusy) };
                return new
                {
                    travel = MappingTheRealmBridge.Available ? "automatic (MappingTheRealm)" : "the player goes to the map flag",
                    enteringHomes = LifestreamLoaded ? "automatic (Lifestream)" : "the player enters the inn room or house",
                    plugins,
                    navigation = running is null ? "idle" : phase,
                    preferredBellLocation = config.PreferredBellLocation,
                };
            }),
        };

        yield return new McpTool
        {
            Name = "stop_navigation",
            Description = "Stops a running navigate_to, and any walking or travel the navigation plugins are doing, immediately.",
            ReadOnly = false,
            Handler = (_, _) =>
            {
                running?.Cancel();
                StopAll();
                return Task.FromResult<object?>(new { stopped = true });
            },
        };
    }

    // ------------------------------------------------------------------ flow

    /// <summary>
    /// To a summoning bell the current zone's layout places (the nearest by MappingTheRealm's travel cost when there are several, else by
    /// distance); null when the zone has none.
    /// </summary>
    private static async Task<object?> ZoneBell(List<string> steps, CancellationToken ct)
    {
        var (here, map, bells, at) = await Game.Run(() => (Svc.ClientState.TerritoryType, Svc.ClientState.MapId,
            ZoneLayout.EventObjects(Svc.ClientState.TerritoryType, InteractionTools.BellObjectIdSet), Svc.Objects.LocalPlayer?.Position ?? default)).ConfigureAwait(false);
        if (bells.Count == 0) return null;
        var pick = bells.Count == 1 ? 0 : await MappingTheRealmBridge.Closest(bells.Select(b => (here, b.Position)).ToArray(), ct).ConfigureAwait(false);
        if (pick < 0) pick = bells.Select((b, i) => (Distance: Vector3.Distance(b.Position, at), i)).Min().i;
        var bell = bells[pick];
        steps.Add($"This zone has {(bells.Count == 1 ? "a summoning bell" : $"{bells.Count} summoning bells")}; going to the nearest.");
        return await GoToNpc(new NpcSpot(bell.BaseId, "Summoning Bell", here, map, bell.Position, true), steps, ct).ConfigureAwait(false);
    }

    private static async Task<object> Navigate(string destination, string? name, string? zone, bool preferredBell, Configuration config, List<string> steps,
                                               CancellationToken ct)
    {
        switch (destination)
        {
            case "fishing_spot":
            {
                if (config.AllowOnlineData && FishingSources.Cached is null)
                    try { await FishingSources.Get(ct).ConfigureAwait(false); } catch (ToolException) { /* the sheet's position is used */ }
                var spotId = await Task.Run(() => FishingTools.ResolveSpotName(name!), ct).ConfigureAwait(false);
                var place = await Game.Run(() => FindFishingSpot(spotId)).ConfigureAwait(false)
                            ?? throw new ToolException($"Fishing spot '{name}' has no place in the game data.");
                return await GoToFishingSpot(place, steps, ct).ConfigureAwait(false);
            }

            case "npc":
            {
                var territory = await Game.Run(() => (uint)Svc.ClientState.TerritoryType).ConfigureAwait(false);
                var spot = await Task.Run(() => TriadData.FindNpc(name!, territory, zone), ct).ConfigureAwait(false)
                           ?? throw new ToolException(zone is null ? $"No NPC named '{name}' has a place in the game data."
                                                                   : $"No NPC named '{name}' stands in a zone matching '{zone}'.");
                return await GoToNpc(spot, steps, ct).ConfigureAwait(false);
            }

            case "object":
                return await WalkTo(name!, o => o.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase) || Game.Matches(o.Name.TextValue, name), steps, ct)
                       ?? throw new ToolException($"No object named '{name}' in this zone.");

            case "summoning_bell":
            {
                if (await WalkTo("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } here) return here;
                // A bell this zone places comes first, though it isn't loaded yet: MappingTheRealm's nearest by travel cost picked a
                // teleport to the Gold Saucer over Rhalgr's Reach's own bell, 180 yalms from its gear exchange (2026-12-03).
                if (!preferredBell && await ZoneBell(steps, ct).ConfigureAwait(false) is { } inZone) return inZone;
                // Then the nearest bell by travel cost, as the market board goes; without MappingTheRealm, the player's place.
                if (!preferredBell &&
                    await TravelToNearest(InteractionTools.BellObjectIds, "the nearest summoning bell", steps, ct).ConfigureAwait(false) &&
                    await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } nearest)
                    return nearest;
                var preference = config.PreferredBellLocation;
                try
                {
                    await TravelTo(preference, steps, ct).ConfigureAwait(false);
                    if (await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } bell) return bell;
                }
                catch (ToolException e) when (preference != "inn")
                {
                    // This character has no such property (another character's preference): the inn has a bell for everyone.
                    steps.Add(e.Message);
                }
                if (preference != "inn")
                {
                    steps.Add("No summoning bell at that property; going to the inn instead.");
                    await TravelTo("inn", steps, ct).ConfigureAwait(false);
                    if (await WalkToWhenLoaded("Summoning Bell", InteractionTools.IsSummoningBell, steps, ct) is { } innBell) return innBell;
                }
                throw new ToolException("No summoning bell found at the destination.");
            }

            case "company_chest":
            {
                if (await WalkTo("Company Chest", IsObject(CompanyChestIds), steps, ct) is { } here) return here;
                await TravelTo("fc", steps, ct).ConfigureAwait(false);
                if (await WalkToWhenLoaded("Company Chest", IsObject(CompanyChestIds), steps, ct) is { } inHouse) return inHouse;
                // Many free companies keep the chest in the workshop rather than in the house itself.
                steps.Add("No company chest in the house; looking in the workshop.");
                await TravelTo("workshop", steps, ct).ConfigureAwait(false);
                return await WalkToWhenLoaded("Company Chest", IsObject(CompanyChestIds), steps, ct)
                       ?? throw new ToolException("Neither the FC house nor its workshop has a company chest.");
            }

            case "workshop":
            {
                if (await WalkTo("Voyage Control Panel", IsObject(VoyagePanelIds), steps, ct) is { } here) return here;
                await TravelTo("workshop", steps, ct).ConfigureAwait(false);
                return await WalkToWhenLoaded("Voyage Control Panel", IsObject(VoyagePanelIds), steps, ct)
                       ?? throw new ToolException("Arrived at the workshop, but no voyage control panel was found.");
            }

            case "fc_house": await TravelTo("fc", steps, ct).ConfigureAwait(false); return await Where().ConfigureAwait(false);
            default: await TravelTo(destination, steps, ct).ConfigureAwait(false); return await Where().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Travel to "lifestream" (Lifestream's property priority), "inn", "fc", "home", "apartment" or "workshop": with Lifestream, or by
    /// asking the player to go there and waiting.
    /// </summary>
    private static async Task TravelTo(string where, List<string> steps, CancellationToken ct)
    {
        if (!LifestreamLoaded)
        {
            await GuidePlace(where, steps, ct).ConfigureAwait(false);
            return;
        }
        // Lifestream can ignore the request (right after a quest turn-in, say) and the wait below then "settles" at once: check the
        // zone really changed, ask again twice, and fail clearly instead of reporting an arrival that never happened.
        var (startZone, startUse) = await Game.Run(() => (Svc.ClientState.TerritoryType, CurrentIntendedUse())).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            if (await Game.Run(() => Recovery.Occupied).ConfigureAwait(false) && await Recovery.Run(ct).ConfigureAwait(false) is { } freed)
                steps.AddRange(freed.Actions);
            await Game.RunLoggedIn(() =>
            {
                EnsureCanTravel();
                switch (where)
                {
                    case "inn": GoToInn(); break;
                    case "fc": EnsureOwns(HasFcHouse, "a free company house"); GoToProperty(PropertyType.FC, HouseEnterMode.Enter_house); break;
                    case "workshop": EnsureOwns(HasFcHouse, "a free company house"); GoToProperty(PropertyType.FC, HouseEnterMode.Enter_workshop); break;
                    case "home": EnsureOwns(HasHouse, "a private house"); GoToProperty(PropertyType.Home, HouseEnterMode.Enter_house); break;
                    case "apartment": EnsureOwns(HasApartment, "an apartment"); GoToProperty(PropertyType.Apartment, HouseEnterMode.Enter_house); break;
                    default: GoToProperty(PropertyType.Auto, HouseEnterMode.Enter_house); break; // Lifestream's own property priority
                }
                return true;
            }).ConfigureAwait(false);
            steps.Add($"Lifestream: travelling to {(where == "lifestream" ? "your preferred property (Lifestream's priority list)" : where)}.");
            phase = $"travelling to {where} (Lifestream)";

            await Task.Delay(2000, ct).ConfigureAwait(false);
            await WaitUntilSettled(ct).ConfigureAwait(false);
            var now = await Game.Run(() => Svc.ClientState.TerritoryType).ConfigureAwait(false);
            if (!XivMcp.Maps.PlayerGuidance.PropertyTripFailed(startZone, startUse, now)) break;
            if (attempt == 3)
                throw new ToolException($"Lifestream did not travel to {where}: still in {await Game.Run(ZoneName).ConfigureAwait(false)} after three tries.");
            steps.Add("Lifestream did not leave the zone; asking again.");
            await Task.Delay(3000, ct).ConfigureAwait(false);
        }

        if (where == "workshop" && !await InWorkshop().ConfigureAwait(false) && await Game.Run(() => CanMoveToWorkshop).ConfigureAwait(false))
        {
            await Game.Run(() => { MoveToWorkshop(); return true; }).ConfigureAwait(false);
            steps.Add("Lifestream: moving into the workshop.");
            await WaitUntilSettled(ct).ConfigureAwait(false);
        }
        steps.Add($"Arrived in {await Game.Run(ZoneName).ConfigureAwait(false)}.");
    }

    /// <summary>Waits for Lifestream to finish and the zone to be loaded and stable.</summary>
    internal static async Task WaitUntilSettled(CancellationToken ct)
    {
        await Task.Delay(1500, ct).ConfigureAwait(false);
        var stableSince = DateTime.MaxValue;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var settled = await Game.Run(() => !LifestreamBusy && Svc.Objects.LocalPlayer is not null &&
                                               !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51] &&
                                               !Svc.Condition[ConditionFlag.Casting]).ConfigureAwait(false);
            if (!settled) stableSince = DateTime.MaxValue;
            else if (stableSince == DateTime.MaxValue) stableSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - stableSince > TimeSpan.FromSeconds(2)) return;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="WalkTo"/> right after arriving somewhere: the zone's objects appear a moment after it has loaded, so it looks for
    /// a few seconds before giving up.
    /// </summary>
    private static async Task<object?> WalkToWhenLoaded(string label, Func<IGameObject, bool> match, List<string> steps, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (true)
        {
            if (await WalkTo(label, match, steps, ct).ConfigureAwait(false) is { } found) return found;
            if (DateTime.UtcNow > deadline) return null;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string StepsSoFar(List<string> steps) => steps.Count == 0 ? "" : " Steps so far: " + string.Join(" ", steps);

    /// <summary>
    /// Right after gathering, a cast or a zone change the character is busy for a moment (a job's next step starts at once),
    /// so wait a little for that to pass before refusing.
    /// </summary>
    private static async Task WaitUntilFreeToTravel(CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                await Game.RunLoggedIn(() => { EnsureCanTravel(); return true; }).ConfigureAwait(false);
                return;
            }
            catch (ToolException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits until the character has not been casting for a second (up to 15 seconds): a teleport asked for during a cast is refused.
    /// A cast can still begin right after; travel asks again when refused.
    /// Casts often come in a row right after a step, e.g. Saucy registering the cards that just dropped, one item use each.
    /// </summary>
    private static async Task WaitOutCasts(CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        var freeSince = DateTime.UtcNow;
        while (DateTime.UtcNow < until)
        {
            if (await Game.Run(() => Svc.Condition[ConditionFlag.Casting]).ConfigureAwait(false)) freeSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - freeSince >= TimeSpan.FromSeconds(1)) return;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    internal static void EnsureCanTravel()
    {
        InventoryActionTools.EnsureNotBusy();
        if (Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95])
            throw new ToolException("Can't navigate while in a duty.");
    }

    private static void EnsureOwns(bool? owns, string what)
    {
        if (owns == false) throw new ToolException($"This character doesn't have {what} (according to Lifestream).");
    }

    internal static void StopAll()
    {
        Svc.Framework.RunOnFrameworkThread(() => { StopMoving(); LifestreamAbort(); MappingTheRealmBridge.Stop(); });
    }

    private static Task<object> Where() => Game.Run<object>(() => new { zone = ZoneName() });

    private static string ZoneName() =>
        Excel.Name(Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.PlaceName ?? default) ?? Svc.ClientState.TerritoryType.ToString();

    /// <summary>In the FC workshop: a housing interior (intended use 14, shared with houses and apartments) with a voyage control panel.</summary>
    private static Task<bool> InWorkshop() =>
        Game.Run(() => Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.TerritoryIntendedUse.RowId == XivMcp.Maps.PlayerGuidance.HousingInteriorUse
                       && Svc.Objects.Any(o => VoyagePanelIds.Value.Contains(o.BaseId)));

    private static bool SafeBool(Func<bool> f)
    {
        try { return f(); }
        catch { return false; }
    }

    private static Func<IGameObject, bool> IsObject(Lazy<HashSet<uint>> ids) => o => ids.Value.Contains(o.BaseId);

    /// <summary>All event objects sharing a reference object's name (so every chest/panel variant is found, in any client language).</summary>
    private static Lazy<HashSet<uint>> SameNameAs(uint referenceId) => new(() =>
    {
        var names = Svc.Data.GetExcelSheet<EObjName>();
        var reference = names.GetRowOrDefault(referenceId)?.Singular.ExtractText();
        return reference is null ? [referenceId] : names.Where(e => e.Singular.ExtractText().Equals(reference, StringComparison.OrdinalIgnoreCase)).Select(e => e.RowId).ToHashSet();
    });

    private static readonly Lazy<HashSet<uint>> CompanyChestIds = SameNameAs(2000470);
    internal static readonly Lazy<HashSet<uint>> VoyagePanelIds = SameNameAs(2011587);
}

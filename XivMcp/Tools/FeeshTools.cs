using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Fishing;
using XivMcp.Inventory;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Catching a fish with WahTools' Feesh (integration "WahTools"): Feesh does it end to end (Fisher, bait, travel, the fish's window,
/// fishing), XIV MCP asks for the catch, follows it and lets Feesh discard the fish again once the catch is counted.
/// </summary>
internal static class FeeshTools
{
    public static IEnumerable<McpTool> Create(Func<JobManager> jobs, Func<string?> client)
    {
        yield return new McpTool
        {
            Name = "fish_until",
            Description = "Catches 'quantity' more of a fish with WahTools as a job step, waiting until it is done.\n" +
                          "WahTools switches to Fisher, buys missing bait (if its setting allows), travels to a spot, waits for the fish's " +
                          "time and weather window and fishes. With 'collectability', only collectables at or above it count (lower ones " +
                          "stay as plain fish). Fails with WahTools' reason when it ends short, and at the timeout; when WahTools says it is " +
                          "done with fewer in the bags, the outcome is partial. Not for ocean fish. " +
                          "Requires the 'Fishing and hunting' module in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "fish": { "type": "string", "description": "The fish's name or item id." },
                    "quantity": { "type": "integer", "minimum": 1, "maximum": 999, "description": "How many more to catch (default 1)." },
                    "collectability": { "type": "integer", "minimum": 1, "maximum": 1000, "description": "Catch collectables of at least this collectability." },
                    "timeout_minutes": { "type": "integer", "minimum": 1, "maximum": 1440, "description": "Give up after this long, waiting for the window included (default 240)." }
                  },
                  "required": ["fish"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) => await FishUntil(args, ct).ConfigureAwait(false),
        };

        yield return new McpTool
        {
            Name = "catch_fish",
            Description = "Catches a fish for you with WahTools in a background job: Fisher, bait, travel, its window and the fishing.\n" +
                          "Starts a job with one fish_until step and returns it. Watch it with wait_for_job; as a job step it adds its steps after itself.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "fish": { "type": "string", "description": "The fish's name or item id." },
                    "quantity": { "type": "integer", "minimum": 1, "maximum": 999, "description": "How many to catch (default 1)." },
                    "collectability": { "type": "integer", "minimum": 1, "maximum": 1000, "description": "Catch collectables of at least this collectability." },
                    "timeout_minutes": { "type": "integer", "minimum": 1, "maximum": 1440, "description": "How long it may take, waiting for the window included (default 240)." }
                  },
                  "required": ["fish"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                var fish = await Task.Run(() => FishingTools.ResolveFish(args.String("fish") ?? throw new ToolException("'fish' is required."), ItemMatch.Exact), ct).ConfigureAwait(false);
                var quantity = args.Int("quantity", 1, 1, 999);
                var step = CatchStep(fish, quantity, args.Node("collectability") is null ? 0 : args.Int("collectability", 1, 1, 1000),
                                     args.Int("timeout_minutes", 240, 1, 1440), "");
                var launch = jobs().StartOrInsert("catch_fish", $"Fishing: {quantity} {Items.Name(fish)}", [step], client());
                return new { started = launch.Started, added = launch.AddedText, next = launch.Next };
            },
        };

        yield return new McpTool
        {
            Name = "stop_fishing",
            Description = "Stops WahTools' fishing (a catch or ocean fishing trip) and lets it discard fish kept for XIV MCP again.\n" +
                          "It also skips a voyage booked in WahTools that it is getting ready for (later bookings stay); the result says what " +
                          "it was doing. Refused while a job step runs: pause or cancel the job instead.",
            ReadOnly = false,
            Handler = async (_, _) =>
            {
                // Stopped first; what it was doing is told after (from its line read just before, and its saved bookings).
                var line = await Game.Run(() =>
                {
                    var before = WahToolsBridge.Loaded ? WahToolsBridge.CatchStatus() : null;
                    WahToolsBridge.StopFishing();
                    WahToolsBridge.ReleaseHeldFish();
                    return before;
                }).ConfigureAwait(false);
                return new { stopped = true, was = line is null ? null : WahToolsBridge.Doing(line) };
            },
        };
    }

    /// <summary>The fish_until step for a catch, for catch_fish's job or part of another (custom deliveries).</summary>
    internal static JobManager.Step CatchStep(uint fish, int quantity, int collectability, int timeoutMinutes, string idPrefix)
    {
        var args = new JsonObject { ["fish"] = fish.ToString(), ["quantity"] = quantity, ["timeout_minutes"] = timeoutMinutes };
        if (collectability > 0) args["collectability"] = collectability;
        return new()
        {
            Id = idPrefix + "catch", Tool = "fish_until", Args = args,
            Note = $"Catch {quantity} {Items.Name(fish)}{(collectability > 0 ? $" (collectability {collectability}+)" : "")} with WahTools",
        };
    }

    private static async Task<object?> FishUntil(ToolArgs args, CancellationToken ct)
    {
        var fish = await Task.Run(() => FishingTools.ResolveFish(args.String("fish") ?? throw new ToolException("'fish' is required."), ItemMatch.Exact), ct).ConfigureAwait(false);
        var quantity = args.Int("quantity", 1, 1, 999);
        var collectability = args.Node("collectability") is null ? 0 : args.Int("collectability", 1, 1, 1000);
        var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 240, 1, 1440));
        var name = Items.Name(fish);
        int Have() => collectability > 0 ? Items.CountInBags(fish, collectability) : Items.CountInBags(fish);

        bool? doneEvent = null;
        using var done = WahToolsBridge.OnCatchDone((caught, full) => { if (caught == fish) doneEvent = full; });
        var asked = DateTime.UtcNow;
        var (before, taken, busy) = await Game.RunLoggedIn(() =>
        {
            WahToolsBridge.Require();
            if (WahToolsBridge.Busy) return (0, false, WahToolsBridge.CatchStatus());
            var have = Have();
            return (have, WahToolsBridge.Catch(fish, quantity, collectability), (string?)null);
        }).ConfigureAwait(false);
        // What it is busy with matters: stop_fishing also skips a voyage WahTools is getting ready for.
        if (busy is not null)
            throw new ToolException($"WahTools is busy: {WahToolsBridge.Doing(busy)}. Ask the player before stop_fishing: it stops that, a booked voyage it is getting ready for included.");
        if (!taken)
        {
            var why = await WahToolsBridge.Refusal(collectability > 0 ? "CatchCollectable" : "Catch", asked, ct).ConfigureAwait(false);
            throw new ToolException($"WahTools did not take the catch of {quantity} {name}: " +
                                    (why is not null ? $"{why} (from its log)." : "no spot it can reach, no bait it may buy, or it is still loading its fish data. Its log in /xllog says why."));
        }

        var started = DateTime.UtcNow;
        var watch = new WahToolsWatch(started, timeout, $"the catch of {quantity} {name}");
        var finished = false;
        string? logged = null;
        try
        {
            while (true)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                var (line, have) = await Game.Run(() => (WahToolsBridge.CatchStatus(), Have())).ConfigureAwait(false);
                // WahTools' own line (what it does now) with the fish caught of those wanted.
                if (!string.IsNullOrWhiteSpace(line)) logged = line;
                XivMcp.Jobs.CallStatus.Set(logged ?? $"Fishing for {name}", Math.Clamp(have - before, 0, quantity), quantity, null, XivMcp.Jobs.Activities.Fish);
                var (end, why) = watch.Next(line, doneEvent, DateTime.UtcNow);
                if (end == WatchEnd.Wait) continue;
                // At the timeout WahTools is still at it: the finally stops it.
                finished = doneEvent is not null || WahToolsLine.Parse(line) is { Ended: true } or { Idle: true };
                var caught = await Game.Run(Have).ConfigureAwait(false) - before;
                if (end == WatchEnd.Failed) throw new ToolException($"{why} ({Math.Max(0, caught)} of {quantity} {name} caught).");
                // WahTools said it is done; the bags say how many came in.
                List<LeftOut> left = caught < quantity
                    ? [new LeftOut(name, $"WahTools ended with {Math.Max(0, caught)} of {quantity} caught{(string.IsNullOrWhiteSpace(line) ? "" : $" ({line})")}", LeftOutCodes.Missing, quantity - Math.Max(0, caught))]
                    : [];
                return ToolOutcome.Of(new { done = true, fish = name, caught, minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1), wahTools = line },
                                      left, () => $"Caught {Math.Max(0, caught)} of {quantity} {name}.");
            }
        }
        finally
        {
            await Game.Run(() =>
            {
                if (!finished) WahToolsBridge.StopFishing();
                WahToolsBridge.ReleaseHeldFish();
                return true;
            }).ConfigureAwait(false);
        }
    }
}

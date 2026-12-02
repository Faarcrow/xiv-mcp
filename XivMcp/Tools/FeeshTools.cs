using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Fishing;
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
            Description = "Has WahTools catch 'quantity' more of a fish and waits until it is done: WahTools switches to Fisher, buys missing " +
                          "bait (if its setting allows), travels to a spot, waits for the fish's time and weather window and fishes. With " +
                          "'collectability', only collectables at or above it count (lower ones stay in the bags as plain fish). Fails with " +
                          "WahTools' reason when it ends short, and at the timeout. Not for ocean fish (go_ocean_fishing). Meant as a job step; " +
                          "catch_fish starts the job.",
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
            Description = "Starts a background job that has WahTools catch a fish (fish_until): Fisher, bait, travel, the window and the " +
                          "fishing are WahTools'. Returns the job; follow it with get_job. Use find_fish for where and how it bites.",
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
                var fish = await Task.Run(() => FishingTools.ResolveFish(args.String("fish") ?? throw new ToolException("'fish' is required.")), ct).ConfigureAwait(false);
                var quantity = args.Int("quantity", 1, 1, 999);
                var step = CatchStep(fish, quantity, args.Node("collectability") is null ? 0 : args.Int("collectability", 1, 1, 1000),
                                     args.Int("timeout_minutes", 240, 1, 1440), "");
                var job = jobs().Start($"Fishing: {quantity} {Items.Name(fish)}", [step], client());
                return new { started = JobManager.Describe(job) };
            },
        };

        yield return new McpTool
        {
            Name = "stop_fishing",
            Description = "Stops WahTools' fishing (a catch or an ocean voyage trip) and lets it discard the fish it kept for XIV MCP again. A " +
                          "running fish_until step stops too when its job is paused or cancelled.",
            ReadOnly = false,
            Handler = (_, _) => Game.Run<object?>(() =>
            {
                WahToolsBridge.StopFishing();
                WahToolsBridge.ReleaseHeldFish();
                return new { stopped = true };
            }),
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
        var fish = await Task.Run(() => FishingTools.ResolveFish(args.String("fish") ?? throw new ToolException("'fish' is required.")), ct).ConfigureAwait(false);
        var quantity = args.Int("quantity", 1, 1, 999);
        var collectability = args.Node("collectability") is null ? 0 : args.Int("collectability", 1, 1, 1000);
        var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 240, 1, 1440));
        var name = Items.Name(fish);
        int Have() => collectability > 0 ? Items.CountInBags(fish, collectability) : Items.CountInBags(fish);

        bool? doneEvent = null;
        using var done = WahToolsBridge.OnCatchDone((caught, full) => { if (caught == fish) doneEvent = full; });
        var before = await Game.RunLoggedIn(() =>
        {
            WahToolsBridge.Require();
            if (WahToolsBridge.Busy) throw new ToolException("WahTools is busy with something else (stop_fishing stops its fishing).");
            var have = Have();
            if (!WahToolsBridge.Catch(fish, quantity, collectability))
                throw new ToolException($"WahTools did not take the catch of {quantity} {name}: no spot it can reach, no bait it may buy, or " +
                                        "it is still loading its fish data. Its log in /xllog says why.");
            return have;
        }).ConfigureAwait(false);

        var started = DateTime.UtcNow;
        var watch = new WahToolsWatch(started, timeout, $"the catch of {quantity} {name}");
        var finished = false;
        string? logged = null;
        try
        {
            while (true)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                var line = await Game.Run(WahToolsBridge.CatchStatus).ConfigureAwait(false);
                // Into the job's log only when WahTools says something new.
                if (line != logged) JobManager.Instance?.StepProgress("fish_until", logged = line);
                var (end, why) = watch.Next(line, doneEvent, DateTime.UtcNow);
                if (end == WatchEnd.Wait) continue;
                // At the timeout WahTools is still at it: the finally stops it.
                finished = doneEvent is not null || WahToolsLine.Parse(line) is { Ended: true } or { Idle: true };
                var caught = await Game.Run(Have).ConfigureAwait(false) - before;
                if (end == WatchEnd.Failed) throw new ToolException($"{why} ({Math.Max(0, caught)} of {quantity} {name} caught).");
                return new { done = true, fish = name, caught, minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1), wahTools = line };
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

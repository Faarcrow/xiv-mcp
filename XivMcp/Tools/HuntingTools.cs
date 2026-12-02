using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using XivMcp.Fishing;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Farming a monster's drop with WahTools' Hunter (integration "WahTools"): Teamcraft's drop data names the monster, Hunter finds
/// where it lives, travels there and kills it (with Boss Mod or Wrath Combo, its own setting), and XIV MCP stops the hunt once the bags
/// hold enough.
/// </summary>
internal static class HuntingTools
{
    public static McpTool FarmMonsterDropsTool(Configuration config) => new()
    {
        Name = "farm_monster_drops",
        Description = "Kills monsters until the bags hold 'quantity' of an item they drop: Teamcraft's drop data names the monster ('monster' " +
                      "picks one when several drop it), and WahTools' Hunter travels to where it lives and kills it, at most 'max_kills' " +
                      "times, fighting with the job and combat plugin set in WahTools. Stops the hunt once enough are in the bags and the " +
                      "fight going on then is over. Fails " +
                      "with WahTools' reason when the hunt ends short, and at the timeout. Meant as a job step. Requires 'Online lookups'.",
        InputSchema = """
            {
              "type": "object",
              "properties": {
                "item": { "type": "string", "description": "The item (name or id) the monster drops." },
                "quantity": { "type": "integer", "minimum": 1, "description": "How many to have in the bags (default 1)." },
                "monster": { "type": "string", "description": "Which monster to farm, when several drop the item (default: the first Teamcraft lists)." },
                "max_kills": { "type": "integer", "minimum": 1, "maximum": 999, "description": "Kill at most this many (default 200)." },
                "timeout_minutes": { "type": "integer", "minimum": 1, "maximum": 600, "description": "Give up after this long (default 120)." }
              },
              "required": ["item"]
            }
            """,
        ReadOnly = false,
        Handler = async (args, ct) =>
        {
            ItemSourceTools.RequireOnline(config);
            var wanted = args.Int("quantity", 1, 1, 9999);
            var maxKills = args.Int("max_kills", 200, 1, 999);
            var timeout = TimeSpan.FromMinutes(args.Int("timeout_minutes", 120, 1, 600));
            var item = await Game.Run(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
            var itemName = item.Name.ExtractText();
            var sources = await Teamcraft.Sources(item.RowId, ct).ConfigureAwait(false);
            var (monster, nameId) = await Game.Run(() => PickMonster(sources, args.String("monster"), itemName)).ConfigureAwait(false);

            bool? doneEvent = null;
            using var done = WahToolsBridge.OnHuntDone((hunted, full) => { if (hunted == nameId) doneEvent = full; });
            var have = await Game.RunLoggedIn(() =>
            {
                WahToolsBridge.Require();
                var now = Items.CountInBags(item.RowId);
                if (now >= wanted) return now;
                if (WahToolsBridge.Busy) throw new ToolException("WahTools is busy with something else (its own window stops it).");
                if (!WahToolsBridge.Hunt(nameId, maxKills))
                    throw new ToolException($"WahTools did not take the hunt for {monster}: it may not know where it lives, or its combat plugin is " +
                                            "not running. Its log in /xllog says why.");
                return now;
            }).ConfigureAwait(false);
            var started = DateTime.UtcNow;
            if (have >= wanted) return new { item = itemName, inBags = have, wanted, monster, minutes = 0.0 };

            var watch = new WahToolsWatch(started, timeout, $"the hunt for {monster}");
            var hunting = true;
            string? logged = null;
            try
            {
                while (true)
                {
                    await Task.Delay(3000, ct).ConfigureAwait(false);
                    var (line, count) = await Game.Run(() => (WahToolsBridge.HuntStatus(), Items.CountInBags(item.RowId))).ConfigureAwait(false);
                    // Into the job's log only when the count or WahTools' status changes.
                    var progress = $"{count}/{wanted} {itemName}. {line}";
                    if (progress != logged) JobManager.Instance?.StepProgress("farm_monster_drops", logged = progress);
                    if (count >= wanted)
                        return new { item = itemName, inBags = count, wanted, monster, minutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1) };
                    var (end, why) = watch.Next(line, doneEvent, DateTime.UtcNow, isCatch: false);
                    if (end == WatchEnd.Wait) continue;
                    hunting = doneEvent is null && !WahToolsLine.Parse(line).Idle;
                    throw new ToolException(end == WatchEnd.Done
                        ? $"WahTools killed {monster} {maxKills} times, but the bags hold {count}/{wanted} {itemName}. Run it again for more."
                        : $"{why} ({count}/{wanted} {itemName} in the bags).");
                }
            }
            finally
            {
                if (hunting) await StopAfterFight().ConfigureAwait(false);
            }
        },
    };

    /// <summary>
    /// Stops the hunt once the character is out of combat (WahTools fights on meanwhile), at most two minutes later: stopped mid-fight,
    /// its combat plugin stops too and leaves the character standing in the fight.
    /// </summary>
    private static async Task StopAfterFight()
    {
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (DateTime.UtcNow < until && await Game.Run(() => Svc.Condition[ConditionFlag.InCombat]).ConfigureAwait(false))
            await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
        await Game.Run(() => { WahToolsBridge.StopHunting(); return true; }).ConfigureAwait(false);
    }

    /// <summary>The monster to farm, from Teamcraft's drops: the named one, else the first. Its name and BNpcName id. Framework thread.</summary>
    private static (string Name, uint NameId) PickMonster(JsonArray? sources, string? monster, string itemName)
    {
        var drops = (sources ?? []).OfType<JsonObject>()
            .Where(s => JsonNumber.Int(s["type"]) == (int)Teamcraft.SourceType.Drops)
            .SelectMany(s => s["data"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(d => (uint)(JsonNumber.Int(d["id"]) ?? 0))
            .Where(id => id != 0)
            .Distinct()
            .Select(id => (Name: Excel.NameOf<BNpcName>(id) is { Length: > 0 } n ? Game.TitleCase(n) : $"monster {id}", NameId: id))
            .ToList();
        if (drops.Count == 0) throw new ToolException($"Teamcraft knows no monster that drops {itemName}.");
        if (monster is null) return drops[0];
        return drops.FirstOrDefault(d => Game.Matches(d.Name, monster)) is { NameId: not 0 } pick
            ? pick
            : throw new ToolException($"No monster named '{monster}' drops {itemName}; it drops from {string.Join(", ", drops.Select(d => d.Name))}.");
    }
}

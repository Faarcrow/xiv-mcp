using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using XivMcp.Gear;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>The Gear Set list: what is saved, and switching job by equipping a set.</summary>
internal static class GearsetTools
{
    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "list_gearsets",
            Description = "Lists the saved gearsets (number, name, job, item level, missing items) and which one is worn.\n" +
                          "With 'gearset' (number, name or job) one set with its pieces; with items=true every set with its pieces: per slot " +
                          "the item, quality, item level, materia, dyes and glamour as saved, and where the piece is now (worn, armoury chest " +
                          "or bags, with container and slot) or that it is missing, so it shows which sets use an item. Two pieces never share " +
                          "one item, so a ring worn on both hands needs two.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "gearset": { "type": "string", "description": "Only this set, with its pieces: number, name or job." },
                    "items": { "type": "boolean", "description": "List every set's pieces (default false)." }
                  }
                }
                """,
            Handler = async (args, _) =>
            {
                var query = args.String("gearset");
                var withItems = args.Bool("items", false);
                var sets = await Game.RunLoggedIn(() => query is null ? Gearsets.All() : [Gearsets.Resolve(query)]).ConfigureAwait(false);
                if (query is not null) return Summary(sets[0], true);
                return new
                {
                    current = sets.FirstOrDefault(s => s.Current)?.Number,
                    gearsets = sets.Select(s => Summary(s, withItems)).ToList(),
                };
            },
        };

        yield return new McpTool
        {
            Name = "switch_gearset",
            Description = "Changes job by equipping a gearset, like clicking it in the Gear Set list: by number, name or job.\n" +
                          "A job (\"WAR\", \"Warrior\") picks its highest item level set. When an item of the set is missing, the game asks " +
                          "whether to replace it with another it found; replace_missing answers that (default Yes). Returns once the job has " +
                          "changed (up to 30 seconds) and the set's pieces are on; items of the set not found, with nothing put in their " +
                          "place, make the outcome partial. Not in combat, while crafting or gathering. Needs 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "gearset": { "type": "string", "description": "Gearset number, name or job." },
                    "replace_missing": { "type": "boolean", "description": "Answer Yes when the game offers to replace a missing item of the set (default true)." }
                  },
                  "required": ["gearset"]
                }
                """,
            ReadOnly = false,
            Handler = async (args, ct) =>
            {
                if (!config.AllowGameNavigation)
                    throw new ToolException("Switching gearsets is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
                var steps = new List<string>();
                var set = await Gearsets.Switch(args.String("gearset") ?? throw new ToolException("Give 'gearset'."), ct,
                    args.Bool("replace_missing", true), steps).ConfigureAwait(false);
                // Pieces of the set the character doesn't have, nothing put in their place: the set is on, short of them.
                List<LeftOut> missing = set.MissingItems > 0 && steps.Count == 0
                    ? [new LeftOut($"{set.MissingItems} item(s) of {set.Name}", "not in your inventory", LeftOutCodes.NotFound, set.MissingItems)]
                    : [];
                return ToolOutcome.Of(new
                {
                    equipped = set.Number, name = set.Name, job = set.Job, itemLevel = set.ItemLevel,
                    warning = set.MissingItems > 0 && steps.Count == 0 ? $"{set.MissingItems} item(s) of this set are not in your inventory." : null,
                    steps = steps.Count > 0 ? steps : null,
                }, missing, () => $"Switched to {set.Name}, without {set.MissingItems} of its items (not in your inventory).");
            },
        };

        yield return new McpTool
        {
            Name = "equip_recommended_gear",
            Description = "Puts on the best gear you have for your current job, as the game's own Recommended Gear button does.\n" +
                          "(Character → Gear Set → Recommended Gear.) It picks from the bags and armoury chest by item level and the job's " +
                          "stats, and returns what changed. save=true also saves the gear worn afterwards into the worn gear set, even when " +
                          "nothing changed (off by default: the saved set stays as it is). Pieces the game recommends but leaves off (e.g. a full " +
                          "armoury chest tab with no room for the piece taken off) are in notPutOn with what the game said. Not in combat, " +
                          "while crafting or gathering. A recommended piece the game left off makes the outcome partial. Needs 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "save": { "type": "boolean", "description": "Also save the gear worn afterwards into the gear set you are wearing (default false)." }
                  }
                }
                """,
            ReadOnly = false,
            // save=true overwrites the worn gear set, as update_gearset does.
            Destructive = true,
            Handler = async (args, ct) =>
            {
                if (!config.AllowGameNavigation)
                    throw new ToolException("Changing gear is disabled. Enable \"Game & navigation\" in the XIV MCP settings window (/xivmcp) in game.");
                var save = args.Bool("save", false);
                var before = await Game.RunLoggedIn(() =>
                {
                    Gearsets.EnsureCanChangeGear();
                    unsafe { RecommendEquipModule.Instance()->SetupForClassJob((byte)Gearsets.CurrentJob()); }
                    return Worn();
                }).ConfigureAwait(false);
                // The game works out the recommendation over a few frames.
                var until = System.DateTime.UtcNow.AddSeconds(10);
                while (await Game.Run(() => { unsafe { return RecommendEquipModule.Instance()->IsUpdating; } }).ConfigureAwait(false))
                {
                    if (System.DateTime.UtcNow > until) throw new ToolException("The game did not work out the recommended gear within 10 seconds.");
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                var recommended = await Game.Run(() =>
                {
                    var ids = new List<uint>();
                    unsafe
                    {
                        foreach (var piece in RecommendEquipModule.Instance()->RecommendedItems)
                            if (piece.Value != null && piece.Value->ItemId != 0) ids.Add(piece.Value->ItemId);
                    }
                    return ids;
                }).ConfigureAwait(false);
                using var feedback = new GameCommands.Feedback();
                await Game.Run(() => { unsafe { RecommendEquipModule.Instance()->EquipRecommendedGear(); } return true; }).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
                if (!await Gearsets.WaitUntilSettled(null, System.TimeSpan.FromSeconds(15), ct).ConfigureAwait(false))
                    throw new ToolException("The gear did not settle within 15 seconds after the game put on the recommended gear.");
                var after = await Game.Run(Worn).ConfigureAwait(false);
                var changed = before.Keys.Union(after.Keys).Order().Where(slot => before.GetValueOrDefault(slot) != after.GetValueOrDefault(slot))
                                    .Select(slot => new
                                    {
                                        slot = XivMcp.Fashion.GearSlots.Name(slot),
                                        was = before.TryGetValue(slot, out var w) ? Excel.NameOf<Item>(w % GearsetPieces.HqOffset) : null,
                                        now = after.TryGetValue(slot, out var n) ? Excel.NameOf<Item>(n % GearsetPieces.HqOffset) : null,
                                    })
                                    .ToList();
                var notPutOn = recommended.Where(id => !after.Values.Any(w => w % GearsetPieces.HqOffset == id)).Distinct()
                                          .Select(id => Excel.NameOf<Item>(id)).ToList();
                int? saved = null;
                if (save)
                    saved = await Game.Run(() =>
                    {
                        unsafe
                        {
                            var module = RaptureGearsetModule.Instance();
                            var index = module->CurrentGearsetIndex;
                            if (index < 0) throw new ToolException("You are not wearing a saved gear set, so there is none to save the gear into.");
                            if (module->UpdateGearset(index) < 0) throw new ToolException($"The game refused to save gear set {index + 1}.");
                            return (int?)(index + 1);
                        }
                    }).ConfigureAwait(false);
                return ToolOutcome.Of(new
                {
                    changed,
                    note = notPutOn.Count > 0 ? null : changed.Count == 0 ? "You already wear the recommended gear." : null,
                    notPutOn = notPutOn.Count > 0 ? notPutOn : null,
                    gameSaid = notPutOn.Count > 0 && feedback.Messages.Count > 0 ? feedback.Messages.Distinct().ToList() : null,
                    notPutOnNote = notPutOn.Count > 0
                        ? "The game recommended these but left them off. A full armoury chest tab keeps a piece from going on when the piece it " +
                          "replaces has nowhere to go: make room there (move_items to the bags), or put the piece on with equip_items."
                        : null,
                    savedIntoGearset = saved,
                }, notPutOn.Select(p => new LeftOut(p?.ToString() ?? "a piece", "the game recommended it but left it off (a full armoury chest tab?)", LeftOutCodes.Failed)).ToList(),
                () => $"Not put on: {string.Join(", ", notPutOn)}.");
            },
        };

        yield return new McpTool
        {
            Name = "update_gearset",
            Description = "Saves the gear you are wearing into a gearset, or copies, renames or deletes a saved gearset.\n" +
                          "Like the Gear Set list's menu. action=save stores the worn gear in it (you must be its job; 'from' puts on another set " +
                          "first, so {gearset: 32, from: 39} copies set 39's gear into set 32), delete removes it (not the one you wear), rename " +
                          "gives it 'name'. Tools that pick a job's gearset (crafting, for example) take its first one. Not in combat, while " +
                          "crafting or gathering. Requires 'UI editing' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "gearset": { "type": "string", "description": "The set to change: its number or name." },
                    "action": { "type": "string", "enum": ["save", "delete", "rename"] },
                    "from": { "type": "string", "description": "For save: a set (number or name) to put on first." },
                    "name": { "type": "string", "description": "For rename: the new name." }
                  },
                  "required": ["gearset", "action"]
                }
                """,
            ReadOnly = false,
            Destructive = true,
            Handler = (args, ct) => Update(args, ct),
        };
    }

    private static async Task<object?> Update(ToolArgs args, CancellationToken ct)
    {
        var query = args.String("gearset") ?? throw new ToolException("Give 'gearset'.");
        var action = args.String("action") switch
        {
            "save" => GearsetEdit.Action.Save,
            "delete" => GearsetEdit.Action.Delete,
            "rename" => GearsetEdit.Action.Rename,
            var other => throw new ToolException($"Unknown action '{other}': save, delete or rename."),
        };
        var name = args.String("name");
        var steps = new List<string>();

        // Resolve the target before 'from' changes which set is worn.
        var number = (await Game.RunLoggedIn(() => Gearsets.Resolve(query)).ConfigureAwait(false)).Number;
        if (action == GearsetEdit.Action.Save && args.String("from") is { } from)
        {
            var worn = await Gearsets.Switch(from, ct).ConfigureAwait(false);
            steps.Add($"Put on gearset {worn.Number} ({worn.Name}).");
        }

        var before = await Game.RunLoggedIn(() =>
        {
            Gearsets.EnsureCanChangeGear();
            var set = Gearsets.All().First(s => s.Number == number);
            var job = Gearsets.CurrentJob();
            var abbreviation = Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(job)?.Abbreviation.ExtractText() ?? "?";
            if (GearsetEdit.Problem(action, new GearsetEdit.Target(set.Number, set.Name, set.JobId, set.Job, set.Current), job, abbreviation, name) is { } problem)
                throw new ToolException(problem);
            Apply(action, number - 1, name);
            return set;
        }).ConfigureAwait(false);
        steps.Add(action switch
        {
            GearsetEdit.Action.Save => $"Saved the worn gear in gearset {number} ({before.Name}).",
            GearsetEdit.Action.Delete => $"Deleted gearset {number} ({before.Name}).",
            _ => $"Renamed gearset {number} from {before.Name} to {name}.",
        });

        if (action == GearsetEdit.Action.Delete) return new { deleted = number, name = before.Name, job = before.Job, steps };
        await Task.Delay(300, ct).ConfigureAwait(false);
        var after = await Game.RunLoggedIn(() => Gearsets.All().First(s => s.Number == number)).ConfigureAwait(false);
        return new
        {
            gearset = after.Number, name = after.Name, job = after.Job,
            itemLevel = new { before = before.ItemLevel, after = after.ItemLevel },
            missingItems = after.MissingItems > 0 ? after.MissingItems : (int?)null,
            steps,
        };
    }

    private static Dictionary<string, object?> Summary(Gearsets.Set s, bool withItems)
    {
        var d = new Dictionary<string, object?>
        {
            ["number"] = s.Number, ["name"] = s.Name, ["job"] = s.Job, ["jobName"] = s.JobName, ["itemLevel"] = s.ItemLevel,
            ["kind"] = s.CombatJob ? "combat" : "crafter/gatherer", ["current"] = s.Current,
        };
        if (s.MissingItems > 0) d["missingItems"] = s.MissingItems;
        if (withItems) d["items"] = s.Pieces.Select(Describe).ToList();
        return d;
    }

    private static Dictionary<string, object?> Describe(Gearsets.Piece p)
    {
        var id = p.ItemId % GearsetPieces.HqOffset;
        var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(id);
        var d = new Dictionary<string, object?>
        {
            ["slot"] = Fashion.GearSlots.Name(p.Slot),
            ["itemId"] = id,
            ["name"] = row?.Name.ExtractText(),
        };
        if (p.ItemId >= GearsetPieces.HqOffset) d["hq"] = true;
        if (row is { } r) d["itemLevel"] = r.LevelItem.RowId;
        var materia = p.Materia
            .Select(m => Svc.Data.GetExcelSheet<Materia>().GetRowOrDefault(m.Type) is { } mr && m.Grade < mr.Item.Count
                ? Excel.Name(mr.Item[m.Grade])
                : $"materia {m.Type}/{m.Grade}")
            .ToList();
        if (materia.Count > 0) d["materia"] = materia;
        var dyes = p.Stains.Where(st => st != 0).Select(st => Excel.Ref<Stain>(st)).ToList();
        if (dyes.Count > 0) d["dyes"] = dyes;
        if (p.GlamourId != 0) d["glamour"] = new { itemId = p.GlamourId % GearsetPieces.HqOffset, name = Excel.NameOf<Item>(p.GlamourId % GearsetPieces.HqOffset) };
        if (p.Held is { } h)
        {
            d["location"] = new { container = h.Container, slot = h.Slot };
            if (h.ItemId != p.ItemId) d["note"] = h.ItemId >= GearsetPieces.HqOffset
                ? "Saved as normal quality; only the high-quality one is held."
                : "Saved as high quality; only the normal-quality one is held.";
        }
        else if (p.Missing) d["missing"] = true;
        return d;
    }

    /// <summary>The worn items by slot (container slot index), item id with the HQ offset. Framework thread.</summary>
    private static unsafe Dictionary<int, uint> Worn()
    {
        var equipped = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()->GetInventoryContainer(FFXIVClientStructs.FFXIV.Client.Game.InventoryType.EquippedItems);
        var worn = new Dictionary<int, uint>();
        if (equipped == null) return worn;
        for (var i = 0; i < equipped->Size; i++)
        {
            var slot = equipped->GetInventorySlot(i);
            if (slot->ItemId != 0) worn[i] = slot->ItemId + (slot->Flags.HasFlag(FFXIVClientStructs.FFXIV.Client.Game.InventoryItem.ItemFlags.HighQuality) ? GearsetPieces.HqOffset : 0);
        }
        return worn;
    }

    /// <summary>Asks the game's gearset module to save, delete or rename (index 0-based). Framework thread.</summary>
    private static unsafe void Apply(GearsetEdit.Action action, int index, string? name)
    {
        var module = RaptureGearsetModule.Instance();
        switch (action)
        {
            case GearsetEdit.Action.Save:
                if (module->UpdateGearset(index) < 0) throw new ToolException($"The game refused to save gearset {index + 1}.");
                break;
            case GearsetEdit.Action.Delete:
                module->DeleteGearset(index);
                break;
            case GearsetEdit.Action.Rename:
                var text = Utf8String.FromString(name!);
                try
                {
                    if (!module->RenameGearset(index, text)) throw new ToolException($"The game refused to rename gearset {index + 1}.");
                }
                finally { text->Dtor(true); }
                break;
        }
    }
}

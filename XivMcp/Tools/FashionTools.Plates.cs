using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Fashion;
using XivMcp.Mcp;
using XivMcp.Util;
using PlateFlag = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMiragePrismMiragePlateData.ItemFlag;
using PlateSource = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMiragePrismMiragePlateData.ItemSource;

namespace XivMcp.Tools;

/// <summary>
/// Writing a glamour plate at a glamour dresser, as the plate editor does: the looks go in through the editor's own functions (as if
/// picked from the dresser or armoire list and dyed), and Save, its confirmation and Apply are the editor's buttons.
/// </summary>
internal static partial class FashionTools
{
    private const string DresserWindow = "MiragePrismPrismBox", PlateEditor = "MiragePrismMiragePlate", PlateConfirm = "MiragePrismMiragePlateConfirm";
    private static readonly TimeSpan PlateConsentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>A look asked for: the plate slot, the item and the dye colors (0 = keep the color the look has).</summary>
    private sealed record PlateRequest(int Slot, Item Item, byte Want0, byte Want1);

    /// <summary>
    /// A look for a plate slot: where it is stored (a dresser slot or an armoire row), whether the plate holds it already (then it stays
    /// and only its dyes may change), the dyes it has there or in the stored copy, and the dyes wanted.
    /// </summary>
    private sealed record PlateLook(int Slot, uint ItemId, string Name, PlateSource Source, uint SourceId, uint StoredId, bool OnPlate,
                                    byte Have0, byte Have1, byte Want0, byte Want1)
    {
        public byte Final0 => Want0 != 0 ? Want0 : Have0;
        public byte Final1 => Want1 != 0 ? Want1 : Have1;
    }

    /// <summary>Where a dyed channel takes its dye from: a stack in the bags.</summary>
    private readonly record struct DyeFrom(InventoryType Container, int Index, uint ItemId);

    private static McpTool EditPlateTool(Configuration config, GlamourTracker glamour) => new()
    {
        Name = "edit_glamour_plate",
        Description = "Puts glamour dresser or armoire looks, with dyes, on a glamour plate, saves it and applies it to the worn gear.\n" +
                      "As the plate editor does, in an inn room: XIV MCP walks to the dresser and opens it. The plate's other slots are " +
                      "cleared, so applying changes only the slots given. Which plate: 'plate', else the one chosen in /xivmcp (Items & " +
                      "retainers), else the one XIV MCP wrote before while it still holds what it put there, else the last empty one, " +
                      "counting down from 20. A plate in use is overwritten only after the player approves in game, unless it's the one " +
                      "chosen in /xivmcp. Dyes come from the bags and are used up when the plate is saved; a channel left out or \"\" keeps " +
                      "the look's color. Applying puts each look on the piece worn in that slot (since patch 7.4 any piece of the slot, a " +
                      "weapon only one of its job), and it stays on that piece; if a worn piece would lose another look, the player is " +
                      "asked first. A worn piece that doesn't show its look after applying makes the outcome partial. Requires 'Items & " +
                      "retainers' in /xivmcp.",
        InputSchema = """
            {
              "type": "object",
              "properties": {
                "looks": {
                  "type": "array", "minItems": 1, "maxItems": 12,
                  "items": {
                    "type": "object",
                    "properties": {
                      "slot": { "type": "string", "description": "weapon, off_hand, head, body, hands, legs, feet, ears, neck, wrists, right_ring or left_ring." },
                      "item": { "type": ["string", "integer"], "description": "Item name or id, stored in the glamour dresser or the armoire." },
                      "dyes": { "type": "array", "maxItems": 2, "items": { "type": "string" }, "description": "Dye colors for its first and second dye channel, in the client's language or in English, e.g. [\"Soot Black\"] or [\"\", \"Soot Black\"]. \"\" or left out: the color the look has." }
                    },
                    "required": ["slot", "item"]
                  }
                },
                "plate": { "type": "integer", "minimum": 1, "maximum": 20, "description": "The plate to write (default: the setting in /xivmcp, else as described)." },
                "apply": { "type": "boolean", "description": "Apply the plate to the gear worn now once it is saved (default true)." }
              },
              "required": ["looks"]
            }
            """,
        ReadOnly = false,
        Handler = async (args, ct) =>
        {
            var requested = await Game.RunLoggedIn(() => PlateRequests(args.Array("looks") ?? throw new ToolException("'looks' is required."))).ConfigureAwait(false);
            int? plate = null;
            if (args.Node("plate") is { } p)
            {
                if (p is not JsonValue v || !v.TryGetValue<int>(out var n) || n is < 1 or > GlamourPlates.Count)
                    throw new ToolException($"'plate' is a glamour plate number from 1 to {GlamourPlates.Count}.");
                plate = n;
            }
            return await EditPlate(requested, plate, args.Bool("apply", true), config, glamour, args.Caller, ct).ConfigureAwait(false);
        },
    };

    /// <summary>The looks asked for, checked: a slot each, an item that goes in it, and dye colors it has channels for. Framework thread.</summary>
    private static List<PlateRequest> PlateRequests(JsonArray looks)
    {
        var requests = new List<PlateRequest>();
        foreach (var node in looks)
        {
            if (node is not JsonObject look) throw new ToolException("Each look is an object with 'slot' and 'item'.");
            int slot;
            try { slot = GlamourPlates.SlotNamed(look["slot"]?.ToString() ?? throw new ToolException("Each look needs a 'slot'.")); }
            catch (ArgumentException ex) { throw new ToolException(ex.Message); }
            if (requests.Any(r => r.Slot == slot)) throw new ToolException($"Two looks for the {GearSlots.Name(GlamourPlates.Slots[slot])} slot.");
            var item = ResolveItem(look["item"]?.ToString() ?? throw new ToolException("Each look needs an 'item'."));
            var name = item.Name.ExtractText();
            if (!PlateFits(item, GlamourPlates.Slots[slot])) throw new ToolException($"{name} does not go in the {GearSlots.Name(GlamourPlates.Slots[slot])} slot.");
            // Dyes by channel: an empty entry keeps that channel's color, so ["", "Soot Black"] dyes only the second.
            var stains = new byte[2];
            if (look["dyes"] is { } dyes)
            {
                if (dyes is not JsonArray list || list.Count > 2) throw new ToolException("'dyes' is a list of at most two dye colors.");
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i]?.ToString() is not { Length: > 0 } color) continue;
                    if (i >= item.DyeCount)
                        throw new ToolException(item.DyeCount == 0 ? $"{name} cannot be dyed." : $"{name} has only {item.DyeCount} dye channel{(item.DyeCount == 1 ? "" : "s")}.");
                    stains[i] = StainNamed(color);
                }
            }
            requests.Add(new PlateRequest(slot, item, stains[0], stains[1]));
        }
        return requests;
    }

    private static bool PlateFits(Item item, int gearSlot)
    {
        if (item.EquipSlotCategory.ValueNullable is not { } c) return false;
        sbyte[] flags = [c.MainHand, c.OffHand, c.Head, c.Body, c.Gloves, c.Waist, c.Legs, c.Feet, c.Ears, c.Neck, c.Wrists, c.FingerL, c.FingerR, c.SoulCrystal];
        var target = GearSlots.Target(flags);
        return target == gearSlot || target is GearSlots.RingRight or GearSlots.RingLeft && gearSlot is GearSlots.RingRight or GearSlots.RingLeft;
    }

    private static byte StainNamed(string color)
    {
        try { return (byte)XivMcp.Gear.DyeColors.Find(DyeTools.Colors(), color).Id; }
        catch (ArgumentException ex) { throw new ToolException($"{ex.Message} (dye colors as the game names them, e.g. Soot Black)"); }
    }

    private static string StainName(byte stain) => Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(stain)?.Name.ExtractText() ?? $"dye {stain}";

    /// <summary>A dye as a window's cell, with a swatch of its color; "none" for no dye.</summary>
    private static Permissions.PromptCell DyeCell(uint stain) =>
        stain == 0 ? "none"
        : Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(stain) is { } row ? Permissions.PromptCell.OfDye(row.Name.ExtractText(), row.Color) : $"dye {stain}";

    private static IReadOnlyList<uint> DyeItemsFor(byte stain) =>
        Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(stain)?.Item.Where(i => i.RowId != 0).Select(i => i.RowId).ToList() ?? [];

    private static async Task<object> EditPlate(List<PlateRequest> requested, int? plateArg, bool apply, Configuration config, GlamourTracker glamour,
                                                Permissions.Caller? caller, CancellationToken ct)
    {
        // A plate editor the player left open with unsaved changes: those are theirs, so it stops before anything is touched (the
        // cleanup below would close the editor and throw them away).
        if (await Game.Run(() => { unsafe { var d = AgentMiragePrismMiragePlate.Instance()->Data; return GameWindows.Ready(PlateEditor) && d != null && d->HasChanges; } })
                .ConfigureAwait(false))
            throw new ToolException("The glamour plate editor is open with changes that are not saved: save or close it first.");
        var saved = false;
        var unchanged = false;
        try
        {
            // A plate editor the player left open without changes: closed, and opened again from the dresser once that is back.
            if (await Game.Run(() => GameWindows.Ready(PlateEditor)).ConfigureAwait(false))
            {
                await Game.Run(() => { FireIn(PlateEditor, 18, 0u); return true; }).ConfigureAwait(false);
                await GameWindows.WaitFor(() => !GameWindows.Ready(PlateEditor), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                await GameWindows.WaitFor(() => GameWindows.Ready(DresserWindow), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            await OpenStorage("Glamour Dresser", GlamourDressers, DresserWindow, ct).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => { unsafe { return MirageManager.Instance()->PrismBoxLoaded; } }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
                throw new ToolException("The glamour dresser's items did not load.");
            var stored = await Game.RunLoggedIn(() => requested.Select(StoredLook).ToList()).ConfigureAwait(false);

            await Game.Run(() => { FireIn(DresserWindow, 5u, null, null); return true; }).ConfigureAwait(false);
            if (!await GameWindows.WaitFor(() => { unsafe { return GameWindows.Ready(PlateEditor) && AgentMiragePrismMiragePlate.Instance()->Data != null && MirageManager.Instance()->GlamourPlatesLoaded; } },
                    TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
                throw new ToolException("The glamour plate editor did not open.");

            var (plate, ask, holds, before) = await Game.Run(() => ChoosePlate(plateArg, config.GlamourPlateForXivMcp, glamour)).ConfigureAwait(false);
            // What the plate holds already stays; the dyes are checked against it before anything changes, and before the player is
            // asked to overwrite a plate (so a yes is not followed by "missing dyes").
            var looks = stored.Select(l => OnPlate(l, before[l.Slot])).ToList();
            var dyes = await Game.RunLoggedIn(() => AllocateDyes(looks)).ConfigureAwait(false);
            if (ask != PlateAsk.No) await ApproveOverwrite(plate, ask, holds, caller, ct).ConfigureAwait(false);

            if (!await Game.Run(() => PlateHolds(plate, looks)).ConfigureAwait(false))
            {
                await Game.Run(() => { FireIn(PlateEditor, 17, (uint)(plate - 1)); return true; }).ConfigureAwait(false);
                if (!await GameWindows.WaitFor(() => { unsafe { var d = AgentMiragePrismMiragePlate.Instance()->Data; return d != null && d->SelectedMiragePlateIndex == plate - 1; } },
                        TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                    throw new ToolException($"Glamour plate {plate} could not be selected in the editor.");
                await Task.Delay(300, ct).ConfigureAwait(false);

                // The editor can load an item's data a frame late: set the looks again until every slot holds what it should.
                var set = false;
                for (var attempt = 0; attempt < 4 && !set; attempt++)
                {
                    set = await Game.Run(() => SetPlateLooks(looks, dyes)).ConfigureAwait(false);
                    if (!set) await Task.Delay(300, ct).ConfigureAwait(false);
                }
                if (!set) throw new ToolException("The plate editor did not take every look and dye; nothing was saved.");

                await Game.Run(() => { FireIn(PlateEditor, 14, 0u); return true; }).ConfigureAwait(false);
                if (await GameWindows.WaitFor(() => GameWindows.Ready(PlateConfirm), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                    await Game.Run(() => { FireIn(PlateConfirm, 0); return true; }).ConfigureAwait(false);
                saved = await GameWindows.WaitFor(() => PlateHolds(plate, looks), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                var changed = await Game.Run(() => !PlateEntries(plate).SequenceEqual(before)).ConfigureAwait(false);
                if (changed) await Game.Run(() => { RememberPlate(plate, glamour); return true; }).ConfigureAwait(false);
                if (!saved)
                    throw new ToolException(changed
                        ? $"Glamour plate {plate} was saved, but does not hold exactly the looks and dyes asked for."
                        : $"Glamour plate {plate} was not saved.");
            }
            else
            {
                saved = unchanged = true;
                await Game.Run(() => { RememberPlate(plate, glamour); return true; }).ConfigureAwait(false);
            }

            List<object>? applied = null;
            if (apply)
            {
                await ApproveLostLooks(plate, looks, caller, ct).ConfigureAwait(false);
                await Game.Run(() => { FireIn(PlateEditor, 15, 0u); return true; }).ConfigureAwait(false);
                await GameWindows.WaitFor(() => WornLooks(looks).All(w => w.Worn is null || w.Shows), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                applied = await Game.Run(() => WornLooks(looks).Select(w => (object)new
                {
                    slot = GearSlots.Name(GlamourPlates.Slots[w.Look.Slot]), piece = w.Worn ?? "nothing worn", look = w.Look.Name,
                    shows = w.Worn is null ? (bool?)null : w.Shows,
                }).ToList()).ConfigureAwait(false);
            }
            // Applied, and a worn piece doesn't show its look: the plate was written, the glamour didn't take there.
            var notShown = applied is null ? [] : await Game.Run(() => WornLooks(looks).Where(w => w.Worn is not null && !w.Shows)
                .Select(w => new LeftOut($"{GearSlots.Name(GlamourPlates.Slots[w.Look.Slot])}: {w.Look.Name}", $"{w.Worn} doesn't show it after applying", LeftOutCodes.Failed)).ToList()).ConfigureAwait(false);
            return ToolOutcome.Of(new
            {
                plate,
                written = looks.Select(l => new
                {
                    slot = GearSlots.Name(GlamourPlates.Slots[l.Slot]), item = l.Name,
                    from = l.OnPlate ? "already on the plate" : l.Source == PlateSource.PrismBox ? "glamour dresser" : "armoire",
                    dyes = new[] { l.Final0, l.Final1 }.Where(s => s != 0).Select(StainName).ToList(),
                }),
                dyesUsed = looks.SelectMany(l => GlamourPlates.DyesUsed(l.Have0, l.Have1, l.Want0, l.Want1)).GroupBy(s => s)
                    .Select(g => new { dye = StainName(g.Key), count = g.Count() }),
                applied,
                note = (unchanged ? "The plate held these looks already: nothing was saved, and no dye was used. " : "") +
                       (apply ? "Each look stays on the piece it was applied to." : unchanged ? "Not applied." : "Saved, not applied."),
            }, notShown, () => $"Plate {plate} written; not showing after applying: {ToolOutcome.List(notShown)}.");
        }
        finally
        {
            // Not the caller's token: a call given up on (an app timing out during an approval) still closes the windows.
            await ClosePlateWindows(saved, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Where a look is stored: the dresser first (a copy with the wanted dyes if there is one), else the armoire. Framework thread.</summary>
    private static unsafe PlateLook StoredLook(PlateRequest r)
    {
        var name = r.Item.Name.ExtractText();
        var mirage = MirageManager.Instance();
        var copies = new List<int>();
        for (var i = 0; i < mirage->PrismBoxItemIds.Length; i++)
            if (mirage->PrismBoxItemIds[i] is var stored && stored != 0 && stored % 1_000_000 % 500_000 == r.Item.RowId) copies.Add(i);
        if (copies.Count > 0)
        {
            var best = copies.OrderBy(i => GlamourPlates.DyesUsed(mirage->PrismBoxStain0Ids[i], mirage->PrismBoxStain1Ids[i], r.Want0, r.Want1).Count()).First();
            return new PlateLook(r.Slot, r.Item.RowId, name, PlateSource.PrismBox, (uint)best, mirage->PrismBoxItemIds[best], false,
                mirage->PrismBoxStain0Ids[best], mirage->PrismBoxStain1Ids[best], r.Want0, r.Want1);
        }
        if (CabinetRow(r.Item.RowId) is { } row && UIState.Instance()->Cabinet.IsCabinetLoaded() && UIState.Instance()->Cabinet.IsItemInCabinet(row))
            return new PlateLook(r.Slot, r.Item.RowId, name, PlateSource.Cabinet, row, r.Item.RowId, false, 0, 0, r.Want0, r.Want1);
        throw new ToolException($"{name} is not in your glamour dresser or armoire.");
    }

    /// <summary>A look the plate holds already keeps its place there, and its dyes are the plate's: a dye it has already is not used again.</summary>
    private static PlateLook OnPlate(PlateLook look, PlateEntry entry) =>
        entry.Plain.ItemId == look.ItemId ? look with { OnPlate = true, Have0 = entry.Stain0, Have1 = entry.Stain1 } : look;

    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    /// <summary>The stack each changed channel takes its dye from (see <see cref="GlamourPlates.AllocateDyes"/>); throws naming what is missing. Framework thread.</summary>
    private static unsafe Dictionary<(int Slot, int Channel), DyeFrom> AllocateDyes(List<PlateLook> looks)
    {
        var im = InventoryManager.Instance();
        var places = new List<DyeFrom>();
        var stacks = new List<DyeStack>();
        foreach (var type in Bags)
        {
            var c = im->GetInventoryContainer(type);
            for (var i = 0; c != null && i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s == null || s->ItemId == 0) continue;
                places.Add(new DyeFrom(type, i, s->ItemId));
                stacks.Add(new DyeStack(s->ItemId, s->Quantity));
            }
        }
        var (taken, missing) = GlamourPlates.AllocateDyes(looks.Select(l => (l.Have0, l.Have1, l.Want0, l.Want1)).ToList(), DyeItemsFor, stacks);
        if (missing.Count > 0)
            throw new ToolException("The bags are missing dyes: " + string.Join("; ", missing.Select(m =>
                $"{StainName(m.Color)} for {looks[m.Look].Name} ({(DyeItemsFor(m.Color) is { Count: > 0 } items ? Items.Name(items[0]) : "a dye")})")) + ". Nothing was changed.");
        return taken.ToDictionary(t => (looks[t.Key.Look].Slot, t.Key.Channel), t => places[t.Value]);
    }

    /// <summary>The plate to write, whether to ask first, what it holds now (for the question) and its slots before anything changes. Framework thread.</summary>
    private static unsafe (int Plate, PlateAsk Ask, Permissions.PromptTable Holds, PlateEntry[] Before) ChoosePlate(int? plateArg, int setting, GlamourTracker glamour)
    {
        var plates = Enumerable.Range(1, GlamourPlates.Count).Select(p => (IReadOnlyList<PlateEntry>)PlateEntries(p)).ToList();
        var snapshot = glamour.Get(Svc.PlayerState.ContentId);
        var ownLooks = snapshot?.OwnPlateLooks?.Select(i => new PlateEntry(i.ItemId, i.Stain0, i.Stain1)).ToList();
        var (plate, ask) = GlamourPlates.Choose(plates, plateArg, setting, snapshot?.OwnPlate, ownLooks);
        var before = PlateEntries(plate);
        // Slot | Piece | Dye, and Dye 2 only when a piece there has a second dye.
        var held = before.Select((e, i) => (e, i)).Where(x => x.e.ItemId != 0).ToList();
        var second = held.Any(x => x.e.Stain1 != 0);
        Permissions.PromptCell Dye(byte stain) => stain == 0 ? "" : DyeCell(stain);
        var holds = new Permissions.PromptTable(
            second ? [new("Slot"), new("Piece"), new("Dye"), new("Dye 2")] : [new("Slot"), new("Piece"), new("Dye")],
            held.Select(x => (IReadOnlyList<Permissions.PromptCell>)
                [GearSlots.Name(GlamourPlates.Slots[x.i]), new(Items.Name(x.e.Plain.ItemId), x.e.Plain.ItemId), Dye(x.e.Stain0), .. second ? [Dye(x.e.Stain1)] : Array.Empty<Permissions.PromptCell>()]).ToList(),
            $"Plate {plate} holds now");
        return (plate, ask, holds, before);
    }

    /// <summary>A saved plate's 12 slots. Framework thread.</summary>
    private static unsafe PlateEntry[] PlateEntries(int plate)
    {
        ref var saved = ref MirageManager.Instance()->GlamourPlates[plate - 1];
        var entries = new PlateEntry[12];
        for (var i = 0; i < 12; i++) entries[i] = new PlateEntry(saved.ItemIds[i], saved.Stain0Ids[i], saved.Stain1Ids[i]);
        return entries;
    }

    private static async Task ApproveOverwrite(int plate, PlateAsk ask, Permissions.PromptTable holds, Permissions.Caller? caller, CancellationToken ct)
    {
        await AskOrStop(new Permissions.ApprovalPrompt
        {
            Title = $"Overwrite glamour plate {plate}?",
            Context = ask == PlateAsk.AllInUse
                ? "Every glamour plate is in use. Choose a plate XIV MCP may use in /xivmcp (Items & retainers) to stop this question."
                : null,
            Sections = holds.Rows.Count > 0 ? [holds] : [],
        }, "no glamour plate was changed", caller, ct).ConfigureAwait(false);
    }

    /// <summary>Asks before applying onto worn pieces that show another look: the plate's look replaces it, and the old look is gone from them.</summary>
    private static async Task ApproveLostLooks(int plate, List<PlateLook> looks, Permissions.Caller? caller, CancellationToken ct)
    {
        var lost = await Game.Run(() => LostLooks(looks)).ConfigureAwait(false);
        if (lost.Count == 0) return;
        await AskOrStop(new Permissions.ApprovalPrompt
        {
            Title = $"Apply glamour plate {plate} to your worn gear?",
            Context = "Each of these pieces takes the plate's look, and the look it shows now is lost.",
            Sections = [new Permissions.PromptTable([new("Piece"), new("Now"), new("New")], lost)],
            IfDeclined = $"Plate {plate} is saved, not applied.",
        }, $"glamour plate {plate} was saved, not applied", caller, ct).ConfigureAwait(false);
    }

    /// <summary>The worn pieces in the plate's slots that show a look other than the plate's, as rows: the piece, its look now, the plate's. Framework thread.</summary>
    private static unsafe List<IReadOnlyList<Permissions.PromptCell>> LostLooks(List<PlateLook> looks)
    {
        var equipped = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        var lines = new List<IReadOnlyList<Permissions.PromptCell>>();
        foreach (var look in looks)
        {
            var worn = equipped->GetInventorySlot(GlamourPlates.Slots[look.Slot]);
            if (worn == null || worn->ItemId == 0 || worn->GlamourId == 0 || worn->GlamourId % 1_000_000 % 500_000 == look.ItemId) continue;
            var now = worn->GlamourId % 1_000_000 % 500_000;
            lines.Add([new(Items.Name(worn->ItemId), worn->ItemId), new(Items.Name(now), now), new(look.Name, look.ItemId)]);
        }
        return lines;
    }

    private static async Task AskOrStop(Permissions.ApprovalPrompt prompt, string otherwise, Permissions.Caller? caller, CancellationToken ct) =>
        (await Consent.Ask(prompt with { Source = caller?.Name, Timeout = PlateConsentTimeout }, ct).ConfigureAwait(false)).OrThrow(otherwise);

    /// <summary>
    /// Puts the looks in the editor's open plate and clears its other slots, through the editor's functions for picking an item and
    /// dyeing it. True once every slot holds what it should, its dyes included. Framework thread.
    /// </summary>
    private static unsafe bool SetPlateLooks(List<PlateLook> looks, Dictionary<(int Slot, int Channel), DyeFrom> dyes)
    {
        var agent = AgentMiragePrismMiragePlate.Instance();
        var data = agent->Data;
        if (data == null) throw new ToolException("The glamour plate editor closed.");
        var (selected, context) = (data->SelectedItemIndex, data->ContextMenuItemIndex);
        for (var slot = 0; slot < 12; slot++)
        {
            data->SelectedItemIndex = (uint)slot;
            if (looks.FirstOrDefault(l => l.Slot == slot) is not { } look)
            {
                if (data->CurrentItems[slot].ItemId != 0) agent->ClearItemData((uint)slot);
                continue;
            }
            if (!look.OnPlate && (data->CurrentItems[slot].ItemId != look.StoredId || data->CurrentItems[slot].Source != look.Source))
                agent->SetSelectedItemData(look.Source, look.SourceId, look.StoredId, look.Have0, look.Have1);
            if (!GlamourPlates.DyesUsed(look.Have0, look.Have1, look.Want0, look.Want1).Any() || SlotDyes(data, slot) == (look.Final0, look.Final1)) continue;
            data->ContextMenuItemIndex = (uint)slot;
            if (look.Final0 != 0) data->CurrentItems[slot].Flags |= PlateFlag.HasStain0;
            if (look.Final1 != 0) data->CurrentItems[slot].Flags |= PlateFlag.HasStain1;
            // A changed channel takes its dye from a stack in the bags; one that keeps its color passes the color's dye item without a
            // stack, as the editor does for a color the slot has already.
            InventoryItem* Dye(int channel, byte color, out uint itemId)
            {
                itemId = 0;
                if (color == 0) return null;
                if (!dyes.TryGetValue((slot, channel), out var d))
                {
                    itemId = DyeItemsFor(color) is { Count: > 0 } items ? items[0] : 0;
                    return null;
                }
                itemId = d.ItemId;
                return InventoryManager.Instance()->GetInventoryContainer(d.Container)->GetInventorySlot(d.Index);
            }
            var item0 = Dye(0, look.Final0, out var id0);
            var item1 = Dye(1, look.Final1, out var id1);
            agent->SetSelectedItemStains(item0, look.Final0, id0, item1, look.Final1, id1);
        }
        (data->SelectedItemIndex, data->ContextMenuItemIndex) = (selected, context);
        data->HasChanges = true;
        for (var slot = 0; slot < 12; slot++)
        {
            var look = looks.FirstOrDefault(l => l.Slot == slot);
            if (look is null ? data->CurrentItems[slot].ItemId != 0
                : data->CurrentItems[slot].ItemId % 1_000_000 % 500_000 != look.ItemId || SlotDyes(data, slot) != (look.Final0, look.Final1))
                return false;
        }
        return true;
    }

    /// <summary>The dyes an editor slot will have once saved: a pending dye, else the one it has.</summary>
    private static unsafe (byte, byte) SlotDyes(AgentMiragePrismMiragePlateData* data, int slot)
    {
        ref var item = ref data->CurrentItems[slot];
        return (item.PendingStainIds[0] != 0 ? item.PendingStainIds[0] : item.StainIds[0], item.PendingStainIds[1] != 0 ? item.PendingStainIds[1] : item.StainIds[1]);
    }

    /// <summary>Whether the saved plate holds exactly the looks, with their dyes, and nothing else. Framework thread.</summary>
    private static unsafe bool PlateHolds(int plate, List<PlateLook> looks)
    {
        if (!MirageManager.Instance()->GlamourPlatesLoaded) return false;
        var entries = PlateEntries(plate);
        for (var slot = 0; slot < 12; slot++)
        {
            var look = looks.FirstOrDefault(l => l.Slot == slot);
            var entry = entries[slot].Plain;
            if (look is null ? entry.ItemId != 0 : entry != new PlateEntry(look.ItemId, look.Final0, look.Final1)) return false;
        }
        return true;
    }

    private static void RememberPlate(int plate, GlamourTracker glamour) =>
        glamour.RememberOwnPlate(plate, PlateEntries(plate).Select(e => new PlateItem(e.ItemId, e.Stain0, e.Stain1)).ToList());

    /// <summary>For each look, the piece worn in its slot (null when none) and whether it shows the look now. Framework thread.</summary>
    private static unsafe List<(PlateLook Look, string? Worn, bool Shows)> WornLooks(List<PlateLook> looks)
    {
        var equipped = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        return looks.Select(l =>
        {
            var worn = equipped->GetInventorySlot(GlamourPlates.Slots[l.Slot]);
            if (worn == null || worn->ItemId == 0) return (l, (string?)null, false);
            var shows = worn->GlamourId % 1_000_000 % 500_000 == l.ItemId && worn->GetStain(0) == l.Final0 && worn->GetStain(1) == l.Final1;
            return (l, Items.Name(worn->ItemId), shows);
        }).ToList();
    }

    /// <summary>
    /// Closes the confirmation if it is still up, the plate editor (dropping changes not saved) with its close button, then the dresser,
    /// which only shows again a moment after the editor closed; the character stays busy with the dresser until it is closed too.
    /// </summary>
    private static async Task ClosePlateWindows(bool saved, CancellationToken ct)
    {
        try
        {
            if (await Game.Run(() => GameWindows.Ready(PlateConfirm)).ConfigureAwait(false)) await Game.Run(() => Close(PlateConfirm)).ConfigureAwait(false);
            if (await Game.Run(() => GameWindows.Ready(PlateEditor)).ConfigureAwait(false))
            {
                if (!saved) await Game.Run(() => { unsafe { var d = AgentMiragePrismMiragePlate.Instance()->Data; if (d != null) d->HasChanges = false; } return true; }).ConfigureAwait(false);
                await Game.Run(() => { FireIn(PlateEditor, 18, 0u); return true; }).ConfigureAwait(false);
                await GameWindows.WaitFor(() => !GameWindows.Ready(PlateEditor), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            if (await GameWindows.WaitFor(() => GameWindows.Ready(DresserWindow), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
            {
                await Game.Run(() => Close(DresserWindow)).ConfigureAwait(false);
                await GameWindows.WaitFor(() => !GameWindows.Ready(DresserWindow), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            // The game lets go of the character a moment after the dresser closed: return once it has, so the next step finds it free.
            await GameWindows.WaitFor(() => !Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInQuestEvent], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Closing the glamour plate windows: {ex.Message}"); }
    }

    private static unsafe void FireIn(string window, params object?[] values)
    {
        var ptr = GameWindows.Ptr(window);
        if (ptr.IsNull) throw new ToolException($"The {window} window closed unexpectedly.");
        GameWindows.Fire((AtkUnitBase*)ptr.Address, true, values);
    }
}

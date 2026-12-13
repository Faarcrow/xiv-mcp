using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using XivMcp.Fashion;
using XivMcp.Gear;
using XivMcp.Mcp;
using XivMcp.Util;
using Piece = XivMcp.Gear.OutfitRestore.Piece;

namespace XivMcp.Tools;

/// <summary>
/// Putting back the outfit worn when a job began, as its finally step (see XivMcp.Jobs.FinallySteps): complete_fashion_report takes a
/// snapshot when it starts its job, and restore_outfit puts that outfit back and the pieces worn for the report into the bags.
/// </summary>
internal static partial class FashionTools
{
    /// <summary>The armoury chest, where gear goes when it comes off.</summary>
    private static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];

    /// <summary>The armoury chest's section for each gear slot (rings share one).</summary>
    private static InventoryType ArmouryFor(int slot) => slot switch
    {
        GearSlots.MainHand => InventoryType.ArmoryMainHand,
        GearSlots.OffHand => InventoryType.ArmoryOffHand,
        GearSlots.Head => InventoryType.ArmoryHead,
        GearSlots.Body => InventoryType.ArmoryBody,
        GearSlots.Hands => InventoryType.ArmoryHands,
        GearSlots.Legs => InventoryType.ArmoryLegs,
        GearSlots.Feet => InventoryType.ArmoryFeets,
        GearSlots.Ears => InventoryType.ArmoryEar,
        GearSlots.Neck => InventoryType.ArmoryNeck,
        GearSlots.Wrists => InventoryType.ArmoryWrist,
        GearSlots.RingRight or GearSlots.RingLeft => InventoryType.ArmoryRings,
        GearSlots.SoulCrystal => InventoryType.ArmorySoulCrystal,
        _ => InventoryType.ArmoryWaist,
    };

    private static McpTool RestoreOutfitTool() => new()
    {
        Name = "restore_outfit",
        Description = "Puts back the outfit worn when a job began, as that job's finally step; direct calls are refused.\n" +
                      "Only with the job's snapshot (complete_fashion_report adds the step): the weapon, and every worn item counted in " +
                      "'held_before'. Each piece of 'outfit' goes into its slot, the very copy (quality, glamour, dyes) where the player " +
                      "still has it, else another copy, the weapon first so the class comes back too; a slot that was empty is emptied. A " +
                      "piece in its slot that only lost its dye or glamour stays. With 'held_before' (how many of each item the armoury " +
                      "chest and the worn gear held), the armoury chest's copies beyond that go to the bags: pieces worn in between from the " +
                      "bags, a retainer, the glamour dresser, the armoire or a purchase. Fails, after doing what it can, when a piece is " +
                      "nowhere to be found; pieces kept in the armoury chest for full bags make the outcome partial. Not in combat. " +
                      "Requires 'Items & retainers' in /xivmcp.",
        InputSchema = """
            {
              "type": "object",
              "properties": {
                "outfit": {
                  "type": "array",
                  "description": "The pieces to wear; slots left out end up empty.",
                  "items": {
                    "type": "object",
                    "properties": {
                      "slot": { "type": ["string", "integer"], "description": "MainHand, OffHand, Head, Body, Hands, Legs, Feet, Ears, Neck, Wrists, RightRing, LeftRing or SoulCrystal." },
                      "item": { "type": "integer", "description": "Item id." },
                      "hq": { "type": "boolean" },
                      "glamour": { "type": "integer", "description": "The glamour on that copy, as the game stores it (0: none)." },
                      "dyes": { "type": "array", "items": { "type": "integer" }, "description": "Its two dye channels (stain ids)." }
                    },
                    "required": ["slot", "item"]
                  }
                },
                "held_before": { "type": "object", "description": "Item id to count: what the armoury chest and the worn gear held. Optional; without it nothing goes to the bags.", "additionalProperties": { "type": "integer" } }
              },
              "required": ["outfit"]
            }
            """,
        ReadOnly = false,
        Handler = async (args, ct) => await RestoreOutfit(args, ct).ConfigureAwait(false),
    };

    /// <summary>
    /// The outfit worn now as restore_outfit's arguments: each piece, and how many of each item the armoury chest and the worn gear
    /// hold. Framework thread.
    /// </summary>
    private static unsafe JsonObject OutfitSnapshot()
    {
        var im = InventoryManager.Instance();
        if (Armoury.Append(InventoryType.EquippedItems).Any(t => im->GetInventoryContainer(t) is var c && (c == null || !c->IsLoaded)))
            throw new ToolException("The armoury chest is not loaded yet; try again in a moment.");
        var outfit = new JsonArray();
        foreach (var piece in Worn().Values)
        {
            var node = new JsonObject { ["slot"] = GearSlots.Name(piece.Slot), ["item"] = piece.ItemId };
            if (piece.Hq) node["hq"] = true;
            if (piece.Glamour != 0) node["glamour"] = piece.Glamour;
            if (piece.Stain != 0 || piece.Stain2 != 0) node["dyes"] = new JsonArray(piece.Stain, piece.Stain2);
            outfit.Add(node);
        }
        var held = new JsonObject();
        foreach (var (item, count) in Count([.. Armoury, InventoryType.EquippedItems])) held[item.ToString()] = count;
        return new JsonObject { ["outfit"] = outfit, ["held_before"] = held };
    }

    private static async Task<object> RestoreOutfit(ToolArgs args, CancellationToken ct)
    {
        var outfit = new Dictionary<int, Piece>();
        Dictionary<uint, int>? before;
        try
        {
            foreach (var node in args.Array("outfit") ?? throw new ToolException("Give 'outfit'."))
            {
                if (node is not JsonObject o || o["slot"] is null || o["item"] is null) throw new ToolException("Each piece of 'outfit' needs 'slot' and 'item'.");
                var slot = OutfitRestore.SlotOf(o["slot"]!.ToString());
                var dyes = o["dyes"] as JsonArray;
                outfit[slot] = new Piece(slot, o["item"]!.GetValue<uint>(), o["hq"]?.GetValue<bool>() ?? false, o["glamour"]?.GetValue<uint>() ?? 0,
                                         dyes is { Count: > 0 } ? dyes[0]!.GetValue<byte>() : (byte)0, dyes is { Count: > 1 } ? dyes[1]!.GetValue<byte>() : (byte)0);
            }
            before = (args.Node("held_before") as JsonObject)?.ToDictionary(kv => uint.Parse(kv.Key), kv => kv.Value!.GetValue<int>());
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or OverflowException or NullReferenceException)
        {
            throw new ToolException($"'outfit' or 'held_before' is not as described: {ex.Message}");
        }
        // Only the snapshot a job took: a made-up outfit would strip the slots it leaves out, and a made-up 'held_before' would send the
        // player's own armoury pieces to the bags.
        if (!args.InJob)
            throw new ToolException("restore_outfit only runs as a job's step, with the outfit the job noted when it began (complete_fashion_report adds it).");
        if (OutfitRestore.SnapshotProblem(outfit.Values, before) is { } problem) throw new ToolException(problem);

        var putBack = new List<string>();
        var notFound = new List<string>();
        var toBags = new List<string>();
        var keptInArmoury = new List<string>();
        await InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
            await Game.RunLoggedIn(() => { Gearsets.EnsureCanChangeGear(); return true; }).ConfigureAwait(false);
            var slots = Enumerable.Range(0, GearSlots.SoulCrystal + 1).Where(s => s != GearSlots.Waist);
            foreach (var slot in OutfitRestore.Order(slots, s => s))
                if (await PutBack(slot, outfit, ct).ConfigureAwait(false) is { } done) (done.Found ? putBack : notFound).Add(done.Text);
            if (before is not null)
            {
                var plan = await Game.RunLoggedIn(() => OutfitRestore.ToBags(before, Count(Armoury), Count([InventoryType.EquippedItems]))).ConfigureAwait(false);
                foreach (var (item, count) in plan)
                    for (var i = 0; i < count; i++)
                        (await ToBag(item, ct).ConfigureAwait(false) ? toBags : keptInArmoury).Add(Items.Name(item));
            }
        }
        finally { InventoryActionTools.Gate.Release(); }

        if (notFound.Count > 0)
            throw new ToolException($"Could not put back: {string.Join("; ", notFound)}." +
                                    (putBack.Count > 0 ? $" Put back: {string.Join("; ", putBack)}." : "") +
                                    (toBags.Count > 0 ? $" Moved to the bags: {string.Join(", ", toBags)}." : ""));
        // Pieces meant for the bags that stayed in the armoury chest: the bags are full.
        return ToolOutcome.Of(new
        {
            putBack = putBack.Count > 0 ? putBack : null,
            movedToBags = toBags.Count > 0 ? toBags : null,
            keptInArmoury = keptInArmoury.Count > 0 ? new { items = keptInArmoury, reason = "the bags are full" } : null,
            unchanged = putBack.Count == 0 && toBags.Count == 0 ? true : (bool?)null,
        }, keptInArmoury.Select(i => new LeftOut(i, "kept in the armoury chest: the bags are full", LeftOutCodes.NoRoom)).ToList(),
        () => $"Put the outfit back; not moved to the bags: {string.Join(", ", keptInArmoury)} (the bags are full).");
    }

    /// <summary>What putting back one slot did: put a piece back or emptied the slot, or found no copy of the piece.</summary>
    private sealed record PutBackDone(bool Found, string Text);

    /// <summary>A copy of a piece the player holds, and where.</summary>
    private sealed record HeldCopy(InventoryType Container, int Index, Piece Piece);

    /// <summary>A move of one piece: from where (null when no copy is held) to where.</summary>
    private sealed record PieceMove((InventoryType Container, int Index)? From, (InventoryType Container, int Index) To);

    /// <summary>
    /// Puts the outfit's piece back into <paramref name="slot"/>, or empties the slot when nothing was worn there. Null when the slot is
    /// as it was.
    /// </summary>
    private static async Task<PutBackDone?> PutBack(int slot, IReadOnlyDictionary<int, Piece> outfit, CancellationToken ct)
    {
        var want = outfit.GetValueOrDefault(slot);
        var what = want is null ? $"took off the {GearSlots.Name(slot)} piece" : $"{Items.Name(want.ItemId)} ({GearSlots.Name(slot)})";
        for (var attempt = 1; ; attempt++)
        {
            if (!await InventoryActionTools.WaitForNoPendingOperation(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                throw new ToolException("The game is still busy with an earlier inventory change.");
            var move = await Game.RunLoggedIn(() => PutBackMove(slot, outfit)).ConfigureAwait(false);
            if (move is null) return attempt == 1 ? null : new PutBackDone(true, what);
            if (move.From is not { } from) return new PutBackDone(false, $"{what}: not in the bags or armoury chest");
            await Game.Run(() =>
            {
                unsafe { InventoryManager.Instance()->MoveItemSlot(from.Container, (ushort)from.Index, move.To.Container, (ushort)move.To.Index, true); }
                return true;
            }).ConfigureAwait(false);
            if (await GameWindows.WaitFor(() => PutBackMove(slot, outfit) is null, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            {
                // The weapon changes the class: the game moves gear for a moment.
                if (slot == GearSlots.MainHand) await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
                return new PutBackDone(true, what);
            }
            if (EquipRetry.Next(attempt, false) == EquipStep.GiveUp) throw new ToolException(EquipRetry.Refused(what, attempt));
            await Task.Delay(EquipRetry.Delay, ct).ConfigureAwait(false);
            await Gearsets.WaitUntilSettled(null, GearSettle.SettleTimeout, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The move that puts the outfit's piece back into <paramref name="slot"/>. Null when nothing needs to move: the very piece is worn,
    /// or a copy of it whose dye or glamour the job changed, and the very copy is nowhere else. A slot that was empty is emptied into
    /// the armoury chest, or the bags when it is full. Framework thread.
    /// </summary>
    private static unsafe PieceMove? PutBackMove(int slot, IReadOnlyDictionary<int, Piece> outfit)
    {
        var worn = Worn();
        var have = worn.GetValueOrDefault(slot);
        if (outfit.GetValueOrDefault(slot) is not { } want)
        {
            if (have is null) return null;
            var free = FreeSlot(ArmouryFor(slot)) ?? Bags.Select(FreeSlot).FirstOrDefault(f => f is not null)
                ?? throw new ToolException($"The armoury chest and the bags are full: the {GearSlots.Name(slot)} piece cannot come off.");
            return new PieceMove((InventoryType.EquippedItems, slot), free);
        }
        if (OutfitRestore.Same(want, have)) return null;
        var held = new List<HeldCopy>();
        var im = InventoryManager.Instance();
        foreach (var type in Armoury.Concat(Bags))
        {
            var c = im->GetInventoryContainer(type);
            for (var i = 0; c != null && i < c->Size; i++)
                if (c->GetInventorySlot(i) is var item && item != null && item->ItemId == want.ItemId) held.Add(new HeldCopy(type, i, PieceOf(i, item)));
        }
        // A ring may be worn on the other hand, where something else goes back.
        foreach (var (other, piece) in worn)
            if (other != slot && piece.ItemId == want.ItemId && (outfit.GetValueOrDefault(other) is not { } otherWant || !OutfitRestore.Same(otherWant, piece)))
                held.Add(new HeldCopy(InventoryType.EquippedItems, other, piece));
        var best = OutfitRestore.Best(want, held, h => h.Piece);
        if (have is not null && have.ItemId == want.ItemId && have.Hq == want.Hq && (best is null || !OutfitRestore.Same(want, best.Piece)))
            return null;
        return new PieceMove(best is null ? null : (best.Container, best.Index), (InventoryType.EquippedItems, slot));
    }

    /// <summary>The pieces worn now, by slot. Framework thread.</summary>
    private static unsafe Dictionary<int, Piece> Worn()
    {
        var worn = new Dictionary<int, Piece>();
        var equipped = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        for (var i = 0; equipped != null && i < equipped->Size; i++)
            if (equipped->GetInventorySlot(i) is var item && item != null && item->ItemId != 0) worn[i] = PieceOf(i, item);
        return worn;
    }

    private static unsafe Piece PieceOf(int slot, InventoryItem* item) =>
        new(slot, item->ItemId, item->IsHighQuality(), item->GlamourId, item->GetStain(0), item->GetStain(1));

    /// <summary>How many of each item the containers hold. Framework thread.</summary>
    private static unsafe Dictionary<uint, int> Count(IEnumerable<InventoryType> containers)
    {
        var im = InventoryManager.Instance();
        var counts = new Dictionary<uint, int>();
        foreach (var type in containers)
        {
            var c = im->GetInventoryContainer(type);
            for (var i = 0; c != null && i < c->Size; i++)
                if (c->GetInventorySlot(i) is var item && item != null && item->ItemId != 0) counts[item->ItemId] = counts.GetValueOrDefault(item->ItemId) + 1;
        }
        return counts;
    }

    private static unsafe (InventoryType, int)? FreeSlot(InventoryType type)
    {
        var c = InventoryManager.Instance()->GetInventoryContainer(type);
        for (var i = 0; c != null && i < c->Size; i++)
            if (c->GetInventorySlot(i) is var item && item != null && item->ItemId == 0) return (type, i);
        return null;
    }

    /// <summary>Moves one copy of the item from the armoury chest into a free bag slot; false when the bags are full.</summary>
    private static async Task<bool> ToBag(uint itemId, CancellationToken ct)
    {
        if (!await InventoryActionTools.WaitForNoPendingOperation(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw new ToolException("The game is still busy with an earlier inventory change.");
        var before = await Game.Run(() => Count(Bags).GetValueOrDefault(itemId)).ConfigureAwait(false);
        var moved = await Game.RunLoggedIn(() =>
        {
            unsafe
            {
                if (Bags.Select(FreeSlot).FirstOrDefault(f => f is not null) is not { } free) return false;
                var im = InventoryManager.Instance();
                foreach (var type in Armoury)
                {
                    var c = im->GetInventoryContainer(type);
                    for (var i = 0; c != null && i < c->Size; i++)
                        if (c->GetInventorySlot(i)->ItemId == itemId)
                        {
                            im->MoveItemSlot(type, (ushort)i, free.Item1, (ushort)free.Item2, true);
                            return true;
                        }
                }
                return false;
            }
        }).ConfigureAwait(false);
        return moved && await GameWindows.WaitFor(() => Count(Bags).GetValueOrDefault(itemId) > before, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
    }
}

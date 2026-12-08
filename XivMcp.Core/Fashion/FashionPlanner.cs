using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Permissions;

namespace XivMcp.Fashion;

/// <summary>
/// How the Masked Rose scores an outfit, as players have worked it out (it is not in the game data): each of the 11 judged slots is
/// worth 10 points (weapon, head, body, hands, legs, feet) or 8 (earrings, necklace, bracelets, each ring). A slot with nothing in it
/// scores 0. A slot the week gives a hint for scores in full only for a piece that matches it, and 2 for any other piece. Each of the
/// six left-side slots also gets 2 points for the week's exact dye color. The score is capped at 100.
/// </summary>
public static class FashionScore
{
    public const int Cap = 100, Participation = 2, ExactDye = 2;

    public static readonly int[] Judged =
    [
        GearSlots.MainHand, GearSlots.Head, GearSlots.Body, GearSlots.Hands, GearSlots.Legs, GearSlots.Feet,
        GearSlots.Ears, GearSlots.Neck, GearSlots.Wrists, GearSlots.RingRight, GearSlots.RingLeft,
    ];

    /// <summary>Slots whose dye counts: the weapon and the five armour slots.</summary>
    public static bool DyeCounts(int slot) => slot is GearSlots.MainHand or GearSlots.Head or GearSlots.Body or GearSlots.Hands or GearSlots.Legs or GearSlots.Feet;

    public static int Max(int slot) => DyeCounts(slot) ? 10 : 8;

    /// <summary>The points of a piece (or of nothing) in a slot, its dye left out.</summary>
    public static int Piece(int slot, bool hinted, bool filled, bool matches) => !filled ? 0 : hinted && !matches ? Participation : Max(slot);
}

/// <summary>
/// Where a candidate piece is, in the order the planner prefers when two score the same (a dungeon that drops it last). Plate: the look
/// of an item in the glamour dresser or armoire, put on another piece (its <see cref="FashionCandidate.Base"/>) with a glamour plate.
/// </summary>
public enum PieceSource { Empty, Worn, Carried, Retainer, Armoire, Dresser, Plate, Vendor, Market, Duty }

/// <summary>
/// The piece a glamour plate's look goes on: a spare one the player carries (no glamour, no dye, in no gear set), one bought from a
/// vendor for it, or the gear set's own piece worn there (<see cref="PieceSource.Worn"/>), whose look the player chose, so it is only
/// used once they approve.
/// </summary>
public sealed record PlateBase(uint ItemId, string Name, PieceSource Source, long? Price = null);

/// <summary>What happens to a piece's dye: nothing, it already has the week's color, it gets dyed (it has no dye yet or was bought
/// for the report), or an existing dye of another color is replaced (only once the player approves).</summary>
public enum DyeChange { None, AlreadyRight, Dye, Replace }

/// <summary>
/// A piece the planner may put in a slot. <see cref="Stain"/> and <see cref="Stain2"/> are its dyes in the two channels (0 = none,
/// null = not known, e.g. an older retainer snapshot); <see cref="Channels"/> how many it has (0 = takes no dye); <see cref="Price"/>
/// what buying it costs (vendor price, or the lowest market listing when known); <see cref="Copies"/> how many the player has
/// (rings can be worn twice); <see cref="Base"/> the piece a glamour plate's look goes on; <see cref="Look"/> the look (glamour) the
/// carried copy to put on shows, when it is not the item's own. The judging counts the better of the two channels.
/// </summary>
public sealed record FashionCandidate(uint ItemId, string Name, PieceSource Source, bool Matches, byte? Stain, int Channels,
                                      long? Price = null, string? Retainer = null, int Copies = 1, byte? Stain2 = 0, PlateBase? Base = null,
                                      uint? Look = null)
{
    /// <summary>A plate's look on the gear set's own piece: it replaces a look the player chose.</summary>
    public bool ReplacesLook => Source == PieceSource.Plate && Base?.Source == PieceSource.Worn;
}

/// <summary>One slot to plan: whether it has a hint, the week's exact dye for it (null when it has none or it doesn't count), and the
/// pieces it may take (the worn one included, when it can stay).</summary>
public sealed record FashionSlot(int Slot, bool Hinted, uint? WantedStain, IReadOnlyList<FashionCandidate> Candidates);

/// <summary>
/// What the planner chose for a slot: the piece (null = left empty), what happens to its dye and in which channel, and the points it
/// brings.
/// </summary>
public sealed record FashionChoice(int Slot, FashionCandidate? Piece, DyeChange Dye, int Points, long Cost, int Channel = 1);

/// <summary>The chosen outfit: one choice per judged slot, the expected score (capped), and whether it reaches the target.</summary>
public sealed record FashionOutfit(IReadOnlyList<FashionChoice> Choices, int Score, bool ReachesTarget)
{
    /// <summary>What the planner counts the outfit to cost, in its own units (see <see cref="FashionPlanner"/>).</summary>
    public long Cost => Choices.Sum(c => c.Cost);
}

/// <summary>
/// Picks the cheapest outfit that reaches a score: pieces already worn cost nothing, then pieces carried, then a trip to a retainer,
/// the armoire or the dresser, then buying (vendor or market board, by price). Dyeing costs a dye, and buying one if the bags have
/// none; replacing an existing dye of another color costs far more than anything else, so it is only chosen when nothing else reaches
/// the target. Slots are independent apart from the target, so one pass over the slots with the score so far finds the cheapest mix.
/// </summary>
public static class FashionPlanner
{
    public const long Carry = 1, Switch = 10, Trip = 20, Buy = 1_000, DyeOwned = 2, ReplaceDye = 1_000_000;

    /// <summary>
    /// The outfit for <paramref name="target"/> points. <paramref name="dyeCost"/> is what a dye of a color costs (one in the bags, or
    /// one to buy). Without <paramref name="allowReplace"/>, existing dyes of another color are never replaced. When no outfit reaches
    /// the target, the best-scoring one is returned with <see cref="FashionOutfit.ReachesTarget"/> false.
    /// </summary>
    public static FashionOutfit Plan(IReadOnlyList<FashionSlot> slots, int target, Func<uint, long> dyeCost, bool allowReplace = true)
    {
        target = Math.Clamp(target, 0, FashionScore.Cap);
        var banned = new HashSet<(int Slot, uint Item)>();
        for (var round = 0; ; round++)
        {
            var options = slots.Select(s => Options(s, dyeCost, allowReplace).Where(o => o.Piece is null || !banned.Contains((s.Slot, o.Piece.ItemId))).ToList()).ToList();
            var outfit = Solve(options, target);
            // A ring the player has once can't be worn on both hands, also when it is one hand's base for a glamour plate's look and the
            // other hand's ring: keep it on one and plan the other again.
            var clash = outfit.Choices.Select(c => (Choice: c, Piece: OwnPiece(c.Piece))).Where(x => x.Piece is not null)
                .GroupBy(x => x.Piece!.Value).FirstOrDefault(g => g.Count() > 1);
            if (clash is null || round >= 5) return outfit;
            var last = clash.Last().Choice;
            banned.Add((last.Slot, last.Piece!.ItemId));
        }
    }

    /// <summary>The player's own piece a choice puts on, when they have only one of it: the piece itself, or the spare a plate's look goes on.</summary>
    private static uint? OwnPiece(FashionCandidate? piece) => piece switch
    {
        { Source: PieceSource.Plate, Base: { Source: PieceSource.Carried } b } => b.ItemId,
        { Source: PieceSource.Carried or PieceSource.Retainer or PieceSource.Armoire or PieceSource.Dresser, Copies: < 2 } p => p.ItemId,
        _ => null,
    };

    /// <summary>The ways to fill a slot: each candidate with and without dyeing, and leaving it empty.</summary>
    public static IEnumerable<FashionChoice> Options(FashionSlot slot, Func<uint, long> dyeCost, bool allowReplace)
    {
        var worn = slot.Candidates.Any(c => c.Source == PieceSource.Worn);
        if (!worn) yield return new FashionChoice(slot.Slot, null, DyeChange.None, 0, 0);
        foreach (var piece in slot.Candidates)
        {
            if (piece.ReplacesLook && !allowReplace) continue;
            var points = FashionScore.Piece(slot.Slot, slot.Hinted, true, piece.Matches);
            var cost = SourceCost(piece);
            var dyeCounts = FashionScore.DyeCounts(slot.Slot) && slot.WantedStain is not null;
            if (dyeCounts && piece.Channels > 0 && (piece.Stain == slot.WantedStain || piece.Channels > 1 && piece.Stain2 == slot.WantedStain))
            {
                yield return new FashionChoice(slot.Slot, piece, DyeChange.AlreadyRight, points + FashionScore.ExactDye, cost);
                continue;
            }
            yield return new FashionChoice(slot.Slot, piece, DyeChange.None, points, cost);
            if (!dyeCounts || piece.Channels == 0 || piece.Stain is not { } stain) continue;
            // An empty channel takes the color without touching a dye the player put on; a bought piece has none, and a plate's
            // look gets the plate's own dye.
            var (change, channel) =
                stain == 0 || piece.Source is PieceSource.Vendor or PieceSource.Market or PieceSource.Duty or PieceSource.Plate ? (DyeChange.Dye, 1)
                : piece.Channels > 1 && piece.Stain2 == 0 ? (DyeChange.Dye, 2)
                : (DyeChange.Replace, 1);
            if (change == DyeChange.Replace && !allowReplace) continue;
            yield return new FashionChoice(slot.Slot, piece, change, points + FashionScore.ExactDye,
                cost + dyeCost(slot.WantedStain!.Value) + (change == DyeChange.Replace ? ReplaceDye : 0), channel);
        }
    }

    /// <summary>
    /// Outfits planned for several gear sets, best first: those that reach the target before those that do not, then the cheapest
    /// (presenting as another gear set than the current one costs <see cref="Switch"/> more, so a tie stays on the current one),
    /// then the higher score.
    /// </summary>
    public static List<T> Order<T>(IEnumerable<T> options, Func<T, FashionOutfit> outfit, Func<T, bool> current) =>
        options.OrderByDescending(o => outfit(o).ReachesTarget)
            .ThenBy(o => outfit(o).ReachesTarget ? outfit(o).Cost + (current(o) ? 0 : Switch) : 0)
            .ThenByDescending(o => outfit(o).Score)
            .ThenByDescending(current)
            .ToList();

    /// <summary>
    /// The gear sets the step that plans again after a gear set change may still choose from: every gear set planned for, except, when
    /// that step itself plans again, the one worn now, which it has just tried. Each change leaves one more out, so the changes end.
    /// </summary>
    public static int[] NextGearsets(IEnumerable<(int? Gearset, bool Current)> planned, bool replanning) =>
        planned.Where(p => p.Gearset is not null && !(replanning && p.Current)).Select(p => p.Gearset!.Value).Distinct().ToArray();

    public static long SourceCost(FashionCandidate piece) => piece.Source switch
    {
        PieceSource.Worn or PieceSource.Empty => 0,
        PieceSource.Carried => Carry,
        PieceSource.Retainer or PieceSource.Armoire or PieceSource.Dresser => Trip,
        PieceSource.Duty => Buy * 1_000,
        PieceSource.Plate => Trip + piece.Base?.Source switch
        {
            PieceSource.Vendor => Buy + (piece.Base.Price ?? 0),
            PieceSource.Worn => ReplaceDye,
            _ => Carry,
        },
        _ => Buy + (piece.Price ?? 0),
    };

    /// <summary>Cheapest mix reaching the target: cost by score so far (capped at the target), slot after slot.</summary>
    private static FashionOutfit Solve(List<List<FashionChoice>> options, int target)
    {
        const long none = long.MaxValue;
        var cost = Enumerable.Repeat(none, target + 1).ToArray();
        cost[0] = 0;
        var from = new List<(int Prev, int Option)[]>();
        foreach (var slot in options)
        {
            var next = Enumerable.Repeat(none, target + 1).ToArray();
            var back = new (int, int)[target + 1];
            for (var score = 0; score <= target; score++)
            {
                if (cost[score] == none) continue;
                for (var o = 0; o < slot.Count; o++)
                {
                    var to = Math.Min(target, score + slot[o].Points);
                    var c = cost[score] + slot[o].Cost;
                    if (c < next[to]) { next[to] = c; back[to] = (score, o); }
                }
            }
            cost = next;
            from.Add(back);
        }
        var end = Enumerable.Range(0, target + 1).Last(s => cost[s] != none);
        var chosen = new FashionChoice[options.Count];
        for (int i = options.Count - 1, at = end; i >= 0; i--)
        {
            var (prev, o) = from[i][at];
            chosen[i] = options[i][o];
            at = prev;
        }
        var total = Math.Min(FashionScore.Cap, chosen.Sum(c => c.Points));
        return new FashionOutfit(chosen, total, total >= target);
    }
}

/// <summary>The score the Fashion Report is done for: 80 points (the full MGP) or 100 (also the "Fashion Leader" title, once).</summary>
public static class FashionTarget
{
    /// <summary>The Title row of "Fashion Leader", given once for 100 points.</summary>
    public const uint LeaderTitle = 141;

    /// <summary>
    /// The score asked for: <paramref name="target"/> (80 or 100), or the older 'set' argument ("easy80", "easy100"), 80 when neither
    /// is given.
    /// </summary>
    public static int Of(int? target, string? set) => target switch
    {
        80 or 100 => target.Value,
        { } other => throw new ArgumentException($"'target' is 80 or 100, not {other}."),
        null => set?.Trim().ToLowerInvariant() switch
        {
            null or "easy80" or "80" => 80,
            "easy100" or "100" => 100,
            _ => throw new ArgumentException($"'set' is easy80 or easy100, not '{set}'; better give 'target' (80 or 100)."),
        },
    };
}

/// <summary>An outfit for the player: what is put on, where it comes from, what it costs and what is dyed.</summary>
public static class FashionOutfitText
{
    /// <summary>The gil buying the outfit's pieces costs: vendor prices, and the market listings the plan was made with.</summary>
    public static long PiecesGil(FashionOutfit outfit) =>
        outfit.Choices.Where(c => c.Piece is { Source: PieceSource.Vendor or PieceSource.Market }).Sum(c => c.Piece!.Price ?? 0)
        + outfit.Choices.Where(c => c.Piece?.Base is { Source: PieceSource.Vendor }).Sum(c => c.Piece!.Base!.Price ?? 0);

    /// <summary>
    /// The outfit as the approval window's table, one row per slot that changes (a piece not worn yet, or a worn piece that gets dyed):
    /// Slot | Piece (with its icon) | From | Cost (when something is bought) | Dye (when something is dyed, with a swatch of the color).
    /// <paramref name="dye"/> gives the week's dye for a slot as a cell; <paramref name="dyesGil"/> what buying the dyes costs, a row of
    /// its own; the total row adds it all up, and a note gives the market board's cap per piece when a piece is bought there.
    /// </summary>
    public static PromptTable Table(FashionOutfit outfit, Func<int, PromptCell?> dye, long marketCap, long dyesGil = 0)
    {
        var rows = new List<(string Slot, PromptCell Piece, string From, long? Cost, PromptCell? Dye)>();
        foreach (var c in outfit.Choices)
        {
            if (c.Piece is not { } p || p.Source == PieceSource.Worn && c.Dye is not (DyeChange.Dye or DyeChange.Replace)) continue;
            var from = p.Source switch
            {
                PieceSource.Worn => "worn",
                PieceSource.Carried => "bags",
                PieceSource.Retainer => p.Retainer ?? "a retainer",
                PieceSource.Armoire => "armoire",
                PieceSource.Dresser => "glamour dresser",
                PieceSource.Vendor => "vendor",
                PieceSource.Market => "market board",
                PieceSource.Duty => "dungeon",
                PieceSource.Plate => p.Base switch
                {
                    { Source: PieceSource.Vendor } b => $"plate, on a {b.Name} bought for it",
                    { Source: PieceSource.Worn } b => $"plate, on your {b.Name}",
                    { } b => $"plate, on your spare {b.Name}",
                    _ => "glamour plate",
                },
                _ => "",
            };
            var cost = p.Source is PieceSource.Vendor or PieceSource.Market ? p.Price : p.Base is { Source: PieceSource.Vendor } bought ? bought.Price : null;
            var color = c.Dye switch
            {
                DyeChange.Dye => dye(c.Slot),
                DyeChange.Replace => dye(c.Slot) is { } r ? r with { Text = $"{r.Text} (replaces yours)" } : null,
                DyeChange.AlreadyRight => dye(c.Slot) is { } a ? a with { Text = $"already {a.Text}" } : null,
                _ => null,
            };
            rows.Add((GearSlots.Name(c.Slot), new PromptCell(p.Name, p.ItemId), from, cost, color));
        }
        if (dyesGil > 0) rows.Add(("", "Dyes", "vendor", dyesGil, null));
        var costs = rows.Any(r => r.Cost is > 0);
        var dyes = rows.Any(r => r.Dye is not null);
        var columns = new List<PromptColumn> { new("Slot"), new("Piece"), new("From") };
        if (costs) columns.Add(new("Cost", PromptAlign.Right));
        if (dyes) columns.Add(new("Dye"));
        IReadOnlyList<PromptCell> Row(string slot, PromptCell piece, string from, PromptCell cost, PromptCell? color)
        {
            var cells = new List<PromptCell> { slot, piece, from };
            if (costs) cells.Add(cost);
            if (dyes) cells.Add(color ?? "");
            return cells;
        }
        return new PromptTable(columns,
            rows.Select(r => Row(r.Slot, r.Piece, r.From, r.Cost is { } v and > 0 ? PromptText.Gil(v) : "", r.Dye)).ToList(),
            "The outfit",
            costs ? Row("Total", "", "", PromptText.Gil(rows.Sum(r => r.Cost ?? 0)), null) : null,
            outfit.Choices.Any(c => c.Piece?.Source == PieceSource.Market) ? $"Market board pieces cost at most {PromptText.Gil(marketCap)} each." : null);
    }
}

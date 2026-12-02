using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using XivMcp.Caching;
using XivMcp.Fashion;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// The Fashion Report planner: from the week's hints, the items fashionreportxiv.com lists for each, the week's dyes and what the
/// player has, the cheapest outfit that reaches the score asked for (<see cref="FashionPlanner"/>), and the job that gets it on.
/// </summary>
internal static partial class FashionTools
{
    private const string HintUrl = "https://fashionreportxiv.com/api/hint";

    /// <summary>The items the site lists per hint, kept like the report.</summary>
    private static readonly TimedCache<string, IReadOnlyList<string>> HintLists = new(TimeSpan.FromMinutes(5));

    /// <summary>
    /// Who the outfit is planned for: the outfit worn now, or a saved gear set as changing to it would put it on. A gear set's pieces
    /// are taken as they are now, with the glamours and dyes on them, as a glamour belongs to the item and not to the gear set. The job
    /// and its level decide what else can be worn. <see cref="Pieces"/> are where the gear set's pieces are kept, so they are not
    /// counted again among the pieces carried.
    /// </summary>
    private sealed record Wearer(int? Gearset, string Name, ClassJob Job, int Level, IReadOnlyDictionary<int, WornPiece> Worn,
                                 IReadOnlySet<(InventoryType Container, int Slot)> Pieces, bool Current)
    {
        public string Label => Gearset is { } n ? $"{Name} (gear set {n})" : Name;

        public object Describe() => new { gearset = Gearset, name = Name, job = Job.Abbreviation.ExtractText(), level = Level, current = Current };
    }

    /// <summary>A piece as worn: the item, what it looks like (its glamour, or the item itself), and its dyes.</summary>
    private readonly record struct WornPiece(uint ItemId, uint Look, byte Stain, byte Stain2);

    /// <summary>A planned outfit, who wears it, and what the steps need to know about it.</summary>
    private sealed record Planned(FashionOutfit Outfit, int Target, IReadOnlyDictionary<int, (uint Stain, string Name, List<uint> DyeItems)> Wanted,
                                  Dictionary<uint, (uint TerritoryType, string Name, string Mode)> Duties, bool DyesKnown, long Gil, Wearer Wearer)
    {
        public IEnumerable<FashionChoice> Changes => Outfit.Choices.Where(c => c.Piece is not null);

        /// <summary>What changes, as lines for the player, and what it costs. <paramref name="back"/> is the outfit the job changes back to.</summary>
        public IReadOnlyList<string> Lines(Wearer? back = null)
        {
            var lines = new List<string>();
            if (!Wearer.Current)
                lines.Add($"As your {Wearer.Label}: the job changes to it first{(back is null ? "" : $", and back to {(back.Gearset is not null ? $"your {back.Label}" : "what you wear now")} at the end")}.");
            lines.AddRange(FashionOutfitText.Lines(Outfit, slot => Wanted.TryGetValue(slot, out var w) ? w.Name : null));
            if (FashionOutfitText.CostLine(Gil) is { } cost) lines.Add(cost);
            return lines;
        }

        public object Describe() => new
        {
            gearset = Wearer.Describe(), target = Target, expectedScore = Outfit.Score, reachesTarget = Outfit.ReachesTarget, dyesKnown = DyesKnown, gil = Gil,
            slots = Outfit.Choices.Select(c => new
            {
                slot = GearSlots.Name(c.Slot), item = c.Piece?.Name, source = c.Piece?.Source.ToString() ?? "Empty", retainer = c.Piece?.Retainer,
                matchesHint = c.Piece?.Matches, dye = c.Dye == DyeChange.None ? null : c.Dye.ToString(),
                color = c.Dye == DyeChange.None ? null : Wanted.GetValueOrDefault(c.Slot).Name,
                channel = c.Dye is DyeChange.Dye or DyeChange.Replace ? c.Channel : (int?)null, points = c.Points,
            }),
            note = "Expected scores follow the rules players have worked out (not game data): 10 points for the weapon and each armour " +
                   "slot, 8 for each accessory, only 2 in a hinted slot without a matching piece, 0 for an empty slot, and 2 more for the " +
                   "week's exact dye on the weapon and armour. Dyes of the right color family (1 point in game) are not counted.",
        };

        /// <summary>The outfit in short, for comparing gear sets.</summary>
        public object Summary() => new
        {
            gearset = Wearer.Gearset, name = Wearer.Name, job = Wearer.Job.Abbreviation.ExtractText(), expectedScore = Outfit.Score,
            reachesTarget = Outfit.ReachesTarget, gil = Gil,
        };
    }

    /// <summary>
    /// What the outfits are planned from: the week's dyes, the outfit worn now, the slots of each one to plan for with the pieces they
    /// may take, the gear sets left out and why, the dungeons that drop the site's pieces, and what a dye of each color costs.
    /// </summary>
    private sealed record Gathered(IReadOnlyDictionary<int, (uint Stain, string Name, List<uint> DyeItems)> Wanted, bool DyesKnown, Wearer Now,
                                   List<(Wearer Wearer, List<FashionSlot> Slots)> Options, List<object> LeftOut,
                                   Dictionary<uint, (uint TerritoryType, string Name, string Mode)> Duties, Dictionary<uint, long> DyeCost);

    /// <summary>
    /// Gathers what the plans are made from, for the outfit worn now and every saved gear set (<paramref name="only"/> limits them to
    /// some; the outfit worn now counts as its gear set). Goes online for the hint lists and the market prices of pieces to buy there.
    /// </summary>
    private static async Task<Gathered> Gather(WeeklyReport report, FashionSet set, RetainerTracker retainers, int maxMarketPrice,
                                               IReadOnlySet<int>? only, bool canSwitch, CancellationToken ct)
    {
        if (report.Hints.Count == 0) throw new ToolException("fashionreportxiv.com has no hints for this week yet.");
        // From the hints until the site posts its set, its set is the week before's: its pieces don't match these hints.
        set = set.ForTheHints;
        var lists = new Dictionary<FashionHint, IReadOnlyList<string>>();
        foreach (var hint in report.Hints) lists[hint] = await HintItemNames(hint, ct).ConfigureAwait(false);

        // Until the site has found this week's dyes, its dyes are last week's; when the whole guide is an earlier week's, they go with it.
        var dyesKnown = report.DyesFresh || report.Week != FashionSchedule.WeekAt(DateTime.UtcNow);
        var (week, now, wearers, leftOut) = await Game.RunLoggedIn(() =>
        {
            var (now, options, left) = Wearers(only);
            return (Week(report, set, lists, dyesKnown), now, options, left);
        }).ConfigureAwait(false);
        if (!canSwitch && wearers.Any(w => !w.Current))
        {
            leftOut.Add(new { reason = "switch_gearset is turned off in /xivmcp (Game & navigation): only the outfit worn now is planned." });
            wearers = wearers.Where(w => w.Current).ToList();
        }
        if (wearers.Count == 0)
            throw new ToolException($"None of the gear sets given can be planned for: {System.Text.Json.JsonSerializer.Serialize(leftOut)}");

        // One frame per gear set, so the game does not stall while they are all looked at.
        var options = new List<(Wearer Wearer, List<FashionSlot> Slots)>();
        var market = new HashSet<uint>();
        foreach (var wearer in wearers)
        {
            var (slots, onMarket) = await Game.RunLoggedIn(() => Candidates(week, retainers, wearer)).ConfigureAwait(false);
            options.Add((wearer, slots));
            market.UnionWith(onMarket);
        }

        // Pieces only on the market board: their lowest listing on the home world, so the plans compare real prices.
        var prices = new Dictionary<uint, long>();
        var pricesRead = false;
        if (market.Count > 0)
        {
            try
            {
                var world = await Game.RunLoggedIn(() => Universalis.HomeScopes().World).ConfigureAwait(false);
                foreach (var (id, m) in await Universalis.Get([.. market], world, 5, 0, ct).ConfigureAwait(false))
                    if (m.Listings.Count > 0) prices[id] = m.Listings.Min(l => l.PricePerUnit);
                pricesRead = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Svc.Log.Warning($"[MCP] Fashion Report market prices: {ex.Message}"); }
        }
        // A piece with no listing cannot be bought: leave it out. Only when the prices could not be read at all is it kept, at the cap.
        options = options.Select(o => (o.Wearer, o.Slots.Select(s => s with
        {
            Candidates = s.Candidates
                .Where(c => c.Source != PieceSource.Market || !pricesRead || prices.ContainsKey(c.ItemId))
                .Select(c => c.Source == PieceSource.Market ? c with { Price = prices.TryGetValue(c.ItemId, out var p) ? p : maxMarketPrice } : c)
                .Where(c => c.Source != PieceSource.Market || c.Price <= maxMarketPrice).ToList(),
        }).ToList())).ToList();

        // Pieces with no other way: a dungeon that drops them, if AutoDuty can run one. Only for the site's own pieces, as before, and
        // only for those someone planned for could wear.
        var duties = new Dictionary<uint, (uint TerritoryType, string Name, string Mode)>();
        var unreachable = await Game.RunLoggedIn(() => week.Picks.Values.Distinct()
            .Where(id => !options.Any(o => o.Slots.Any(s => s.Candidates.Any(c => c.ItemId == id))) && options.Any(o => Wearable(id, o.Wearer))).ToList()).ConfigureAwait(false);
        foreach (var id in unreachable)
            if (await DutyTools.FindFarmDuty(id, ct).ConfigureAwait(false) is { } duty) duties[id] = duty;
        if (duties.Count > 0)
            options = await Game.RunLoggedIn(() => options.Select(o => (o.Wearer, o.Slots.Select(s => s with
            {
                Candidates = s.Candidates.Concat(duties.Keys.Where(id => s.Hinted && Fits(id, s.Slot) && Wearable(id, o.Wearer)).Select(id =>
                    new FashionCandidate(id, Items.Name(id), PieceSource.Duty, true, 0, Channels(id)))).ToList(),
            }).ToList())).ToList()).ConfigureAwait(false);

        var dyeCost = await Game.RunLoggedIn(() => DyeCosts(week.Wanted)).ConfigureAwait(false);
        return new Gathered(week.Wanted, dyesKnown, now, options, leftOut, duties, dyeCost);
    }

    /// <summary>
    /// The outfit for <paramref name="target"/> points for each one gathered, best first (see <see cref="FashionPlanner.Order{T}"/>).
    /// Pieces that would replace a dye of another color are only planned when <paramref name="allowReplace"/>.
    /// </summary>
    private static async Task<List<Planned>> Solve(Gathered g, int target, bool allowReplace)
    {
        var outfits = g.Options.Select(o => (o.Wearer, Outfit: FashionPlanner.Plan(o.Slots, target, stain => g.DyeCost.GetValueOrDefault(stain, FashionPlanner.Buy), allowReplace)))
            .ToList();
        var dyesGil = await Game.RunLoggedIn(() => outfits.Select(o => DyesGil(o.Outfit, g.Wanted)).ToList()).ConfigureAwait(false);
        var plans = outfits.Select((o, i) => new Planned(o.Outfit, target, g.Wanted, g.Duties, g.DyesKnown, FashionOutfitText.PiecesGil(o.Outfit) + dyesGil[i], o.Wearer));
        return FashionPlanner.Order(plans, p => p.Outfit, p => p.Wearer.Current);
    }

    private static async Task<IReadOnlyList<string>> HintItemNames(FashionHint hint, CancellationToken ct)
    {
        var url = $"{HintUrl}?hint={Uri.EscapeDataString(hint.Hint)}&slot={Uri.EscapeDataString(hint.Slot)}";
        try
        {
            return (await HintLists.Get(url, async () =>
            {
                using var timeout = new CancellationTokenSource(ReportTimeout);
                return WeeklyReport.HintItems(await Teamcraft.Http.GetStringAsync(url, timeout.Token).ConfigureAwait(false));
            }, ct).ConfigureAwait(false)).Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Without the list the hint's slot still has the site's own piece.
            Svc.Log.Warning($"[MCP] Fashion Report hint list for '{hint.Hint}': {ex.Message}");
            return [];
        }
    }

    /// <summary>The week's wants: the exact dye per slot, the items that match each hinted slot, and the site's own piece per slot.</summary>
    private sealed record WeekWants(Dictionary<int, (uint Stain, string Name, List<uint> DyeItems)> Wanted, Dictionary<int, HashSet<uint>> Hinted,
                                    Dictionary<int, uint> Picks);

    /// <summary>Framework thread.</summary>
    private static WeekWants Week(WeeklyReport report, FashionSet set, Dictionary<FashionHint, IReadOnlyList<string>> lists, bool dyesKnown)
    {
        var wanted = new Dictionary<int, (uint, string, List<uint>)>();
        foreach (var (slotName, dye) in report.WantedDyes(set, dyesKnown))
        {
            int slot;
            try { slot = GearSlots.FromName(slotName); }
            catch (ArgumentException) { continue; }
            if (!FashionScore.DyeCounts(slot)) continue;
            var (stain, items) = DyeItemsOf(dye);
            // The color as the client names it: dye_item finds colors in the client's language, and the player reads it in the approval.
            wanted[slot] = (stain, Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(stain)?.Name.ExtractText() ?? dye, items);
        }

        var hinted = new Dictionary<int, HashSet<uint>>();
        foreach (var (hint, names) in lists)
        {
            int slot;
            try { slot = GearSlots.FromName(hint.Slot); }
            catch (ArgumentException) { continue; }
            hinted[slot] = names.Select(TryResolve).OfType<uint>().ToHashSet();
        }
        // The site's own piece for a slot is a candidate even when the hint list lacks it, and is the only one that may come out of the dresser.
        var picks = new Dictionary<int, uint>();
        foreach (var piece in set.Pieces)
        {
            if (TryResolve(piece.Item) is not { } id) continue;
            int slot;
            try { slot = GearSlots.FromName(piece.Slot); }
            catch (ArgumentException) { continue; }
            picks[slot] = id;
            if (hinted.TryGetValue(slot, out var ids)) ids.Add(id);
        }
        return new WeekWants(wanted, hinted, picks);
    }

    /// <summary>
    /// The outfit worn now, and who to plan for: it, unless <paramref name="only"/> leaves its gear set out, and every other saved gear
    /// set <paramref name="only"/> allows whose weapon is at hand. Framework thread.
    /// </summary>
    private static unsafe (Wearer Now, List<Wearer> Options, List<object> LeftOut) Wearers(IReadOnlySet<int>? only)
    {
        var player = Svc.Objects.LocalPlayer ?? throw new ToolException("The character is not loaded yet.");
        var im = InventoryManager.Instance();
        var sets = Gearsets.All();
        var currentSet = sets.FirstOrDefault(s => s.Current && s.JobId == player.ClassJob.RowId);
        var equipped = im->GetInventoryContainer(InventoryType.EquippedItems);
        var worn = new Dictionary<int, WornPiece>();
        for (var i = 0; i < equipped->Size; i++)
            if (Worn(equipped->GetInventorySlot(i)) is { } piece) worn[i] = piece;
        var job = player.ClassJob.Value;
        var now = new Wearer(currentSet?.Number, currentSet?.Name ?? job.Abbreviation.ExtractText(), job, player.Level, worn, new HashSet<(InventoryType, int)>(), true);

        var options = new List<Wearer>();
        if (only is null || currentSet is not null && only.Contains(currentSet.Number)) options.Add(now);
        var leftOut = new List<object>();
        var levels = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance()->ClassJobLevels.ToArray();
        // Until the game has loaded the bags and the armoury chest, no gear set's pieces can be found.
        bool Loaded(InventoryType type) => im->GetInventoryContainer(type) is var c && c != null && c->IsLoaded;
        if (!Carried.All(Loaded) || !Loaded(InventoryType.ArmorySoulCrystal))
        {
            leftOut.Add(new { reason = "The bags and the armoury chest are not loaded yet: only the outfit worn now is planned." });
            return (now, options, leftOut);
        }
        foreach (var set in sets)
        {
            if (set.Number == currentSet?.Number || only is not null && !only.Contains(set.Number)) continue;
            if (Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(set.JobId) is not { } setJob) continue;
            var pieces = new Dictionary<int, WornPiece>();
            var at = new HashSet<(InventoryType, int)>();
            foreach (var p in set.Pieces)
            {
                if (p.Held is not { } held || !Enum.TryParse<InventoryType>(held.Container, out var type)) continue;
                var container = im->GetInventoryContainer(type);
                if (container == null || Worn(container->GetInventorySlot(held.Slot)) is not { } piece) continue;
                pieces[p.Slot] = piece;
                at.Add((type, held.Slot));
            }
            if (!pieces.ContainsKey(GearSlots.MainHand))
            {
                leftOut.Add(new { gearset = set.Number, name = set.Name, reason = "Its weapon is not in the bags or the armoury chest." });
                continue;
            }
            // Without its soul crystal, changing to the gear set gives the base class, not the job.
            if (set.Pieces.Any(p => p.Slot == GearSlots.SoulCrystal && p.Held is null))
            {
                leftOut.Add(new { gearset = set.Number, name = set.Name, reason = "Its soul crystal is not in the armoury chest." });
                continue;
            }
            var level = setJob.ExpArrayIndex >= 0 && setJob.ExpArrayIndex < levels.Length ? levels[setJob.ExpArrayIndex] : 0;
            options.Add(new Wearer(set.Number, set.Name, setJob, level, pieces, at, false));
        }
        return (now, options, leftOut);
    }

    private static unsafe WornPiece? Worn(InventoryItem* item) =>
        item == null || item->ItemId == 0 ? null
            : new WornPiece(item->ItemId, item->GlamourId != 0 ? item->GlamourId % 1_000_000 % 500_000 : item->ItemId, item->GetStain(0), item->GetStain(1));

    /// <summary>Every judged slot with the pieces <paramref name="w"/> may take there, and the pieces only the market board has. Framework thread.</summary>
    private static unsafe (List<FashionSlot> Slots, List<uint> Market) Candidates(WeekWants week, RetainerTracker retainers, Wearer w)
    {
        var im = InventoryManager.Instance();
        // Changing to another gear set puts what is worn now into the armoury chest, and the set's own pieces are worn, not carried.
        InventoryType[] containers = w.Current ? Carried : [.. Carried, InventoryType.EquippedItems];
        var carried = new List<(uint ItemId, byte Stain, byte Stain2)>();
        foreach (var type in containers)
        {
            var c = im->GetInventoryContainer(type);
            for (var i = 0; c != null && i < c->Size; i++)
                if (!w.Pieces.Contains((type, i)) && c->GetInventorySlot(i) is var s && s != null && s->ItemId != 0) carried.Add((s->ItemId, s->GetStain(0), s->GetStain(1)));
        }
        var stored = retainers.Get(Svc.PlayerState.ContentId)?.Retainers.SelectMany(r => r.Items.Select(i => (r.Name, Item: i))).ToList() ?? [];

        var market = new List<uint>();
        var slots = new List<FashionSlot>();
        foreach (var slot in FashionScore.Judged)
        {
            var isHinted = week.Hinted.TryGetValue(slot, out var hintIds);
            hintIds ??= [];
            var stain = week.Wanted.TryGetValue(slot, out var wanted) ? wanted.Stain : (uint?)null;
            var list = new List<FashionCandidate>();

            if (w.Worn.TryGetValue(slot, out var worn) && !Blocks(worn.ItemId))
                list.Add(new FashionCandidate(worn.ItemId, Items.Name(worn.Look), PieceSource.Worn, hintIds.Contains(worn.Look), worn.Stain, Channels(worn.Look),
                    Stain2: worn.Stain2));
            // The weapon goes with the job: never changed.
            if (slot == GearSlots.MainHand) { slots.Add(new FashionSlot(slot, isHinted, stain, list)); continue; }

            bool Taken(uint id) => list.Any(c => c.ItemId == id);
            foreach (var id in hintIds.Where(id => !Taken(id) && Fits(id, slot) && Wearable(id, w)))
            {
                var copies = carried.Where(c => c.ItemId == id).ToList();
                var retainer = stored.FirstOrDefault(s => s.Item.ItemId == id);
                var item = Svc.Data.GetExcelSheet<Item>().GetRow(id);
                var source =
                    copies.Count > 0 ? PieceSource.Carried
                    : retainer.Name is not null ? PieceSource.Retainer
                    : week.Picks.GetValueOrDefault(slot) == id && InDresser(id) ? PieceSource.Dresser
                    : InArmoire(id) ? PieceSource.Armoire
                    : BuyableAtVendor(id) ? PieceSource.Vendor
                    : !item.IsUntradable && item.ItemSearchCategory.RowId != 0 ? PieceSource.Market
                    : PieceSource.Empty;
                if (source == PieceSource.Empty) continue;
                if (source == PieceSource.Market) market.Add(id);
                var copy = source == PieceSource.Carried ? copies.FirstOrDefault(c => c.Stain == stain || c.Stain2 == stain, copies[0]) : default;
                (byte? dye, byte? dye2) = source switch
                {
                    PieceSource.Carried => (copy.Stain, copy.Stain2),
                    PieceSource.Retainer => (retainer.Item.Stain, retainer.Item.Stain2),
                    PieceSource.Dresser => (null, null), // the dresser's copy may be dyed; not changed here
                    _ => ((byte?)0, (byte?)0),
                };
                list.Add(new FashionCandidate(id, Items.Name(id), source, true, dye, Channels(id),
                    source == PieceSource.Vendor ? item.PriceMid : null, retainer.Name, source == PieceSource.Carried ? copies.Count : 1, dye2));
            }

            // Other pieces for the slot: one already in the week's color, one undyed to dye, one of any kind to fill it.
            var fitting = carried.Where(c => !Taken(c.ItemId) && !hintIds.Contains(c.ItemId) && Fits(c.ItemId, slot) && Wearable(c.ItemId, w)).ToList();
            var others = new[]
            {
                stain is { } s ? fitting.FirstOrDefault(c => c.Stain == s || c.Stain2 == s && Channels(c.ItemId) > 1) : default,
                stain is not null ? fitting.FirstOrDefault(c => Channels(c.ItemId) > 0 && (c.Stain == 0 || c.Stain2 == 0 && Channels(c.ItemId) > 1)) : default,
                fitting.FirstOrDefault(),
            };
            foreach (var (id, dye, dye2) in others.Where(o => o.ItemId != 0).Distinct())
                list.Add(new FashionCandidate(id, Items.Name(id), PieceSource.Carried, false, dye, Channels(id), Copies: fitting.Count(c => c.ItemId == id), Stain2: dye2));
            // A piece a retainer holds that already has the week's color: the dye without dyeing anything.
            if (stain is { } wantedStain && !list.Any(c => c.Stain == wantedStain || c.Channels > 1 && c.Stain2 == wantedStain)
                && stored.FirstOrDefault(s => !Taken(s.Item.ItemId) && !hintIds.Contains(s.Item.ItemId) && Channels(s.Item.ItemId) > 0
                                              && (s.Item.Stain == wantedStain || Channels(s.Item.ItemId) > 1 && s.Item.Stain2 == wantedStain)
                                              && Fits(s.Item.ItemId, slot) && Wearable(s.Item.ItemId, w)) is { Name: not null } kept)
                list.Add(new FashionCandidate(kept.Item.ItemId, Items.Name(kept.Item.ItemId), PieceSource.Retainer, false, kept.Item.Stain,
                    Channels(kept.Item.ItemId), Retainer: kept.Name, Stain2: kept.Item.Stain2));
            foreach (var id in new[] { CheapestAtVendor(slot, false, w), stain is not null ? CheapestAtVendor(slot, true, w) : null }.OfType<uint>().Distinct())
                if (!Taken(id)) list.Add(new FashionCandidate(id, Items.Name(id), PieceSource.Vendor, hintIds.Contains(id), 0, Channels(id), Svc.Data.GetExcelSheet<Item>().GetRow(id).PriceMid));

            slots.Add(new FashionSlot(slot, isHinted, stain, list));
        }
        return (slots, market.Distinct().ToList());
    }

    /// <summary>
    /// What a dye of each wanted color costs the plan: one in the bags costs what replacing it would (its vendor price; one no vendor
    /// sells costs more than buying a vendor's, so a rarer dye is not spent while a cheaper one would do); otherwise buying one.
    /// Framework thread.
    /// </summary>
    private static unsafe Dictionary<uint, long> DyeCosts(IReadOnlyDictionary<int, (uint Stain, string Name, List<uint> DyeItems)> wanted)
    {
        var im = InventoryManager.Instance();
        var items = Svc.Data.GetExcelSheet<Item>();
        long Price(uint dye) => SoldByVendor(dye) ? items.GetRowOrDefault(dye)?.PriceMid ?? 0 : 2 * FashionPlanner.Buy;
        return wanted.Values.DistinctBy(w => w.Stain).ToDictionary(w => w.Stain, w =>
            w.DyeItems.FirstOrDefault(i => im->GetInventoryItemCount(i) > 0) is var owned && owned != 0 ? FashionPlanner.DyeOwned + Price(owned)
            : FashionPlanner.Buy + (w.DyeItems.Count > 0 ? Price(w.DyeItems[0]) : 0));
    }

    private static uint? TryResolve(string name)
    {
        try { return ResolveItem(name, english: true).RowId; }
        catch (ToolException) { return null; }
    }

    /// <summary>How many dye channels the item has (0 = it takes no dye).</summary>
    private static int Channels(uint itemId) => Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.DyeCount ?? 0;

    private static sbyte[] SlotFlags(uint itemId)
    {
        if (Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.EquipSlotCategory.ValueNullable is not { } c) return [];
        return [c.MainHand, c.OffHand, c.Head, c.Body, c.Gloves, c.Waist, c.Legs, c.Feet, c.Ears, c.Neck, c.Wrists, c.FingerL, c.FingerR, c.SoulCrystal];
    }

    /// <summary>Whether the item goes in this slot (a ring in either hand).</summary>
    private static bool Fits(uint itemId, int slot)
    {
        var flags = SlotFlags(itemId);
        if (flags.Length == 0 || GearSlots.Target(flags) is not { } target) return false;
        return target == slot || (target is GearSlots.RingRight or GearSlots.RingLeft && slot is GearSlots.RingRight or GearSlots.RingLeft);
    }

    /// <summary>Pieces that cover more than one slot (a robe without legs) are left out: the slot they hide would be judged empty.</summary>
    private static bool Blocks(uint itemId) => SlotFlags(itemId).Skip(2).Any(f => f == -1);

    /// <summary>Whether <paramref name="w"/> can wear it: its job and that job's level, and the race and gender some gear is made for. Framework thread.</summary>
    private static bool Wearable(uint itemId, Wearer w)
    {
        if (Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is not { } item || Blocks(itemId)) return false;
        var player = Svc.Objects.LocalPlayer;
        if (player is null || item.LevelEquip > w.Level || !FitsBody(item, player.Customize.ToArray())) return false;
        return item.ClassJobCategory.ValueNullable is not { } jobs || JobCategories.Includes(jobs, w.Job.RowId) is not false;
    }

    /// <summary>Gear made for one gender or some races only (Hempen Underpants, racial starter gear). Customize: [0] race 1-8, [1] 0 male, 1 female.</summary>
    private static bool FitsBody(Item item, IReadOnlyList<byte> customize)
    {
        if (item.EquipRestriction.ValueNullable is not { } r || customize.Count < 2) return true;
        var gender = customize[1] == 0 ? r.Male : r.Female;
        var race = customize[0] switch
        {
            1 => r.Hyur, 2 => r.Elezen, 3 => r.Lalafell, 4 => r.Miqote, 5 => r.Roegadyn, 6 => r.AuRa, 7 => r.Hrothgar, 8 => r.Viera, _ => true,
        };
        return gender && race;
    }

    /// <summary>Gear sold for gil, by the slot it goes in: for filling a slot when the player has nothing that fits.</summary>
    private static readonly Lazy<List<(uint ItemId, int Slot, uint Price, bool Dyeable)>> VendorGear = new(() =>
        VendorItems.Value.Select(id => Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(id)).OfType<Item>()
            .Where(i => i.EquipSlotCategory.RowId != 0 && i.PriceMid > 0 && !Blocks(i.RowId))
            .Select(i => (i.RowId, Slot: GearSlots.Target(SlotFlags(i.RowId)) ?? -1, i.PriceMid, i.DyeCount > 0))
            .Where(i => i.Slot > GearSlots.OffHand).OrderBy(i => i.PriceMid).ToList());

    private static uint? CheapestAtVendor(int slot, bool dyeable, Wearer w)
    {
        var target = slot == GearSlots.RingLeft ? GearSlots.RingRight : slot;
        foreach (var g in VendorGear.Value)
            if (g.Slot == target && (!dyeable || g.Dyeable) && Wearable(g.ItemId, w) && BuyableAtVendor(g.ItemId)) return g.ItemId;
        return null;
    }

    /// <summary>Each gil shop entry of an item: the shop, and what it asks of the player first (quests done, an achievement).</summary>
    private static readonly Lazy<ILookup<uint, (uint Shop, uint[] Quests, uint Achievement)>> VendorEntries = new(() =>
        Svc.Data.GetSubrowExcelSheet<GilShopItem>()
            .SelectMany(rows => rows.Where(i => i.Item.RowId != 0).Select(i => (Shop: rows.RowId, Entry: i)))
            .ToLookup(e => e.Entry.Item.RowId, e => (e.Shop, e.Entry.QuestRequired.Where(q => q.RowId != 0).Select(q => q.RowId).ToArray(), e.Entry.AchievementRequired.RowId)));

    /// <summary>The NPCs that carry each gil shop: directly, or behind a greeting or a sub-menu, as buy_item follows them.</summary>
    private static readonly Lazy<ILookup<uint, uint>> ShopNpcs = new(() =>
    {
        var pairs = new List<(uint Shop, uint Npc)>();
        foreach (var npc in Svc.Data.GetExcelSheet<ENpcBase>())
            foreach (var data in npc.ENpcData) Visit(npc.RowId, data, 0);
        return pairs.Distinct().ToLookup(p => p.Shop, p => p.Npc);

        void Visit(uint npc, Lumina.Excel.RowRef entry, int depth)
        {
            if (entry.RowId == 0 || depth > 3) return;
            if (entry.RowId is >= 262144 and < 327680) pairs.Add((entry.RowId, npc));
            else if (entry.Is<PreHandler>() && entry.GetValueOrDefault<PreHandler>() is { } pre) Visit(npc, pre.Target, depth + 1);
            else if (entry.Is<TopicSelect>() && entry.GetValueOrDefault<TopicSelect>() is { } topic)
                foreach (var shop in topic.Shop) Visit(npc, shop, depth + 1);
        }
    });

    /// <summary>
    /// Whether a gil shop sells the item to this player at an NPC buy_item can go to. The shop's entry must ask for nothing, or for
    /// quests the player has done and an achievement they have (seasonal event shops only list an event's items to players who did
    /// it; an achievement only counts once the game has sent them). And one of the NPCs carrying that shop must stand outside a house
    /// (NPCs players hire into their homes, like the Journeyman Salvager, carry shops no one else does). Without Item Vendor
    /// Location the NPCs' places are unknown, and any NPC counts. Framework thread.
    /// </summary>
    private static unsafe bool BuyableAtVendor(uint itemId)
    {
        var achievements = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
        var territories = Svc.Data.GetExcelSheet<TerritoryType>();
        bool Reachable(uint npc) =>
            !ShopTools.ItemVendorLocationLoaded
            || ShopTools.VendorTerritory(npc) is { } t && territories.GetRowOrDefault(t)?.TerritoryIntendedUse.RowId != HouseInterior;
        return VendorEntries.Value[itemId].Any(e =>
            e.Quests.All(q => QuestManager.IsQuestComplete(q))
            && (e.Achievement == 0 || achievements != null && achievements->IsLoaded() && achievements->IsComplete((int)e.Achievement))
            && ShopNpcs.Value[e.Shop].Any(Reachable));
    }

    /// <summary>TerritoryIntendedUse of house, apartment and company workshop interiors.</summary>
    private const uint HouseInterior = 14;

    /// <summary>The job's steps for a planned outfit: get the pieces (by place), buy the dyes, dye, and present when judging is open.</summary>
    /// <summary>
    /// Remembers the pieces the job buys, so present_fashion_report may throw them away afterwards. Only once the player agreed to the
    /// job: a declined plan marks nothing.
    /// </summary>
    private static void MarkBought(Planned plan)
    {
        foreach (var c in plan.Changes.Where(c => c.Piece!.Source is PieceSource.Vendor or PieceSource.Market)) BoughtForReport[c.Piece!.ItemId] = 0;
    }

    private static List<JobManager.Step> Steps(Planned plan, int maxMarketPrice, bool judging, IReadOnlyDictionary<uint, int> dyesOwned)
    {
        var steps = new List<JobManager.Step>();
        void Add(string tool, JsonObject args, string note) => steps.Add(new JobManager.Step { Id = $"s{steps.Count + 1}", Tool = tool, Args = args, Note = note });
        var pieces = plan.Changes.ToList();
        bool From(FashionChoice c, PieceSource s) => c.Piece!.Source == s;

        var fromRetainers = pieces.Where(c => From(c, PieceSource.Retainer)).GroupBy(c => c.Piece!.Retainer).ToList();
        if (fromRetainers.Count > 0)
        {
            // transfer_retainer_items needs the retainer list open; closing it afterwards lets a paused retainer plugin go on.
            Add("navigate_to", new JsonObject { ["destination"] = "summoning_bell" }, "Goes to a summoning bell");
            Add("interact_with_object", new JsonObject { ["name"] = "summoning_bell" }, "Opens the retainer list");
            foreach (var group in fromRetainers)
            {
                var transfers = new JsonArray(group.Select(c => (JsonNode)new JsonObject { ["item_id"] = c.Piece!.ItemId, ["from"] = group.Key, ["to"] = "player", ["stacks"] = 1 }).ToArray());
                Add("transfer_retainer_items", new JsonObject { ["transfers"] = transfers }, $"Takes {string.Join(", ", group.Select(c => c.Piece!.Name))} from {group.Key}");
            }
            Add("close_retainer", new JsonObject { ["close_list"] = true }, "Closes the retainer list");
        }
        var stored = pieces.Where(c => From(c, PieceSource.Armoire) || From(c, PieceSource.Dresser)).ToList();
        if (stored.Count > 0)
        {
            Add("navigate_to", new JsonObject { ["destination"] = "inn" }, "Goes to the inn room");
            foreach (var c in stored)
                Add("retrieve_glamour_item", new JsonObject { ["item"] = c.Piece!.ItemId, ["from"] = From(c, PieceSource.Armoire) ? "armoire" : "dresser" },
                    $"Takes {c.Piece.Name} out of the {(From(c, PieceSource.Armoire) ? "armoire" : "glamour dresser")}");
        }
        foreach (var c in pieces.Where(c => From(c, PieceSource.Vendor)))
            Add("buy_item", new JsonObject { ["item"] = c.Piece!.ItemId, ["quantity"] = 1 }, $"Buys {c.Piece.Name}");
        foreach (var c in pieces.Where(c => From(c, PieceSource.Duty)))
        {
            var duty = plan.Duties[c.Piece!.ItemId];
            Add("run_duty", new JsonObject
            {
                ["duty"] = duty.TerritoryType.ToString(), ["mode"] = duty.Mode, ["loops"] = 99,
                ["until"] = new JsonArray(new JsonObject { ["item"] = c.Piece.ItemId.ToString(), ["quantity"] = 1 }),
            }, $"Runs {duty.Name} ({duty.Mode}) until {c.Piece.Name} drops");
        }
        foreach (var c in pieces.Where(c => From(c, PieceSource.Market)))
            Add("buy_from_market_board", new JsonObject { ["item"] = c.Piece!.ItemId, ["quantity"] = 1, ["max_unit_price"] = maxMarketPrice },
                $"Buys {c.Piece.Name} on the market board (at most {maxMarketPrice:N0} gil)");

        var dyed = pieces.Where(c => c.Dye is DyeChange.Dye or DyeChange.Replace).ToList();
        var uses = dyed.Select(c => (IReadOnlyList<uint>)plan.Wanted[c.Slot].DyeItems).ToList();
        foreach (var (dyeId, count) in FashionDyes.ToBuy(uses, item => dyesOwned.GetValueOrDefault(item)))
        {
            var dyeItem = Items.Name(dyeId);
            if (SoldByVendor(dyeId)) Add("buy_item", new JsonObject { ["item"] = dyeId, ["quantity"] = count }, $"Buys {count} {dyeItem}");
            else Add("buy_from_market_board", new JsonObject { ["item"] = dyeId, ["quantity"] = count, ["max_unit_price"] = maxMarketPrice },
                     $"Buys {count} {dyeItem} on the market board");
        }
        foreach (var c in dyed)
        {
            var color = plan.Wanted[c.Slot].Name;
            var args = From(c, PieceSource.Worn)
                ? new JsonObject { ["slot"] = DyeSlotName(c.Slot), ["dye"] = color }
                : new JsonObject { ["item"] = c.Piece!.ItemId, ["dye"] = color };
            if (c.Channel != 1) args["channel"] = c.Channel;
            Add("dye_item", args, $"Dyes {c.Piece!.Name}{(From(c, PieceSource.Worn) ? " (worn)" : "")} {color}{(c.Channel != 1 ? $" (dye channel {c.Channel})" : "")}");
        }

        if (judging)
        {
            var put = pieces.Where(c => !From(c, PieceSource.Worn)).ToList();
            var args = new JsonObject { ["items"] = new JsonArray(put.Where(c => c.Slot != GearSlots.RingLeft).Select(c => (JsonNode)c.Piece!.ItemId).ToArray()) };
            if (put.FirstOrDefault(c => c.Slot == GearSlots.RingLeft) is { } left) args["left_ring"] = left.Piece!.ItemId;
            Add("present_fashion_report", args, "Puts on the outfit, presents it to the Masked Rose, and throws away cheap pieces it bought");
        }
        return steps;
    }

    /// <summary>What buying the dyes the bags don't cover costs, at vendor prices (a dye no vendor sells counts as 0). Framework thread.</summary>
    private static unsafe long DyesGil(FashionOutfit outfit, IReadOnlyDictionary<int, (uint Stain, string Name, List<uint> DyeItems)> wanted)
    {
        var im = InventoryManager.Instance();
        var uses = outfit.Choices.Where(c => c.Dye is DyeChange.Dye or DyeChange.Replace && wanted.ContainsKey(c.Slot))
            .Select(c => (IReadOnlyList<uint>)wanted[c.Slot].DyeItems).ToList();
        return FashionDyes.ToBuy(uses, item => im->GetInventoryItemCount(item))
            .Sum(d => SoldByVendor(d.Key) ? (long)(Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(d.Key)?.PriceMid ?? 0) * d.Value : 0);
    }

    /// <summary>Whether the player has the "Fashion Leader" title 100 points give; null while the game hasn't sent the titles. Framework thread.</summary>
    private static bool? HasLeaderTitle() =>
        Svc.Unlocks.IsTitleListLoaded && Svc.Data.GetExcelSheet<Title>().GetRowOrDefault(FashionTarget.LeaderTitle) is { } title
            ? Svc.Unlocks.IsTitleUnlocked(title) : null;

    /// <summary>The gear sets 'gearsets' names (numbers, names or jobs); null when it names none.</summary>
    private static async Task<IReadOnlySet<int>?> GearsetsArg(ToolArgs args) =>
        args.Array("gearsets") is { Count: > 0 } list
            ? await Game.RunLoggedIn(() => (IReadOnlySet<int>)list.Select(n => Gearsets.Resolve(n?.ToString() ?? "").Number).ToHashSet()).ConfigureAwait(false)
            : null;

    /// <summary>The score asked for, from 'target' (or the older 'set').</summary>
    private static int TargetArg(ToolArgs args)
    {
        try { return FashionTarget.Of(args.Node("target") is { } t ? args.Int("target", 80, 0, 1000) : null, args.String("set")); }
        catch (ArgumentException ex) { throw new ToolException(ex.Message); }
    }

    /// <summary>A note for aiming at 100 when the title is already the player's: 80 gives the same MGP.</summary>
    private static string? TitleNote(int target, bool? hasTitle) =>
        target == 100 && hasTitle == true ? "You already have the Fashion Leader title: 80 points give the same MGP, often for less (target 80)." : null;

    /// <summary>How many of each dye item of the planned colors the bags hold. Framework thread.</summary>
    private static unsafe Dictionary<uint, int> DyesOwned(Planned plan)
    {
        var im = InventoryManager.Instance();
        return plan.Wanted.Values.SelectMany(w => w.DyeItems).Distinct().ToDictionary(i => i, i => im->GetInventoryItemCount(i));
    }

    private static string DyeSlotName(int slot) => slot switch
    {
        GearSlots.MainHand => "weapon", GearSlots.Head => "head", GearSlots.Body => "body", GearSlots.Hands => "hands",
        GearSlots.Legs => "legs", GearSlots.Feet => "feet", _ => GearSlots.Name(slot),
    };

    /// <summary>
    /// The in-game question before replacing dyes the player put on pieces, asked only when no outfit reaches the score without it:
    /// each piece with its old and new color.
    /// </summary>
    private static async Task<bool> ApproveDyeReplacements(Planned plan, Permissions.Caller? caller, CancellationToken ct)
    {
        var replaced = plan.Changes.Where(c => c.Dye == DyeChange.Replace).ToList();
        if (replaced.Count == 0) return true;
        var lines = await Game.RunLoggedIn(() => replaced.Select(c =>
            $"{c.Piece!.Name}: {Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(c.Piece.Stain ?? 0)?.Name.ExtractText() ?? "?"} → {plan.Wanted[c.Slot].Name}").ToList()).ConfigureAwait(false);
        lines.Add("Without this, nothing is done: no outfit reaches the score without changing these dyes.");
        var request = new Consent.Request($"Replace the dye on {replaced.Count} piece{(replaced.Count == 1 ? "" : "s")} for the Fashion Report?", lines)
        {
            Deadline = DateTime.UtcNow + ConsentTimeout,
            Source = caller?.Name ?? "your AI assistant",
        };
        return await Consent.Ask(request, ConsentTimeout, ct).ConfigureAwait(false) != Permissions.ApprovalDecision.Denied;
    }
}

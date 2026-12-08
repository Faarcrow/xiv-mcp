using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Permissions;
using static XivMcp.Permissions.PromptText;

namespace XivMcp.Shops;

/// <summary>An item of a market board list still to buy, as the windows name it: how many, and the most per item.</summary>
public sealed record TripLine(uint ItemId, string Name, bool? Hq, int Need, int Max)
{
    public string Label => Name + (Hq is { } hq ? hq ? " (HQ)" : " (NQ)" : "");
}

/// <summary>
/// A listing that was not as planned when the trip came to buy it: gone, changed (<paramref name="NewQuantity"/>,
/// <paramref name="NewCost"/>), or refused by the game when bought. <paramref name="Cost"/> is the whole listing's, tax included.
/// </summary>
public sealed record ListingChange(uint World, string Item, uint Quantity, long Cost, uint? NewQuantity = null, long? NewCost = null, bool Refused = false,
                                   uint ItemId = 0, bool Hq = false);

/// <summary>
/// Where the trip stands, for its windows: the world the character is on, the base world, world names, and when Universalis last saw
/// an item's listings on a world (null when it didn't).
/// </summary>
public sealed record TripView(uint Here, uint BaseWorld, Func<uint, string> WorldName, Func<uint, uint, DateTime?> Uploaded, DateTime Now);

/// <summary>
/// The market board trip's question in the middle of a trip. <paramref name="Fits"/> are the plans offered (the plan on the worlds
/// already approved first when it only costs more); <paramref name="Within"/> is the plan on those worlds, which declining keeps to;
/// <paramref name="Dearer"/>: it costs more than <paramref name="Cap"/>. <paramref name="CapApproved"/>: the cap is gil the player
/// approved in a window, else the "ask above" setting, or none (<see cref="long.MaxValue"/>). <paramref name="Stay"/> are the worlds
/// declining keeps to, in the order the trip goes (this world first, the base world last); <paramref name="Change"/> is why it planned
/// again, if a listing was the reason.
/// </summary>
public sealed record TripReplan(IReadOnlyList<TripLine> Lines, IReadOnlyList<TripOption> Fits, TripOption Within, bool Dearer, long Cap, bool CapApproved,
                                long Spent, IReadOnlySet<uint> ApprovedWorlds, IReadOnlyList<uint> Stay, ListingChange? Change);

/// <summary>The market board trip's approval windows and the plan descriptions it logs.</summary>
public static class MarketTripPrompts
{
    public const string UniversalisNote = "Prices seen on Universalis are checked again on arrival.";

    /// <summary>What a question asked during a trip starts with.</summary>
    public const string MidTrip = "Mid-trip: ";

    /// <summary>A plan for the log and the assistant: where it goes, what it costs, what it leaves missing.</summary>
    public static string Describe(TripOption o, TripView v)
    {
        var missing = o.Missing > 0 ? $", {o.Missing} still missing" : "";
        return $"{Route(o, v)}: {o.Gil:N0} gil{missing}";
    }

    /// <summary>
    /// A plan as a choice in a window: the worlds it adds (the start and end are said above it), what it costs, what it can't find,
    /// and what it saves over buying on <paramref name="first"/> alone when that is the plan without other worlds.
    /// </summary>
    public static string Option(TripOption o, TripView v, TripOption? first = null)
    {
        var where = o.ExtraWorlds.Count > 0 ? $"Also {Names(o.ExtraWorlds.Select(v.WorldName).ToList())}"
                  : $"Only {Names(new[] { v.Here, v.BaseWorld }.Distinct().Select(v.WorldName).ToList())}";
        var text = $"{where}: {Gil(o.Gil)}" + (o.Missing > 0 ? $", {o.Missing} not found" : "");
        if (first is { ExtraWorlds.Count: 0 } && !ReferenceEquals(first, o) && o.Missing == first.Missing && o.Gil < first.Gil)
            text += $" ({Gil(first.Gil - o.Gil)} less)";
        return text;
    }

    /// <summary>
    /// The plans to pick from as a table question: how many worlds each adds, what it costs, what it saves over the plan without other
    /// worlds (when it finds as much), what it can't find, and when its oldest price was seen (now for this world's, read live). The
    /// Saves and Not found columns only when a plan has something in them; the worlds' names show on hover. <paramref name="added"/>
    /// gives a plan's worlds.
    /// </summary>
    public static PromptChoice Plans(string label, IReadOnlyList<TripOption> options, Func<TripOption, IReadOnlyList<uint>> added,
                                     TripView v, string costHeader = "Cost")
    {
        var plain = options.FirstOrDefault(o => added(o).Count == 0);
        long? Saves(TripOption o) => plain is not null && o != plain && o.Missing == plain.Missing && o.Gil < plain.Gil ? plain.Gil - o.Gil : null;
        var saves = options.Any(o => Saves(o) is not null);
        var missing = options.Any(o => o.Missing > 0);
        // The question says which worlds these are besides: the column only counts them.
        var columns = new List<PromptColumn> { new("Worlds", PromptAlign.Right), new(costHeader, PromptAlign.Right) };
        if (saves) columns.Add(new("Saves", PromptAlign.Right));
        if (missing) columns.Add(new("Not found", PromptAlign.Right));
        columns.Add(new("Seen", PromptAlign.Right));
        var rows = options.Select(o =>
        {
            var row = new List<PromptCell> { Number(added(o).Count), Gil(o.Gil) };
            if (saves) row.Add(Saves(o) is { } s ? Gil(s) : "");
            if (missing) row.Add(o.Missing > 0 ? Number(o.Missing) : "");
            row.Add(Seen(o, v));
            return (IReadOnlyList<PromptCell>)row;
        }).ToList();
        return new PromptChoice(label, options.Select(o => Option(o, v, plain)).ToList())
        {
            Columns = columns, Rows = rows,
            Hints = options.Select(o => added(o) is { Count: > 0 } w ? Names(w.Select(v.WorldName).ToList()) : null).ToList(),
        };
    }

    /// <summary>When the oldest price a plan relies on was seen: "now" when it buys only on this world (read live), else Universalis' age.</summary>
    public static string Seen(TripOption o, TripView v)
    {
        var elsewhere = o.Buys.Where(b => b.World != v.Here).ToList();
        if (elsewhere.Count == 0) return "now";
        var seen = elsewhere.Select(b => v.Uploaded(b.ItemId, b.World)).OfType<DateTime>().ToList();
        return seen.Count == 0 ? "" : $"{Duration(v.Now - seen.Min())} ago";
    }

    /// <summary>Where a plan goes: "Only Odin", or "Odin, Zodiark (prices 4 h old), back to Odin".</summary>
    public static string Route(TripOption o, TripView v)
    {
        var worlds = new List<string> { v.WorldName(v.Here) };
        worlds.AddRange(o.ExtraWorlds.Select(w => WithAge(o, w, v)));
        return worlds.Count == 1 && v.BaseWorld == v.Here ? $"Only {worlds[0]}"
             : string.Join(", ", worlds) + (v.BaseWorld == v.Here ? ", back to " + v.WorldName(v.Here) : $", ending on {v.WorldName(v.BaseWorld)}");
    }

    /// <summary>A world of a plan, with how old the Universalis prices the plan uses there are.</summary>
    public static string WithAge(TripOption o, uint world, TripView v)
    {
        var ages = o.Buys.Where(b => b.World == world).Select(b => v.Uploaded(b.ItemId, world)).OfType<DateTime>().ToList();
        return ages.Count == 0 ? v.WorldName(world) : $"{v.WorldName(world)} (prices {Duration(v.Now - ages.Min())} old)";
    }


    /// <summary>The question when picking a plan at the start: how many worlds besides this one (and the base world).</summary>
    public static string HowMany(TripView v) => $"How many worlds besides {Names(new[] { v.Here, v.BaseWorld }.Distinct().Select(v.WorldName).ToList())}?";

    /// <summary>Worlds to add, as a title or button says them: the name of one, else how many ("2 more worlds").</summary>
    private static string Worlds(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : $"{names.Count} more worlds";

    /// <summary>"A", "A and B", "A, B and C".</summary>
    public static string Names(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>
    /// What a plan buys: per item and world, how many, what they cost, when the price was seen (now for this world, read live; else
    /// Universalis' age) and where; a row for what it can't find; the total. A note says Universalis prices are checked on arrival.
    /// </summary>
    public static PromptTable PlanTable(TripOption o, IReadOnlyList<TripLine> lines, TripView v, string heading)
    {
        var rows = new List<IReadOnlyList<PromptCell>>();
        foreach (var line in lines.Where(l => o.Items.Any(i => i.ItemId == l.ItemId)))
        {
            foreach (var world in o.Buys.Where(b => b.ItemId == line.ItemId).GroupBy(b => b.World))
            {
                var seen = world.Key == v.Here ? "now" : v.Uploaded(line.ItemId, world.Key) is { } t ? $"{Duration(v.Now - t)} ago" : "";
                rows.Add([Item(line), Number(world.Sum(b => (long)b.Quantity)), Gil(world.Sum(b => b.Cost)), seen, v.WorldName(world.Key)]);
            }
            if (o.Items.First(i => i.ItemId == line.ItemId).Missing is > 0 and var missing)
                rows.Add([Item(line), Number(missing), "", "", "not listed"]);
        }
        return new PromptTable(
            [new("Item"), new("Qty", PromptAlign.Right), new("Cost", PromptAlign.Right), new("Seen", PromptAlign.Right), new("World")],
            rows, heading, ["Total", "", Gil(o.Gil), "", ""],
            o.Buys.Any(b => b.World != v.Here) ? UniversalisNote : null);
    }

    /// <summary>An item's name in a table, with its icon.</summary>
    private static PromptCell Item(TripLine l) => new(l.Label, l.ItemId, l.Hq == true);

    /// <summary>The list as asked: how many of each, and the most per item.</summary>
    public static PromptTable WantedTable(IReadOnlyList<TripLine> lines, string heading) => new(
        [new("Item"), new("Qty", PromptAlign.Right), new("At most each", PromptAlign.Right)],
        lines.Where(l => l.Need > 0).Select(l => (IReadOnlyList<PromptCell>)[Item(l), Number(l.Need), Gil(l.Max)]).ToList(),
        heading);

    /// <summary>
    /// The question in the middle of a trip, when the plan on the worlds already approved costs more than the cap, or misses items
    /// other worlds have, or other worlds have it for less. The title starts "Mid-trip: ", so it isn't taken for the trip's first
    /// question, and says what approving changes (more worlds, more gil, or both);
    /// the decline button's line says what declining buys and, by the trip's own rule (<see cref="TripBuying"/>), what it won't.
    /// </summary>
    public static ApprovalPrompt Replan(TripReplan r, TripView v)
    {
        var capped = r.Cap != long.MaxValue;
        var left = capped ? Math.Max(0, r.Cap - r.Spent) : long.MaxValue;
        var stayNames = Names(r.Stay.Select(v.WorldName).ToList());
        var thanLimit = r.CapApproved ? "than you approved" : "than your \"ask above\" limit";
        var keep = r.Stay.Count == 1 ? $"Stay on {stayNames}" : r.CapApproved ? "Keep to what I approved" : "Keep to the plan";
        List<uint> NewWorlds(TripOption o) => o.ExtraWorlds.Where(w => !r.ApprovedWorlds.Contains(w)).ToList();
        static string Items(int n) => n == 1 ? "1 item" : $"{n} items";

        var context = new List<PromptCell>();
        if (r.Change is { } c)
        {
            // "The Odin listing of 5x [icon] Lignum Vitae Log for 1,400 ₽ is gone."
            context.Add($"The {v.WorldName(c.World)} listing of ");
            context.Add(new PromptCell(c.Item, c.ItemId == 0 ? null : c.ItemId, c.Hq, c.Quantity));
            context.Add($" for {Gil(c.Cost)}" + (c.Refused ? " could not be bought."
                      : c.NewCost is { } cost ? $" changed to {Number(c.NewQuantity ?? c.Quantity)} for {Gil(cost)}."
                      : " is gone.") + "\n");
        }
        // Only what the offered plans really do better: more items found, or the same for less gil.
        var found = r.Within.Missing - r.Fits.Min(o => o.Missing);
        var saved = r.Within.Gil - r.Fits.Where(o => o.Missing == r.Within.Missing).Select(o => o.Gil).DefaultIfEmpty(r.Within.Gil).Min();
        context.Add(r.Dearer ? $"The rest now costs {Gil(r.Within.Gil)} on {stayNames}."
                  : found > 0 ? $"{Items(r.Within.Missing)} still needed {(r.Within.Missing == 1 ? "isn't" : "aren't")} listed on {stayNames}; " +
                                $"other worlds have {(found == r.Within.Missing ? "them" : Number(found))}."
                  : $"Other worlds have the rest for {Gil(saved)} less.");

        // What declining does: the plan on these worlds, bought by the trip's rule with the gil left.
        var need = r.Lines.Where(l => l.Need > 0).ToDictionary(l => l.ItemId, l => l.Need);
        var unbought = TripBuying.Left(r.Within, r.Stay, need, left);
        var notBought = r.Lines.Where(l => unbought.GetValueOrDefault(l.ItemId) > 0)
                         .Select(l => new PromptCell(l.Label, l.ItemId, l.Hq == true, unbought[l.ItemId])).ToList();
        var on = r.Stay.Count == 1 ? "" : $" on {stayNames}";
        var declined = r.Within.Buys.Count == 0 ? "nothing more is bought."
                     : r.Dearer ? $"buys what fits in the {Gil(left)} left{on}."
                     : $"buys the rest{on} for {Gil(r.Within.Gil)}.";
        // Prices on the worlds still to visit may be different by then.
        if (notBought.Count > 0) declined += r.Within.Buys.All(b => b.World == v.Here) ? " These won't be bought:" : " At the prices seen, these won't be bought:";
        IReadOnlyList<PromptFact> facts = !capped ? [new("Spent so far", Gil(r.Spent))]
            : [new(r.CapApproved ? "Approved" : "Ask above", Gil(r.Cap)), new("Spent so far", Gil(r.Spent)), new("Left", Gil(left))];

        if (r.Fits.Count == 1)
        {
            var o = r.Fits[0];
            var over = capped ? r.Spent + o.Gil - r.Cap : 0;
            var added = NewWorlds(o).Select(v.WorldName).ToList();
            return new ApprovalPrompt
            {
                Title = MidTrip + (added.Count > 0 && over > 0 ? $"visit {Worlds(added)} for {Gil(over)} more?"
                      : added.Count > 0 ? $"also visit {Worlds(added)}?"
                      : over > 0 ? $"spend {Gil(over)} more {thanLimit}?"
                      : "change the market board plan?"),
                Context = new PromptParagraph(context),
                Facts = facts,
                Sections = [PlanTable(o, r.Lines, v, "Still to buy")],
                IfDeclined = declined,
                IfDeclinedItems = notBought,
                ApproveLabel = added.Count > 0 ? $"Visit {Worlds(added)}" : over > 0 ? $"Spend {Gil(over)} more" : null,
                DeclineLabel = keep,
            };
        }
        return new ApprovalPrompt
        {
            Title = MidTrip + (r.Dearer ? $"spend more {thanLimit}?" : found > 0 ? "visit more worlds for the missing items?" : "visit other worlds to spend less?"),
            Context = new PromptParagraph(context),
            Facts = facts,
            Sections = [WantedTable(r.Lines, "Still to buy") with { Note = r.Fits.Any(o => o.Buys.Any(b => b.World != v.Here)) ? UniversalisNote : null }],
            Choices = [Plans("How many more worlds?", r.Fits, NewWorlds, v, "Cost of the rest")],
            IfDeclined = declined,
            IfDeclinedItems = notBought,
            DeclineLabel = keep,
        };
    }
}

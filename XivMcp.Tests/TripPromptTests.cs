using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Permissions;
using XivMcp.Shops;
using Xunit;

namespace XivMcp.Tests;

/// <summary>How a market board trip buys (<see cref="TripBuying"/>) and what its windows say (<see cref="MarketTripPrompts"/>).</summary>
public class TripPromptTests
{
    private const uint Odin = 66, Zodiark = 42, Cerberus = 80;
    private const uint Log = 1, Ore = 2, Matter = 3, Shard = 4;
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string G = PromptText.GilIcon;

    private static ulong id;

    private static TripListing L(uint item, uint world, uint unit, uint qty) => new(item, world, ++id, unit, qty, 0, false);

    private static TripOption Plan(IReadOnlyList<uint> extra, params TripListing[] buys) => new(extra, buys,
        buys.GroupBy(b => b.ItemId).Select(g => new TripItemOutcome(g.Key, (int)g.Sum(b => b.Quantity), (int)g.Sum(b => b.Quantity), g.Sum(b => b.Cost))).ToList());

    private static readonly Dictionary<uint, string> WorldNames = new() { [Odin] = "Odin", [Zodiark] = "Zodiark", [Cerberus] = "Cerberus" };

    private static TripView View(uint here = Odin) => new(here, Odin, w => WorldNames[w], (item, world) => (item, world) switch
    {
        (Log, Zodiark) => Now.AddHours(-4),
        (Ore, Cerberus) => Now.AddHours(-7),
        (Matter, Zodiark) => Now.AddHours(-2),
        _ => null,
    }, Now);

    [Fact]
    public void An_item_stops_at_the_first_listing_past_the_gil_and_later_items_are_still_bought()
    {
        // Logs first in the plan: 100 fits, then 300 would pass 350, so the logs stop; the 200 shards after them still fit.
        var plan = Plan([], L(Log, Odin, 10, 10), L(Log, Odin, 30, 10), L(Shard, Odin, 2, 100));
        var left = TripBuying.Left(plan, [Odin], new Dictionary<uint, int> { [Log] = 20, [Shard] = 100 }, 350);
        Assert.Equal(10, left[Log]);
        Assert.Equal(0, left[Shard]);
    }

    [Fact]
    public void A_stopped_item_is_not_bought_on_later_worlds()
    {
        var plan = Plan([Zodiark], L(Log, Odin, 50, 10), L(Log, Zodiark, 1, 10));
        var left = TripBuying.Left(plan, [Odin, Zodiark], new Dictionary<uint, int> { [Log] = 20 }, 100);
        Assert.Equal(20, left[Log]);
    }

    [Fact]
    public void The_order_is_the_plans_items_each_cheapest_first()
    {
        var plan = Plan([], L(Ore, Odin, 9, 1), L(Log, Odin, 5, 1), L(Ore, Odin, 3, 1));
        var order = TripBuying.Order(plan, Odin);
        Assert.Equal([Ore, Log], order.Select(o => o.ItemId));
        Assert.Equal([3u, 9u], order[0].Listings.Select(l => l.UnitPrice));
    }

    private static readonly TripLine[] Lines =
    [
        new(Log, "Lignum Vitae Log", null, 10, 400), new(Ore, "Manganese Ore", null, 20, 200),
        new(Matter, "Grade 4 Dark Matter", null, 5, 600), new(Shard, "Wind Shard", null, 99, 10),
    ];

    /// <summary>The window as approved in preview (2026-12-08): visit two more worlds for 524 gil more, or stay on Odin.</summary>
    private static ApprovalPrompt Replan()
    {
        var better = Plan([Zodiark, Cerberus], L(Log, Zodiark, 312, 10), L(Ore, Cerberus, 108, 20), L(Matter, Zodiark, 476, 5), L(Shard, Odin, 3, 99));
        // On Odin alone: logs first in the plan (4,000), then ore (2,200), matter (1,600), shards (300): 8,100.
        var within = Plan([], L(Log, Odin, 400, 10), L(Ore, Odin, 110, 20), L(Matter, Odin, 320, 5), L(Shard, Odin, 3, 100));
        var change = new ListingChange(Odin, "Lignum Vitae Log", 5, 1_400, ItemId: Log);
        return MarketTripPrompts.Replan(new TripReplan(Lines, [better], within, Dearer: true, Cap: 14_805, CapApproved: true, Spent: 7_372,
                                                       new HashSet<uint>(), [Odin], change), View());
    }

    [Fact]
    public void The_replan_asks_with_the_worlds_and_the_gil_in_the_title_and_short_buttons()
    {
        var p = Replan();
        p.Check();
        Assert.Equal($"Mid-trip: visit 2 more worlds for 524 gil more?", p.Title.Plain);
        Assert.Equal($"The Odin listing of 5x Lignum Vitae Log for 1,400 gil is gone.\nThe rest now costs 8,100 gil on Odin.", p.Context?.Plain);
        // The listing's item is a run of its own: its count and icon go before its name.
        Assert.Equal(new PromptCell("Lignum Vitae Log", Log, Count: 5), p.Context!.Runs[1]);
        Assert.Equal(new PromptFact[] { new("Approved", $"14,805 {G}"), new("Spent so far", $"7,372 {G}"), new("Left", $"7,433 {G}") }, p.Facts);
        Assert.Equal("Visit 2 more worlds", p.ApproveLabel);
        Assert.Equal("Stay on Odin", p.DeclineLabel);
        Assert.Null(p.IfApproved);
    }

    [Fact]
    public void The_replan_table_says_when_each_price_was_seen()
    {
        var t = Assert.IsType<PromptTable>(Assert.Single(Replan().Sections));
        Assert.Equal(["Item", "Qty", "Cost", "Seen", "World"], t.Columns.Select(c => c.Name));
        Assert.Equal(["Lignum Vitae Log", "10", $"3,120 {G}", "4 h ago", "Zodiark"], t.Rows[0].Select(c => c.Text));
        Assert.Equal(["Wind Shard", "99", $"297 {G}", "now", "Odin"], t.Rows[3].Select(c => c.Text));
        Assert.Equal(Log, t.Rows[0][0].Item);
        Assert.Equal(["Total", "", $"7,957 {G}", "", ""], t.Total);
        Assert.Equal(MarketTripPrompts.UniversalisNote, t.Note);
    }

    [Fact]
    public void Declining_names_what_the_trip_would_not_buy_by_its_own_rule()
    {
        var p = Replan();
        // 7,433 left: logs 4,000 fit, ore 2,200 fits (6,200), matter 1,600 would pass it and stops, shards 297 still fit.
        Assert.Equal($"buys what fits in the 7,433 {G} left. These won't be bought:", p.IfDeclined);
        Assert.Equal(new[] { new PromptCell("Grade 4 Dark Matter", Matter, Count: 5) }, p.IfDeclinedItems);
        Assert.Equal("5x Grade 4 Dark Matter", p.IfDeclinedItems[0].Plain);
        Assert.Equal("Stay on Odin: buys what fits in the 7,433 ₽ left. These won't be bought:".Replace("₽", G), $"{p.DeclinedLead} {p.IfDeclined}");
    }

    [Fact]
    public void Plans_to_pick_name_only_the_worlds_they_add_and_what_they_save()
    {
        var odin = Plan([], L(Log, Odin, 400, 10));
        var zodiark = Plan([Zodiark], L(Log, Zodiark, 312, 10));
        var both = Plan([Zodiark, Cerberus], L(Log, Zodiark, 300, 5), L(Log, Cerberus, 290, 5));
        Assert.Equal($"Only Odin: 4,000 {G}", MarketTripPrompts.Option(odin, View(), odin));
        Assert.Equal($"Also Zodiark: 3,120 {G} (880 {G} less)", MarketTripPrompts.Option(zodiark, View(), odin));
        Assert.Equal($"Also Zodiark and Cerberus: 2,950 {G} (1,050 {G} less)", MarketTripPrompts.Option(both, View(), odin));
    }

    [Fact]
    public void Plans_to_pick_line_up_as_table_rows_however_many_worlds_they_add()
    {
        var odin = Plan([], L(Log, Odin, 400, 10), L(Ore, Odin, 150, 18));
        var zodiark = Plan([Zodiark], L(Log, Zodiark, 312, 10), L(Ore, Odin, 150, 18));
        var four = Plan([Zodiark, Cerberus, 90, 91], L(Log, Zodiark, 300, 10), L(Ore, Cerberus, 100, 20));
        WorldNames[90] = "Lich";
        WorldNames[91] = "Shiva";
        var c = MarketTripPrompts.Plans(MarketTripPrompts.HowMany(View()), [odin, zodiark, four], o => o.ExtraWorlds, View());
        Assert.Equal("How many worlds besides Odin?", c.Label);
        new ApprovalPrompt { Title = "x", Choices = [c] }.Check();
        // How many worlds and how old the prices are, not which worlds: their names show on hover.
        Assert.Equal(["Worlds", "Cost", "Saves", "Seen"], c.Columns!.Select(x => x.Name));
        Assert.Equal(["0", $"6,700 {G}", "", "now"], c.Rows![0]);
        Assert.Equal(["1", $"5,820 {G}", $"880 {G}", "4 h ago"], c.Rows[1]);
        Assert.Equal(["4", $"5,000 {G}", $"1,700 {G}", "7 h ago"], c.Rows[2]);
        Assert.Equal([null, "Zodiark", "Zodiark, Cerberus, Lich and Shiva"], c.Hints!);
        Assert.Equal($"Also Zodiark: 5,820 {G} (880 {G} less)", c.Options[1]);
    }

    [Fact]
    public void Without_an_approved_cap_the_window_shows_no_approved_gil()
    {
        var within = Plan([], L(Log, Odin, 400, 10));
        var better = Plan([Zodiark], L(Log, Zodiark, 300, 10));
        var r = MarketTripPrompts.Replan(new TripReplan([Lines[0]], [better], within, Dearer: false, Cap: long.MaxValue, CapApproved: false, Spent: 0,
                                                        new HashSet<uint>(), [Odin], null), View());
        Assert.Equal(new[] { new PromptFact("Spent so far", $"0 {G}") }, r.Facts);
        Assert.Equal("Mid-trip: also visit Zodiark?", r.Title.Plain);
        Assert.Equal($"Other worlds have the rest for 1,000 gil less.", r.Context?.Plain);
        Assert.Empty(r.IfDeclinedItems);
    }
}

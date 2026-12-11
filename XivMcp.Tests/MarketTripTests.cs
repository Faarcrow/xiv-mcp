using XivMcp.Shops;

namespace XivMcp.Tests;

public class MarketTripTests(ITestOutputHelper output)
{
    private const uint Home = 33, Other = 40, Third = 41, Fourth = 42;
    private const uint Fish = 5000, Crystal = 2, Dye = 6000;
    private static ulong nextId = 1;

    private static TripListing L(uint world, uint price, uint quantity, uint item = Fish, bool hq = false) =>
        new(item, world, nextId++, price, quantity, (uint)(price * quantity * 5 / 100), hq);

    /// <summary>A trip; by default any saving is worth a world (worldCost 0), so the structure tests don't depend on the amount.</summary>
    private static MarketTrip Trip(IEnumerable<TripNeed> needs, IEnumerable<TripListing> listings, long worldCost = 0,
                                   uint baseWorld = Home, uint current = Home, IEnumerable<uint>? excluded = null, IEnumerable<uint>? allowed = null) =>
        new(needs.ToList(), listings.ToList(), baseWorld, current, (excluded ?? []).ToHashSet(), worldCost, allowed?.ToHashSet());

    private static TripNeed Need(int wanted, int max = 1_000_000, uint item = Fish, bool? hq = null) => new(item, wanted, max, hq);

    // ------------------------------------------------------------------ extras

    [Fact]
    public void Only_a_stack_bigger_than_needed_is_refused_unless_extras_are_fine()
    {
        // 2026-12-05: 1 Growth Formula Kappa wanted under 2,500, only a stack of 2 at 1,999 listed: 4,197 with tax for the 1 wanted.
        var listings = new[] { L(Other, 1999, 2) };
        Assert.Equal(1, Trip([Need(1, max: 2500)], listings).Best().Missing);
        var withExtras = Trip([new TripNeed(Fish, 1, 2500, null, Extras: true)], listings).Best();
        Assert.Equal(0, withExtras.Missing);
        Assert.Equal(2u, withExtras.Buys.Single().Quantity);
        // Above the limit per unit stays refused, extras or not.
        Assert.Equal(1, Trip([new TripNeed(Fish, 1, 1900, null, Extras: true)], listings).Best().Missing);
    }

    [Fact]
    public void The_message_names_the_cheapest_cover_not_the_cheapest_unit_price()
    {
        var stack = MarketPurchase.OverLimit(1, 2500, [L(Other, 1999, 2)], w => w == Other ? "Zodiark" : "?");
        Assert.Equal("only as a stack of 2 at 1,999 gil on Zodiark: 4,197 gil with tax for the 1 you want (4,197 each); your limit is 2,500 each " +
                     "('extras' buys it anyway)", stack);
        var dear = MarketPurchase.OverLimit(3, 100, [L(Home, 150, 2), L(Other, 160, 1)], w => w == Home ? "Odin" : "Zodiark");
        Assert.StartsWith("the cheapest 3 cost", dear);
        // Already allowing spares, or a stack above the limit per unit: no hint that extras would help.
        Assert.DoesNotContain("extras", MarketPurchase.OverLimit(1, 2500, [L(Other, 1999, 2)], _ => "Zodiark", extras: true));
        Assert.DoesNotContain("extras", MarketPurchase.OverLimit(1, 1900, [L(Other, 1999, 2)], _ => "Zodiark"));
        // Cheap enough in the region: the worlds were the problem, not the price.
        Assert.StartsWith("within your limit only on worlds", MarketPurchase.OverLimit(2, 100, [L(Other, 90, 2)], _ => "Zodiark"));
        Assert.Equal("nobody sells it in your region right now", MarketPurchase.OverLimit(1, 100, [], _ => ""));
        Assert.StartsWith("only 1 are listed", MarketPurchase.OverLimit(4, 100, [L(Home, 150, 1)], _ => "Odin"));
    }

    [Theory]
    [InlineData(502, 0, true, 1)]
    [InlineData(null, 1, true, 3)]
    [InlineData(503, 2, false, 0)]
    [InlineData(400, 0, false, 1)]
    public void Universalis_is_asked_again_after_a_server_error_or_no_answer(int? status, int attempt, bool again, int seconds)
    {
        Assert.Equal(again, UniversalisRetry.Again(status, attempt, out var pause));
        if (again) Assert.Equal(TimeSpan.FromSeconds(seconds), pause);
    }

    // ------------------------------------------------------------------ StackCover

    [Fact]
    public void Stack_cover_finds_the_cheapest_whole_listings_for_the_wanted_units()
    {
        // 5 wanted: a 3-stack at 20 and a 2-stack at 10 (80) beat the 5-stack at 100 (500) and 2 at 10 + 3 at 50 (170).
        var listings = new (long, long)[] { (3, 60), (5, 500), (2, 20), (3, 150) };
        var chosen = StackCover.Choose(listings, 5, (u, _) => true);
        Assert.Equal([0, 2], chosen);
    }

    [Fact]
    public void Stack_cover_keeps_the_most_units_the_filter_allows()
    {
        var listings = new (long, long)[] { (2, 100), (2, 400) };
        // At most 100 gil per unit: the second listing would make 4 units for 500, more than 400.
        var chosen = StackCover.Choose(listings, 4, (u, g) => g <= u * 100L);
        Assert.Equal([0], chosen);
    }

    [Fact]
    public void Stack_cover_matches_trying_every_combination()
    {
        // Small random cases against brute force: most units the per-unit limit allows, then least gil.
        var random = new Random(4242);
        for (var round = 0; round < 400; round++)
        {
            var n = random.Next(1, 11);
            var wanted = random.Next(1, 40);
            var limit = random.Next(5, 60);
            var listings = Enumerable.Range(0, n).Select(_ =>
            {
                var q = (long)random.Next(1, 30);
                return (q, q * random.Next(1, 70) + random.Next(0, 5));
            }).ToArray();
            bool Allowed(int u, long g) => g <= MarketPurchase.WithTax((long)Math.Min(u, wanted) * limit);
            var bestUnits = -1;
            var bestGil = long.MaxValue;
            for (var m = 0; m < 1 << n; m++)
            {
                long units = 0, gil = 0;
                for (var i = 0; i < n; i++)
                    if ((m & (1 << i)) != 0) { units += listings[i].Item1; gil += listings[i].Item2; }
                var u = (int)Math.Min(wanted, units);
                if (!Allowed(u, gil)) continue;
                if (u > bestUnits || (u == bestUnits && gil < bestGil)) { bestUnits = u; bestGil = gil; }
            }
            long work = 0;
            var pick = StackCover.Solve(listings, wanted, Allowed, ref work);
            Assert.Equal((bestUnits, bestGil), (pick.Units, pick.Gil));
            Assert.Equal((bestUnits, bestGil), StackCover.Value(listings, wanted, Allowed, ref work));
            Assert.Equal(pick.Gil, pick.Listings.Sum(i => listings[i].Item2));
        }
    }

    [Fact]
    public void Stack_cover_matches_an_exact_programme_on_long_lists()
    {
        // Up to 40 listings, so the quick bound's core (more than 20) is checked too; the oracle is the plain 0/1 programme over
        // units counted up to wanted: the least gil for each count, then the most units the price limit allows.
        var random = new Random(9001);
        for (var round = 0; round < 300; round++)
        {
            var n = random.Next(1, 41);
            var wanted = random.Next(1, 400);
            var limit = random.Next(5, 60);
            var flat = round % 2 == 0; // crystal-like: nearly the same gil per unit everywhere
            var listings = Enumerable.Range(0, n).Select(_ =>
            {
                var q = (long)random.Next(1, flat ? 200 : 40);
                return (q, q * (flat ? random.Next(28, 32) : random.Next(1, 70)) + random.Next(0, 5));
            }).ToArray();
            bool Allowed(int u, long g) => g <= MarketPurchase.WithTax((long)Math.Min(u, wanted) * limit);
            var least = Enumerable.Repeat(long.MaxValue, wanted + 1).ToArray();
            least[0] = 0;
            foreach (var (q, c) in listings)
                for (var u = wanted; u >= 0; u--)
                    if (least[u] != long.MaxValue)
                    {
                        var to = (int)Math.Min(wanted, u + q);
                        least[to] = Math.Min(least[to], least[u] + c);
                    }
            var units = Enumerable.Range(0, wanted + 1).Last(u => least[u] != long.MaxValue && Allowed(u, least[u]));
            long work = 0;
            var pick = StackCover.Solve(listings, wanted, Allowed, ref work);
            Assert.Equal((units, least[units]), (pick.Units, pick.Gil));
            Assert.Equal((units, least[units]), StackCover.Value(listings, wanted, Allowed, ref work));
        }
    }

    // ------------------------------------------------------------------ Real examples

    [Fact]
    public void A_dearer_smaller_stack_on_another_world_beats_a_big_stack_at_home()
    {
        // 5 wanted, at most 250 each. Home: only stacks of 10 at 100 (1,050 with tax). Other: a stack of 6 at 110 (693).
        var trip = Trip([Need(5, max: 250)], [L(Home, 100, 10), L(Other, 110, 6)]);
        var options = trip.Options();
        Assert.Equal(2, options.Count);
        Assert.Empty(options[0].ExtraWorlds);
        Assert.Equal(0, options[0].Missing);
        Assert.Equal(1050, options[0].Gil);
        Assert.Equal([Other], options[1].ExtraWorlds);
        Assert.Equal(693, options[1].Gil);
    }

    [Fact]
    public void With_a_limit_of_150_home_alone_is_too_dear_and_the_other_world_fits()
    {
        // 5 at most 150 each: 788 with tax. Home's 1,050 is over it, so home alone buys nothing.
        var trip = Trip([Need(5, max: 150)], [L(Home, 100, 10), L(Other, 110, 6)]);
        var options = trip.Options();
        Assert.Equal(5, options[0].Missing);
        Assert.Equal(0, options[^1].Missing);
    }

    [Fact]
    public void Stacks_from_two_worlds_make_the_cheapest_five()
    {
        // World A: 3 at 20, 5 at 100. World B: 2 at 10, 3 at 50. Home: nothing.
        var trip = Trip([Need(5)], [L(Other, 20, 3), L(Other, 100, 5), L(Third, 10, 2), L(Third, 50, 3)]);
        var best = trip.Best();
        Assert.Equal([Other, Third], best.ExtraWorlds);
        Assert.Equal(0, best.Missing);
        Assert.Equal([3u, 2u], best.Buys.Select(b => b.Quantity).OrderDescending().ToArray());
        Assert.Equal(60 + 3 + 20 + 1, best.Gil);
    }

    [Fact]
    public void Two_worlds_that_only_pay_off_together_are_found()
    {
        // Neither world alone has 5; together they do.
        var trip = Trip([Need(5)], [L(Other, 20, 3), L(Third, 10, 2)]);
        var best = trip.Best();
        Assert.Equal([Other, Third], best.ExtraWorlds);
        Assert.Equal(0, best.Missing);
    }

    // ------------------------------------------------------------------ the gil a world must save

    [Fact]
    public void A_world_saving_less_than_the_world_cost_is_not_visited()
    {
        // 10 at 100 at home (1,050), at 96 elsewhere (1,008): 42 gil saved, the player wants 1,000.
        var trip = Trip([Need(10)], [L(Home, 100, 10), L(Other, 96, 10)], worldCost: 1000);
        var options = trip.Options();
        Assert.Single(options);
        Assert.Empty(options[0].ExtraWorlds);
    }

    [Fact]
    public void A_world_saving_more_than_the_world_cost_is_visited()
    {
        // 10,500 at home, 8,400 elsewhere: 2,100 saved.
        var trip = Trip([Need(10)], [L(Home, 1000, 10), L(Other, 800, 10)], worldCost: 1000);
        Assert.Equal([Other], trip.Best().ExtraWorlds);
    }

    [Fact]
    public void Savings_on_several_items_add_up()
    {
        // Five items, each 300 gil cheaper on Other (1,500 in all): worth a 1,000 gil trip though no item alone is.
        var needs = Enumerable.Range(0, 5).Select(i => Need(1, item: (uint)(8000 + i))).ToList();
        var listings = needs.SelectMany(n => new[] { L(Home, 1000, 1, n.ItemId), L(Other, 700, 1, n.ItemId) }).ToList();
        var best = Trip(needs, listings, worldCost: 1000).Best();
        Assert.Equal([Other], best.ExtraWorlds);
        Assert.All(best.Buys, b => Assert.Equal(Other, b.World));
    }

    [Fact]
    public void At_zero_any_saving_is_worth_it()
    {
        var trip = Trip([Need(10)], [L(Home, 100, 10), L(Other, 99, 10)], worldCost: 0);
        Assert.Equal([Other], trip.Best().ExtraWorlds);
    }

    [Fact]
    public void Once_a_world_is_visited_items_with_a_small_saving_are_bought_there_too()
    {
        // The fish saves 210 on Other (worth a 100 gil trip); the dye only 21, but the trip goes there anyway.
        var trip = Trip([Need(10, item: Fish), Need(10, item: Dye)],
                        [L(Home, 100, 10, Fish), L(Other, 80, 10, Fish), L(Home, 100, 10, Dye), L(Other, 98, 10, Dye)], worldCost: 100);
        var best = trip.Best();
        Assert.Equal([Other], best.ExtraWorlds);
        Assert.All(best.Buys, b => Assert.Equal(Other, b.World));
    }

    [Fact]
    public void A_world_that_only_adds_a_small_saving_to_a_trip_is_left_out()
    {
        // Other saves 2,100 on the fish; Third would save 52 more on the dye: not worth another 100 gil world.
        var trip = Trip([Need(10, item: Fish), Need(10, item: Dye)],
                        [L(Home, 1000, 10, Fish), L(Other, 800, 10, Fish), L(Home, 100, 10, Dye), L(Other, 100, 10, Dye), L(Third, 95, 10, Dye)],
                        worldCost: 100);
        var options = trip.Options();
        Assert.Equal([Other], options[^1].ExtraWorlds);
        Assert.DoesNotContain(options, o => o.ExtraWorlds.Count == 2);
    }

    [Fact]
    public void An_item_home_cannot_sell_makes_a_world_that_can_worth_it()
    {
        // Missing units outweigh any amount of gil.
        var trip = Trip([Need(3)], [L(Other, 10, 3)], worldCost: 1_000_000);
        Assert.Equal([Other], trip.Best().ExtraWorlds);
        Assert.Equal(0, trip.Best().Missing);
    }

    // ------------------------------------------------------------------ limits

    [Fact]
    public void Listings_above_the_price_limit_are_never_bought()
    {
        var trip = Trip([Need(5, max: 50)], [L(Other, 51, 5), L(Home, 40, 2)]);
        var best = trip.Best();
        Assert.Empty(best.ExtraWorlds);
        Assert.Equal(3, best.Missing);
    }

    [Fact]
    public void Hq_only_takes_hq_listings()
    {
        var trip = Trip([Need(2, hq: true)], [L(Home, 10, 2, hq: false), L(Other, 50, 2, hq: true)]);
        var best = trip.Best();
        Assert.Equal([Other], best.ExtraWorlds);
        Assert.All(best.Buys, b => Assert.True(b.Hq));
    }

    [Fact]
    public void Excluded_worlds_are_never_planned_again()
    {
        var trip = Trip([Need(5)], [L(Other, 1, 5), L(Third, 50, 5)], excluded: [Other]);
        Assert.Equal([Third], trip.Best().ExtraWorlds);
    }

    [Fact]
    public void Allowed_worlds_limit_the_extra_ones()
    {
        var trip = Trip([Need(5)], [L(Other, 1, 5), L(Third, 50, 5)], allowed: [Third]);
        Assert.Equal([Third], trip.Best().ExtraWorlds);
    }

    [Fact]
    public void The_world_the_character_is_on_is_free()
    {
        // Starting on Other (base Home): Other's cheap listing is bought without counting as an extra world.
        var trip = Trip([Need(5)], [L(Home, 100, 5), L(Other, 50, 5)], current: Other);
        var options = trip.Options();
        Assert.Single(options);
        Assert.Empty(options[0].ExtraWorlds);
        Assert.Equal(Other, options[0].Buys.Single().World);
    }

    [Fact]
    public void Re_planning_after_a_listing_vanished_takes_the_next_best()
    {
        // The trip planned A's 3-stack and B's 2-stack; on B, the 2-stack was gone: the 2 still needed come from B's 3-stack or home.
        var b3 = L(Third, 50, 3);
        var trip = Trip([Need(2, max: 100)], [b3, L(Home, 90, 2)], current: Third, excluded: [Other]);
        var best = trip.Best();
        Assert.Equal(0, best.Missing);
        Assert.Equal(b3.Id, best.Buys.Single().Id); // 157 for 3 beats 189 for 2
    }

    [Fact]
    public void Re_planning_several_times_in_one_trip_never_goes_back()
    {
        // Other is cheapest and stays cheapest in the data: only 'excluded' keeps the trip from going back there.
        var listings = new List<TripListing> { L(Other, 10, 5), L(Third, 12, 5), L(Fourth, 14, 5), L(Home, 30, 5) };
        // On Third, after Other: the planner never offers Other again.
        var second = Trip([Need(5)], listings.Where(l => l.World != Third), current: Third, excluded: [Other]);
        Assert.DoesNotContain(second.Options(), o => o.ExtraWorlds.Contains(Other));
        Assert.Equal([Fourth], second.Best().ExtraWorlds);
        // On Fourth, after Other and Third: home is what is left.
        var third = Trip([Need(5)], listings.Where(l => l.World != Fourth), current: Fourth, excluded: [Other, Third]);
        Assert.Empty(third.Best().ExtraWorlds);
        Assert.Equal(Home, third.Best().Buys.Single().World);
    }

    [Fact]
    public void A_plan_found_when_the_budget_ran_out_is_still_offered()
    {
        // No world alone gets everything; the two together do. With no budget left the search for 2 worlds never runs, but the
        // plan the best purchase over every world uses (both) is found anyway and must be offered.
        var trip = new MarketTrip([Need(1, item: Fish), Need(1, item: Dye)], [L(Other, 10, 1, Fish), L(Third, 10, 1, Dye)],
                                  Home, Home, new HashSet<uint>(), 0, null, budget: 0);
        Assert.Equal(0, trip.Best().Missing);
        Assert.Equal([Other, Third], trip.Best().ExtraWorlds);
        Assert.False(trip.Exact);
    }

    [Fact]
    public void Options_go_from_fewest_worlds_to_cheapest()
    {
        var trip = Trip([Need(10, item: Fish), Need(10, item: Dye)],
                        [L(Home, 100, 10, Fish), L(Home, 100, 10, Dye), L(Other, 50, 10, Fish), L(Third, 50, 10, Dye)]);
        var options = trip.Options();
        Assert.Equal([0, 1, 2], options.Select(o => o.ExtraWorlds.Count).ToArray());
        Assert.True(options[0].Gil > options[1].Gil && options[1].Gil > options[2].Gil);
    }

    [Fact]
    public void The_options_match_trying_every_set_of_worlds()
    {
        var random = new Random(77);
        for (var round = 0; round < 80; round++)
        {
            var worlds = new uint[] { Home, Other, Third, Fourth, 43, 44, 45 };
            var worldCost = new long[] { 0, 30, 150, 1000 }[round % 4];
            var needs = Enumerable.Range(0, random.Next(1, 4)).Select(i => Need(random.Next(1, 25), max: 60, item: (uint)(7000 + i))).ToList();
            var listings = new List<TripListing>();
            foreach (var need in needs)
                foreach (var w in worlds)
                    for (var n = random.Next(0, 4); n > 0; n--)
                        listings.Add(L(w, (uint)random.Next(10, 70), (uint)random.Next(1, 15), need.ItemId));
            var trip = Trip(needs, listings, worldCost: worldCost);
            var options = trip.Options();
            Assert.True(trip.Exact);

            // Brute force: every set of the other worlds, worth = (missing units, gil + the world cost per world).
            var others = worlds.Skip(1).ToArray();
            (long Missing, long Gil) Come(IEnumerable<uint> set)
            {
                long missing = 0, gil = 0;
                foreach (var need in needs)
                {
                    var pool = listings.Where(l => l.ItemId == need.ItemId && (l.World == Home || set.Contains(l.World)) && l.UnitPrice <= need.MaxUnitPrice).ToList();
                    long work = 0;
                    var pick = StackCover.Solve(pool.Select(l => ((long)l.Quantity, l.Cost)).ToList(), need.Wanted,
                                                (u, g) => g <= MarketPurchase.WithTax((long)Math.Min(u, need.Wanted) * need.MaxUnitPrice), ref work);
                    missing += need.Wanted - pick.Units;
                    gil += pick.Gil;
                }
                return (missing, gil);
            }
            var sets = Enumerable.Range(0, 1 << others.Length).Select(m => others.Where((_, i) => (m & (1 << i)) != 0).ToArray())
                                 .Select(s => (Size: s.Length, Come: Come(s))).ToList();
            (long, long) Worth((int Size, (long Missing, long Gil) Come) s) => (s.Come.Missing, s.Come.Gil + worldCost * s.Size);
            // The plans: the best with 0 to 3 extra worlds, and the best of all (fewest worlds on a tie).
            var plans = sets.Where(s => s.Size <= MarketTrip.ExactWorlds).GroupBy(s => s.Size).Select(g => g.MinBy(s => s.Come)).ToList();
            var bestOfAll = sets.OrderBy(Worth).ThenBy(s => s.Size).First();
            if (bestOfAll.Size > MarketTrip.ExactWorlds) plans.Add(bestOfAll);
            var expected = new List<(int Size, (long, long) Worth)>();
            (long, long) shown = (long.MaxValue, long.MaxValue);
            foreach (var plan in plans.OrderBy(p => p.Size))
            {
                if (Worth(plan).CompareTo(shown) >= 0) continue;
                shown = Worth(plan);
                expected.Add((plan.Size, plan.Come));
            }
            Assert.Equal(expected.Select(e => e.Size), options.Select(o => o.ExtraWorlds.Count));
            Assert.Equal(expected.Select(e => e.Worth), options.Select(o => ((long)o.Missing, o.Gil)));
            // Each shown plan is what it says, and each of its extra worlds pays its cost: without it the plan does worse.
            foreach (var o in options)
            {
                Assert.Equal(((long)o.Missing, o.Gil), Come(o.ExtraWorlds));
                foreach (var w in o.ExtraWorlds)
                {
                    var (m0, g0) = Come(o.ExtraWorlds.Where(x => x != w));
                    Assert.True(m0 > o.Missing || (m0 == o.Missing && g0 - o.Gil > worldCost), $"round {round}: {w} does not pay its {worldCost} in {string.Join(",", o.ExtraWorlds)}");
                }
            }
        }
    }

    // ------------------------------------------------------------------ size

    [Fact]
    public void A_search_of_cheap_steps_still_stops_within_the_budget()
    {
        // Each of 22 items is cheaper on its own world by just over the world cost: every set of worlds is worth looking at and
        // each one is quick (no stack programme to speak of). Found in review: the search went through all 4 million sets.
        var needs = Enumerable.Range(0, 22).Select(i => Need(1, item: (uint)(9000 + i))).ToList();
        var listings = needs.SelectMany((n, i) => new[] { L(Home, 2000, 1, n.ItemId), L((uint)(500 + i), 900, 1, n.ItemId) }).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var trip = Trip(needs, listings, worldCost: 1000);
        var best = trip.Best();
        output.WriteLine($"22 one-item worlds: {watch.ElapsedMilliseconds} ms, {trip.Work:N0} work, {trip.Sets:N0} sets, {(trip.Exact ? "exact" : "best found")}");
        Assert.True(trip.Work < MarketTrip.Budget * 2, $"Work {trip.Work:N0}");
        // Every world saves 1,155 gil (2,100 - 945) for a 1,000 gil trip: the best plan visits them all.
        Assert.Equal(22, best.ExtraWorlds.Count);
    }

    /// <summary>
    /// The worst realistic case: every world of a region (16 in Europe, 32 in North America and Japan), 20 items, quantities up to 999 plus crystals at 9,999, 50 listings per
    /// world and item, prices spread so many worlds pay off, crystals at a few gil each (nearly the same gil per unit everywhere, the
    /// hardest case for the stack programme). CI bounds the work, not the time (machines differ).
    /// </summary>
    [Theory]
    [InlineData(16, 1000)]
    [InlineData(16, 0)]
    [InlineData(32, 1000)]
    [InlineData(32, 0)]
    public void A_whole_region_with_a_long_list_stays_within_bounds(int worldCount, long worldCost)
    {
        var random = new Random(20261203);
        var worlds = Enumerable.Range(0, worldCount).Select(i => (uint)(400 + i)).ToArray();
        var needs = new List<TripNeed>();
        var listings = new List<TripListing>();
        for (var item = 0; item < 20; item++)
        {
            var id = (uint)(10_000 + item);
            var wanted = item == 0 ? 9_999 : item switch { < 5 => 999, < 10 => 99, _ => random.Next(1, 20) };
            var basePrice = item == 0 ? 3 : random.Next(50, 5000);
            needs.Add(new TripNeed(id, wanted, basePrice * 2, null));
            foreach (var w in worlds)
            {
                var worldFactor = 0.7 + random.NextDouble() * 0.6;
                for (var n = 0; n < 50; n++)
                {
                    var price = (uint)Math.Max(1, basePrice * worldFactor * (1 + n * 0.02 + random.NextDouble() * 0.05));
                    var quantity = (uint)(wanted >= 999 ? random.Next(1, 1000) : random.Next(1, 100));
                    listings.Add(new TripListing(id, w, nextId++, price, quantity, (uint)(price * quantity * 5 / 100), random.Next(4) == 0));
                }
            }
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var trip = new MarketTrip(needs, listings, worlds[0], worlds[0], new HashSet<uint>(), worldCost);
        var options = trip.Options();
        watch.Stop();
        output.WriteLine($"{worldCount} worlds, {worldCost} gil: {watch.ElapsedMilliseconds} ms, {trip.Work:N0} work, {trip.Sets:N0} sets, {options.Count} options, best {options[^1].ExtraWorlds.Count} extra, {(trip.Exact ? "exact" : "best found")}");
        Assert.NotEmpty(options);
        Assert.Equal(0, options[^1].Missing);
        // Europe's 16 worlds are planned exactly within the budget. Past it the search stops with the best plans found; the first
        // plan of all (the worlds the best purchase over all of them uses, less those that don't pay) is worked out in full even past
        // it, as the plans offered rely on it, so the work can run over by that much. Measured 2026-12-04 on the player's desktop:
        // 16 worlds 0.3 to 0.6 s, exact; 32 worlds about 1.2 s.
        if (worldCount <= 16) Assert.True(trip.Exact, $"Work {trip.Work:N0}");
        Assert.True(trip.Work < MarketTrip.Budget * 2, $"Work {trip.Work:N0}");
    }
}

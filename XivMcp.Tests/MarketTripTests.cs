using XivMcp.Shops;

namespace XivMcp.Tests;

public class MarketTripTests
{
    private const uint Home = 33, Other = 40, Third = 41, Fourth = 42;
    private const uint Fish = 5000, Crystal = 2, Dye = 6000;
    private static ulong nextId = 1;

    private static TripListing L(uint world, uint price, uint quantity, uint item = Fish, bool hq = false) =>
        new(item, world, nextId++, price, quantity, (uint)(price * quantity * 5 / 100), hq);

    private static MarketTrip Trip(IEnumerable<TripNeed> needs, IEnumerable<TripListing> listings, double threshold = 0.05,
                                   uint baseWorld = Home, uint current = Home, IEnumerable<uint>? excluded = null, IEnumerable<uint>? allowed = null) =>
        new(needs.ToList(), listings.ToList(), baseWorld, current, (excluded ?? []).ToHashSet(), threshold, allowed?.ToHashSet());

    private static TripNeed Need(int wanted, int max = 1_000_000, uint item = Fish, bool? hq = null) => new(item, wanted, max, hq);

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
    public void Market_purchase_cheapest_still_matches_the_old_cases()
    {
        // From MarketPurchaseTests, through the new frontier.
        var offers = new[] { new MarketOffer(1, 1897, 96, 0), new MarketOffer(2, 1998, 35, 0), new MarketOffer(3, 2000, 2, 0), new MarketOffer(4, 2000, 2, 0) };
        var chosen = MarketPurchase.Cheapest(offers, 2);
        Assert.Single(chosen);
        Assert.Equal(2u, chosen[0].Quantity);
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
        // 5 at most 150 each: 787 with tax. Home's 1,050 is over it, so home alone buys nothing.
        var trip = Trip([Need(5, max: 150)], [L(Home, 100, 10), L(Other, 110, 6)]);
        var options = trip.Options();
        Assert.Equal(5, options[0].Missing);
        Assert.Equal(0, options[^1].Missing);
    }

    [Fact]
    public void Stacks_from_two_worlds_make_the_cheapest_five()
    {
        // World A: 3 at 20, 5 at 100. World B: 2 at 10, 3 at 50. Home: nothing.
        var trip = Trip([Need(5)], [L(Other, 20, 3), L(Other, 100, 5), L(Third, 10, 2), L(Third, 50, 3)], threshold: 0.05);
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

    // ------------------------------------------------------------------ the threshold

    [Fact]
    public void A_world_saving_less_than_the_threshold_is_not_visited()
    {
        // 4% cheaper elsewhere, threshold 5%: home only.
        var trip = Trip([Need(10)], [L(Home, 100, 10), L(Other, 96, 10)]);
        var options = trip.Options();
        Assert.Single(options);
        Assert.Empty(options[0].ExtraWorlds);
    }

    [Fact]
    public void At_zero_threshold_any_saving_is_worth_it()
    {
        var trip = Trip([Need(10)], [L(Home, 100, 10), L(Other, 99, 10)], threshold: 0);
        Assert.Equal([Other], trip.Best().ExtraWorlds);
    }

    [Fact]
    public void Once_a_world_is_visited_items_with_a_small_saving_are_bought_there_too()
    {
        // Item A is 20% cheaper on Other (worth it); item B only 2% cheaper there, but the trip goes anyway.
        var trip = Trip([Need(10, item: Fish), Need(10, item: Dye)],
                        [L(Home, 100, 10, Fish), L(Other, 80, 10, Fish), L(Home, 100, 10, Dye), L(Other, 98, 10, Dye)]);
        var best = trip.Best();
        Assert.Equal([Other], best.ExtraWorlds);
        Assert.All(best.Buys, b => Assert.Equal(Other, b.World));
    }

    [Fact]
    public void A_world_that_only_adds_a_small_saving_to_a_trip_is_left_out()
    {
        // Other saves 20% on the fish; Third would save 1% more on it. With threshold 5%, Third is not worth it.
        var trip = Trip([Need(10)], [L(Home, 100, 10), L(Other, 80, 10), L(Third, 79, 10)], threshold: 0.05);
        var options = trip.Options();
        Assert.Equal([Third], options[^1].ExtraWorlds); // Third alone is cheapest and worth it vs home
        Assert.DoesNotContain(options, o => o.ExtraWorlds.Count == 2);
    }

    [Fact]
    public void An_item_home_cannot_sell_makes_a_world_that_can_worth_it()
    {
        var trip = Trip([Need(3)], [L(Other, 1000, 3)], threshold: 0.5);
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
        var listings = new List<TripListing> { L(Other, 10, 5), L(Third, 12, 5), L(Fourth, 14, 5), L(Home, 30, 5) };
        // On Other: its listing vanished. Then on Third: vanished too. Each time the planner only offers worlds still ahead.
        var first = Trip([Need(5)], listings.Where(l => l.World != Other), current: Other);
        Assert.Equal([Third], first.Best().ExtraWorlds);
        var second = Trip([Need(5)], listings.Where(l => l.World is not Other and not Third), current: Third, excluded: [Other]);
        Assert.Equal([Fourth], second.Best().ExtraWorlds);
        var third = Trip([Need(5)], listings.Where(l => l.World == Home), current: Fourth, excluded: [Other, Third]);
        Assert.Empty(third.Best().ExtraWorlds);
        Assert.Equal(0, third.Best().Missing);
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
        for (var round = 0; round < 60; round++)
        {
            var worlds = new uint[] { Home, Other, Third, Fourth, 43, 44 };
            var threshold = round % 3 == 0 ? 0.0 : 0.05;
            var needs = Enumerable.Range(0, random.Next(1, 4)).Select(i => Need(random.Next(1, 25), max: 60, item: (uint)(7000 + i))).ToList();
            var listings = new List<TripListing>();
            foreach (var need in needs)
                foreach (var w in worlds)
                    for (var n = random.Next(0, 4); n > 0; n--)
                        listings.Add(L(w, (uint)random.Next(10, 70), (uint)random.Next(1, 15), need.ItemId));
            var trip = Trip(needs, listings, threshold: threshold);
            var options = trip.Options();

            // Brute force over every set of the other worlds: what it comes to, and whether every world in it is worth it.
            var others = worlds.Skip(1).ToArray();
            (int Missing, long Gil) Come(IEnumerable<uint> set, TripNeed need)
            {
                var pool = listings.Where(l => l.ItemId == need.ItemId && (l.World == Home || set.Contains(l.World)) && l.UnitPrice <= need.MaxUnitPrice).ToList();
                long work = 0;
                var pick = StackCover.Solve(pool.Select(l => ((long)l.Quantity, l.Cost)).ToList(), need.Wanted,
                                            (u, g) => g <= MarketPurchase.WithTax((long)Math.Min(u, need.Wanted) * need.MaxUnitPrice), ref work);
                return (need.Wanted - pick.Units, pick.Gil);
            }
            long Total(IEnumerable<uint> set) => needs.Sum(n => { var (m, g) = Come(set, n); return m * 10_000_000_000_000L + g; });
            bool Worth(uint[] set) => set.All(w => needs.Any(n =>
            {
                var with = Come(set, n);
                var without = Come(set.Where(o => o != w), n);
                return with.Missing < without.Missing || (with.Missing == without.Missing && without.Gil > 0 && with.Gil < (1 - threshold) * without.Gil);
            }));
            var sets = Enumerable.Range(0, 1 << others.Length).Select(m => others.Where((_, i) => (m & (1 << i)) != 0).ToArray()).Where(Worth).ToList();
            var bestPerSize = sets.GroupBy(s => s.Length).ToDictionary(g => g.Key, g => g.Min(Total));

            // Each option is the best of its size, and cheaper than every set with fewer worlds.
            foreach (var option in options)
            {
                var total = option.Missing * 10_000_000_000_000L + option.Gil;
                Assert.Equal(Total(option.ExtraWorlds), total);
                Assert.True(Worth([.. option.ExtraWorlds]), $"round {round}: {string.Join(",", option.ExtraWorlds)} is not worth it");
                if (option.ExtraWorlds.Count <= MarketTrip.ExactWorlds) Assert.Equal(bestPerSize[option.ExtraWorlds.Count], total);
            }
            // No size up to three is missing that would have been cheaper than all fewer.
            var shownBest = long.MaxValue;
            for (var k = 0; k <= MarketTrip.ExactWorlds; k++)
            {
                if (!bestPerSize.TryGetValue(k, out var b) || b >= shownBest) continue;
                Assert.Contains(options, o => o.ExtraWorlds.Count == k);
                shownBest = b;
            }
            // With any saving counting, the last option is the cheapest of all.
            if (threshold == 0) Assert.Equal(bestPerSize.Values.Min(), options[^1].Missing * 10_000_000_000_000L + options[^1].Gil);
        }
    }

    // ------------------------------------------------------------------ size

    /// <summary>
    /// The worst realistic case: every world of a region (16 in Europe, 32 in North America and Japan), 20 items, quantities up to 999 plus crystals at 9,999, 50 listings per
    /// world and item, prices spread so many worlds pay off, crystals at a few gil each (nearly the same gil per unit everywhere, the
    /// hardest case for the stack programme). CI bounds the work, not the time (machines differ).
    /// </summary>
    [Theory]
    [InlineData(16, 0.0)]
    [InlineData(16, 0.05)]
    [InlineData(32, 0.0)]
    [InlineData(32, 0.05)]
    public void A_whole_region_with_a_long_list_stays_within_bounds(int worldCount, double threshold)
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
        var trip = new MarketTrip(needs, listings, worlds[0], worlds[0], new HashSet<uint>(), threshold);
        var options = trip.Options();
        Assert.NotEmpty(options);
        Assert.Equal(0, options[^1].Missing);
        // Measured 2026-12-04: 4.6 to 47.5 million points (16 worlds: 145 to 240 ms, 32 worlds: 0.9 to 1.3 s on the player's desktop).
        Assert.True(trip.Work < 150_000_000, $"Work {trip.Work:N0}");
    }
}

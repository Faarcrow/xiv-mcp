using XivMcp.Deliveries;

namespace XivMcp.Tests;

public class GrandCompanyDeliveryTests
{
    private static readonly Mission Carpenter = new(8, 1001, 1, false, 500, 20_000);
    private static readonly Mission Alchemist = new(14, 1002, 3, true, 600, 30_000);
    private static readonly Mission Miner = new(16, 1003, 5, false, 300, 10_000);
    private static readonly ExpertEntry Hatchet = new(39834, 1, 1, true, 1929);
    private static readonly HashSet<uint> NoGearsets = [];

    private static BagStack Stack(uint item, int quantity, bool hq = false, int slot = 0, bool melded = false, bool collectable = false) =>
        new(item, 0, slot, quantity, hq, melded, collectable);

    [Fact]
    public void Supply_takes_a_high_quality_stack_first_and_provisioning_a_normal_one()
    {
        var nq = Stack(1001, 1, slot: 1);
        var hq = Stack(1001, 1, hq: true, slot: 2);
        Assert.Equal(hq, GrandCompanyDelivery.StackFor(Carpenter, [nq, hq], NoGearsets).Stack);

        var ore = Stack(1003, 5, slot: 3);
        var hqOre = Stack(1003, 5, hq: true, slot: 4);
        Assert.Equal(ore, GrandCompanyDelivery.StackFor(Miner, [hqOre, ore], NoGearsets).Stack);
    }

    [Fact]
    public void The_smallest_stack_holding_the_amount_goes()
    {
        var big = Stack(1003, 99, slot: 1);
        var exact = Stack(1003, 5, slot: 2);
        var small = Stack(1003, 4, slot: 3);
        Assert.Equal(exact, GrandCompanyDelivery.StackFor(Miner, [big, small, exact], NoGearsets).Stack);
    }

    [Fact]
    public void A_mission_says_why_it_cannot_go()
    {
        Assert.Equal("none in your bags", GrandCompanyDelivery.StackFor(Carpenter, [], NoGearsets).Why);
        Assert.Contains("gear set", GrandCompanyDelivery.StackFor(Carpenter, [Stack(1001, 1)], new HashSet<uint> { 1001 }).Why);
        Assert.Contains("materia", GrandCompanyDelivery.StackFor(Carpenter, [Stack(1001, 1, melded: true)], NoGearsets).Why);
        Assert.Contains("materia", GrandCompanyDelivery.StackFor(Carpenter, [Stack(1001, 1, collectable: true)], NoGearsets).Why);
        Assert.Equal("you have 2 of 3 in your bags", GrandCompanyDelivery.StackFor(Alchemist, [Stack(1002, 2)], NoGearsets).Why);
        Assert.Equal("split across stacks",
                     GrandCompanyDelivery.StackFor(Alchemist, [Stack(1002, 2, slot: 1), Stack(1002, 1, slot: 2)], NoGearsets).Why);
        // Sorting never merges NQ with HQ.
        Assert.Equal("split between NQ and HQ",
                     GrandCompanyDelivery.StackFor(Alchemist, [Stack(1002, 2, slot: 1), Stack(1002, 1, hq: true, slot: 2)], NoGearsets).Why);
        // A melded copy is never counted, even when it would make up the amount.
        Assert.Equal("you have 2 of 3 in your bags",
            GrandCompanyDelivery.StackFor(Alchemist, [Stack(1002, 2, slot: 1), Stack(1002, 1, slot: 2, melded: true)], NoGearsets).Why);
    }

    [Fact]
    public void Only_what_is_ready_and_left_counts_as_falling_short()
    {
        // Enough in the bags, in two stacks: ready, and not handed in. None in the bags, or too few: not ready, only reported.
        var plan = GrandCompanyDelivery.Plan([Alchemist, Carpenter, Miner], [Stack(1002, 2, slot: 1), Stack(1002, 1, slot: 2), Stack(1003, 4, slot: 3)], [],
                                             NoGearsets, 0, 90_000);
        Assert.Equal(XivMcp.Mcp.LeftOutCodes.Failed, plan.Left.Single(l => l.ItemId == 1002).Short);
        Assert.Null(plan.Left.Single(l => l.ItemId == 1001).Short);
        Assert.Null(plan.Left.Single(l => l.ItemId == 1003).Short);
    }

    [Fact]
    public void High_quality_doubles_supply_rewards_only()
    {
        Assert.Equal(1000, GrandCompanyDelivery.Doubled(GcTab.Supply, true, 500));
        Assert.Equal(500, GrandCompanyDelivery.Doubled(GcTab.Supply, false, 500));
        Assert.Equal(300, GrandCompanyDelivery.Doubled(GcTab.Provisioning, true, 300));
    }

    [Fact]
    public void Missions_go_by_job_before_expert_items()
    {
        var plan = GrandCompanyDelivery.Plan([Miner, Carpenter], [Stack(1003, 5), Stack(1001, 1, hq: true, slot: 1)], [Hatchet], NoGearsets, 0, 90_000);
        Assert.Equal([GcTab.Supply, GcTab.Provisioning, GcTab.Expert], plan.Fits.Select(h => h.Tab));
        Assert.Equal([1000L, 300L, 1929L], plan.Fits.Select(h => h.Seals));
        Assert.Equal(40_000, plan.Fits[0].Exp);
        Assert.Equal(3229, plan.SealsAfter);
        Assert.Empty(plan.PastCap);
        Assert.Equal(0, plan.SealsLost);
    }

    [Fact]
    public void Whatever_would_pass_the_cap_waits_on_every_tab()
    {
        var second = Hatchet with { Slot = 2 };
        var ring = new ExpertEntry(4549, 0, 7, true, 600);
        // 88,500 + 1,000 (HQ carpenter) = 89,500; the hatchets would pass 90,000, the ring (600) neither: 89,500 + 600 = 90,100.
        var plan = GrandCompanyDelivery.Plan([Carpenter], [Stack(1001, 1, hq: true)], [Hatchet, second, ring], NoGearsets, 88_500, 90_000);
        Assert.Equal([1001u], plan.Fits.Select(h => h.ItemId));
        Assert.Equal([39834u, 39834u, 4549u], plan.PastCap.Select(h => h.ItemId));
        Assert.Equal(89_500 + 1929 + 1929 + 600 - 90_000, plan.SealsLost);

        // A mission past the cap waits too, while a later smaller item still fits.
        var nearCap = GrandCompanyDelivery.Plan([Carpenter], [Stack(1001, 1, hq: true)], [ring], NoGearsets, 89_200, 90_000);
        Assert.Equal([4549u], nearCap.Fits.Select(h => h.ItemId));
        Assert.Equal([1001u], nearCap.PastCap.Select(h => h.ItemId));
        Assert.Equal(89_800 + 1000 - 90_000, nearCap.SealsLost);
    }

    [Fact]
    public void Left_out_missions_and_expert_items_say_why()
    {
        var plan = GrandCompanyDelivery.Plan([Alchemist], [], [Hatchet with { Container = 3500 }], NoGearsets, 0, 90_000);
        Assert.Empty(plan.Fits);
        Assert.Contains(plan.Left, l => l.Tab == GcTab.Supply && l.JobId == 14 && l.Why == "none in your bags");
        Assert.Contains(plan.Left, l => l.Tab == GcTab.Expert && l.Why.Contains("not in the bags"));
    }

    [Fact]
    public void A_tab_reads_only_when_every_row_is_one_mission()
    {
        Mission[] supply = [Carpenter, Alchemist];
        Assert.Equal([Alchemist, Carpenter], GrandCompanyDelivery.Listed(supply, [(1002, 3), (1001, 1)]));
        Assert.Equal([Alchemist], GrandCompanyDelivery.Listed(supply, [(1002, 3)])); // the carpenter's is not listed
        Assert.Null(GrandCompanyDelivery.Listed(supply, [(1002, 2)])); // an amount no mission asks for
        Assert.Null(GrandCompanyDelivery.Listed(supply, [(1002, 3), (1002, 3)]));
        Assert.Null(GrandCompanyDelivery.Listed([Carpenter, Carpenter with { JobId = 9 }], [(1001, 1)])); // two missions, same item and amount
    }

    // The first 0x24 bytes of three entries as the game held them on 2026-12-05 at 17:5x UTC, after 10 of 11 missions were delivered:
    // CRP (Sandteak Cane, delivered), GSM (Bluespirit Star Globe, starred, delivered) and FSH (2 Turali Beaded Lizard, starred, open).
    private const string CrpEntry = "04660000B4820F004803000013000000150000000000000000000100080000004C000000";
    private const string GsmEntry = "6865000070F21A0078060000260000002A00000000000000010001000B0000004A000000";
    private const string FshEntry = "D5AA00004877E500DA0A0000300000003600000000000000010102011200000060000000";

    [Fact]
    public void Missions_are_read_from_the_games_entries()
    {
        var block = new byte[GrandCompanyDelivery.MissionBlockSize];
        Convert.FromHexString(CrpEntry).CopyTo(block, 0);
        Convert.FromHexString(GsmEntry).CopyTo(block, 3 * GrandCompanyDelivery.EntrySize);
        Convert.FromHexString(FshEntry).CopyTo(block, 10 * GrandCompanyDelivery.EntrySize);
        var missions = GrandCompanyDelivery.ReadMissions(block);
        Assert.Equal(
            [
                new Mission(8, 26116, 1, false, 840, 1_016_500, Open: false),
                new Mission(11, 25960, 1, true, 1656, 1_766_000, Open: false),
                new Mission(18, 43733, 2, true, 2778, 15_038_280, Open: true),
            ], missions);
        Assert.Empty(GrandCompanyDelivery.ReadMissions(new byte[GrandCompanyDelivery.MissionBlockSize])); // nothing received yet
    }

    [Fact]
    public void The_mission_day_begins_at_20_utc()
    {
        Assert.Equal(new DateTime(2026, 12, 4, 20, 0, 0), GrandCompanyDelivery.MissionDayStart(new DateTime(2026, 12, 5, 17, 55, 0)));
        Assert.Equal(new DateTime(2026, 12, 5, 20, 0, 0), GrandCompanyDelivery.MissionDayStart(new DateTime(2026, 12, 5, 20, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 5, 20, 0, 0), GrandCompanyDelivery.MissionDayStart(new DateTime(2026, 12, 6, 3, 0, 0)));
    }

    [Fact]
    public void A_mission_row_is_found_by_item_and_amount()
    {
        Assert.Equal(1, GrandCompanyDelivery.RowOf([(1002, 3), (1001, 1)], Carpenter));
        Assert.Equal(-1, GrandCompanyDelivery.RowOf([(1001, 2)], Carpenter));
        Assert.Equal(-1, GrandCompanyDelivery.RowOf([(1001, 1), (1001, 1)], Carpenter));
    }

    [Fact]
    public void After_buying_only_the_approved_items_past_the_cap_go_again()
    {
        var second = Hatchet with { Slot = 2 };
        var first = GrandCompanyDelivery.Plan([Carpenter], [Stack(1001, 1, hq: true)], [Hatchet, second], NoGearsets, 88_500, 90_000);
        Assert.Equal(2, first.PastCap.Count);
        // The carpenter went (89,500), then 3,600 seals spent: both hatchets fit now (85,900 + 3,858); a ring just bought is on the
        // expert tab too and wasn't approved.
        var ring = new ExpertEntry(4549, 0, 7, true, 600);
        var again = GrandCompanyDelivery.Plan([], [], [Hatchet, second, ring], NoGearsets, 85_900, 90_000);
        var (fits, past, missing) = GrandCompanyDelivery.Again(first.PastCap, again);
        Assert.Equal([39834u, 39834u], fits.Select(h => h.ItemId));
        Assert.Empty(past);
        Assert.Empty(missing);

        // Still past the cap (fewer seals spent), and one gone from the list.
        var short_ = GrandCompanyDelivery.Again(first.PastCap, GrandCompanyDelivery.Plan([], [], [Hatchet], NoGearsets, 88_500, 90_000));
        Assert.Empty(short_.Fits);
        Assert.Single(short_.PastCap);
        Assert.Single(short_.Missing);
    }

    [Fact]
    public void The_projection_counts_ready_missions_as_they_are_and_all_of_them_nq_or_hq()
    {
        // 80,785 seals (the 2026-12-11 run): the carpenter ready in HQ (1,000), the alchemist not ready, the miner ready (300; no HQ doubling).
        var p = GrandCompanyDelivery.Project([(Carpenter, true), (Alchemist, null), (Miner, false)], 80_785, 90_000);
        Assert.Equal(80_785 + 1000 + 300, p.AfterReady);
        Assert.Equal(80_785 + 500 + 600 + 300, p.AfterAllNq);
        Assert.Equal(80_785 + 1000 + 1200 + 300, p.AfterAllHq);
        Assert.Equal(0, p.PastCapReady);
        var near = GrandCompanyDelivery.Project([(Carpenter, true), (Alchemist, null)], 89_500, 90_000);
        Assert.Equal(500, near.PastCapReady);
        Assert.Equal(1_700, near.PastCapAllHq);
    }

    [Theory]
    [InlineData("buy:21069", OverflowWay.Buy, 21069u)]
    [InlineData("lose", OverflowWay.Lose, 0u)]
    [InlineData("leave", OverflowWay.Leave, 0u)]
    public void An_overflow_choice_reads_back_as_saved(string saved, OverflowWay way, uint item)
    {
        var choice = OverflowChoice.Parse(saved);
        Assert.Equal(new OverflowChoice(way, item), choice);
        Assert.Equal(saved, choice!.Saved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("buy:")]
    [InlineData("buy:0")]
    [InlineData("always")]
    public void An_unknown_overflow_choice_is_asked_again(string? saved) => Assert.Null(OverflowChoice.Parse(saved));

    [Fact]
    public void Enough_is_bought_to_make_room_for_the_seals_past_the_cap()
    {
        Assert.Equal(8, SealOverflow.ToBuy(1_600, 200));
        Assert.Equal(9, SealOverflow.ToBuy(1_601, 200));
        Assert.Equal(0, SealOverflow.ToBuy(0, 200));
    }

    [Fact]
    public void Overflow_options_are_items_that_sell_within_a_day_by_gil_per_seal_then_items_the_player_keeps()
    {
        SealBuy[] shop =
        [
            new(21800, 200, true, 12, GilEach: 145, SoldADay: 4_902), // Glamour Prism: 0.73 gil a seal, 8 sell in a day
            new(6141, 500, true, 0, GilEach: 330, SoldADay: 92),      // Cordial: 0.66 gil a seal
            new(6662, 1100, true, 0, GilEach: 3_000, SoldADay: 1),    // Eorzean Map: 2.7 gil a seal, but 2 wouldn't sell in a day
            new(5598, 230, true, 0, GilEach: 9, SoldADay: 14),        // Grade 5 Dark Matter: 0.04 gil a seal
            new(1619, 1060, true, 0),                                 // no sales on the home world
            new(21069, 200, false, 40),                               // aetheryte tickets: kept
            new(21072, 200, false, 3_000),                            // ventures: kept
            new(6017, 200, false, 0),                                 // a chocobo issuance: none kept
            new(4567, 1710, false, 2),
            new(4374, 5000, false, 1, Stacks: false),                 // spectacles worn: gear, not used up
        ];
        var options = SealOverflow.Options(shop, 1_600, sellable: 3);
        Assert.Equal([21800u, 6141u, 5598u, 21069u, 21072u, 4567u], options.Select(o => o.ItemId));
    }
}

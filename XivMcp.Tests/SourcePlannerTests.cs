using System.Text.Json.Nodes;
using XivMcp.Planning;

namespace XivMcp.Tests;

/// <summary>The crafting planner's source decisions (S75), on trees from the Grand Company run of 2026-12-11.</summary>
public class SourcePlannerTests
{
    private const uint Rod = 1, Lumber = 2, Log = 3, Ingot = 4, Thighboots = 10, Rubber = 11, Latex = 12, Shard = 13, Glue = 20, Vine = 21, Sap = 22,
                       Whetstone = 30, Chloroschist = 31, Zircon = 40;

    private static ListingFacts L(long qty, long price, string world = "Odin") => new(qty, price, world);

    /// <summary>The rod: 2 lumber (4 logs each, or about 830 a lumber on the market) and an ingot (market, 599).</summary>
    private static Dictionary<uint, ItemFacts> RodTree() => new()
    {
        [Rod] = new(Rod, "Sandteak Fishing Rod", Recipe: new(100, "CRP", 1, [(Lumber, 2), (Ingot, 1)])),
        [Lumber] = new(Lumber, "Sandteak Lumber", Market: [L(1, 821), L(1, 840)], Recipe: new(101, "CRP", 1, [(Log, 4)])),
        [Log] = new(Log, "Sandteak Log", Market: [L(4, 162), L(4, 165), L(99, 150)], Gather: new("BTN", 76, Blocked: "not gathered in this test")),
        [Ingot] = new(Ingot, "Titanbronze Ingot", Market: [L(1, 599)]),
    };

    private static Decision For(SourcePlan plan, uint item) => plan.Decisions.Single(d => d.ItemId == item);

    [Fact]
    public void Buy_first_buys_an_intermediate_under_the_cap_and_cheapest_crafts_it_from_cheaper_logs()
    {
        var gc = SourcePlanner.Plan([(Rod, 1)], RodTree(), PlanPolicy.Preset("grand_company"));
        Assert.Equal(ItemSource.Craft, For(gc, Rod).From.Single().Source);
        Assert.Equal(ItemSource.Market, For(gc, Lumber).From.Single().Source);
        Assert.DoesNotContain(gc.Decisions, d => d.ItemId == Log);

        // 4 logs at 162 (+tax) per lumber is less than 821 (+tax): cheapest crafts the lumber, and the logs are bought.
        var cheapest = SourcePlanner.Plan([(Rod, 1)], RodTree(), PlanPolicy.Preset("cheapest"));
        Assert.Equal(ItemSource.Craft, For(cheapest, Lumber).From.Single().Source);
        Assert.Equal(8, For(cheapest, Log).Needed);
        Assert.True(cheapest.Gil < gc.Gil);
    }

    [Fact]
    public void Over_the_cap_it_crafts_and_says_why_it_did_not_buy()
    {
        // Starch Glue: 6,998 on the market, over 1,000; crafted from Vampire Cup Vine (on a retainer) and Vampire Vine Sap (500).
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Glue] = new(Glue, "Starch Glue", Market: [L(3, 6998)], Recipe: new(200, "ALC", 1, [(Vine, 2), (Sap, 2)])),
            [Vine] = new(Vine, "Vampire Cup Vine", OnRetainers: [("Ada", 2)]),
            [Sap] = new(Sap, "Vampire Vine Sap", Market: [L(1, 499, "Moogle"), L(1, 869, "Spriggan"), L(99, 565)]),
        };
        var plan = SourcePlanner.Plan([(Glue, 1)], facts, PlanPolicy.Preset("grand_company"));
        var glue = For(plan, Glue);
        Assert.Equal(ItemSource.Craft, glue.From.Single().Source);
        Assert.Contains(glue.Considered, c => c.Source == ItemSource.Market && c.Why.Contains("over your cap of 1,000"));
        Assert.Equal(ItemSource.Retainers, For(plan, Vine).From.Single().Source);
        Assert.Equal(("Ada", 2), For(plan, Vine).From.Single().Places!.Single());
        // The two single listings (499 and 869; the stack of 99 would be 565 each for 99), with tax: as bought that day (1,435).
        Assert.Equal((long)Math.Ceiling((499 + 869) * 1.05), For(plan, Sap).Gil);
    }

    [Fact]
    public void A_big_stack_for_a_few_is_over_the_cap()
    {
        // 2026-12-05, the Kappa: a stack of 2 at 1,999 each, 1 wanted, under a 2,500 cap: 3,998 for one is over it.
        var (units, _, why) = SourcePlanner.Cover([L(2, 1999)], 1, 2500);
        Assert.Equal(0, units);
        Assert.Contains("as a stack of 2", why);
        Assert.Equal(1, SourcePlanner.Cover([L(2, 1999), L(1, 2380)], 1, 2500).Units);
    }

    [Fact]
    public void A_recipe_the_job_cannot_open_yet_is_bought_or_named()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Whetstone] = new(Whetstone, "Chloroschist Whetstone", Market: [L(5, 1800)],
                              Recipe: new(300, "GSM", 1, [(Chloroschist, 3)], Blocked: "GSM is level 76: the crafting log page 81-85 opens at level 78.")),
            [Chloroschist] = new(Chloroschist, "Chloroschist", Market: [L(10, 165)]),
        };
        var plan = SourcePlanner.Plan([(Whetstone, 1)], facts, PlanPolicy.Preset("grand_company"));
        var whetstone = For(plan, Whetstone);
        Assert.Equal(1, whetstone.Missing);
        Assert.Contains(whetstone.Considered, c => c.Source == ItemSource.Craft && c.Why.Contains("opens at level 78"));
        Assert.Contains(whetstone.Considered, c => c.Source == ItemSource.Market && c.Why.Contains("over your cap"));
        Assert.Single(plan.Missing);
    }

    [Fact]
    public void The_rubber_a_market_buy_left_out_is_crafted_from_vendor_latex_next_pass()
    {
        // 2026-12-11: Rubber (99 on Zodiark) was in no picked plan, and the Thighboots were lost. The next pass sends it another way.
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Thighboots] = new(Thighboots, "Gliderskin Thighboots of Fending", Recipe: new(400, "LTW", 1, [(Rubber, 1)])),
            [Rubber] = new(Rubber, "Rubber", Market: [L(1, 95, "Zodiark")], Recipe: new(401, "ALC", 1, [(Latex, 1), (Shard, 1)])),
            [Latex] = new(Latex, "Latex", Vendor: 7),
            [Shard] = new(Shard, "Water Shard", InBags: 500, Crystal: true),
        };
        var policy = PlanPolicy.Preset("grand_company");
        var first = SourcePlanner.Plan([(Thighboots, 1)], facts, policy);
        Assert.Equal(ItemSource.Market, For(first, Rubber).From.Single().Source);

        var tried = PlanSteps.Tried(first, null);
        var again = PlanSteps.ParseTried(PlanSteps.TriedJson(tried));
        var second = SourcePlanner.Plan([(Thighboots, 1)], facts, policy with { Excluded = again });
        var rubber = For(second, Rubber);
        Assert.Equal(ItemSource.Craft, rubber.From.Single().Source);
        Assert.Contains(rubber.Considered, c => c.Source == ItemSource.Market && c.Why.StartsWith("tried already"));
        Assert.Equal(7, For(second, Latex).Gil);
        Assert.Equal(1, For(second, Shard).From.Single(p => p.Source == ItemSource.Bags).Quantity);
    }

    [Fact]
    public void Stock_goes_first_and_kept_items_are_left_alone()
    {
        var facts = RodTree();
        facts[Ingot] = facts[Ingot] with { InBags = 1 };
        facts[Lumber] = facts[Lumber] with { OnRetainers = [("Ada", 1)] };
        var plan = SourcePlanner.Plan([(Rod, 1)], facts, PlanPolicy.Preset("grand_company"));
        Assert.Equal(ItemSource.Bags, For(plan, Ingot).From.Single().Source);
        Assert.Equal([ItemSource.Retainers, ItemSource.Market], For(plan, Lumber).From.Select(p => p.Source));

        var kept = SourcePlanner.Plan([(Rod, 1)], facts, PlanPolicy.Preset("grand_company") with { Reserved = new HashSet<uint> { Ingot } });
        Assert.Equal(ItemSource.Market, For(kept, Ingot).From.Single().Source);
        Assert.Contains(For(kept, Ingot).Considered, c => c.Why.StartsWith("kept"));
    }

    [Fact]
    public void A_target_counts_the_bags_and_gathering_stands_in_when_no_gil_is_wanted()
    {
        var facts = new Dictionary<uint, ItemFacts> { [Zircon] = new(Zircon, "Raw Blue Zircon", InBags: 8, Market: [L(28, 3)], Gather: new("MIN", 85)) };
        var plan = SourcePlanner.Plan([(Zircon, 20)], facts, PlanPolicy.Preset("no_gil"));
        var zircon = For(plan, Zircon);
        Assert.Equal(12, zircon.Needed);
        Assert.Equal(ItemSource.Gather, zircon.From.Single().Source);
        Assert.Empty(SourcePlanner.Plan([(Zircon, 8)], facts, PlanPolicy.Preset("no_gil")).Missing);
    }

    [Fact]
    public void A_craft_whose_ingredient_cannot_be_had_is_not_chosen()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Rod] = new(Rod, "Sandteak Fishing Rod", Market: [L(1, 900)], Recipe: new(100, "CRP", 1, [(Lumber, 2)])),
            [Lumber] = new(Lumber, "Sandteak Lumber", Gather: new("BTN", 76, Blocked: "BTN is level 70, the node needs 76")),
        };
        var plan = SourcePlanner.Plan([(Rod, 1)], facts, new PlanPolicy([ItemSource.Craft, ItemSource.Market, ItemSource.Gather], 1000));
        var rod = For(plan, Rod);
        Assert.Equal(ItemSource.Market, rod.From.Single().Source);
        Assert.Contains(rod.Considered, c => c.Source == ItemSource.Craft && c.Why.Contains("BTN is level 70"));
    }

    [Fact]
    public void The_steps_get_things_first_then_craft_then_check_again()
    {
        var facts = RodTree();
        facts[Ingot] = facts[Ingot] with { OnRetainers = [("Ada", 3)] };
        var policy = PlanPolicy.Preset("grand_company");
        var plan = SourcePlanner.Plan([(Rod, 1)], facts, policy);
        var again = new JsonObject { ["pass"] = 2 };
        var steps = PlanSteps.For(plan, facts, policy.MaxUnitPrice, "MCP: obtain Sandteak Fishing Rod", again);
        Assert.Equal(["transfer_retainer_items", "buy_from_market_board", "prepare_craft_plan", "run_crafting_list", "obtain_items"], steps.Select(s => s.Tool));
        var market = steps[1].Args["items"]!.AsArray().Single()!;
        Assert.Equal("2", market["item"]!.GetValue<string>());
        Assert.Equal(2, market["own"]!.GetValue<int>());
        // The ingot comes from Ada: no market buy for it.
        Assert.Equal(4u, steps[0].Args["transfers"]![0]!["item_id"]!.GetValue<uint>());
        // The cap counts the tax: the buy step takes listings up to 952 (1,000 with tax).
        Assert.Equal(952, market["max_unit_price"]!.GetValue<long>());
        Assert.Equal(1, steps[2].Args["items"]![0]!["quantity"]!.GetValue<int>());
        Assert.True(steps.Take(4).All(s => s.BestEffort));
        Assert.False(steps[4].BestEffort);
    }

    [Fact]
    public void Presets_are_named_and_an_unknown_one_says_which_exist()
    {
        Assert.Equal(1000, PlanPolicy.Preset("grand_company").MaxUnitPrice);
        Assert.Equal(500, PlanPolicy.Preset("grand_company", 500).MaxUnitPrice);
        Assert.DoesNotContain(ItemSource.Market, PlanPolicy.Preset("no_gil").Order);
        Assert.Contains("buy_first", Assert.Throws<ArgumentException>(() => PlanPolicy.Preset("fastest")).Message);
    }

    [Fact]
    public void The_budget_is_the_most_the_purchase_steps_may_pay_and_they_carry_the_approval()
    {
        var facts = RodTree();
        var policy = PlanPolicy.Preset("grand_company");
        var plan = SourcePlanner.Plan([(Rod, 1)], facts, policy);
        // 2 lumber and 1 ingot on the market at most 1,000 a unit, tax included.
        Assert.Equal(2000 + 1000, PlanSteps.Budget(plan, policy.MaxUnitPrice));
        Assert.True(PlanSteps.Budget(plan, policy.MaxUnitPrice) >= plan.Gil);
        var steps = PlanSteps.For(plan, facts, policy.MaxUnitPrice, "list", null, new Dictionary<uint, string> { [1] = "ab12cd34" });
        Assert.Equal("ab12cd34", steps.Single(s => s.Tool == "buy_from_market_board").Args["approval"]!.GetValue<string>());
        Assert.Null(steps.Single(s => s.Tool == "run_crafting_list").Args["approval"]);
    }

    [Fact]
    public void The_craft_list_is_exactly_the_plans_crafts_intermediates_included()
    {
        // Cheapest crafts the lumber (2 crafts) and the rod (1); the ingot is bought. Artisan gets those three crafts and nothing it
        // would decide again from the bags (an ingot short after a purchase is not crafted instead).
        var facts = RodTree();
        var plan = SourcePlanner.Plan([(Rod, 1)], facts, PlanPolicy.Preset("cheapest"));
        var prepare = PlanSteps.For(plan, facts, null, "list", null).Single(s => s.Tool == "prepare_craft_plan");
        var exact = prepare.Args["exact_crafts"]!.AsArray().Select(n => (n!["item"]!.GetValue<string>(), n["crafts"]!.GetValue<int>())).OrderBy(x => x.Item1).ToList();
        Assert.Equal([("1", 1), ("2", 2)], exact);
        Assert.Null(prepare.Args["craft_intermediates"]);
        Assert.Equal("1", prepare.Args["items"]!.AsArray().Single()!["item"]!.GetValue<string>());
    }

    private const uint Seal = 20, Poetics = 28, Ticket = 50, Potion = 51;

    [Fact]
    public void A_gil_vendor_comes_before_a_currency_exchange_and_the_exchange_before_the_market()
    {
        var both = new Dictionary<uint, ItemFacts>
        {
            [Potion] = new(Potion, "Potion", Vendor: 300, Market: [L(99, 10)], Exchanges: [new(Seal, "Storm Seal", 200, 5_000, "Storm Quartermaster")]),
        };
        Assert.Equal(ItemSource.Vendor, For(SourcePlanner.Plan([(Potion, 2)], both, PlanPolicy.Preset("buy_first")), Potion).From.Single().Source);

        // No gil vendor open: the exchange, before the cheaper market (spending a currency is asked in game, not ranked by gil).
        var noVendor = new Dictionary<uint, ItemFacts> { [Potion] = both[Potion] with { Vendor = null, VendorBlocked = "its gil vendors aren't open to you: needs the quest \"X\"" } };
        var plan = SourcePlanner.Plan([(Potion, 2)], noVendor, PlanPolicy.Preset("buy_first"));
        var from = For(plan, Potion).From.Single();
        Assert.Equal((ItemSource.Currency, 2, Seal, 400L), (from.Source, from.Quantity, from.Currency, from.Spend));
        Assert.Equal(400, plan.Spends[Seal]);
        Assert.Contains(For(plan, Potion).Considered, c => c.Source == ItemSource.Vendor && c.Why.Contains("needs the quest"));

        // Cheapest: right after the gil vendor, first when no gil vendor can give it (it costs no gil).
        Assert.Equal(ItemSource.Currency, For(SourcePlanner.Plan([(Potion, 2)], noVendor, PlanPolicy.Preset("cheapest")), Potion).From.Single().Source);
    }

    [Fact]
    public void A_currency_pays_only_what_is_held_shared_across_items_and_a_declined_one_is_planned_around()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Potion] = new(Potion, "Potion", Market: [L(99, 10)], Exchanges: [new(Seal, "Storm Seal", 200, 1_000, "Storm Quartermaster")]),
            [Ticket] = new(Ticket, "Aetheryte Ticket", Exchanges: [new(Seal, "Storm Seal", 200, 1_000, "Storm Quartermaster")]),
        };
        // 1,000 seals: 3 potions (600), then 2 tickets (400); the potions' rest comes from the market.
        var plan = SourcePlanner.Plan([(Potion, 5), (Ticket, 2)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal(1_000, plan.Spends[Seal]);
        Assert.Equal(0, For(plan, Ticket).Missing);
        Assert.Equal(5, For(plan, Potion).From.Sum(p => p.Quantity));

        var declined = SourcePlanner.Plan([(Potion, 5), (Ticket, 2)], facts, PlanPolicy.Preset("buy_first") with { Declined = new HashSet<uint> { Seal } });
        Assert.Empty(declined.Spends);
        Assert.Equal(ItemSource.Market, For(declined, Potion).From.Single().Source);
        Assert.Equal(2, For(declined, Ticket).Missing);
        Assert.Contains(For(declined, Ticket).Considered, c => c.Why == "you said no to spending Storm Seal");
    }

    [Fact]
    public void Each_currency_gets_its_own_buy_step_paying_with_it_under_its_own_approval()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Potion] = new(Potion, "Potion", Vendor: 300),
            [Ticket] = new(Ticket, "Aetheryte Ticket", Exchanges: [new(Seal, "Storm Seal", 2_000, 5_000, "Storm Quartermaster")]),
            [Rod] = new(Rod, "Rod", Exchanges: [new(Poetics, "Allagan Tomestone of Poetics", 100, 500, "Auriana")]),
        };
        var plan = SourcePlanner.Plan([(Potion, 1), (Ticket, 1), (Rod, 2)], facts, PlanPolicy.Preset("buy_first"));
        var steps = PlanSteps.For(plan, facts, null, "list", null, new Dictionary<uint, string> { [1] = "gil", [Seal] = "seals", [Poetics] = "tomes" });
        Assert.Equal("vendor", steps[0].Id);
        Assert.Equal(["exchange20", "exchange28"], steps.Skip(1).Select(s => s.Id).Order());
        var seals = steps.Single(s => s.Id == "exchange20");
        Assert.Equal("seals", seals.Args["approval"]!.GetValue<string>());
        Assert.Equal("20", seals.Args["items"]![0]!["pay_with"]!.GetValue<string>());
        Assert.Equal("Buy 1 item with Storm Seal", seals.Note);
        Assert.Equal("gil", steps.Single(s => s.Id == "vendor").Args["approval"]!.GetValue<string>());
        Assert.Equal(0, PlanSteps.Budget(plan, null) - 300);
    }

    private const uint Kilij = 60, Ore = 61;

    [Fact]
    public void What_the_player_owns_comes_first_armoury_and_saddlebag_before_retainers_in_whole_stacks()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            // A mission's sword sits in the armoury chest (no gear set uses it).
            [Kilij] = new(Kilij, "Titanbronze Kilij", Market: [L(1, 900)], InArmoury: [("ArmoryMainHand", 1)]),
            // 30 ore: 12 in the bags, stacks of 10 and 5 in the saddlebag, 20 on a retainer.
            [Ore] = new(Ore, "Iron Ore", InBags: 12, InSaddlebag: [("SaddleBag1", 5), ("SaddleBag2", 10)], OnRetainers: [("Ada", 20)], Market: [L(99, 5)]),
        };
        var plan = SourcePlanner.Plan([(Kilij, 1), (Ore, 30)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal(ItemSource.Armoury, For(plan, Kilij).From.Single().Source);
        // The target's 12 in the bags are netted: 18 more, the 10 and 5 stacks, then 3 from the retainer.
        Assert.Equal([(ItemSource.Saddlebag, 15), (ItemSource.Retainers, 3)], For(plan, Ore).From.Select(p => (p.Source, p.Quantity)));
        Assert.Equal(0, plan.Gil);

        var steps = PlanSteps.For(plan, facts, null, "list", null);
        Assert.Equal(["open_window", "move_items", "transfer_retainer_items"], steps.Select(s => s.Tool));
        var moves = steps[1].Args["moves"]!.AsArray();
        Assert.Equal(3, moves.Count);
        Assert.All(moves, m => Assert.Equal("bags", m!["to_container"]!.GetValue<string>()));
        Assert.Equal("Take 2 items from the armoury chest and the saddlebag", steps[1].Note);

        // Kept items stay where they are.
        var kept = SourcePlanner.Plan([(Kilij, 1)], facts, PlanPolicy.Preset("buy_first") with { Reserved = new HashSet<uint> { Kilij } });
        Assert.Equal(ItemSource.Market, For(kept, Kilij).From.Single().Source);
    }

    [Fact]
    public void The_company_chest_comes_after_the_retainers_only_when_allowed_and_its_stacks_come_from_a_chest()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Ore] = new(Ore, "Iron Ore", OnRetainers: [("Ada", 5)], InFcChest: [("FreeCompanyPage2", 99)], Market: [L(99, 5)]),
        };
        var plan = SourcePlanner.Plan([(Ore, 20)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal([(ItemSource.Retainers, 5), (ItemSource.FcChest, 15)], For(plan, Ore).From.Select(p => (p.Source, p.Quantity)));
        var steps = PlanSteps.For(plan, facts, null, "list", null);
        Assert.Equal(["navigate_to", "interact_with_object", "move_items", "transfer_retainer_items"], steps.Select(s => s.Tool));
        Assert.Equal("FreeCompanyPage2", steps[2].Args["moves"]![0]!["from_container"]!.GetValue<string>());

        // Said no: the market instead, and the plan says why.
        var no = SourcePlanner.Plan([(Ore, 20)], facts, PlanPolicy.Preset("buy_first") with { UseFcChest = false });
        Assert.Equal([ItemSource.Retainers, ItemSource.Market], For(no, Ore).From.Select(p => p.Source));
        Assert.Contains(For(no, Ore).Considered, c => c.Source == ItemSource.FcChest);
    }

    private const uint Hide = 70, Fang = 71;

    [Fact]
    public void Monster_drops_come_after_gathering_and_a_duty_last_with_a_limit_on_runs()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            // Sold nowhere: hunted (WahTools), the duty only as the last resort.
            [Hide] = new(Hide, "Dhalmel Hide", Hunt: new("Dhalmel", 0), Duty: new("Sastasha", 0)),
            // Only a duty drops it.
            [Fang] = new(Fang, "Coeurl Fang", Duty: new("Sastasha", 0)),
        };
        var plan = SourcePlanner.Plan([(Hide, 3), (Fang, 1)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal(ItemSource.Hunt, For(plan, Hide).From.Single().Source);
        Assert.Equal(ItemSource.Duty, For(plan, Fang).From.Single().Source);
        var steps = PlanSteps.For(plan, facts, null, "list", null);
        Assert.Equal(["farm_monster_drops", "farm_duty_item"], steps.Select(s => s.Tool));
        Assert.Equal(PlanSteps.DutyRuns, steps[1].Args["max_runs"]!.GetValue<int>());

        // WahTools missing: the hide waits for the duty too, and says why the hunt can't.
        facts[Hide] = facts[Hide] with { Hunt = new("Dhalmel", 0, "WahTools isn't loaded") };
        var noHunt = SourcePlanner.Plan([(Hide, 3)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal(ItemSource.Duty, For(noHunt, Hide).From.Single().Source);
        Assert.Contains(For(noHunt, Hide).Considered, c => c.Source == ItemSource.Hunt && c.Why == "WahTools isn't loaded");

        // A later pass doesn't send it to the same duty again.
        var tried = PlanSteps.Tried(plan, null);
        Assert.Contains(ItemSource.Duty, tried[Fang]);
    }

    [Fact]
    public void Seals_that_would_pass_the_cap_at_a_later_hand_in_are_spent_before_a_gil_vendor()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            // Sold for gil and for seals: gil vendors come first, unless seals would be lost.
            [Potion] = new(Potion, "Potion", Vendor: 300, Exchanges: [new(Seal, "Storm Seal", 200, 88_000, "Storm Quartermaster")]),
            [Ticket] = new(Ticket, "Aetheryte Ticket", Vendor: 500, Exchanges: [new(Seal, "Storm Seal", 2_000, 88_000, "Storm Quartermaster")]),
        };
        var plain = SourcePlanner.Plan([(Potion, 10), (Ticket, 1)], facts, PlanPolicy.Preset("buy_first"));
        Assert.All(plain.Decisions, d => Assert.Equal(ItemSource.Vendor, d.From.Single().Source));

        // 710 seals would pass the cap: 4 potions (800) use them up; the rest still comes from the gil vendor, the ticket too.
        var plan = SourcePlanner.Plan([(Potion, 10), (Ticket, 1)], facts, PlanPolicy.Preset("buy_first") with { Overflow = new Dictionary<uint, long> { [Seal] = 710 } });
        Assert.Equal([(ItemSource.Currency, 4, true), (ItemSource.Vendor, 6, false)], For(plan, Potion).From.Select(p => (p.Source, p.Quantity, p.Overflow)));
        Assert.Equal(ItemSource.Vendor, For(plan, Ticket).From.Single().Source);
        Assert.Equal(800, plan.OverflowSpends[Seal]);

        // One ticket for 1,360 seals past the cap: it's lost otherwise.
        var big = SourcePlanner.Plan([(Ticket, 1)], facts, PlanPolicy.Preset("buy_first") with { Overflow = new Dictionary<uint, long> { [Seal] = 1_360 } });
        Assert.True(For(big, Ticket).From.Single() is { Source: ItemSource.Currency, Overflow: true, Spend: 2_000 });

        // Never more than held, and not when the player said no to it, or pinned the item elsewhere.
        var poor = facts[Potion] with { Exchanges = [new(Seal, "Storm Seal", 200, 300, "Storm Quartermaster")] };
        Assert.Equal(1, For(SourcePlanner.Plan([(Potion, 10)], new Dictionary<uint, ItemFacts> { [Potion] = poor }, PlanPolicy.Preset("buy_first") with
            { Overflow = new Dictionary<uint, long> { [Seal] = 710 } }), Potion).From.First().Quantity);
        var no = PlanPolicy.Preset("buy_first") with { Overflow = new Dictionary<uint, long> { [Seal] = 710 }, Declined = new HashSet<uint> { Seal } };
        Assert.Empty(SourcePlanner.Plan([(Potion, 10)], facts, no).OverflowSpends);
        var pinned = PlanPolicy.Preset("buy_first") with { Overflow = new Dictionary<uint, long> { [Seal] = 710 }, Pins = new Dictionary<uint, ItemSource> { [Potion] = ItemSource.Vendor } };
        Assert.Empty(SourcePlanner.Plan([(Potion, 10)], facts, pinned).OverflowSpends);
    }

    [Fact]
    public void An_item_with_two_portions_of_one_kind_is_one_entry_of_its_step()
    {
        // Found in review 2026-12-13: seals past the cap buy 3, more seals the other 7; buy_item refuses an item listed twice.
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Potion] = new(Potion, "Potion", Exchanges: [new(Seal, "Storm Seal", 200, 88_000, "Storm Quartermaster")]),
        };
        var plan = SourcePlanner.Plan([(Potion, 10)], facts, PlanPolicy.Preset("buy_first") with { Overflow = new Dictionary<uint, long> { [Seal] = 510 } });
        Assert.Equal(2, For(plan, Potion).From.Count(p => p.Source == ItemSource.Currency));
        var exchange = PlanSteps.For(plan, facts, null, "list", null).Single(s => s.Tool == "buy_item");
        var entry = Assert.Single(exchange.Args["items"]!.AsArray())!;
        Assert.Equal(10, entry["own"]!.GetValue<int>());
        Assert.Equal(Seal.ToString(), entry["pay_with"]!.ToString());
    }

    private const uint Lure = 80, OldSword = 81, OldShield = 82;

    [Fact]
    public void Desynthesis_uses_up_owned_items_nothing_else_uses_before_a_duty_at_most_ten_a_pass()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Lure] = new(Lure, "Lure", Duty: new("Sastasha", 0),
                         Desynth: new([(OldSword, "Old Sword", 7), (OldShield, "Old Shield", 6)])),
        };
        var plan = SourcePlanner.Plan([(Lure, 2)], facts, PlanPolicy.Preset("buy_first"));
        var from = For(plan, Lure).From.Single();
        Assert.Equal(ItemSource.Desynth, from.Source);
        // The 7 swords, then 3 of the shields: 10 a pass.
        Assert.Equal([(OldSword, 7), (OldShield, 3)], from.Consumes!);
        var steps = PlanSteps.For(plan, facts, null, "list", null);
        Assert.Equal("desynthesize_items", steps.Single().Tool);
        Assert.Equal(2, steps.Single().Args["items"]!.AsArray().Count);
        // A later pass doesn't desynthesize for it again: the duty then.
        var again = SourcePlanner.Plan([(Lure, 2)], facts, PlanPolicy.Preset("buy_first") with
            { Excluded = PlanSteps.Tried(plan, null).ToDictionary(kv => kv.Key, kv => (IReadOnlySet<ItemSource>)kv.Value) });
        Assert.Equal(ItemSource.Duty, For(again, Lure).From.Single().Source);

        // Kept items aren't used up; not unlocked says why.
        var kept = SourcePlanner.Plan([(Lure, 2)], facts, PlanPolicy.Preset("buy_first") with { Reserved = new HashSet<uint> { OldSword } });
        Assert.Equal([(OldShield, 6)], For(kept, Lure).From.Single().Consumes!);
        facts[Lure] = facts[Lure] with { Desynth = facts[Lure].Desynth! with { Blocked = "desynthesis isn't unlocked" } };
        Assert.Contains(For(SourcePlanner.Plan([(Lure, 2)], facts, PlanPolicy.Preset("buy_first")), Lure).Considered, c => c.Why == "desynthesis isn't unlocked");
    }

    private const uint IronOre = 90;

    [Fact]
    public void A_free_retainers_venture_comes_after_hunting_each_retainer_once_and_its_items_are_collected_before_the_crafts()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [IronOre] = new(IronOre, "Iron Ore", Duty: new("Sastasha", 0),
                            Ventures: [new("Lumi", 300, 20, 1, 5), new("Ada", 301, 15, 1, 5)]),
            [Hide] = new(Hide, "Dhalmel Hide", Ventures: [new("Lumi", 400, 5, 1, 5)]),
        };
        // Items are decided in order (the hide first): Lumi goes for the hide, Ada for 15 of the ore, a duty for the rest.
        var plan = SourcePlanner.Plan([(IronOre, 30), (Hide, 2)], facts, PlanPolicy.Preset("buy_first"));
        Assert.Equal("Lumi", For(plan, Hide).From.Single().Ventures!.Single().Retainer);
        Assert.Equal([(ItemSource.Venture, 15), (ItemSource.Duty, 15)], For(plan, IronOre).From.Select(p => (p.Source, p.Quantity)));
        Assert.Equal("Ada", For(plan, IronOre).From[0].Ventures!.Single().Retainer);
        Assert.Equal(2, plan.Spends[SourcePlanner.VentureToken]);

        var steps = PlanSteps.For(plan, facts, null, "list", null, self: "obtain");
        // The retainers are away while the other steps run (the duty here): collected last, before any crafts.
        Assert.Equal(["assign_venture", "assign_venture", "farm_duty_item", "wait", "collect_venture", "transfer_retainer_items", "wait",
                      "collect_venture", "transfer_retainer_items"], steps.Select(s => s.Tool));
        Assert.Equal("{{obtain-venture-lumi.returns}}", steps[3].Args["until"]!.GetValue<string>());

        // Alone, the ore takes both retainers.
        var ore = For(SourcePlanner.Plan([(IronOre, 30)], facts, PlanPolicy.Preset("buy_first")), IronOre).From.Single();
        Assert.Equal(["Lumi", "Ada"], ore.Ventures!.Select(v => v.Retainer));

        // Tokens run out: only one goes.
        var poor = facts.ToDictionary(kv => kv.Key, kv => kv.Value with { Ventures = kv.Value.Ventures!.Select(v => v with { Held = 1 }).ToList() });
        Assert.Single(For(SourcePlanner.Plan([(IronOre, 30)], poor, PlanPolicy.Preset("buy_first")), IronOre).From.First().Ventures!);
    }

    private const uint Crystal = 91, CollectableFish = 92;

    [Fact]
    public void Reduction_uses_up_owned_collectables_after_desynthesis_and_before_a_duty()
    {
        var facts = new Dictionary<uint, ItemFacts>
        {
            [Crystal] = new(Crystal, "Shiny Sand", Duty: new("Sastasha", 0), Reduce: new([(CollectableFish, "Collectable Fish", 12)])),
        };
        var plan = SourcePlanner.Plan([(Crystal, 3)], facts, PlanPolicy.Preset("buy_first"));
        var from = For(plan, Crystal).From.Single();
        Assert.Equal((ItemSource.Reduce, 10), (from.Source, from.Consumes!.Single().Count));
        var step = PlanSteps.For(plan, facts, null, "list", null).Single();
        Assert.Equal(("reduce_items", "Reduce 1 item"), (step.Tool, step.Note));

        // Said no to using items up: the duty instead.
        var no = PlanPolicy.Preset("buy_first") with { Order = PlanPolicy.Preset("buy_first").Order.Where(s => s is not (ItemSource.Desynth or ItemSource.Reduce)).ToList() };
        Assert.Equal(ItemSource.Duty, For(SourcePlanner.Plan([(Crystal, 3)], facts, no), Crystal).From.Single().Source);
    }

    [Fact]
    public void The_gil_cap_counts_the_market_tax()
    {
        // 952 with tax is 999.6: under a cap of 1,000. 988 with tax is 1,037.4: over it.
        Assert.Equal(1, SourcePlanner.Cover([L(1, 952)], 1, 1000).Units);
        var (units, _, why) = SourcePlanner.Cover([L(1, 988)], 1, 1000);
        Assert.Equal(0, units);
        Assert.Equal("cheapest is 988 gil each (1,038 with tax), over your cap of 1,000", why);
    }
}

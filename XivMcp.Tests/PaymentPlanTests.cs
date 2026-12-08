using XivMcp.Shops;

namespace XivMcp.Tests;

public class PaymentPlanTests
{
    private const uint Mendacity = 39365, AstronomyII = 51751, AstronomyI = 51750, Moogle = 1009435;

    private static string Name(uint id) => id switch
    {
        Mendacity => "Irregular Tomestone of Mendacity",
        AstronomyII => "Irregular Tomestone of Astronomy II",
        AstronomyI => "Irregular Tomestone of Astronomy I",
        _ => $"item {id}",
    };

    // Magicked Prisms (Job Mastery) at the Itinerant Moogle: ten per irregular tomestone.
    private static PaymentOption Prisms(string shop, uint shopId, uint tomestone, long held, string? locked = null, uint[]? npcs = null) =>
        new(shop, [shopId], 10, [new PaymentCost(tomestone, 1, held)], npcs ?? [Moogle], locked);

    private static PaymentDecision Decide(IReadOnlyList<PaymentOption> options, int quantity = 10, bool upTo = false, uint? payWith = null,
                                          uint? approval = null) =>
        PaymentPlan.Decide(options, quantity, upTo, payWith, approval, Name);

    [Fact]
    public void Two_tomestones_in_the_bags_make_the_player_choose()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        var newest = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyII, 10);
        var decision = Decide([newest, past]);
        Assert.Equal(PaymentDecisionKind.Choose, decision.Kind);
        Assert.Equal([newest, past], decision.Options);
    }

    [Fact]
    public void Pay_with_leaves_one_way()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        var newest = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyII, 10);
        var decision = Decide([newest, past], payWith: Mendacity);
        Assert.Equal(PaymentDecisionKind.One, decision.Kind);
        Assert.Same(past, decision.Options[0]);
    }

    [Fact]
    public void Ways_the_player_cannot_pay_for_are_refused_with_what_each_costs()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, AstronomyI, 0);
        var decision = Decide([past], quantity: 20);
        Assert.Equal(PaymentDecisionKind.Refuse, decision.Kind);
        Assert.Contains("not have enough for 20", decision.Problem);
        Assert.Contains("2 Irregular Tomestone of Astronomy I (you have 0)", decision.Problem);
    }

    [Fact]
    public void A_pay_with_no_exchange_takes_is_refused_by_name()
    {
        var decision = Decide([Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48)], payWith: AstronomyII);
        Assert.Equal(PaymentDecisionKind.Refuse, decision.Kind);
        Assert.StartsWith("No shop sells it for Irregular Tomestone of Astronomy II.", decision.Problem);
    }

    [Fact]
    public void A_standing_approval_pays_with_its_currency_without_a_choice()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        var newest = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyII, 10);
        var decision = Decide([newest, past], approval: AstronomyII);
        Assert.Equal(PaymentDecisionKind.One, decision.Kind);
        Assert.Same(newest, decision.Options[0]);
    }

    [Fact]
    public void Exchanges_without_an_npc_or_with_a_quest_left_are_not_offered()
    {
        var noNpc = Prisms("Items in Development", 1769524, Mendacity, 48, npcs: []);
        var locked = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48, locked: "needs the quest Endwalker");
        var decision = Decide([noNpc, locked]);
        Assert.Equal(PaymentDecisionKind.Refuse, decision.Kind);
        Assert.Contains("cannot be used yet", decision.Problem);
        Assert.Contains("(needs the quest Endwalker)", decision.Problem);
    }

    [Fact]
    public void Up_to_needs_one_trade_and_counts_trades_per_bundle()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 1);
        Assert.Equal(PaymentDecisionKind.Refuse, Decide([past], quantity: 20).Kind); // 2 trades, 1 held
        Assert.Equal(PaymentDecisionKind.One, Decide([past], quantity: 20, upTo: true).Kind);
        Assert.Equal(PaymentDecisionKind.One, Decide([past], quantity: 7).Kind);       // 7 of 10: one trade
    }

    [Fact]
    public void The_same_name_and_price_at_two_exchanges_is_one_way()
    {
        // The moogle's two "Newest Irregular Tomestone Exchange" rows both take Astronomy I.
        var a = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyI, 5);
        var b = Prisms("Newest Irregular Tomestone Exchange", 1770710, AstronomyI, 5, npcs: [1009434]);
        var other = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyII, 10);
        var grouped = PaymentPlan.Group([a, b, other]);
        Assert.Equal(2, grouped.Count);
        Assert.Equal([1769929u, 1770710u], grouped[0].ShopIds);
        Assert.Equal([Moogle, 1009434u], grouped[0].Npcs);
        Assert.Equal("Newest Irregular Tomestone Exchange", grouped[0].Shop);
    }

    [Fact]
    public void The_same_price_in_differently_named_exchanges_is_one_way_to_pay()
    {
        // Craftsman's Cunning Materia IX: 200 Purple Crafters' Scrip on a city scrip exchange page and in another NPC's shop.
        const uint Purple = 33913;
        PaymentOption Materia(string shop, uint id, uint npc, string? locked = null) => new(shop, [id], 1, [new PaymentCost(Purple, 200, 3570)], [npc], locked);
        var grouped = PaymentPlan.Group([Materia("Purple Scrip Exchange (Materia)", 1770302, 1),
                                         Materia("Materia", 1770419, 2), Materia("Materia I", 1770867, 3, locked: "needs a quest")]);
        Assert.Equal(2, grouped.Count);
        Assert.Equal("Purple Scrip Exchange (Materia) or Materia", grouped[0].Shop);
        Assert.Equal([1u, 2u], grouped[0].Npcs);
        Assert.Equal(PaymentDecisionKind.One, Decide(grouped, quantity: 2).Kind); // the quest-locked one is not a second choice
    }

    [Fact]
    public void What_the_player_keeps_is_not_spent_when_choosing_how_to_pay()
    {
        // Gil would win, but all but 100 gil is kept: the tomestone way is the one left.
        var gil = new PaymentOption("a merchant", [262144], 10, [new PaymentCost(PaymentOption.Gil, 280, 1000)], [Moogle], Kind: ShopKind.Gil);
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        var decision = PaymentPlan.Decide([gil, past], 10, false, null, null, Name, id => id == PaymentOption.Gil ? 900 : 0);
        Assert.Equal(PaymentDecisionKind.One, decision.Kind);
        Assert.Same(past, decision.Options[0]);
        var none = PaymentPlan.Decide([gil], 10, false, null, null, Name, id => id == PaymentOption.Gil ? 900 : 0);
        Assert.Contains("above what you keep", none.Problem);
    }

    [Fact]
    public void Paying_with_a_currency_whose_only_shop_is_locked_says_so()
    {
        var newest = Prisms("Newest Irregular Tomestone Exchange", 1769929, AstronomyII, 10, locked: "needs a quest");
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        Assert.StartsWith("The shops that sell it for Irregular Tomestone of Astronomy II cannot be used yet.", Decide([newest, past], payWith: AstronomyII).Problem);
    }

    [Fact]
    public void Npcs_with_no_way_to_them_are_left_out_and_a_way_without_any_is_locked()
    {
        var both = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48, npcs: [1, 2]);
        var far = Prisms("Newest Irregular Tomestone Exchange", 1769929, 51751, 10, npcs: [3]);
        var unknown = Prisms("Another", 7, 51750, 10, npcs: [4]);
        var result = PaymentPlan.Reachable([both, far, unknown], n => n switch { 2 or 3 => false, 4 => null, _ => true });
        Assert.Equal([1u], result[0].Npcs);
        Assert.Null(result[0].Locked);
        Assert.NotNull(result[1].Locked);
        Assert.Same(unknown, result[2]);
        Assert.Equal(PaymentDecisionKind.Choose, Decide(result).Kind); // the locked way is no choice; the other two are
    }

    [Fact]
    public void An_option_reads_as_what_it_costs_for_the_quantity()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        Assert.Equal("3 Irregular Tomestone of Mendacity (you have 48): Past Irregular Tomestone Exchange, 10 per trade",
                     PaymentPlan.Describe(past, 25, Name));
        Assert.Equal("3 Irregular Tomestone of Mendacity (you have 48): Past Irregular Tomestone Exchange, 10 per trade", PaymentPlan.Choice(past, 25, Name));
    }

    [Fact]
    public void A_way_to_pay_reads_as_the_currency_with_its_icon_then_plain_numbers()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        var cells = PaymentPlan.Way(past, 25, Name, get: true);
        // 25 wanted, 10 per trade: 3 tomestones for 30. How many it gives comes first: it is about the item, not the currency.
        Assert.Equal(["30", "Irregular Tomestone of Mendacity", "3", "48"], cells.Select(c => c.Text));
        Assert.Equal(new Permissions.PromptCell("Irregular Tomestone of Mendacity", Mendacity), cells[1]);
        Assert.True(PaymentPlan.GivesMore(past, 25));
        Assert.False(PaymentPlan.GivesMore(past, 30));
        Assert.Equal("Past Irregular Tomestone Exchange, 10 per trade", PaymentPlan.Where(past));
    }

    private static PaymentOption Token(uint id, uint amount, long held) => new("Exchange", [1], 1, [new PaymentCost(id, amount, held)], []);

    [Fact]
    public void A_list_paying_with_several_currencies_totals_each_in_a_row_of_its_own()
    {
        // Glamour pieces each paid with one of several tokens: each token's total, and what the player has of it.
        var totals = PaymentPlan.Totals([(Token(Mendacity, 2, 9), 1), (Token(AstronomyI, 2, 4), 1), (Token(Mendacity, 2, 9), 2)], Name)!;
        Assert.Equal(["Pay with", "Cost", "You have"], totals.Columns.Select(c => c.Name));
        Assert.Equal(["Irregular Tomestone of Mendacity", "6", "9"], totals.Rows[0].Select(c => c.Text));
        Assert.Equal(Mendacity, totals.Rows[0][0].Item);
        Assert.Equal("2", totals.Rows[1][1].Text);
        Assert.Equal("Total", totals.Heading);
    }

    [Fact]
    public void No_totals_table_when_the_rows_say_it_all()
    {
        // One currency: its total is a row of the list.
        Assert.Null(PaymentPlan.Totals([(Token(Mendacity, 2, 9), 1), (Token(Mendacity, 2, 9), 1)], Name));
        // Every currency pays for one item: each row already is its total.
        Assert.Null(PaymentPlan.Totals([(Token(Mendacity, 2, 9), 1), (Token(AstronomyI, 2, 4), 1)], Name));
    }

    [Fact]
    public void Gil_wins_when_a_gil_shop_sells_it_unless_the_caller_names_another_way()
    {
        var gil = new PaymentOption("Merchant", [262144], 1, [new PaymentCost(PaymentOption.Gil, 50, 1000)], [1001], Kind: ShopKind.Gil);
        var scrip = new PaymentOption("Scrip Exchange", [1770111], 1, [new PaymentCost(33913, 10, 500)], [1002]);
        Assert.Same(gil, Decide([scrip, gil]).Options[0]);
        Assert.Same(scrip, Decide([scrip, gil], payWith: 33913).Options[0]);
    }

    [Fact]
    public void Many_shop_names_are_shortened()
    {
        PaymentOption Gil(string shop) => new(shop, [262144], 1, [new PaymentCost(PaymentOption.Gil, 50, 1000)], [1001], Kind: ShopKind.Gil);
        var grouped = PaymentPlan.Group([Gil("A"), Gil("B"), Gil("C"), Gil("D"), Gil("E")]);
        Assert.Equal("A, B, C and 2 more", Assert.Single(grouped).Shop);
    }

    // Folklore tomes for Purple Gatherers' Scrip (2026-12-06): Mowen's Merchant sells them, the Agora Merchant only after Endwalker.
    private const uint MowensMerchant = 1033780, AgoraMerchant = 1050993, PurpleScrip = 33914;

    private static string? Story(uint npc) => npc == AgoraMerchant ? "Agora Merchant is there only after you finish \"Endwalker\"" : null;

    [Fact]
    public void An_npc_the_story_has_not_put_up_is_left_out_and_kept_with_why()
    {
        var tomes = new PaymentOption("Folklore Items", [1770881], 1, [new PaymentCost(PurpleScrip, 125, 4000)], [AgoraMerchant, MowensMerchant]);
        var shown = PaymentPlan.Present([tomes], Story).Single();
        Assert.Equal([MowensMerchant], shown.Npcs);
        Assert.Null(shown.Locked);
        Assert.Equal([new AbsentNpc(AgoraMerchant, "Agora Merchant is there only after you finish \"Endwalker\"")], shown.Absent!);
        Assert.Equal(PaymentDecisionKind.One, Decide([shown], quantity: 1).Kind);
    }

    [Fact]
    public void A_way_whose_only_npc_is_not_there_is_locked_with_why()
    {
        var agora = new PaymentOption("Folklore Items", [1770881], 1, [new PaymentCost(PurpleScrip, 125, 4000)], [AgoraMerchant]);
        var shown = PaymentPlan.Present([agora], Story).Single();
        Assert.Equal([AgoraMerchant], shown.Npcs);
        Assert.Equal("Agora Merchant is there only after you finish \"Endwalker\"", shown.Locked);
        var decision = Decide([shown], quantity: 1);
        Assert.Equal(PaymentDecisionKind.Refuse, decision.Kind);
        Assert.Contains("only after you finish \"Endwalker\"", decision.Problem);
    }

    [Fact]
    public void A_way_with_every_npc_there_is_unchanged()
    {
        var mowen = new PaymentOption("Folklore Items", [1770881], 1, [new PaymentCost(PurpleScrip, 125, 4000)], [MowensMerchant]);
        Assert.Same(mowen, PaymentPlan.Present([mowen], Story).Single());
    }
}

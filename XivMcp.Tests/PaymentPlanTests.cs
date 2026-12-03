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
    private static PaymentOption Prisms(string shop, uint shopId, uint tomestone, long held, uint quest = 0, uint[]? npcs = null) =>
        new(shop, [shopId], 10, [new PaymentCost(tomestone, 1, held)], npcs ?? [Moogle], quest);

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
        Assert.StartsWith("No exchange sells it for Irregular Tomestone of Astronomy II.", decision.Problem);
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
        var locked = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48, quest: 70000);
        var decision = Decide([noNpc, locked]);
        Assert.Equal(PaymentDecisionKind.Refuse, decision.Kind);
        Assert.Contains("need a quest first", decision.Problem);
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
        PaymentOption Materia(string shop, uint id, uint npc, uint quest = 0) => new(shop, [id], 1, [new PaymentCost(Purple, 200, 3570)], [npc], quest);
        var grouped = PaymentPlan.Group([Materia("Purple Scrip Exchange (Materia)", 1770302, 1),
                                         Materia("Materia", 1770419, 2), Materia("Materia I", 1770867, 3, quest: 70000)]);
        Assert.Equal(2, grouped.Count);
        Assert.Equal("Purple Scrip Exchange (Materia) or Materia", grouped[0].Shop);
        Assert.Equal([1u, 2u], grouped[0].Npcs);
        Assert.Equal(PaymentDecisionKind.One, Decide(grouped, quantity: 2).Kind); // the quest-locked one is not a second choice
    }

    [Fact]
    public void An_option_reads_as_what_it_costs_for_the_quantity()
    {
        var past = Prisms("Past Irregular Tomestone Exchange", 1769931, Mendacity, 48);
        Assert.Equal("3 Irregular Tomestone of Mendacity (you have 48): Past Irregular Tomestone Exchange, 10 per trade",
                     PaymentPlan.Describe(past, 25, Name));
    }
}

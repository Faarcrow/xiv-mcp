using XivMcp.Shops;

namespace XivMcp.Tests;

public class PurchaseRulesTests
{
    private const uint Gil = PaymentOption.Gil, Poetics = 28, Purple = 33913, Ring = 19277;

    private static PaymentOption Way(uint[] npcs, params (uint Id, uint Amount, long Held)[] costs) =>
        new("Shop", [1], 1, costs.Select(c => new PaymentCost(c.Id, c.Amount, c.Held)).ToList(), npcs, Kind: costs[0].Id == Gil ? ShopKind.Gil : ShopKind.Exchange);

    private static readonly PaymentOption PoeticsOnly = Way([1], (Poetics, 100, 345));
    private static readonly PaymentOption Augment = Way([1], (Ring, 1, 1), (Poetics, 100, 345));
    private static readonly PaymentOption Merchant = Way([2], (Gil, 280, 9_000_000));

    [Fact]
    public void A_standing_approval_pays_only_the_items_it_covers()
    {
        Assert.True(PurchaseRules.UsesApproval(PoeticsOnly, Poetics, approvalCoversItem: true));
        Assert.False(PurchaseRules.UsesApproval(PoeticsOnly, Poetics, approvalCoversItem: false));
        Assert.False(PurchaseRules.UsesApproval(PoeticsOnly, Purple, approvalCoversItem: true));
        Assert.False(PurchaseRules.UsesApproval(PoeticsOnly, null, approvalCoversItem: true));
    }

    [Fact]
    public void A_standing_approval_does_not_pay_a_trade_that_also_takes_an_item() =>
        Assert.False(PurchaseRules.UsesApproval(Augment, Poetics, approvalCoversItem: true));

    [Fact]
    public void Gil_under_the_limit_does_not_ask_and_above_it_does()
    {
        Assert.False(PurchaseRules.MustAsk([new(Merchant, 1, false)], choices: false, toolAsks: false, askAboveGil: 0));
        Assert.False(PurchaseRules.MustAsk([new(Merchant, 1, false)], choices: false, toolAsks: false, askAboveGil: 1000));
        Assert.True(PurchaseRules.MustAsk([new(Merchant, 5, false)], choices: false, toolAsks: false, askAboveGil: 1000));
    }

    [Fact]
    public void Anything_but_gil_asks_unless_a_standing_approval_pays_it()
    {
        Assert.True(PurchaseRules.MustAsk([new(PoeticsOnly, 1, false)], choices: false, toolAsks: false, askAboveGil: 0));
        Assert.False(PurchaseRules.MustAsk([new(PoeticsOnly, 1, true)], choices: false, toolAsks: false, askAboveGil: 0));
    }

    [Fact]
    public void A_choice_or_a_tool_that_must_ask_always_asks()
    {
        Assert.True(PurchaseRules.MustAsk([], choices: true, toolAsks: false, askAboveGil: 0));
        Assert.True(PurchaseRules.MustAsk([new(Merchant, 1, false)], choices: false, toolAsks: true, askAboveGil: 0));
    }

    [Fact]
    public void A_line_still_to_choose_counts_as_sold_by_any_of_its_vendors()
    {
        // Line 0: gil at merchant 2 only. Line 1: Poetics at 1 or gil at 2: one stop (at 2) covers both.
        var choosing = PurchaseRules.Choosing(1, 500, "Item", 1, [PoeticsOnly, Merchant]);
        Assert.Equal([1u, 2u], choosing.Way.Npcs);
        var visits = ShoppingPlan.Visits([new PlannedLine(0, 400, "Other", 1, Merchant), choosing], [2, 1]);
        Assert.Single(visits);
    }
}

using XivMcp.ItemUses;

namespace XivMcp.Tests;

public class ItemUseIndexTests
{
    private const uint Mendacity = 39365, JobMasteryPrism = 25005, PastExchange = 1769931;

    [Fact]
    public void An_old_irregular_tomestone_finds_the_exchange_that_still_takes_it()
    {
        var b = new ItemUseIndex.Builder();
        b.Add(Mendacity, new ItemUse(ItemUseKind.Exchange, PastExchange, 5, 1));
        b.AddSells(JobMasteryPrism, PastExchange);

        var index = b.Build();

        var use = Assert.Single(index.For(Mendacity, []));
        Assert.Equal((ItemUseKind.Exchange, PastExchange, 1u), (use.Kind, use.Source, use.Amount));
        Assert.Equal([PastExchange], index.ShopsSelling(JobMasteryPrism));
    }

    [Fact]
    public void Scrip_costs_count_for_the_item_the_game_maps_their_special_id_to()
    {
        var b = new ItemUseIndex.Builder();
        b.AddSpecialCurrency(2, new ItemUse(ItemUseKind.Exchange, 1770111, 0, 250));
        var index = b.Build();

        // The running game says special id 2 is Purple Crafters' Scrip today; another id is another currency.
        Assert.Single(index.For(33913, [2]));
        Assert.Empty(index.For(33913, [4]));
        Assert.Empty(index.For(33913, []));
    }

    [Fact]
    public void A_shop_selling_an_item_in_several_entries_is_listed_once()
    {
        var b = new ItemUseIndex.Builder();
        b.AddSells(10, 1);
        b.AddSells(10, 1);
        b.AddSells(10, 2);
        b.AddSells(10, 1);
        Assert.Equal([1u, 2u], b.Build().ShopsSelling(10));
    }

    [Fact]
    public void The_same_use_twice_counts_once_and_item_zero_is_ignored()
    {
        var b = new ItemUseIndex.Builder();
        var use = new ItemUse(ItemUseKind.Recipe, 100, 0, 2, 5);
        b.Add(7, use);
        b.Add(7, use);
        b.Add(0, use);
        var index = b.Build();
        Assert.Single(index.For(7, []));
        Assert.Equal(1, index.Count);
        Assert.Equal(1, index.Items);
    }

    [Theory]
    [InlineData(2, 1u, CostCurrency.Tomestone)] // Allagan Tomestones of Poetics (DoW): Tomestones row 1
    [InlineData(3, 2u, CostCurrency.Special)]   // scrip exchanges: special currency id 2
    [InlineData(0, 39365u, CostCurrency.Item)]  // item-for-item trade
    [InlineData(1, 5059u, CostCurrency.Item)]   // high quality item
    [InlineData(0, 2u, CostCurrency.Item)]      // a Fire Shard is an item, whatever its small id
    public void Exchange_costs_are_read_by_their_cost_type(byte costType, uint id, CostCurrency expected)
    {
        Assert.Equal((expected, id), ExchangeCosts.Classify(costType, id));
        Assert.Equal(costType == 1, ExchangeCosts.IsHq(costType));
    }

    [Fact]
    public void Pages_group_by_kind_in_order_and_count_what_is_left()
    {
        var uses = Enumerable.Range(0, 25).Select(i => new ItemUse(ItemUseKind.Recipe, (uint)i))
            .Append(new ItemUse(ItemUseKind.Exchange, 1)).ToList();

        var first = ItemUsePages.Page(uses, [], 10, 0);
        Assert.Equal([ItemUseKind.Exchange, ItemUseKind.Recipe], first.Select(g => g.Kind));
        var recipes = first[1];
        Assert.Equal((25, 10, 15), (recipes.Total, recipes.Shown.Count, recipes.More));

        var last = ItemUsePages.Page(uses, [ItemUseKind.Recipe], 10, 20);
        var page = Assert.Single(last);
        Assert.Equal((5, 0), (page.Shown.Count, page.More));
        Assert.Equal(20u, page.Shown[0].Source);
    }

    [Fact]
    public void A_kind_filter_leaves_other_kinds_out()
    {
        var uses = new[] { new ItemUse(ItemUseKind.Recipe, 1), new ItemUse(ItemUseKind.Quest, 2) };
        Assert.Equal(ItemUseKind.Quest, Assert.Single(ItemUsePages.Page(uses, [ItemUseKind.Quest], 10, 0)).Kind);
        Assert.Empty(ItemUsePages.Page(uses, [ItemUseKind.Aquarium], 10, 0));
    }

    [Theory]
    [InlineData("exchange", ItemUseKind.Exchange)]
    [InlineData("Recipes", ItemUseKind.Recipe)]
    [InlineData("grand company shop", ItemUseKind.GrandCompanyShop)]
    [InlineData("custom-delivery", ItemUseKind.CustomDelivery)]
    public void Kinds_are_found_by_name(string name, ItemUseKind kind) => Assert.Equal(kind, ItemUsePages.Parse(name));

    [Fact]
    public void Every_kind_has_a_name_and_unknown_names_are_null()
    {
        Assert.All(Enum.GetValues<ItemUseKind>(), k => Assert.Equal(k, ItemUsePages.Parse(ItemUsePages.Name(k))));
        Assert.Null(ItemUsePages.Parse("vendor"));
    }

    [Fact]
    public void Without_online_lookups_desynthesis_is_named_as_not_checked()
    {
        Assert.DoesNotContain("desynthesis", ItemUsePages.Checked(online: false));
        Assert.Contains("desynthesis", ItemUsePages.Checked(online: true));
        Assert.Contains(ItemUsePages.NotChecked(online: false), n => n.Contains("Online lookups"));
        Assert.DoesNotContain(ItemUsePages.NotChecked(online: true), n => n.Contains("Online lookups"));
    }

    [Fact]
    public void Scrip_costs_unknown_before_a_login_are_named_as_not_checked()
    {
        Assert.Contains(ItemUsePages.NotChecked(online: true, scripsKnown: false), n => n.Contains("scrips"));
        Assert.DoesNotContain(ItemUsePages.NotChecked(online: true), n => n.Contains("scrips"));
    }
}

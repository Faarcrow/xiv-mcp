using XivMcp.Deliveries;

namespace XivMcp.Tests;

public class CollectableTurnInTests
{
    [Theory]
    [InlineData(1000, 144)]
    [InlineData(800, 120)]
    [InlineData(650, 100)]
    [InlineData(500, 0)]
    public void A_collectable_pays_the_reward_of_the_highest_tier_it_reaches(int collectability, int scrips) =>
        Assert.Equal(scrips, CollectableTurnIn.Scrips(collectability, 650, 800, 1000, 100, 120, 144));

    [Fact]
    public void A_tier_without_a_threshold_doesnt_count() =>
        Assert.Equal(120, CollectableTurnIn.Scrips(1200, 650, 800, 0, 100, 120, 0));

    [Fact]
    public void Turn_ins_keep_an_items_copies_together_up_to_the_most_asked()
    {
        CollectablePay[] bags = [new(1, 800, 33913, 120), new(2, 900, 33914, 50), new(1, 1000, 33913, 144), new(3, 400, 33914, 30)];
        var batches = CollectableTurnIn.Batches(bags, 3);
        Assert.Equal([1u, 2u], batches.Select(b => b.ItemId));
        Assert.Equal(2, batches[0].Copies.Count);
        Assert.Single(batches[1].Copies);
    }
}

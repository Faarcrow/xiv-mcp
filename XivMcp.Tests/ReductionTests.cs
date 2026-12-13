using XivMcp.Inventory;

namespace XivMcp.Tests;

public class ReductionTests
{
    [Fact]
    public void Picks_the_collectable_copies_asked_for_and_says_why_others_are_left()
    {
        ReducibleCopy[] bags = [new(1, 0, 3, true), new(1, 0, 4, true), new(1, 1, 0, true), new(2, 0, 5, false)];
        var (copies, left) = Reduction.Pick([(1, 2), (2, null), (3, null)], bags);
        Assert.Equal([(0u, 3), (0u, 4)], copies.Select(c => (c.Container, c.Slot)));
        Assert.Equal([(2u, "it can't be aetherially reduced"), (3u, "no collectable copy in the bags")], left);
        Assert.Equal(3, Reduction.Pick([(1, null)], bags).Copies.Count);
    }
}

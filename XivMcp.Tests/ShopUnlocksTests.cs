using XivMcp.Shops;

namespace XivMcp.Tests;

public class ShopUnlocksTests
{
    [Fact]
    public void AUniqueItemAlreadyLearnedIsNotBoughtAgain()
    {
        // A master recipe book once read: the scrip exchange refuses to sell it again.
        Assert.True(ShopUnlocks.AlreadyLearned(unlockable: true, unlocked: true, unique: true));
    }

    [Fact]
    public void ItemsNotLearnedYetOrNotUniqueCanBeBought()
    {
        Assert.False(ShopUnlocks.AlreadyLearned(unlockable: true, unlocked: false, unique: true));
        Assert.False(ShopUnlocks.AlreadyLearned(unlockable: true, unlocked: true, unique: false));
        Assert.False(ShopUnlocks.AlreadyLearned(unlockable: false, unlocked: false, unique: true));
    }
}

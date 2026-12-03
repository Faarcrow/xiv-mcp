namespace XivMcp.Shops;

/// <summary>What shops refuse to sell the player (which ways need a quest, achievement or rank is ShopOffers' job, from the game data).</summary>
public static class ShopUnlocks
{
    /// <summary>
    /// A unique item that unlocks something (a master recipe book, say) and is already learned: shops refuse to sell it again,
    /// and it would be of no use.
    /// </summary>
    public static bool AlreadyLearned(bool unlockable, bool unlocked, bool unique) => unlockable && unlocked && unique;
}

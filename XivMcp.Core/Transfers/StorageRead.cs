namespace XivMcp.Transfers;

/// <summary>
/// Whether a read of a storage the game sends only after it is opened (the chocobo saddlebag, the company chest) may replace its
/// snapshot. The game marks those containers loaded before it has sent what they hold: right after XIV MCP started (2026-12-12,
/// a plugin reload) the saddlebag and the chest read loaded and empty, the chest with 0 gil, while they held 58 and 222 stacks. A read
/// with something in it is real; an empty one only while the storage's window is open (the player sees it empty).
/// </summary>
public static class StorageRead
{
    public static bool Counts(int stacks, long gil, bool windowOpen) => stacks > 0 || gil > 0 || windowOpen;
}

using XivMcp.Transfers;

namespace XivMcp.Tests;

public class StorageReadTests
{
    [Theory]
    [InlineData(58, 0, false, true)]  // the saddlebag with its stacks
    [InlineData(0, 120_000, false, true)] // a chest with only gil
    [InlineData(0, 0, false, false)]  // loaded and empty before the game sent it (2026-12-12, after a plugin reload)
    [InlineData(0, 0, true, true)]    // empty with its window open: really empty
    public void An_empty_read_counts_only_with_the_window_open(int stacks, long gil, bool windowOpen, bool counts) =>
        Assert.Equal(counts, StorageRead.Counts(stacks, gil, windowOpen));
}

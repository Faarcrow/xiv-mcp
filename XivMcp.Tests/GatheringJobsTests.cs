using XivMcp.Crafting;

namespace XivMcp.Tests;

public class GatheringJobsTests
{
    [Theory]
    [InlineData(0u, GatheringJobs.Miner)]
    [InlineData(1u, GatheringJobs.Miner)]
    [InlineData(2u, GatheringJobs.Botanist)]
    [InlineData(3u, GatheringJobs.Botanist)]
    [InlineData(4u, GatheringJobs.Fisher)]
    [InlineData(5u, GatheringJobs.Fisher)]
    [InlineData(6u, 0u)]
    public void Each_gathering_type_has_its_job(uint gatheringType, uint job) => Assert.Equal(job, GatheringJobs.Of(gatheringType));
}

using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// Advanced DST suite (Koopmans 2024, Sec. 9.4): enables <see cref="SimulationConfig.InterlaceMessages"/>
/// so inter-node protocol messages (QPID/TAG/SWIM/Membership) and user operations (Join/CheckIn/Leave)
/// arriving on the same millisecond tick are dispatched in seeded randomized order under heavy churn.
/// </summary>
public sealed class DstAdvancedInterlacedTests
{
    [Theory]
    [InlineData(500, 100, 5, 0.0, 0L, 70101UL)]
    [InlineData(1000, 100, 5, 0.10, 0L, 70102UL)]
    [InlineData(2500, SimulationConfig.InfiniteTargetUserCount, 5, 0.0, 0L, 70103UL)]
    [InlineData(300, 50, 3, 0.10, 10_000L, 70104UL)]
    public void InterlacedUserAndClusterMessages_PreservesAllInvariantsAndKendallTauBound(
        int totalUsers,
        int targetUsers,
        int churnCount,
        double dropoutRate,
        long passExpiryMs,
        ulong runId)
    {
        var config = new SimulationConfig
        {
            RunId = runId,
            ScenarioName = $"interlaced-U{totalUsers}-C{churnCount}-D{dropoutRate:P0}",
            StartingNodeCount = 8,
            TargetUserCount = targetUsers,
            TotalUserCount = totalUsers,
            NodesAddedRemoved = churnCount,
            UserDropoutRate = dropoutRate,
            PassExpiryMs = passExpiryMs,
            InterlaceMessages = true,
            UserArrivalWindowMs = 5_000,
            MaxSimulationDurationMs = 260_000,
        };

        var result = new DstSimulationEngine().Run(config);

        Assert.True(
            result.Completed && !result.TimedOut,
            $"Interlaced run {config.ScenarioName} failed to complete. Violations: {string.Join(" | ", result.InvariantViolations)}");
        Assert.Equal(totalUsers, result.TotalUsersCompleted + result.TotalUsersDroppedOut);
        Assert.Empty(result.InvariantViolations);
        Assert.Equal(0, result.TotalMonotonicPositionViolations);
        Assert.True(
            result.EvictionFairness.NormalizedTau <= 0.005,
            $"Interlaced tau {result.EvictionFairness.NormalizedTau:E4} exceeded 0.005.");
    }
}

using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// Realistic TixFlow on-site stay DST suite (PassExpiry = 10s) verifying Koopmans Constraint 2
/// (Active Capacity: on-site passes stay bounded by TargetUserCount while TAG replenishes slots
/// as passes expire) alongside Constraint 1 (Kendall-Tau &lt;= 0.005) and Constraint 3 (No-SPOF).
/// </summary>
public sealed class DstPassExpiryTests
{
    [Theory]
    [InlineData(20, 100, 0, 50101UL)]
    [InlineData(20, 100, 1, 50102UL)]
    [InlineData(100, 300, 0, 50201UL)]
    [InlineData(100, 300, 5, 50202UL)]
    public void RealisticTenSecondPassExpiry_BoundsActiveCapacityAndPreservesFairness(
        int targetUserCount,
        int totalUserCount,
        int churnCount,
        ulong runId)
    {
        var config = new SimulationConfig
        {
            RunId = runId,
            ScenarioName = $"pass10s-T{targetUserCount}-U{totalUserCount}-C{churnCount}",
            StartingNodeCount = 8,
            TargetUserCount = targetUserCount,
            TotalUserCount = totalUserCount,
            NodesAddedRemoved = churnCount,
            PassExpiryMs = 10_000,
            IncludeUnclaimedEvictedInActiveCount = true,
            UserArrivalWindowMs = 5_000,
            MaxSimulationDurationMs = 200_000,
        };

        var result = new DstSimulationEngine().Run(config);

        Assert.True(
            result.Completed && !result.TimedOut,
            $"Run {config.ScenarioName} failed to complete. Violations: {string.Join(" | ", result.InvariantViolations)}");
        Assert.Equal(totalUserCount, result.TotalUsersCompleted);
        Assert.Empty(result.InvariantViolations);
        Assert.Equal(0, result.TotalMonotonicPositionViolations);
        Assert.True(
            result.MaxConcurrentActivePasses <= targetUserCount,
            $"MaxConcurrentActivePasses ({result.MaxConcurrentActivePasses}) exceeded TargetUserCount ({targetUserCount}).");
        Assert.True(
            result.MaxConcurrentActivePasses > 0,
            "Expected active on-site passes to be tracked when PassExpiryMs = 10s.");
        Assert.True(
            result.EvictionFairness.NormalizedTau <= 0.005,
            $"Normalized tau {result.EvictionFairness.NormalizedTau:E4} exceeded 0.005.");
    }
}

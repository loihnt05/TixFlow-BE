using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// Advanced DST suite (Koopmans 2024, Sec. 9.4): simulates users closing their browser tab
/// mid-queue (stopping CheckIns) at 10%–35% dropout rates with concurrent node churn.
/// Verifies that Cleanup reclaims abandoned waiting/evicted tickets, QPID realigns its root
/// without stalling, and surviving users retain normalized Kendall-Tau &lt;= 0.005.
/// </summary>
public sealed class DstAdvancedDropoutTests
{
    [Theory]
    [InlineData(500, 100, 0, 0.15, 60101UL)]
    [InlineData(500, 50, 5, 0.25, 60102UL)]
    [InlineData(1000, 100, 3, 0.35, 60103UL)]
    public void UserDropoutsMidQueue_CleanupReclaimsAbandonedTicketsWithoutBreakingFairnessOrInvariants(
        int totalUsers,
        int targetUsers,
        int churnCount,
        double dropoutRate,
        ulong runId)
    {
        var config = new SimulationConfig
        {
            RunId = runId,
            ScenarioName = $"dropout-U{totalUsers}-T{targetUsers}-C{churnCount}-D{dropoutRate:P0}",
            StartingNodeCount = 8,
            TargetUserCount = targetUsers,
            TotalUserCount = totalUsers,
            NodesAddedRemoved = churnCount,
            UserDropoutRate = dropoutRate,
            TicketRefreshIntervalMs = 600,
            TicketExpiryMs = 3_000,
            UserArrivalWindowMs = 5_000,
            MaxSimulationDurationMs = 150_000,
        };

        var result = new DstSimulationEngine().Run(config);

        Assert.True(
            result.Completed && !result.TimedOut,
            $"Dropout run {config.ScenarioName} did not complete. Violations: {string.Join(" | ", result.InvariantViolations)}");
        Assert.Equal(totalUsers, result.TotalUsersJoined);
        Assert.Equal(totalUsers, result.TotalUsersCompleted + result.TotalUsersDroppedOut);
        Assert.True(result.TotalUsersDroppedOut > 0, "Expected simulated user dropouts to occur.");
        Assert.True(result.TotalUsersCompleted > 0, "Expected surviving users to complete.");
        Assert.Empty(result.InvariantViolations);
        Assert.Equal(0, result.TotalMonotonicPositionViolations);
        Assert.True(
            result.EvictionFairness.NormalizedTau <= 0.005,
            $"Surviving user tau {result.EvictionFairness.NormalizedTau:E4} exceeded 0.005.");
    }
}

using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// Full Koopmans (2024, Table 6.1) 27-combination Deterministic Simulation Testing matrix:
/// TargetUserCount in {20, 100, INF} x TotalUserCount in {100, 500, 2500} x NodesAddedRemoved in {0, 1, 5}
/// on an 8-node cluster with Uniform(10ms, 20ms) latency, 600ms ticket refresh, 500ms SWIM / 200ms timeout,
/// and 1000ms TAG eviction interval.
/// </summary>
public sealed class DstMatrix27CombinationsTests
{
    public static IEnumerable<object[]> All27Cells()
    {
        foreach (var cell in SimulationMatrix.BuildStandard27Cells())
        {
            yield return [cell.CellIndex, cell.CellId, cell.TargetUserCount, cell.TotalUserCount, cell.NodesAddedRemoved];
        }
    }

    [Theory]
    [MemberData(nameof(All27Cells))]
    public void Koopmans27MatrixCell_MaintainsZeroInvariantViolationsAndKendallTauWithinBound(
        int cellIndex,
        string cellId,
        int targetUserCount,
        int totalUserCount,
        int nodesAddedRemoved)
    {
        var cell = new MatrixCellDefinition(cellIndex, cellId, targetUserCount, totalUserCount, nodesAddedRemoved);

        // Run 5 deterministic seeded repetitions per cell in parallel (27 x 5 = 135 full 1ms-tick DST runs in CI).
        const int seedsPerCell = 5;
        var results = new SimulationResult[seedsPerCell];
        Parallel.For(0, seedsPerCell, rep =>
        {
            results[rep] = new DstSimulationEngine().Run(
                cell.CreateConfig(SimulationMatrix.DeriveRunId(cellIndex, rep)));
        });
        var summary = DstStatistics.Aggregate(cell, results);

        var firstViolations = results
            .SelectMany((r, idx) => r.InvariantViolations.Select(v => $"rep{idx}: {v}"))
            .Take(5)
            .ToArray();
        var tauInfo = string.Join(", ", results.Select((r, idx) => $"rep{idx}={r.EvictionFairness.NormalizedTau:E3}(req={r.TotalFailoverRequeues})"));

        Assert.Equal(seedsPerCell, summary.RunCount);
        Assert.All(results, r =>
        {
            var diag = r.InvariantViolations.Count > 0 ? $" Diag: {r.InvariantViolations[0]}" : string.Empty;
            Assert.True(r.Completed, $"Cell {cellId} run {r.RunId} did not complete.{diag}");
            Assert.False(r.TimedOut, $"Cell {cellId} run {r.RunId} timed out.{diag}");
            Assert.Equal(totalUserCount, r.TotalUsersCompleted);
            Assert.Equal(0, r.TotalMonotonicPositionViolations);
        });
        Assert.True(
            summary.TotalInvariantViolations == 0,
            $"Cell {cellId} violations ({summary.TotalInvariantViolations}): {string.Join(" || ", firstViolations)}");
        Assert.True(
            summary.MeanEvictionTau <= 0.005,
            $"Cell {cellId} mean tau {summary.MeanEvictionTau:E4} > 0.005. Taus: {tauInfo}");

        if (nodesAddedRemoved == 0)
        {
            Assert.True(
                summary.MaxEvictionTau <= 0.005,
                $"Steady cell {cellId} max tau {summary.MaxEvictionTau:E4} > 0.005. Taus: {tauInfo}");
        }
    }
}

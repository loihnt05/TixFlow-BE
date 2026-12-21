namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Aggregated multi-seed statistics for a single matrix cell or scenario (Koopmans Table 6.1 &amp; Appendix A.2).
/// </summary>
public sealed record DstCellSummary(
    MatrixCellDefinition Cell,
    int RunCount,
    int PassedRuns,
    int TotalInvariantViolations,
    double MeanEvictionTau,
    double MaxEvictionTau,
    double P95EvictionTau,
    double StdDevEvictionTau,
    double MeanLeaveTau,
    double MeanDrainTimeMs,
    long MaxDrainTimeMs,
    double MeanClusterMessages,
    int TotalFailoverRequeues,
    int TotalConflictRebuilds,
    long MaxRecoveryWindowMs,
    int MaxConcurrentActivePasses,
    double TargetTau)
{
    public bool AllRunsPassed => PassedRuns == RunCount && TotalInvariantViolations == 0 && MaxEvictionTau <= TargetTau;
}

/// <summary>
/// Computes descriptive statistics (mean, max, p95, sample/population stddev) over a batch of DST runs.
/// </summary>
public static class DstStatistics
{
    public static DstCellSummary Aggregate(
        MatrixCellDefinition cell,
        IReadOnlyList<SimulationResult> results,
        double targetTau = 0.005)
    {
        ArgumentNullException.ThrowIfNull(cell);
        ArgumentNullException.ThrowIfNull(results);

        if (results.Count == 0)
        {
            throw new ArgumentException("Cannot aggregate an empty result set.", nameof(results));
        }

        var taus = results.Select(r => r.EvictionFairness.NormalizedTau).OrderBy(x => x).ToArray();
        var leaveTaus = results.Select(r => r.LeaveFairness.NormalizedTau).ToArray();
        var drainTimes = results.Select(r => r.DrainTimeMs).ToArray();

        var meanTau = taus.Average();
        var maxTau = taus[^1];
        var p95Tau = Percentile(taus, 0.95);
        var stdDevTau = StandardDeviation(taus, meanTau);

        var meanLeaveTau = leaveTaus.Average();
        var meanDrain = drainTimes.Average();
        var maxDrain = drainTimes.Max();
        var meanMessages = results.Average(r => (double)r.TotalClusterMessagesSent);

        return new DstCellSummary(
            Cell: cell,
            RunCount: results.Count,
            PassedRuns: results.Count(r => r.PassedAllChecks),
            TotalInvariantViolations: results.Sum(r => r.InvariantViolations.Count),
            MeanEvictionTau: meanTau,
            MaxEvictionTau: maxTau,
            P95EvictionTau: p95Tau,
            StdDevEvictionTau: stdDevTau,
            MeanLeaveTau: meanLeaveTau,
            MeanDrainTimeMs: meanDrain,
            MaxDrainTimeMs: maxDrain,
            MeanClusterMessages: meanMessages,
            TotalFailoverRequeues: results.Sum(r => r.TotalFailoverRequeues),
            TotalConflictRebuilds: results.Sum(r => r.ConflictRebuildCount),
            MaxRecoveryWindowMs: results.Max(r => r.MaxObservedRecoveryWindowMs),
            MaxConcurrentActivePasses: results.Max(r => r.MaxConcurrentActivePasses),
            TargetTau: targetTau);
    }

    public static double Percentile(double[] sortedValues, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedValues);
        if (sortedValues.Length == 0)
        {
            return 0.0;
        }

        if (sortedValues.Length == 1)
        {
            return sortedValues[0];
        }

        var index = (int)Math.Ceiling(percentile * sortedValues.Length) - 1;
        index = Math.Clamp(index, 0, sortedValues.Length - 1);
        return sortedValues[index];
    }

    public static double StandardDeviation(double[] values, double mean)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length <= 1)
        {
            return 0.0;
        }

        var sumSquares = 0.0;
        foreach (var v in values)
        {
            var diff = v - mean;
            sumSquares += diff * diff;
        }

        return Math.Sqrt(sumSquares / values.Length);
    }
}

using System.Diagnostics;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

public sealed record DstMatrixRunReport(
    int SeedsPerCell,
    long PassExpiryMs,
    double UserDropoutRate,
    bool InterlaceMessages,
    TimeSpan WallClockElapsed,
    IReadOnlyList<DstCellSummary> Cells)
{
    public int TotalRuns => Cells.Sum(c => c.RunCount);

    public int TotalPassedRuns => Cells.Sum(c => c.PassedRuns);

    public int TotalInvariantViolations => Cells.Sum(c => c.TotalInvariantViolations);

    public double OverallMinMeanTau => Cells.Count == 0 ? 0.0 : Cells.Min(c => c.MeanEvictionTau);

    public double OverallMaxMeanTau => Cells.Count == 0 ? 0.0 : Cells.Max(c => c.MeanEvictionTau);

    public double OverallMaxSingleRunTau => Cells.Count == 0 ? 0.0 : Cells.Max(c => c.MaxEvictionTau);

    public bool AllCellsPassed => Cells.All(c => c.AllRunsPassed);
}

/// <summary>
/// Executes deterministic multi-seed sweeps across all 27 Koopmans (2024, Table 6.1) matrix cells
/// in parallel while preserving bit-for-bit reproducible per-seed RunId derivation and output order.
/// </summary>
public static class DstMatrixRunner
{
    public static DstMatrixRunReport RunStandard27Matrix(
        int seedsPerCell,
        long passExpiryMs = 0,
        double userDropoutRate = 0.0,
        bool interlaceMessages = false,
        ulong baseSeed = 0x517CC1B727220A95UL,
        int? maxDegreeOfParallelism = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seedsPerCell);

        var cells = SimulationMatrix.BuildStandard27Cells(passExpiryMs);
        return RunCells(cells, seedsPerCell, passExpiryMs, userDropoutRate, interlaceMessages, baseSeed, maxDegreeOfParallelism);
    }

    public static DstCellSummary RunSingleCell(
        MatrixCellDefinition cell,
        int seedsPerCell,
        double userDropoutRate = 0.0,
        bool interlaceMessages = false,
        ulong baseSeed = 0x517CC1B727220A95UL,
        int? maxDegreeOfParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(cell);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seedsPerCell);

        var results = new SimulationResult[seedsPerCell];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism ?? Environment.ProcessorCount,
        };

        Parallel.For(0, seedsPerCell, options, rep =>
        {
            var runId = SimulationMatrix.DeriveRunId(cell.CellIndex, rep, baseSeed);
            var config = cell.CreateConfig(runId, userDropoutRate, interlaceMessages);
            var engine = new DstSimulationEngine();
            results[rep] = engine.Run(config);
        });

        return DstStatistics.Aggregate(cell, results);
    }

    public static DstMatrixRunReport RunCells(
        IReadOnlyList<MatrixCellDefinition> cells,
        int seedsPerCell,
        long passExpiryMs = 0,
        double userDropoutRate = 0.0,
        bool interlaceMessages = false,
        ulong baseSeed = 0x517CC1B727220A95UL,
        int? maxDegreeOfParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seedsPerCell);

        var sw = Stopwatch.StartNew();
        var totalJobs = cells.Count * seedsPerCell;
        var allResults = new SimulationResult[totalJobs];

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism ?? Environment.ProcessorCount,
        };

        Parallel.For(0, totalJobs, options, jobIndex =>
        {
            var cellIdx = jobIndex / seedsPerCell;
            var repIdx = jobIndex % seedsPerCell;
            var cell = cells[cellIdx];
            var runId = SimulationMatrix.DeriveRunId(cell.CellIndex, repIdx, baseSeed);
            var config = cell.CreateConfig(runId, userDropoutRate, interlaceMessages);
            var engine = new DstSimulationEngine();
            allResults[jobIndex] = engine.Run(config);
        });

        var summaries = new List<DstCellSummary>(cells.Count);
        for (var i = 0; i < cells.Count; i++)
        {
            var slice = new ArraySegment<SimulationResult>(allResults, i * seedsPerCell, seedsPerCell);
            summaries.Add(DstStatistics.Aggregate(cells[i], slice));
        }

        sw.Stop();
        return new DstMatrixRunReport(
            SeedsPerCell: seedsPerCell,
            PassExpiryMs: passExpiryMs,
            UserDropoutRate: userDropoutRate,
            InterlaceMessages: interlaceMessages,
            WallClockElapsed: sw.Elapsed,
            Cells: summaries);
    }
}

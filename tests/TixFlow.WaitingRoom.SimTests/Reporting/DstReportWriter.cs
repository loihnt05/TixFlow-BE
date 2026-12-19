using System.Globalization;
using System.Text;
using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Reporting;

public sealed record AdvancedScenarioSummary(
    string ScenarioId,
    string Description,
    int RunCount,
    int PassedRuns,
    int TotalInvariantViolations,
    double MeanEvictionTau,
    double MaxEvictionTau,
    double MeanDrainTimeMs,
    int TotalDroppedOut,
    int TotalFailoverRequeues,
    int MaxConcurrentActivePasses);

/// <summary>
/// Exports deterministic simulation results to machine-readable CSV and thesis-ready Markdown
/// tables aligned with Koopmans (2024, Table 6.1 &amp; Appendix A.2) and TixFlow DVWR-P5 gates.
/// </summary>
public static class DstReportWriter
{
    public static string ToCsv(DstMatrixRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder(4096);
        sb.AppendLine(
            "cell_index,cell_id,target_users,total_users,churn_events,pass_expiry_ms,runs,passed_runs,invariant_violations,mean_eviction_tau,max_eviction_tau,p95_eviction_tau,stddev_eviction_tau,mean_leave_tau,mean_drain_ms,max_drain_ms,mean_cluster_messages,failover_requeues,conflict_rebuilds,max_recovery_ms,max_active_passes");

        foreach (var cell in report.Cells)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9:E4},{10:E4},{11:E4},{12:E4},{13:E4},{14:F1},{15},{16:F1},{17},{18},{19},{20}\n",
                cell.Cell.CellIndex,
                cell.Cell.CellId,
                cell.Cell.TargetLabel,
                cell.Cell.TotalUserCount,
                cell.Cell.NodesAddedRemoved,
                cell.Cell.PassExpiryMs,
                cell.RunCount,
                cell.PassedRuns,
                cell.TotalInvariantViolations,
                cell.MeanEvictionTau,
                cell.MaxEvictionTau,
                cell.P95EvictionTau,
                cell.StdDevEvictionTau,
                cell.MeanLeaveTau,
                cell.MeanDrainTimeMs,
                cell.MaxDrainTimeMs,
                cell.MeanClusterMessages,
                cell.TotalFailoverRequeues,
                cell.TotalConflictRebuilds,
                cell.MaxRecoveryWindowMs,
                cell.MaxConcurrentActivePasses);
        }

        return sb.ToString();
    }

    public static string ToMarkdownMatrixTable(DstMatrixRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder(8192);
        sb.AppendLine("| # | Tổ hợp (`CellId`) | Target | Users | Churn | Runs | Pass | Violations | Mean $\\tau$ | Max $\\tau$ | P95 $\\tau$ | Mean Drain (ms) | Requeues | Max Recovery (ms) |");
        sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var cell in report.Cells)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "| {0} | `{1}` | {2} | {3} | {4} | {5} | {6}/{5} | {7} | `{8:E3}` | `{9:E3}` | `{10:E3}` | {11:F0} | {12} | {13} |\n",
                cell.Cell.CellIndex + 1,
                cell.Cell.CellId,
                cell.Cell.TargetLabel,
                cell.Cell.TotalUserCount,
                cell.Cell.NodesAddedRemoved,
                cell.RunCount,
                cell.PassedRuns,
                cell.TotalInvariantViolations,
                cell.MeanEvictionTau,
                cell.MaxEvictionTau,
                cell.P95EvictionTau,
                cell.MeanDrainTimeMs,
                cell.TotalFailoverRequeues,
                cell.MaxRecoveryWindowMs);
        }

        return sb.ToString();
    }

    public static string ToMarkdownAdvancedTable(IReadOnlyList<AdvancedScenarioSummary> scenarios)
    {
        ArgumentNullException.ThrowIfNull(scenarios);

        var sb = new StringBuilder(2048);
        sb.AppendLine("| Kịch bản | Mô tả | Runs | Pass | Violations | Mean $\\tau$ | Max $\\tau$ | Mean Drain (ms) | Dropouts | Requeues | Max Active Passes |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var s in scenarios)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2} | {3}/{2} | {4} | `{5:E3}` | `{6:E3}` | {7:F0} | {8} | {9} | {10} |\n",
                s.ScenarioId,
                s.Description,
                s.RunCount,
                s.PassedRuns,
                s.TotalInvariantViolations,
                s.MeanEvictionTau,
                s.MaxEvictionTau,
                s.MeanDrainTimeMs,
                s.TotalDroppedOut,
                s.TotalFailoverRequeues,
                s.MaxConcurrentActivePasses);
        }

        return sb.ToString();
    }

    public static void WriteCsvFile(string path, DstMatrixRunReport report)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, ToCsv(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}

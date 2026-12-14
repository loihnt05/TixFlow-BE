namespace TixFlow.Application.WaitingRoom;

/// <summary>
/// Observed join and admission timestamps for a single waiting-room entry,
/// used to evaluate FIFO fairness via normalized Kendall-Tau distance.
/// </summary>
public sealed record QueueOrderObservation(string EntryId, long JoinedAtOrder, long AdmittedAtOrder);

/// <summary>
/// Summary of FIFO fairness measured with the normalized Kendall-Tau (bubble-sort) distance.
/// Target threshold follows Koopmans (2024): normalized tau &lt;= 0.005.
/// </summary>
public sealed record FairnessReport(
    int SampleSize,
    long DiscordantPairs,
    long TotalPairs,
    double NormalizedTau,
    long MaxBackwardDisplacement,
    bool MeetsTarget);

/// <summary>
/// Computes the normalized Kendall-Tau distance (Kendall, 1938; Koopmans, 2024)
/// in O(n log n) time using merge-sort inversion counting.
/// </summary>
public static class KendallTauFairness
{
    public const double DefaultTargetTau = 0.005;

    private static void ValidateInputs<T>(IReadOnlyList<T> joinOrder, IReadOnlyList<T> exitOrder, double targetTau)
    {
        ArgumentNullException.ThrowIfNull(joinOrder);
        ArgumentNullException.ThrowIfNull(exitOrder);
        if (targetTau is < 0 or > 1 || double.IsNaN(targetTau))
            throw new ArgumentOutOfRangeException(nameof(targetTau));
        if (joinOrder.Count != exitOrder.Count)
            throw new ArgumentException("Join and exit orders must contain the same number of entries.");
    }
}
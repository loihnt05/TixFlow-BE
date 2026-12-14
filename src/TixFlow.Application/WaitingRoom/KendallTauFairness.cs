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
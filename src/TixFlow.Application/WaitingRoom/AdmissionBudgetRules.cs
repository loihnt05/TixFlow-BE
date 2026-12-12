namespace TixFlow.Application.WaitingRoom;

public enum AdmissionHealth { Healthy, Degraded, Stopped }

public sealed record AdmissionTrafficWindow(int Requests, int HoldLatencySamples,
    int TooManyRequests, int ServerErrors, int HoldP95UpperBoundMs)
{
    public double Rate429 => Requests == 0 ? 0 : (double)TooManyRequests / Requests;
    public double Rate5xx => Requests == 0 ? 0 : (double)ServerErrors / Requests;
}

public sealed record AdmissionSignals(AdmissionTrafficWindow Traffic, double DbLatencyMs,
    double? WorkerAgeSeconds, bool BrokerAvailable, double OldestPendingSeconds)
{
    public int? PredictiveCap { get; init; }
    public string? ForecastModelVersion { get; init; }
    public double? ForecastHoldsPerSecond { get; init; }
}

public sealed record AdmissionAssessment(AdmissionHealth Health, string Reason);

public sealed record AdmissionBudgetDecision(int ConfiguredRate, int EffectiveRate,
    AdmissionHealth Health, string Reason, long UpdatedAtUnixMs, bool Changed,
    string SignalsJson);

public static class AdmissionBudgetRules
{
    public static AdmissionAssessment Assess(AdmissionSignals signals)
    {
        if (signals.WorkerAgeSeconds is null or > 30)
            return new(AdmissionHealth.Stopped, "WORKER_STALE");
        if (!signals.BrokerAvailable)
            return new(AdmissionHealth.Stopped, "BROKER_UNAVAILABLE");
        if (signals.OldestPendingSeconds >= 60)
            return new(AdmissionHealth.Stopped, "OUTBOX_BACKLOG");
        if (signals.DbLatencyMs >= 1500)
            return new(AdmissionHealth.Stopped, "DB_SLOW");
        if (signals.Traffic.Requests >= 5 && signals.Traffic.Rate5xx >= 0.20)
            return new(AdmissionHealth.Stopped, "HOLD_ERRORS");
        if (signals.Traffic.HoldLatencySamples >= 5 && signals.Traffic.HoldP95UpperBoundMs >= 4000)
            return new(AdmissionHealth.Stopped, "HOLD_LATENCY");
        if (signals.OldestPendingSeconds >= 15)
            return new(AdmissionHealth.Degraded, "OUTBOX_BACKLOG");
        if (signals.DbLatencyMs >= 300)
            return new(AdmissionHealth.Degraded, "DB_SLOW");
        if (signals.Traffic.Requests >= 5 && signals.Traffic.Rate5xx >= 0.05)
            return new(AdmissionHealth.Degraded, "HOLD_ERRORS");
        if (signals.Traffic.Requests >= 5 && signals.Traffic.Rate429 >= 0.10)
            return new(AdmissionHealth.Degraded, "THROTTLED");
        if (signals.Traffic.HoldLatencySamples >= 5 && signals.Traffic.HoldP95UpperBoundMs >= 2000)
            return new(AdmissionHealth.Degraded, "HOLD_LATENCY");
        return new(AdmissionHealth.Healthy, "HEALTHY");
    }
}

public interface IAdmissionBudgetStore
{
    Task RecordOutcomeAsync(Guid sessionId, int statusCode, long latencyMs, CancellationToken ct);
    Task<AdmissionTrafficWindow> ReadWindowAsync(Guid sessionId, CancellationToken ct);
    Task<AdmissionBudgetDecision> DecideAsync(Guid sessionId, int configuredRate,
        AdmissionAssessment assessment, AdmissionSignals signals, CancellationToken ct,
        int? predictiveCap = null);
    Task<AdmissionBudgetDecision?> CurrentAsync(Guid sessionId, CancellationToken ct);
}

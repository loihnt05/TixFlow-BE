using Microsoft.EntityFrameworkCore;
using TixFlow.Application.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class AdaptiveBudgetUpdater
{
    public static async Task<int> UpdateAsync(
        IServiceProvider services,
        TixFlowDbContext db,
        IAdmissionBudgetStore budgets,
        WaitingRoomPolicySnapshot policy,
        WorkerHealth worker,
        double dbProbeMs,
        PredictiveAdmissionOptions predictiveOptions,
        ITrafficForecaster forecaster,
        ILogger logger,
        CancellationToken stoppingToken)
    {
        AdmissionTrafficWindow traffic = await budgets.ReadWindowAsync(policy.EventSessionId, stoppingToken);
        var signals = new AdmissionSignals(traffic, dbProbeMs,
            worker.AgeSeconds, worker.BrokerAvailable, worker.OldestPendingSeconds);
        AdmissionAssessment assessment = AdmissionBudgetRules.Assess(signals);
        int? predictiveCap = null;

        if (predictiveOptions.BoundedAutoEnabled
            && predictiveOptions.CanarySessionIds.Contains(policy.EventSessionId))
        {
            try
            {
                var predictiveStore = services.GetRequiredService<PredictiveTrafficStore>();
                var windows = await predictiveStore.ReadAsync(policy.EventSessionId, stoppingToken);
                TrafficForecast forecast = forecaster.Predict(windows.Previous, windows.Latest)[0];
                predictiveCap = BoundedForecastAdmission.SelectCap(policy.MaxGrantsPerSecond,
                    forecast, windows.Previous.Holds + windows.Latest.Holds,
                    predictiveOptions.MinimumObservedHolds, assessment.Health);
                signals = signals with
                {
                    PredictiveCap = predictiveCap,
                    ForecastModelVersion = forecast.ModelVersion,
                    ForecastHoldsPerSecond = forecast.HoldsPerSecond
                };
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                WaitingRoomMetrics.ForecastFailures.Inc();
                logger.LogWarning("Predictive cap unavailable after {FailureType}; using adaptive budget",
                    exception.GetType().Name);
            }
        }

        AdmissionBudgetDecision decision = await budgets.DecideAsync(policy.EventSessionId,
            policy.MaxGrantsPerSecond, assessment, signals, stoppingToken, predictiveCap);
        if (decision.Changed)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO waiting_room_admission_decisions
                    (event_session_id, decided_at_utc, configured_rate, effective_rate,
                     classification, reason, signals_json)
                VALUES ({policy.EventSessionId},
                    {DateTimeOffset.FromUnixTimeMilliseconds(decision.UpdatedAtUnixMs)},
                    {decision.ConfiguredRate}, {decision.EffectiveRate},
                    {decision.Health.ToString()}, {decision.Reason},
                    CAST({decision.SignalsJson} AS jsonb))
                """, stoppingToken);
        }

        return decision.EffectiveRate;
    }
}

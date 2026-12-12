using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Modules.WaitingRoom;

internal sealed class ShadowForecastEvaluator(
    ITrafficForecaster forecaster,
    ILogger logger)
{
    private readonly Dictionary<Guid, int> _alertStreak = new();
    private readonly HashSet<Guid> _alerted = new();
    private readonly Dictionary<Guid, DateTimeOffset> _lastForecastLog = new();
    private readonly Dictionary<Guid, Queue<(DateTimeOffset At, TrafficForecast Forecast)>> _pendingForecasts = new();

    public void PruneInactive(IReadOnlyCollection<Guid> activeSessionIds)
    {
        foreach (Guid sessionId in _alertStreak.Keys.Where(id => !activeSessionIds.Contains(id)).ToArray())
        {
            _alertStreak.Remove(sessionId);
            _alerted.Remove(sessionId);
            _lastForecastLog.Remove(sessionId);
            _pendingForecasts.Remove(sessionId);
        }
    }

    public async Task<ShadowForecastAggregate> EvaluatePolicyAsync(
        WaitingRoomPolicySnapshot policy,
        int appliedRate,
        PredictiveTrafficStore predictiveStore,
        PredictiveAdmissionOptions options,
        ShadowForecastAggregate aggregate,
        CancellationToken stoppingToken)
    {
        try
        {
            var windows = await predictiveStore.ReadAsync(policy.EventSessionId, stoppingToken);
            TrafficForecast oneMinute = forecaster.Predict(windows.Previous, windows.Latest)[0];
            double joins = aggregate.Joins + oneMinute.JoinsPerSecond;
            ForecastRecommendation recommendation = ForecastRecommendationRules.Recommend(
                policy.MaxGrantsPerSecond, oneMinute);
            int recommendedBudget = aggregate.RecommendedBudget + recommendation.TargetGrantsPerSecond;
            DateTimeOffset forecastAt = DateTimeOffset.UtcNow;

            if (!_pendingForecasts.TryGetValue(policy.EventSessionId, out var pending))
                _pendingForecasts[policy.EventSessionId] = pending = new();

            double maxJoinError = aggregate.MaxJoinError;
            while (pending.Count > 0 && forecastAt - pending.Peek().At >= TimeSpan.FromSeconds(60))
            {
                var previousForecast = pending.Dequeue();
                ForecastError? error = ForecastErrorRules.CompareOneMinute(previousForecast.At,
                    forecastAt, previousForecast.Forecast, windows.Previous, windows.Latest);
                if (error is null) continue;
                WaitingRoomMetrics.ForecastEvaluations.Inc();
                maxJoinError = Math.Max(maxJoinError, error.AbsoluteErrorPerSecond);
                logger.LogInformation(
                    "ShadowForecastError SessionId {SessionId} ModelVersion {ModelVersion} ActualJoinsPerSecond {ActualJoinsPerSecond} AbsoluteErrorPerSecond {AbsoluteErrorPerSecond}",
                    policy.EventSessionId, previousForecast.Forecast.ModelVersion,
                    error.ActualJoinsPerSecond, error.AbsoluteErrorPerSecond);
            }

            if (!_lastForecastLog.TryGetValue(policy.EventSessionId, out DateTimeOffset lastLog)
                || forecastAt - lastLog >= TimeSpan.FromSeconds(30))
            {
                pending.Enqueue((forecastAt, oneMinute));
                logger.LogInformation(
                    "ShadowForecast SessionId {SessionId} WindowEndUtc {WindowEndUtc} PreviousJoins {PreviousJoins} LatestJoins {LatestJoins} PreviousStatus {PreviousStatus} LatestStatus {LatestStatus} PreviousHolds {PreviousHolds} LatestHolds {LatestHolds} ForecastJoinsPerSecond {ForecastJoinsPerSecond} ForecastStatusPerSecond {ForecastStatusPerSecond} ForecastHoldsPerSecond {ForecastHoldsPerSecond} ModelVersion {ModelVersion} ConfiguredGrantsPerSecond {ConfiguredGrantsPerSecond} AppliedGrantsPerSecond {AppliedGrantsPerSecond} RecommendedGrantsPerSecond {RecommendedGrantsPerSecond} RecommendationReason {RecommendationReason}",
                    policy.EventSessionId, forecastAt, windows.Previous.Joins, windows.Latest.Joins,
                    windows.Previous.StatusReads, windows.Latest.StatusReads,
                    windows.Previous.Holds, windows.Latest.Holds, oneMinute.JoinsPerSecond,
                    oneMinute.StatusReadsPerSecond, oneMinute.HoldsPerSecond, oneMinute.ModelVersion,
                    policy.MaxGrantsPerSecond, appliedRate,
                    recommendation.TargetGrantsPerSecond, recommendation.Reason);
                _lastForecastLog[policy.EventSessionId] = forecastAt;
            }

            bool risk = ForecastAlertRules.IsHighTraffic(windows.Previous,
                windows.Latest, oneMinute, options.MinimumObservedJoins,
                options.AlertJoinsPerSecond);
            _alertStreak[policy.EventSessionId] = risk
                ? _alertStreak.GetValueOrDefault(policy.EventSessionId) + 1 : 0;
            int alerts = aggregate.Alerts + (risk ? 1 : 0);
            if (_alertStreak[policy.EventSessionId] >= 2 && _alerted.Add(policy.EventSessionId))
                logger.LogWarning("Shadow forecast high join traffic for session {SessionId}: {JoinsPerSecond} joins/s",
                    policy.EventSessionId, oneMinute.JoinsPerSecond);
            if (!risk && _alerted.Remove(policy.EventSessionId))
                logger.LogInformation("Shadow forecast recovered for session {SessionId}", policy.EventSessionId);

            return new ShadowForecastAggregate(joins, alerts, recommendedBudget, maxJoinError);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            WaitingRoomMetrics.ForecastFailures.Inc();
            logger.LogWarning("Shadow forecast unavailable after {FailureType}", exception.GetType().Name);
            return aggregate;
        }
    }
}

internal readonly record struct ShadowForecastAggregate(
    double Joins,
    int Alerts,
    int RecommendedBudget,
    double MaxJoinError);

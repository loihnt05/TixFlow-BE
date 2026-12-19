using Prometheus;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.WaitingRoom;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomMetrics
{
    public static readonly Gauge QueueDepth = Metrics.CreateGauge("tixflow_waiting_room_queue_depth",
        "Total queued entries across configured waiting rooms on this API replica.");

    public static readonly Gauge ActivePolicies = Metrics.CreateGauge("tixflow_waiting_room_active_policies",
        "Number of active, on-sale waiting room policies on this API replica.");

    public static readonly Gauge ActiveSlots = Metrics.CreateGauge("tixflow_waiting_room_active_slots",
        "Number of admitted, bound, or active booking slots in Redis on this API replica.");

    public static readonly Gauge EffectiveBudget = Metrics.CreateGauge("tixflow_waiting_room_effective_grants_per_second",
        "Sum of current effective grant budgets across active waiting rooms on this API replica.");

    public static readonly Gauge StoppedPolicies = Metrics.CreateGauge("tixflow_waiting_room_adaptive_stopped_policies",
        "Number of adaptive waiting rooms with a zero or stale admission budget on this API replica.");

    public static readonly Gauge LastSuccess = Metrics.CreateGauge("tixflow_waiting_room_controller_last_success_seconds",
        "Unix time of the last successful waiting room controller loop.");

    public static readonly Counter Failures = Metrics.CreateCounter("tixflow_waiting_room_controller_failures_total",
        "Waiting room controller loop failures.");

    public static readonly Gauge ForecastJoins = Metrics.CreateGauge("tixflow_waiting_room_forecast_joins_per_second",
        "Shadow baseline forecast of joins per second across active policies at the one-minute horizon.");

    public static readonly Gauge ForecastAlerts = Metrics.CreateGauge("tixflow_waiting_room_forecast_alert_policies",
        "Number of active policies above the configured shadow join threshold.");

    public static readonly Gauge ForecastRecommendedBudget = Metrics.CreateGauge(
        "tixflow_waiting_room_forecast_recommended_grants_per_second",
        "Shadow advisory sum of recommended grant rates; not applied to admission.");

    public static readonly Counter ForecastFailures = Metrics.CreateCounter("tixflow_waiting_room_forecast_failures_total",
        "Shadow forecast failures, including unavailable telemetry.");

    public static readonly Gauge ForecastJoinError = Metrics.CreateGauge(
        "tixflow_waiting_room_forecast_join_absolute_error_per_second",
        "Largest evaluated one-minute join-rate absolute error across active sales on this replica.");

    public static readonly Counter ForecastEvaluations = Metrics.CreateCounter(
        "tixflow_waiting_room_forecast_evaluations_total",
        "One-minute shadow forecasts compared with observed join traffic.");

    public static readonly Gauge DvwrEffectiveDesiredUsers = Metrics.CreateGauge(
        "tixflow_dvwr_effective_desired_users",
        "Sum of effective TAG desired_user_count across active DVWR sessions.");

    public static readonly Gauge DvwrRecommendedDesiredUsers = Metrics.CreateGauge(
        "tixflow_dvwr_recommended_desired_users",
        "Sum of AI-recommended TAG desired_user_count across active DVWR sessions.");

    public static readonly Gauge DvwrFastPathSlots = Metrics.CreateGauge(
        "tixflow_dvwr_fast_path_slots",
        "Sum of effective fast-path user slots allocated across active DVWR sessions.");

    public static readonly Gauge DvwrHighSurgeSessions = Metrics.CreateGauge(
        "tixflow_dvwr_high_surge_sessions",
        "Number of active DVWR sessions currently classified in HighSurge traffic regime.");

    public static readonly Counter DvwrAiFallbacks = Metrics.CreateCounter(
        "tixflow_dvwr_ai_fallbacks_total",
        "Total DVWR AI control evaluations that fell back safely to the deterministic controller.");

    public static void ResetShadowMetrics()
    {
        ForecastJoins.Set(0);
        ForecastAlerts.Set(0);
        ForecastRecommendedBudget.Set(0);
        ForecastJoinError.Set(0);
    }

    public static async Task SamplePoliciesAsync(
        IReadOnlyList<WaitingRoomPolicySnapshot> policies,
        IConnectionMultiplexer redis,
        IAdmissionBudgetStore budgets,
        CancellationToken stoppingToken)
    {
        long depth = 0;
        long slots = 0;
        long effective = 0;
        int stopped = 0;
        IDatabase redisDb = redis.GetDatabase();

        foreach (WaitingRoomPolicySnapshot policy in policies)
        {
            depth += await redisDb.SortedSetLengthAsync($"wr:queue:{policy.EventSessionId:D}");
            slots += await redisDb.SortedSetLengthAsync($"wr:active:{policy.EventSessionId:D}");
            if (policy.State != WaitingRoomPolicyState.Active || !policy.SaleOpen) continue;
            if (!policy.AdaptiveEnabled)
            {
                effective += policy.MaxGrantsPerSecond;
                continue;
            }

            AdmissionBudgetDecision? current = await budgets.CurrentAsync(policy.EventSessionId, stoppingToken);
            if (current is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - current.UpdatedAtUnixMs > 15000)
                stopped++;
            else
            {
                effective += current.EffectiveRate;
                if (current.EffectiveRate == 0) stopped++;
            }
        }

        QueueDepth.Set(depth);
        ActiveSlots.Set(slots);
        EffectiveBudget.Set(effective);
        StoppedPolicies.Set(stopped);
    }
}

internal sealed record WaitingRoomPolicySnapshot(
    Guid EventSessionId,
    int MaxGrantsPerSecond,
    int MaxConcurrentAdmissions,
    bool AdaptiveEnabled,
    WaitingRoomPolicyState State,
    bool SaleOpen);

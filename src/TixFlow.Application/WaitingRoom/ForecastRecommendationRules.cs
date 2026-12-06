namespace TixFlow.Application.WaitingRoom;

public sealed record ForecastRecommendation(int TargetGrantsPerSecond, string Reason);

public static class ForecastRecommendationRules
{
    // Advisory only: this conservative cap requires workload validation before it can control grants.
    public static ForecastRecommendation Recommend(int configuredRate, TrafficForecast forecast,
        double targetUtilization = .8)
    {
        if (configuredRate < 1) throw new ArgumentOutOfRangeException(nameof(configuredRate));
        if (targetUtilization is <= 0 or > 1 || !double.IsFinite(targetUtilization))
            throw new ArgumentOutOfRangeException(nameof(targetUtilization));
        if (!double.IsFinite(forecast.HoldsPerSecond) || forecast.HoldsPerSecond < 0)
            return new(configuredRate, "FORECAST_UNAVAILABLE");
        if (forecast.HoldsPerSecond < configuredRate * targetUtilization)
            return new(configuredRate, "WITHIN_CAPACITY");
        return new(Math.Max(1, (int)Math.Floor(configuredRate * targetUtilization)),
            "PREDICTED_HOLD_PRESSURE");
    }
}

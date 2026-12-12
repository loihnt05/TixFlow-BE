namespace TixFlow.Application.WaitingRoom;

public static class BoundedForecastAdmission
{
    public static int SelectCap(int configuredRate, TrafficForecast forecast, int observedHoldRequests,
        int minimumObservedHolds, AdmissionHealth health)
    {
        if (configuredRate < 1) throw new ArgumentOutOfRangeException(nameof(configuredRate));
        if (health != AdmissionHealth.Healthy || observedHoldRequests < minimumObservedHolds
            || forecast.HorizonSeconds != 60
            || !forecast.ModelVersion.StartsWith("linear-v1-", StringComparison.Ordinal))
            return configuredRate;
        ForecastRecommendation recommendation = ForecastRecommendationRules.Recommend(configuredRate, forecast);
        return Math.Clamp(recommendation.TargetGrantsPerSecond,
            Math.Max(1, (int)Math.Floor(configuredRate * .8)), configuredRate);
    }
}

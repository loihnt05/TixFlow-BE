namespace TixFlow.Application.WaitingRoom;

public sealed record ForecastError(double ActualJoinsPerSecond, double AbsoluteErrorPerSecond);

public static class ForecastErrorRules
{
    public static ForecastError? CompareOneMinute(DateTimeOffset forecastAt, DateTimeOffset observedAt,
        TrafficForecast forecast, TrafficCounts previous30Seconds, TrafficCounts latest30Seconds)
    {
        if (forecast.HorizonSeconds != 60 || observedAt - forecastAt < TimeSpan.FromSeconds(60)
            || observedAt - forecastAt > TimeSpan.FromSeconds(70)
            || !double.IsFinite(forecast.JoinsPerSecond)) return null;
        double actual = (Math.Max(0, previous30Seconds.Joins) + Math.Max(0, latest30Seconds.Joins)) / 60d;
        return new(actual, Math.Abs(forecast.JoinsPerSecond - actual));
    }
}

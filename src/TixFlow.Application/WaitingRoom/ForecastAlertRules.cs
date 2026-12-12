namespace TixFlow.Application.WaitingRoom;

public static class ForecastAlertRules
{
    public static bool IsHighTraffic(TrafficCounts previous, TrafficCounts latest,
        TrafficForecast forecast, int minimumObservedJoins, double alertJoinsPerSecond) =>
        previous.Joins + latest.Joins >= minimumObservedJoins
        && forecast.HorizonSeconds == 60
        && double.IsFinite(forecast.JoinsPerSecond)
        && forecast.JoinsPerSecond >= alertJoinsPerSecond;
}

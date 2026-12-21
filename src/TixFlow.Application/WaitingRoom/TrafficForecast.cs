namespace TixFlow.Application.WaitingRoom;

public sealed record TrafficCounts(int Joins, int StatusReads, int Holds);

public sealed record TrafficForecast(int HorizonSeconds, double JoinsPerSecond,
    double StatusReadsPerSecond, double HoldsPerSecond, string ModelVersion);

public interface ITrafficForecaster
{
    IReadOnlyList<TrafficForecast> Predict(TrafficCounts previous30Seconds, TrafficCounts latest30Seconds);
}

// Reproducible baseline for shadow evaluation; a trained model must beat this on held-out events.
public sealed class BaselineTrafficForecaster : ITrafficForecaster
{
    private static readonly int[] Horizons = [60, 300, 900];

    public IReadOnlyList<TrafficForecast> Predict(TrafficCounts previous30Seconds, TrafficCounts latest30Seconds)
    {
        static double Rate(int previous, int latest, int horizon)
        {
            double recent = Math.Max(0, latest) / 30d;
            double old = Math.Max(0, previous) / 30d;
            double level = .7 * recent + .3 * old;
            double trend = Math.Clamp(recent - old, -level * .5, level * .5);
            return Math.Round(Math.Max(0, Math.Min(level * 2, level + trend * horizon / 60d)), 3);
        }

        return Horizons.Select(horizon => new TrafficForecast(horizon,
            Rate(previous30Seconds.Joins, latest30Seconds.Joins, horizon),
            Rate(previous30Seconds.StatusReads, latest30Seconds.StatusReads, horizon),
            Rate(previous30Seconds.Holds, latest30Seconds.Holds, horizon),
            "baseline-trend-v1")).ToArray();
    }
}

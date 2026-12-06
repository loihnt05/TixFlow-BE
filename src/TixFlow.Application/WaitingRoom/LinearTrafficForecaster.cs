using System.Text.Json;
using System.Security.Cryptography;

namespace TixFlow.Application.WaitingRoom;

public sealed class LinearTrafficForecaster : ITrafficForecaster
{
    private readonly ForecastModel model;

    public LinearTrafficForecaster(string path, string? expectedSha256 = null)
    {
        byte[] artifact = File.ReadAllBytes(path);
        if (expectedSha256 is not null && !string.Equals(Convert.ToHexString(SHA256.HashData(artifact)),
                expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Forecast model checksum differs from configuration.");
        model = JsonSerializer.Deserialize<ForecastModel>(artifact,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("Forecast model is empty.");
        if (string.IsNullOrWhiteSpace(model.Version) || model.Horizons is null
            || !new[] { 60, 300, 900 }.All(model.Horizons.ContainsKey)
            || model.Horizons.Values.Any(weights => weights is null || !Valid(weights.Joins)
                || !Valid(weights.StatusReads) || !Valid(weights.Holds)))
            throw new InvalidDataException("Forecast model has invalid weights or horizons.");
    }

    private static bool Valid(double[]? weights) => weights is { Length: 4 }
        && weights.All(value => double.IsFinite(value) && Math.Abs(value) <= 1_000_000);

    public IReadOnlyList<TrafficForecast> Predict(TrafficCounts previous30Seconds, TrafficCounts latest30Seconds)
    {
        static double PredictRate(double[] weights, int previous, int latest)
        {
            double oldRate = Math.Max(0, previous) / 30d;
            double recentRate = Math.Max(0, latest) / 30d;
            double value = weights[0] + weights[1] * oldRate
                + weights[2] * recentRate + weights[3] * (recentRate - oldRate);
            return double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, 1_000_000), 3) : 0;
        }

        return new[] { 60, 300, 900 }.Select(horizon =>
        {
            ForecastWeights weights = model.Horizons[horizon];
            return new TrafficForecast(horizon,
                PredictRate(weights.Joins, previous30Seconds.Joins, latest30Seconds.Joins),
                PredictRate(weights.StatusReads, previous30Seconds.StatusReads, latest30Seconds.StatusReads),
                PredictRate(weights.Holds, previous30Seconds.Holds, latest30Seconds.Holds),
                model.Version);
        }).ToArray();
    }

    public sealed record ForecastModel(string Version, Dictionary<int, ForecastWeights> Horizons);
    public sealed record ForecastWeights(double[] Joins, double[] StatusReads, double[] Holds);
}

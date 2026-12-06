using TixFlow.Application.WaitingRoom;
using Xunit;

namespace TixFlow.Api.Tests;

public sealed class PredictiveAdmissionTests
{
    private readonly ITrafficForecaster forecaster = new BaselineTrafficForecaster();

    [Fact]
    public void Forecast_exposes_all_configured_horizons()
    {
        var result = forecaster.Predict(new(30, 60, 9), new(60, 90, 12));
        Assert.Equal([60, 300, 900], result.Select(item => item.HorizonSeconds));
        Assert.All(result, item => Assert.Equal("baseline-trend-v1", item.ModelVersion));
    }

    [Fact]
    public void Increasing_arrivals_raise_the_one_minute_forecast()
    {
        var rising = forecaster.Predict(new(30, 30, 3), new(60, 60, 6))[0];
        var flat = forecaster.Predict(new(60, 60, 6), new(60, 60, 6))[0];
        Assert.True(rising.JoinsPerSecond > flat.JoinsPerSecond);
    }

    [Fact]
    public void Missing_traffic_does_not_create_a_spurious_alert()
    {
        var result = forecaster.Predict(new(0, 0, 0), new(0, 0, 0));
        Assert.All(result, item => Assert.Equal(0, item.JoinsPerSecond));
    }

    [Fact]
    public void Forecast_remains_finite_and_nonnegative_for_sparse_windows()
    {
        var result = forecaster.Predict(new(1000, 400, 100), new(0, 0, 0));
        Assert.All(result, item => Assert.True(double.IsFinite(item.JoinsPerSecond)
            && item.JoinsPerSecond >= 0 && double.IsFinite(item.StatusReadsPerSecond)
            && item.StatusReadsPerSecond >= 0 && double.IsFinite(item.HoldsPerSecond)
            && item.HoldsPerSecond >= 0));
    }

    [Fact]
    public void Alert_requires_sufficient_observations_and_one_minute_horizon()
    {
        var previous = new TrafficCounts(4, 0, 0);
        var latest = new TrafficCounts(5, 0, 0);
        var high = new TrafficForecast(60, 101, 0, 0, "test");
        Assert.False(ForecastAlertRules.IsHighTraffic(previous, latest, high, 10, 100));
        Assert.True(ForecastAlertRules.IsHighTraffic(previous, latest with { Joins = 6 }, high, 10, 100));
        Assert.False(ForecastAlertRules.IsHighTraffic(previous, latest with { Joins = 6 },
            high with { HorizonSeconds = 300 }, 10, 100));
        Assert.False(ForecastAlertRules.IsHighTraffic(previous, latest with { Joins = 6 },
            high with { JoinsPerSecond = double.NaN }, 10, 100));
    }

    [Fact]
    public void Trained_model_loads_all_horizons_and_keeps_rates_nonnegative()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"version":"linear-test","horizons":{
                  "60":{"joins":[0,0,1,0],"statusReads":[0,0,1,0],"holds":[0,0,1,0]},
                  "300":{"joins":[0,0,1,0],"statusReads":[0,0,1,0],"holds":[0,0,1,0]},
                  "900":{"joins":[0,0,1,0],"statusReads":[0,0,1,0],"holds":[0,0,1,0]}}
                }
                """);
            ITrafficForecaster trained = new LinearTrafficForecaster(path);
            var result = trained.Predict(new(30, 30, 3), new(60, 60, 6));
            Assert.Equal(3, result.Count);
            Assert.Equal(2, result[0].JoinsPerSecond);
            Assert.All(result, item => Assert.Equal("linear-test", item.ModelVersion));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Trained_model_rejects_missing_horizons()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"version":"incomplete","horizons":{
                  "60":{"joins":[0,0,1,0],"statusReads":[0,0,1,0],"holds":[0,0,1,0]}}
                }
                """);
            Assert.Throws<InvalidDataException>(() => new LinearTrafficForecaster(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Trained_model_rejects_wrong_checksum()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            Assert.Throws<InvalidDataException>(() => new LinearTrafficForecaster(path,
                new string('0', 64)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Advisory_caps_grants_only_when_forecast_hold_pressure_is_high()
    {
        var low = new TrafficForecast(60, 100, 200, 3, "test");
        var high = low with { HoldsPerSecond = 9 };
        Assert.Equal(10, ForecastRecommendationRules.Recommend(10, low).TargetGrantsPerSecond);
        ForecastRecommendation recommendation = ForecastRecommendationRules.Recommend(10, high);
        Assert.Equal(8, recommendation.TargetGrantsPerSecond);
        Assert.Equal("PREDICTED_HOLD_PRESSURE", recommendation.Reason);
        Assert.Equal(1, ForecastRecommendationRules.Recommend(1, high).TargetGrantsPerSecond);
        Assert.Equal("FORECAST_UNAVAILABLE", ForecastRecommendationRules.Recommend(10,
            high with { HoldsPerSecond = double.NaN }).Reason);
    }

    [Fact]
    public void Live_error_waits_for_full_horizon_and_uses_next_minute()
    {
        DateTimeOffset at = DateTimeOffset.Parse("2026-12-06T00:00:00Z");
        var forecast = new TrafficForecast(60, 2, 0, 0, "test");
        Assert.Null(ForecastErrorRules.CompareOneMinute(at, at.AddSeconds(55), forecast,
            new(30, 0, 0), new(30, 0, 0)));
        ForecastError? error = ForecastErrorRules.CompareOneMinute(at, at.AddSeconds(60), forecast,
            new(30, 0, 0), new(30, 0, 0));
        Assert.NotNull(error);
        Assert.Equal(1, error.ActualJoinsPerSecond);
        Assert.Equal(1, error.AbsoluteErrorPerSecond);
    }

    [Fact]
    public void Bounded_auto_never_exceeds_policy_or_cuts_more_than_twenty_percent()
    {
        var forecast = new TrafficForecast(60, 100, 200, 50, "linear-v1-reviewed");
        Assert.Equal(8, BoundedForecastAdmission.SelectCap(10, forecast, 30, 20, AdmissionHealth.Healthy));
        Assert.Equal(10, BoundedForecastAdmission.SelectCap(10, forecast, 19, 20, AdmissionHealth.Healthy));
        Assert.Equal(10, BoundedForecastAdmission.SelectCap(10, forecast, 30, 20, AdmissionHealth.Degraded));
        Assert.Equal(10, BoundedForecastAdmission.SelectCap(10,
            forecast with { ModelVersion = "baseline-trend-v1" }, 30, 20, AdmissionHealth.Healthy));
        Assert.Equal(1, BoundedForecastAdmission.SelectCap(1, forecast, 30, 20, AdmissionHealth.Healthy));
    }
}

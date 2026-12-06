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
}

using TixFlow.WaitingRoom.Core.Control;

namespace TixFlow.Api.Modules.WaitingRoom;

public sealed class PredictiveAdmissionOptions
{
    public bool ShadowEnabled { get; set; }
    public bool BoundedAutoEnabled { get; set; }
    public AiControlMode ControlMode { get; set; } = AiControlMode.Shadow;
    public bool KillSwitchActive { get; set; }
    public Guid[] CanarySessionIds { get; set; } = [];
    public int MinimumObservedHolds { get; set; } = 20;
    public string? ModelPath { get; set; }
    public string? ModelSha256 { get; set; }
    public double AlertJoinsPerSecond { get; set; } = 100;
    public double LowTrafficJoinsPerSecond { get; set; } = 5;
    public int MinimumObservedJoins { get; set; } = 10;
    public int MaxFastPathSlots { get; set; } = 25;
    public int BaseRefreshIntervalMs { get; set; } = 3_000;
    public int SurgeRefreshIntervalMs { get; set; } = 4_500;
    public double MinForecastConfidence { get; set; } = 0.60;
    public double MinDataQuality { get; set; } = 0.60;
    public int ForecastTtlSeconds { get; set; } = 90;
}

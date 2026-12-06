namespace TixFlow.Api.Modules.WaitingRoom;

public sealed class PredictiveAdmissionOptions
{
    public bool ShadowEnabled { get; set; }
    public bool BoundedAutoEnabled { get; set; }
    public Guid[] CanarySessionIds { get; set; } = [];
    public int MinimumObservedHolds { get; set; } = 20;
    public string? ModelPath { get; set; }
    public string? ModelSha256 { get; set; }
    public double AlertJoinsPerSecond { get; set; } = 100;
    public int MinimumObservedJoins { get; set; } = 10;
}

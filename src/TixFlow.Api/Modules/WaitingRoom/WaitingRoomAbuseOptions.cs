namespace TixFlow.Api.Modules.WaitingRoom;

public sealed class WaitingRoomAbuseOptions
{
    public bool Enabled { get; init; } = true;
    public int SubjectJoinsPerMinute { get; init; } = 60;
    public int IpJoinsPerMinute { get; init; } = 1000;
    public int DistinctSubjectsBeforeChallenge { get; init; } = 80;
    public int StatusReadsPerMinute { get; init; } = 120;
}

public sealed class TurnstileOptions
{
    public bool Enabled { get; init; }
    public string SiteKey { get; init; } = string.Empty;
    public string Secret { get; init; } = string.Empty;
}

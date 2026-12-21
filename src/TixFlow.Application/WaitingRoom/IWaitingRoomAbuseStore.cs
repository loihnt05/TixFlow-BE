namespace TixFlow.Application.WaitingRoom;

public enum WaitingRoomJoinAccess { Allowed, ChallengeRequired, RateLimited }

public sealed record WaitingRoomAbuseLimits(int SubjectJoinsPerMinute, int IpJoinsPerMinute,
    int DistinctSubjectsBeforeChallenge, int StatusReadsPerMinute);

public interface IWaitingRoomAbuseStore
{
    Task<WaitingRoomJoinAccess> CheckJoinAsync(Guid sessionId, string subject, string ip,
        WaitingRoomAbuseLimits limits, bool challengeEnabled, CancellationToken ct);
    Task<bool> CheckStatusAsync(string subject, int limit, CancellationToken ct);
    Task MarkChallengePassedAsync(Guid sessionId, string subject, string ip, CancellationToken ct);
}

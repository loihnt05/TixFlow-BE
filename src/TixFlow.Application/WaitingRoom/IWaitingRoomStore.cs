namespace TixFlow.Application.WaitingRoom;

public sealed record QueueEntrySnapshot(
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    long Sequence,
    long JoinedAtUnixMs,
    long ExpiresAtUnixMs,
    long? PositionEstimate,
    Guid? GrantId);

public interface IWaitingRoomStore
{
    Task<QueueEntrySnapshot> JoinAsync(Guid eventSessionId, string subject, CancellationToken cancellationToken);
    Task<QueueEntrySnapshot?> GetAsync(Guid queueId, string subject, CancellationToken cancellationToken);
    Task<bool> AbandonAsync(Guid queueId, string subject, CancellationToken cancellationToken);
    Task RejectAsync(Guid queueId, string subject, CancellationToken cancellationToken);

    // Redis atomically enforces both the per-second budget and concurrent admission leases.
    Task<QueueEntrySnapshot?> GrantNextAsync(Guid eventSessionId, int maxGrantsPerSecond,
        CancellationToken cancellationToken, int maxConcurrentAdmissions = 500,
        bool adaptiveEnabled = false);
    Task<string> BindIntentAsync(Guid queueId, Guid eventSessionId, Guid grantId, string subject,
        string idempotencyKeyHash, string requestHash, CancellationToken cancellationToken);
    Task<bool> ActivateAsync(Guid queueId, Guid eventSessionId, Guid holdId,
        DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);
    Task ReleaseAsync(Guid queueId, Guid eventSessionId, Guid holdId, CancellationToken cancellationToken);
    Task RestoreAsync(Guid queueId, Guid eventSessionId, Guid holdId,
        DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<WaitingRoomLease>> ListLeasesAsync(Guid eventSessionId, CancellationToken cancellationToken);
}

public sealed record WaitingRoomLease(Guid QueueId, Guid? HoldId, string Status, long ExpiresAtUnixMs);

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

public sealed record WaitingRoomSaleSnapshot(
    bool SessionExists,
    bool SessionClosed,
    bool? IsClosed,
    WaitingRoomPolicyState? PolicyState,
    int MaxGrantsPerSecond,
    bool AdaptiveEnabled,
    int MaxConcurrentAdmissions = 500);

// A short, bounded cache collapses simultaneous join/status reads for the same sale.
// A stale open result can be returned for at most 100 ms; Booking still checks sale state.
public sealed class WaitingRoomSaleStateCache : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 512 });
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<bool?> IsClosedAsync(Guid sessionId, TixFlowDbContext db, CancellationToken ct) =>
        (await GetSnapshotAsync(sessionId, db, ct)).IsClosed;

    public void Invalidate(Guid sessionId) => cache.Remove(sessionId);

    public async Task<WaitingRoomSaleSnapshot> GetSnapshotAsync(
        Guid sessionId, TixFlowDbContext db, CancellationToken ct)
    {
        if (cache.TryGetValue(sessionId, out WaitingRoomSaleSnapshot? cached)) return cached!;
        SemaphoreSlim gate = gates[sessionId.GetHashCode() & 63];
        await gate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(sessionId, out cached)) return cached!;
            var row = await db.EventSessions.AsNoTracking()
                .Where(session => session.Id == sessionId)
                .Select(session => new
                {
                    SessionClosed = session.Status == SessionStatus.SoldOut
                        || session.Status == SessionStatus.Cancelled
                        || session.Status == SessionStatus.Completed
                        || session.Event.Status != EventStatus.Published,
                    Policy = db.WaitingRoomPolicies
                        .Where(policy => policy.EventSessionId == sessionId)
                        .Select(policy => new
                        {
                            policy.State,
                            policy.MaxGrantsPerSecond,
                            policy.AdaptiveEnabled,
                            policy.MaxConcurrentAdmissions
                        })
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(ct);

            WaitingRoomSaleSnapshot snapshot = row is null
                ? new WaitingRoomSaleSnapshot(false, true, null, null, 0, false, 0)
                : new WaitingRoomSaleSnapshot(
                    true,
                    row.SessionClosed,
                    row.SessionClosed
                        || row.Policy is { State: WaitingRoomPolicyState.Closed or WaitingRoomPolicyState.Disabled },
                    row.Policy?.State,
                    row.Policy?.MaxGrantsPerSecond ?? 0,
                    row.Policy?.AdaptiveEnabled ?? false,
                    row.Policy?.MaxConcurrentAdmissions ?? 500);

            cache.Set(sessionId, snapshot, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMilliseconds(100), Size = 1
            });
            return snapshot;
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        cache.Dispose();
        foreach (SemaphoreSlim gate in gates) gate.Dispose();
    }
}

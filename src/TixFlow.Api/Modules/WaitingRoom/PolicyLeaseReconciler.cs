using Microsoft.EntityFrameworkCore;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class PolicyLeaseReconciler
{
    public static async Task ReconcileAsync(
        TixFlowDbContext db,
        IWaitingRoomStore store,
        Guid eventSessionId,
        bool pruneStaleLeases,
        CancellationToken stoppingToken)
    {
        // PostgreSQL is the durable record of a Hold. Rebuild missing Redis
        // leases before this replica can issue another admission.
        var holds = await db.Holds.AsNoTracking()
            .Where(hold => hold.EventSessionId == eventSessionId
                && hold.AdmissionQueueId != null && hold.Status == HoldStatus.Active
                && hold.ExpiresAtUtc > DateTimeOffset.UtcNow)
            .Select(hold => new { hold.Id, hold.AdmissionQueueId, hold.ExpiresAtUtc })
            .ToListAsync(stoppingToken);
        foreach (var hold in holds)
            await store.RestoreAsync(hold.AdmissionQueueId!.Value, eventSessionId,
                hold.Id, hold.ExpiresAtUtc, stoppingToken);

        if (!pruneStaleLeases) return;

        IReadOnlyList<WaitingRoomLease> leases = await store.ListLeasesAsync(eventSessionId, stoppingToken);
        foreach (WaitingRoomLease lease in leases.Where(lease => lease.Status == "Active" && lease.HoldId.HasValue))
        {
            bool stillActive = await db.Holds.AsNoTracking().AnyAsync(hold =>
                hold.Id == lease.HoldId && hold.AdmissionQueueId == lease.QueueId
                && hold.Status == HoldStatus.Active && hold.ExpiresAtUtc > DateTimeOffset.UtcNow,
                stoppingToken);
            if (!stillActive)
                await store.ReleaseAsync(lease.QueueId, eventSessionId, lease.HoldId!.Value, stoppingToken);
        }
    }
}

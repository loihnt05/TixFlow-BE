using System.Collections.Concurrent;

namespace TixFlow.Api.Modules.WaitingRoom;

public enum PassIntentBindStatus
{
    Ok = 0,
    Conflict = 1,
}

/// <summary>
/// Thread-safe, zero-SPOF 1-to-1 binding ledger enforcing that each cryptographically signed
/// DVWR <c>WaitingRoomPass</c> can only be bound to a single <c>(IdempotencyKeyHash, RequestHash)</c>
/// Hold creation intent, while permitting idempotent retries of the exact same intent and remembering
/// the issuing DVWR node ID for prompt Pass release when the Hold finishes.
/// </summary>
public sealed class DistributedPassIntentLedger(TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, BoundPassIntent> _bindings = new();
    private long _lastPruneMs;

    public PassIntentBindStatus TryBindIntent(
        Guid passId,
        Guid eventSessionId,
        string subject,
        uint issuingNodeId,
        string idempotencyKeyHash,
        string requestHash,
        long expiresAtUnixMs)
    {
        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        MaybePruneExpired(nowMs);

        var candidate = new BoundPassIntent(
            passId,
            eventSessionId,
            subject,
            issuingNodeId,
            idempotencyKeyHash,
            requestHash,
            Math.Max(expiresAtUnixMs, nowMs + (long)TimeSpan.FromMinutes(15).TotalMilliseconds));

        var existing = _bindings.GetOrAdd(passId, candidate);
        if (ReferenceEquals(existing, candidate))
        {
            return PassIntentBindStatus.Ok;
        }

        var sameIntent = existing.EventSessionId == eventSessionId
            && string.Equals(existing.Subject, subject, StringComparison.Ordinal)
            && string.Equals(existing.IdempotencyKeyHash, idempotencyKeyHash, StringComparison.Ordinal)
            && string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal);

        return sameIntent ? PassIntentBindStatus.Ok : PassIntentBindStatus.Conflict;
    }

    public uint? TryGetIssuingNodeId(Guid passId)
        => _bindings.TryGetValue(passId, out var binding) ? binding.IssuingNodeId : null;

    public void ExtendForActiveHold(Guid passId, DateTimeOffset holdExpiresAtUtc)
    {
        var holdExpiryMs = holdExpiresAtUtc.ToUnixTimeMilliseconds();
        if (_bindings.TryGetValue(passId, out var existing) && holdExpiryMs > existing.RetentionUntilMs)
        {
            _bindings[passId] = existing with { RetentionUntilMs = holdExpiryMs };
        }
    }

    private void MaybePruneExpired(long nowMs)
    {
        var previous = Interlocked.Read(ref _lastPruneMs);
        if (nowMs - previous < 60_000)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastPruneMs, nowMs, previous) != previous)
        {
            return;
        }

        foreach (var (id, binding) in _bindings)
        {
            if (binding.RetentionUntilMs <= nowMs)
            {
                _bindings.TryRemove(id, out _);
            }
        }
    }

    private sealed record BoundPassIntent(
        Guid PassId,
        Guid EventSessionId,
        string Subject,
        uint IssuingNodeId,
        string IdempotencyKeyHash,
        string RequestHash,
        long RetentionUntilMs);
}

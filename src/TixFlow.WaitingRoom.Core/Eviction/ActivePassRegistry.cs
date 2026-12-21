using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Per-node registry of active on-site <see cref="WaitingRoomPass"/> entries issued or refreshed
/// on this node (Koopmans 2024, Sec. 4.2.3 &amp; 4.5). Supports explicit release when a TixFlow Hold
/// finishes (Paid / Cancelled / Expired) and periodic expiry cleanup.
/// </summary>
public sealed class ActivePassRegistry
{
    private readonly Dictionary<TicketIdentifier, WaitingRoomPass> _passes = new();

    public int TotalStoredCount => _passes.Count;

    public bool Contains(TicketIdentifier ticketId) => _passes.ContainsKey(ticketId);

    public bool TryGet(TicketIdentifier ticketId, out WaitingRoomPass? pass)
        => _passes.TryGetValue(ticketId, out pass);

    public void RegisterOrRefresh(WaitingRoomPass pass)
    {
        ArgumentNullException.ThrowIfNull(pass);
        _passes[pass.Identifier] = pass;
    }

    public bool Release(TicketIdentifier ticketId) => _passes.Remove(ticketId);

    /// <summary>
    /// Counts passes that have not yet expired at <paramref name="nowUnixMs"/>.
    /// </summary>
    public int CountActive(long nowUnixMs)
    {
        var count = 0;
        foreach (var pass in _passes.Values)
        {
            if (!pass.IsExpired(nowUnixMs))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Periodically removes expired passes from this node's active-user table (Koopmans Sec. 4.2.3).
    /// </summary>
    public int CleanupExpired(long nowUnixMs)
    {
        if (_passes.Count == 0)
        {
            return 0;
        }

        List<TicketIdentifier>? expired = null;
        foreach (var (id, pass) in _passes)
        {
            if (pass.IsExpired(nowUnixMs))
            {
                expired ??= [];
                expired.Add(id);
            }
        }

        if (expired is null)
        {
            return 0;
        }

        foreach (var id in expired)
        {
            _passes.Remove(id);
        }

        return expired.Count;
    }
}

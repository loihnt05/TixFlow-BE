using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;
using TixFlow.WaitingRoom.Node.Configuration;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Cluster;

/// <summary>
/// Manages multiple isolated per-<see cref="EventSessionKey"/> DVWR waiting room instances
/// inside a single <c>TixFlow.WaitingRoom.Node</c> process and coordinates dynamic peer joins
/// across all active sessions.
/// </summary>
public sealed class ClusterSessionManager
{
    private readonly ConcurrentDictionary<Guid, SessionWaitingRoomInstance> _sessions = new();
    private readonly NodePeerDirectory _peers;
    private readonly HttpClusterDispatcher _dispatcher;
    private readonly ISimulationClock _clock;
    private readonly ITokenSigner _signer;
    private readonly NodeRuntimeOptions _options;

    public ClusterSessionManager(
        NodePeerDirectory peers,
        HttpClusterDispatcher dispatcher,
        ISimulationClock clock,
        ITokenSigner signer,
        IOptions<NodeRuntimeOptions> options)
    {
        _peers = peers;
        _dispatcher = dispatcher;
        _clock = clock;
        _signer = signer;
        _options = options.Value;
    }

    public NodeId SelfId => _peers.SelfId;

    public NodePeerDirectory Peers => _peers;

    public SessionWaitingRoomInstance GetOrCreateSession(Guid eventSessionId, int? desiredUserCount = null)
    {
        var instance = _sessions.GetOrAdd(eventSessionId, id => CreateInstance(id, desiredUserCount));
        instance.InitializeWithKnownPeers(_peers.GetOrderedNodeIds());
        return instance;
    }

    public SessionWaitingRoomInstance GetOrCreateForTreeUpdate(Guid eventSessionId)
        => _sessions.GetOrAdd(eventSessionId, id => CreateInstance(id, desiredUserCount: null));

    public bool TryGetSession(Guid eventSessionId, out SessionWaitingRoomInstance? instance)
        => _sessions.TryGetValue(eventSessionId, out instance);

    public IReadOnlyList<SessionWaitingRoomInstance> SnapshotSessions()
        => _sessions.Values.ToList();

    /// <summary>
    /// Registers a newly joined peer node in the directory and dynamically adds it to every
    /// active session's spanning tree via <c>MembershipEngine.InitiateAddNode</c>.
    /// </summary>
    public PeerRegisterResponseDto RegisterPeer(NodeId joiningNodeId, string joiningPublicUrl)
    {
        _peers.RegisterOrUpdate(joiningNodeId, joiningPublicUrl);

        foreach (var session in _sessions.Values)
        {
            session.InitiateAddPeer(joiningNodeId);
        }

        return new PeerRegisterResponseDto(
            ResponderNodeId: SelfId.Value,
            KnownPeers: _peers.SnapshotMap(),
            ActiveSessionIds: _sessions.Keys.ToArray());
    }

    /// <summary>
    /// Applies the peer directory and active session list received from a bootstrap peer during startup.
    /// </summary>
    public void ApplyBootstrapResponse(PeerRegisterResponseDto response)
    {
        ArgumentNullException.ThrowIfNull(response);
        _peers.Merge(response.KnownPeers);

        foreach (var sessionId in response.ActiveSessionIds)
        {
            _sessions.GetOrAdd(sessionId, id => CreateInstance(id, desiredUserCount: null));
        }
    }

    public NodeClusterStatusDto GetNodeStatus()
    {
        var sessionStatuses = _sessions
            .OrderBy(kv => kv.Key)
            .Select(kv => kv.Value.GetStatusSnapshot())
            .ToArray();

        return new NodeClusterStatusDto(
            NodeId: SelfId.Value,
            PublicUrl: _peers.SelfUri.ToString().TrimEnd('/'),
            KnownPeers: _peers.SnapshotMap(),
            Sessions: sessionStatuses);
    }

    private SessionWaitingRoomInstance CreateInstance(Guid eventSessionId, int? desiredUserCount)
    {
        var key = new EventSessionKey(eventSessionId);
        var transport = _dispatcher.CreateSessionTransport(key);
        var seed = unchecked((ulong)Environment.TickCount64 ^ (SelfId.Value * 0x9E3779B97F4A7C15UL) ^ (ulong)eventSessionId.GetHashCode());
        var random = new SeededRandom(seed);

        return new SessionWaitingRoomInstance(
            key,
            SelfId,
            _clock,
            random,
            transport,
            _signer,
            _options,
            desiredUserCount);
    }
}

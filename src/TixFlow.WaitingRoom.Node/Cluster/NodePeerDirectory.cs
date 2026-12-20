using System.Collections.Concurrent;
using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Node.Cluster;

/// <summary>
/// Thread-safe endpoint directory mapping DVWR <see cref="NodeId"/> values to their base HTTP URLs.
/// Updated dynamically via <c>/internal/peers/register</c>, <c>/internal/membership/join</c>, and
/// <c>MembershipTreeUpdate</c> peer maps so nodes added at runtime are immediately reachable.
/// </summary>
public sealed class NodePeerDirectory
{
    private readonly ConcurrentDictionary<NodeId, Uri> _peers = new();

    public NodePeerDirectory(NodeId selfId, string selfPublicUrl, IReadOnlyDictionary<uint, string>? initialPeers = null)
    {
        SelfId = selfId;
        SelfUri = NormalizeUri(selfPublicUrl);
        _peers[selfId] = SelfUri;

        if (initialPeers is not null)
        {
            foreach (var (id, url) in initialPeers)
            {
                if (id > 0 && !string.IsNullOrWhiteSpace(url))
                {
                    RegisterOrUpdate(new NodeId(id), url);
                }
            }
        }
    }

    public NodeId SelfId { get; }

    public Uri SelfUri { get; }

    public bool TryGetUri(NodeId nodeId, out Uri? uri)
        => _peers.TryGetValue(nodeId, out uri);

    public void RegisterOrUpdate(NodeId nodeId, string url)
    {
        if (nodeId.Value == 0 || !TryNormalizeUri(url, out var normalized) || normalized is null)
        {
            return;
        }

        _peers[nodeId] = normalized;
    }

    public void Merge(IReadOnlyDictionary<uint, string>? peerMap)
    {
        if (peerMap is null || peerMap.Count == 0)
        {
            return;
        }

        foreach (var (id, url) in peerMap)
        {
            if (id > 0 && !string.IsNullOrWhiteSpace(url))
            {
                RegisterOrUpdate(new NodeId(id), url);
            }
        }
    }

    public bool Remove(NodeId nodeId)
        => nodeId != SelfId && _peers.TryRemove(nodeId, out _);

    public IReadOnlyList<NodeId> GetOrderedNodeIds()
    {
        var ids = _peers.Keys.ToList();
        ids.Sort();
        return ids;
    }

    public Dictionary<uint, string> SnapshotMap()
    {
        var result = new Dictionary<uint, string>(_peers.Count);
        foreach (var (nodeId, uri) in _peers)
        {
            result[nodeId.Value] = uri.ToString().TrimEnd('/');
        }

        return result;
    }

    private static Uri NormalizeUri(string rawUrl)
    {
        var trimmed = rawUrl.Trim().TrimEnd('/') + "/";
        return new Uri(trimmed, UriKind.Absolute);
    }

    private static bool TryNormalizeUri(string? rawUrl, out Uri? uri)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            uri = null;
            return false;
        }

        var trimmed = rawUrl.Trim().TrimEnd('/') + "/";
        return Uri.TryCreate(trimmed, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}

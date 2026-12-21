using System.Text;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Modules.WaitingRoom;

public enum WaitingRoomEngineMode
{
    RedisFifo = 0,
    DistributedQpid = 1,
}

/// <summary>
/// Dual-engine configuration switch (<c>WaitingRoom:Engine</c>) allowing clean switching between
/// the centralized Redis Lua FIFO baseline (<see cref="WaitingRoomEngineMode.RedisFifo"/>) and
/// the No-SPOF QPID+SWIM+TAG cluster (<see cref="WaitingRoomEngineMode.DistributedQpid"/>).
/// </summary>
public sealed class WaitingRoomEngineOptions
{
    public const string SectionName = "WaitingRoom";

    public WaitingRoomEngineMode Engine { get; set; } = WaitingRoomEngineMode.RedisFifo;

    public DistributedWaitingRoomOptions Distributed { get; set; } = new();

    public bool IsDistributed => Engine == WaitingRoomEngineMode.DistributedQpid;
}

public sealed class DistributedWaitingRoomOptions
{
    public string ClusterSecret { get; set; } = string.Empty;

    public string ActiveSigningKeyId { get; set; } = "dvwr-k1";

    public Dictionary<string, string> SigningKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Map of DVWR <c>NodeId</c> -&gt; base HTTP URL for sticky routing and failover discovery.
    /// </summary>
    public Dictionary<uint, string> Nodes { get; set; } = new();

    public int RequestTimeoutMs { get; set; } = 1_500;

    public int NodeFailureCooldownMs { get; set; } = 3_000;

    public bool IsValid(out string error)
    {
        if (Nodes.Count == 0 || Nodes.Any(kv => kv.Key == 0 || !Uri.TryCreate(kv.Value, UriKind.Absolute, out _)))
        {
            error = "WaitingRoom:Distributed:Nodes must define at least one valid NodeId -> HTTP URI entry.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ActiveSigningKeyId)
            || !SigningKeys.TryGetValue(ActiveSigningKeyId, out var raw)
            || DecodeKeyBytes(raw).Length < 32)
        {
            error = "WaitingRoom:Distributed:SigningKeys must include ActiveSigningKeyId with >= 32 bytes.";
            return false;
        }

        if (RequestTimeoutMs is < 100 or > 30_000)
        {
            error = "WaitingRoom:Distributed:RequestTimeoutMs must be between 100 and 30000.";
            return false;
        }

        if (NodeFailureCooldownMs is < 200 or > 60_000)
        {
            error = "WaitingRoom:Distributed:NodeFailureCooldownMs must be between 200 and 60000.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public HmacTokenSigner CreateTokenSigner()
    {
        var keys = new Dictionary<string, byte[]>(SigningKeys.Count, StringComparer.Ordinal);
        foreach (var (keyId, raw) in SigningKeys)
        {
            keys[keyId] = DecodeKeyBytes(raw);
        }

        return new HmacTokenSigner(ActiveSigningKeyId, keys);
    }

    private static byte[] DecodeKeyBytes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        const string base64Prefix = "base64:";
        if (raw.StartsWith(base64Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Convert.FromBase64String(raw[base64Prefix.Length..]);
        }

        return Encoding.UTF8.GetBytes(raw);
    }
}

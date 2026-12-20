using System.Text;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Node.Configuration;

/// <summary>
/// Runtime configuration for a standalone <c>TixFlow.WaitingRoom.Node</c> cluster process
/// (Koopmans 2024, Sec. 4.1 &amp; 4.4 + TixFlow multi-session policy defaults).
/// </summary>
public sealed class NodeRuntimeOptions
{
    public const string SectionName = "DvwrNode";

    public uint NodeId { get; set; } = 1;

    public string PublicUrl { get; set; } = "http://localhost:5201";

    public string? BootstrapPeerUrl { get; set; }

    public Dictionary<uint, string> Peers { get; set; } = new();

    public string ClusterSecret { get; set; } = string.Empty;

    public string ActiveSigningKeyId { get; set; } = "dvwr-k1";

    public Dictionary<string, string> SigningKeys { get; set; } = new(StringComparer.Ordinal);

    public int DefaultDesiredUserCount { get; set; } = 500;

    public int EvictionIntervalMs { get; set; } = 1_000;

    public int FaultDetectionPeriodMs { get; set; } = 500;

    public int FaultDetectionTimeoutMs { get; set; } = 200;

    public int CleanupIntervalMs { get; set; } = 1_000;

    public int TicketRefreshIntervalMs { get; set; } = 3_000;

    public int TicketExpiryMs { get; set; } = 15_000;

    public int PassExpiryMs { get; set; } = 120_000;

    public bool IncludeUnclaimedEvictedInActiveCount { get; set; } = true;

    public int HttpTimeoutMs { get; set; } = 500;

    /// <summary>
    /// Aligns TAG eviction ticks to exact wall-clock multiples of <see cref="EvictionIntervalMs"/>
    /// (matching Koopmans 2024 Sec. 4.5.1 synchronized trigger) so multi-node clusters avoid
    /// phase drift between peers.
    /// </summary>
    public bool AlignEvictionToWallClock { get; set; } = false;

    /// <summary>
    /// Number of concurrent HTTP worker tasks draining outbound inter-node QPID/TAG/SWIM envelopes.
    /// </summary>
    public int ClusterDispatcherWorkers { get; set; } = 12;

    public bool IsValid(out string error)
    {
        if (NodeId == 0)
        {
            error = "DvwrNode:NodeId must be >= 1.";
            return false;
        }

        if (!Uri.TryCreate(PublicUrl, UriKind.Absolute, out _))
        {
            error = "DvwrNode:PublicUrl must be a valid absolute HTTP(S) URI.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(BootstrapPeerUrl)
            && !Uri.TryCreate(BootstrapPeerUrl, UriKind.Absolute, out _))
        {
            error = "DvwrNode:BootstrapPeerUrl must be empty or a valid absolute URI.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ActiveSigningKeyId)
            || !SigningKeys.TryGetValue(ActiveSigningKeyId, out var activeRaw)
            || DecodeKeyBytes(activeRaw).Length < 32)
        {
            error = "DvwrNode:SigningKeys must contain ActiveSigningKeyId with at least 32 bytes.";
            return false;
        }

        if (DefaultDesiredUserCount < 0)
        {
            error = "DvwrNode:DefaultDesiredUserCount cannot be negative.";
            return false;
        }

        if (EvictionIntervalMs < 50 || FaultDetectionPeriodMs < 50 || FaultDetectionTimeoutMs < 20 || CleanupIntervalMs < 50)
        {
            error = "DVWR node timer intervals are below safe minimums.";
            return false;
        }

        if (TicketRefreshIntervalMs < 100 || TicketExpiryMs <= TicketRefreshIntervalMs || PassExpiryMs < 1_000)
        {
            error = "DVWR ticket/pass TTL settings are invalid.";
            return false;
        }

        if (HttpTimeoutMs < 50 || HttpTimeoutMs > 30_000)
        {
            error = "DvwrNode:HttpTimeoutMs must be between 50 and 30000.";
            return false;
        }

        if (ClusterDispatcherWorkers < 1 || ClusterDispatcherWorkers > 64)
        {
            error = "DvwrNode:ClusterDispatcherWorkers must be between 1 and 64.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public HmacTokenSigner CreateTokenSigner()
    {
        var keyRing = new Dictionary<string, byte[]>(SigningKeys.Count, StringComparer.Ordinal);
        foreach (var (keyId, raw) in SigningKeys)
        {
            keyRing[keyId] = DecodeKeyBytes(raw);
        }

        return new HmacTokenSigner(ActiveSigningKeyId, keyRing);
    }

    public static byte[] DecodeKeyBytes(string raw)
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

using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Membership;

/// <summary>
/// Direct health-check ping sent by simplified SWIM fault detection (Koopmans 2024, Sec. 4.6).
/// Indirect probes are omitted under the non-partitioned network assumption (Sec. 2.3).
/// </summary>
public sealed record SwimPingMessage(NodeId Sender, ulong ProbeId) : INodeMessage;

/// <summary>
/// Direct acknowledgement replying to <see cref="SwimPingMessage"/> before the fault timeout.
/// </summary>
public sealed record SwimAckMessage(NodeId Sender, ulong ProbeId) : INodeMessage;

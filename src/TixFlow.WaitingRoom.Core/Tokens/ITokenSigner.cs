using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.WaitingRoom.Core.Tokens;

/// <summary>
/// Cryptographically signs and verifies waiting room Tickets and Passes across all cluster
/// nodes without consulting a central database or Redis (Koopmans 2024, Sec. 2.1).
/// </summary>
public interface ITokenSigner
{
    string SignTicket(WaitingRoomTicket ticket);

    TokenVerificationResult<WaitingRoomTicket> VerifyTicket(
        string? signedToken,
        long nowUnixMs,
        EventSessionKey? expectedEventSessionId = null,
        string? expectedSubject = null);

    string SignPass(WaitingRoomPass pass);

    TokenVerificationResult<WaitingRoomPass> VerifyPass(
        string? signedToken,
        long nowUnixMs,
        EventSessionKey? expectedEventSessionId = null,
        string? expectedSubject = null);
}

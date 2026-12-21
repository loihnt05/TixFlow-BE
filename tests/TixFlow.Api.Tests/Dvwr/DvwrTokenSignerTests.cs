using System.Text;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrTokenSignerTests
{
    private static readonly byte[] KeyV1 = Encoding.UTF8.GetBytes("tixflow-dvwr-test-key-v1-32bytes!");
    private static readonly byte[] KeyV2 = Encoding.UTF8.GetBytes("tixflow-dvwr-test-key-v2-32bytes!");

    private static readonly EventSessionKey SessionA = new(Guid.Parse("11111111-1111-4111-8111-111111111111"));
    private static readonly EventSessionKey SessionB = new(Guid.Parse("22222222-2222-4222-8222-222222222222"));
    private static readonly TicketIdentifier SampleTicketId = TicketIdentifier.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");

    private static WaitingRoomTicket CreateSampleTicket(long? evictionTimeMs = null)
        => new(
            SampleTicketId,
            SessionA,
            "customer-sub-01",
            JoinTimeMs: 10_000,
            NextRefreshTimeMs: 10_600,
            ExpiryTimeMs: 40_000,
            NodeId: new NodeId(3),
            PreviousPositionEstimate: 12,
            EvictionTimeMs: evictionTimeMs);

    private static HmacTokenSigner CreateDefaultSigner()
        => new("k1", new Dictionary<string, byte[]> { ["k1"] = KeyV1 });

    [Fact]
    public void SignAndVerifyTicket_RoundTripsAllFieldsAccurately()
    {
        var signer = CreateDefaultSigner();
        var original = CreateSampleTicket();

        var signed = signer.SignTicket(original);
        var result = signer.VerifyTicket(signed, nowUnixMs: 20_000, SessionA, "customer-sub-01");

        Assert.True(result.IsValid);
        Assert.Equal(TokenVerificationError.None, result.Error);
        Assert.Equal(original, result.Value);
    }

    [Fact]
    public void SignAndVerifyPass_RoundTripsFromEvictedTicket()
    {
        var signer = CreateDefaultSigner();
        var evictedTicket = CreateSampleTicket(evictionTimeMs: 15_000);
        var pass = WaitingRoomPass.CreateFromEvictedTicket(
            evictedTicket,
            issuingNodeId: new NodeId(3),
            passCreationTimeMs: 15_200,
            expiryTimeMs: 135_200);

        var signed = signer.SignPass(pass);
        var result = signer.VerifyPass(signed, nowUnixMs: 50_000, SessionA, "customer-sub-01");

        Assert.True(result.IsValid);
        Assert.Equal(TokenVerificationError.None, result.Error);
        Assert.Equal(pass, result.Value);
    }

    [Fact]
    public void CrossTokenTypeSubstitution_IsRejectedByDomainSeparation()
    {
        var signer = CreateDefaultSigner();
        var evictedTicket = CreateSampleTicket(evictionTimeMs: 15_000);
        var pass = WaitingRoomPass.CreateFromEvictedTicket(evictedTicket, new NodeId(3), 15_200, 135_200);

        var signedTicket = signer.SignTicket(evictedTicket);
        var signedPass = signer.SignPass(pass);

        var ticketAsPass = signer.VerifyPass(signedTicket, nowUnixMs: 20_000, SessionA, "customer-sub-01");
        var passAsTicket = signer.VerifyTicket(signedPass, nowUnixMs: 20_000, SessionA, "customer-sub-01");

        Assert.False(ticketAsPass.IsValid);
        Assert.Equal(TokenVerificationError.InvalidSignature, ticketAsPass.Error);

        Assert.False(passAsTicket.IsValid);
        Assert.Equal(TokenVerificationError.InvalidSignature, passAsTicket.Error);
    }

    [Fact]
    public void TamperedPayloadOrSignature_IsRejected()
    {
        var signer = CreateDefaultSigner();
        var signed = signer.SignTicket(CreateSampleTicket());
        var parts = signed.Split('.');
        Assert.Equal(4, parts.Length);

        // Tamper payload: decode, modify joinMs to jump the queue, re-encode with original MAC
        var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[2]));
        var tamperedJson = payloadJson.Replace("\"joinMs\":10000", "\"joinMs\":1", StringComparison.Ordinal);
        Assert.NotEqual(payloadJson, tamperedJson);

        var tamperedPayloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(tamperedJson))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var tamperedToken = $"{parts[0]}.{parts[1]}.{tamperedPayloadB64}.{parts[3]}";

        var payloadResult = signer.VerifyTicket(tamperedToken, nowUnixMs: 20_000, SessionA, "customer-sub-01");
        Assert.False(payloadResult.IsValid);
        Assert.Equal(TokenVerificationError.InvalidSignature, payloadResult.Error);

        // Tamper MAC character
        var flippedChar = parts[3][0] == 'A' ? 'B' : 'A';
        var tamperedMacToken = $"{parts[0]}.{parts[1]}.{parts[2]}.{flippedChar}{parts[3][1..]}";
        var macResult = signer.VerifyTicket(tamperedMacToken, nowUnixMs: 20_000, SessionA, "customer-sub-01");
        Assert.False(macResult.IsValid);
        Assert.Equal(TokenVerificationError.InvalidSignature, macResult.Error);
    }

    [Fact]
    public void VerifyTicket_EnforcesExpirySubjectAndSessionBindings()
    {
        var signer = CreateDefaultSigner();
        var signed = signer.SignTicket(CreateSampleTicket());

        // Exactly at expiry is expired; 1ms before expiry is still valid
        Assert.True(signer.VerifyTicket(signed, nowUnixMs: 39_999, SessionA, "customer-sub-01").IsValid);

        var expired = signer.VerifyTicket(signed, nowUnixMs: 40_000, SessionA, "customer-sub-01");
        Assert.False(expired.IsValid);
        Assert.Equal(TokenVerificationError.Expired, expired.Error);

        var wrongSession = signer.VerifyTicket(signed, nowUnixMs: 20_000, SessionB, "customer-sub-01");
        Assert.False(wrongSession.IsValid);
        Assert.Equal(TokenVerificationError.EventSessionMismatch, wrongSession.Error);

        var wrongSubject = signer.VerifyTicket(signed, nowUnixMs: 20_000, SessionA, "customer-sub-02");
        Assert.False(wrongSubject.IsValid);
        Assert.Equal(TokenVerificationError.SubjectMismatch, wrongSubject.Error);
    }

    [Fact]
    public void KeyRotation_AllowsOldKeyVerificationAndRejectsRemovedKey()
    {
        var signerV1 = CreateDefaultSigner();
        var ticketSignedByV1 = signerV1.SignTicket(CreateSampleTicket());

        var rotatedSigner = new HmacTokenSigner(
            "k2",
            new Dictionary<string, byte[]>
            {
                ["k1"] = KeyV1,
                ["k2"] = KeyV2,
            });

        // Old token signed with k1 still verifies during rotation window
        var oldVerified = rotatedSigner.VerifyTicket(ticketSignedByV1, nowUnixMs: 20_000, SessionA, "customer-sub-01");
        Assert.True(oldVerified.IsValid);

        // New tokens are signed with k2
        var ticketSignedByV2 = rotatedSigner.SignTicket(CreateSampleTicket());
        Assert.StartsWith("v1.k2.", ticketSignedByV2, StringComparison.Ordinal);
        Assert.True(rotatedSigner.VerifyTicket(ticketSignedByV2, nowUnixMs: 20_000, SessionA, "customer-sub-01").IsValid);

        // Once k1 is retired, tokens signed by k1 return UnknownKeyId
        var signerV2Only = new HmacTokenSigner("k2", new Dictionary<string, byte[]> { ["k2"] = KeyV2 });
        var retired = signerV2Only.VerifyTicket(ticketSignedByV1, nowUnixMs: 20_000, SessionA, "customer-sub-01");
        Assert.False(retired.IsValid);
        Assert.Equal(TokenVerificationError.UnknownKeyId, retired.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("v2.k1.abc.def")]
    [InlineData("v1..abc.def")]
    [InlineData("v1.k1.!!!.!!!")]
    public void MalformedTokens_ReturnMalformedWithoutThrowing(string? badToken)
    {
        var signer = CreateDefaultSigner();
        var result = signer.VerifyTicket(badToken, nowUnixMs: 20_000);

        Assert.False(result.IsValid);
        Assert.Equal(TokenVerificationError.Malformed, result.Error);
    }

    [Fact]
    public void Constructor_RejectsWeakKeysAndMissingActiveKey()
    {
        Assert.Throws<ArgumentException>(() =>
            new HmacTokenSigner("k1", new Dictionary<string, byte[]> { ["k1"] = new byte[16] }));

        Assert.Throws<ArgumentException>(() =>
            new HmacTokenSigner("missing", new Dictionary<string, byte[]> { ["k1"] = KeyV1 }));
    }

    [Fact]
    public void TicketWithRefresh_ClampsPositionMonotonicallyAndPassRejectsUnevictedTicket()
    {
        var ticket = CreateSampleTicket(); // PreviousPositionEstimate = 12

        // Position estimate spikes to 25 (e.g., node churn) -> must stay clamped at 12
        var afterSpike = ticket.WithRefresh(11_200, 41_200, new NodeId(4), currentPositionEstimate: 25, evictionTimeMs: null);
        Assert.Equal(12, afterSpike.PreviousPositionEstimate);
        Assert.Equal(new NodeId(4), afterSpike.NodeId);

        // Position estimate drops to 5 -> updates down to 5
        var afterAdvance = afterSpike.WithRefresh(11_800, 41_800, new NodeId(4), currentPositionEstimate: 5, evictionTimeMs: null);
        Assert.Equal(5, afterAdvance.PreviousPositionEstimate);

        // Unevicted ticket cannot create a Pass
        Assert.Throws<InvalidOperationException>(() =>
            WaitingRoomPass.CreateFromEvictedTicket(afterAdvance, new NodeId(4), 12_000, 132_000));

        // Evicted ticket resets displayed position to 0 and converts cleanly to a Pass
        var evicted = afterAdvance.WithRefresh(12_400, 42_400, new NodeId(4), currentPositionEstimate: 1, evictionTimeMs: 12_000);
        Assert.True(evicted.IsEvicted);
        Assert.Equal(0, evicted.PreviousPositionEstimate);
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => string.Empty,
        };

        return Convert.FromBase64String(padded);
    }
}

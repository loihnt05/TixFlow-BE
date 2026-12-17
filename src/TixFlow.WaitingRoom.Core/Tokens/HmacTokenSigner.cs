using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.WaitingRoom.Core.Tokens;

/// <summary>
/// HMAC-SHA256 token signer with multi-key rotation, domain-separated token types,
/// and constant-time MAC verification.
/// Wire format: <c>v1.&lt;keyId&gt;.&lt;payloadBase64Url&gt;.&lt;macBase64Url&gt;</c>.
/// </summary>
public sealed class HmacTokenSigner : ITokenSigner
{
    private const string VersionPrefix = "v1";
    private const string TicketTypeTag = "ticket";
    private const string PassTypeTag = "pass";
    private const string TicketDomain = "TIXFLOW.DVWR.TICKET.v1";
    private const string PassDomain = "TIXFLOW.DVWR.PASS.v1";
    public const int MinimumKeyBytes = 32;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _activeKeyId;
    private readonly Dictionary<string, byte[]> _keys;

    public HmacTokenSigner(string activeKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeKeyId);
        ArgumentNullException.ThrowIfNull(keys);

        if (activeKeyId.Contains('.', StringComparison.Ordinal) || activeKeyId.Contains('|', StringComparison.Ordinal))
        {
            throw new ArgumentException("Key ID cannot contain '.' or '|' delimiters.", nameof(activeKeyId));
        }

        if (keys.Count == 0)
        {
            throw new ArgumentException("At least one signing key is required.", nameof(keys));
        }

        _keys = new Dictionary<string, byte[]>(keys.Count, StringComparer.Ordinal);
        foreach (var (keyId, rawKey) in keys)
        {
            if (string.IsNullOrWhiteSpace(keyId) || keyId.Contains('.', StringComparison.Ordinal) || keyId.Contains('|', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid key ID '{keyId}'.", nameof(keys));
            }

            if (rawKey is null || rawKey.Length < MinimumKeyBytes)
            {
                throw new ArgumentException(
                    $"Signing key '{keyId}' must be at least {MinimumKeyBytes} bytes.",
                    nameof(keys));
            }

            _keys[keyId] = rawKey.ToArray();
        }

        if (!_keys.ContainsKey(activeKeyId))
        {
            throw new ArgumentException($"Active key ID '{activeKeyId}' was not found in the key ring.", nameof(activeKeyId));
        }

        _activeKeyId = activeKeyId;
    }

    public string SignTicket(WaitingRoomTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!ticket.HasValidStructure())
        {
            throw new ArgumentException("Ticket failed structural validation and cannot be signed.", nameof(ticket));
        }

        var dto = new TicketPayload(
            TicketTypeTag,
            ticket.Identifier.Value,
            ticket.EventSessionId.Value,
            ticket.Subject,
            ticket.JoinTimeMs,
            ticket.NextRefreshTimeMs,
            ticket.ExpiryTimeMs,
            ticket.NodeId.Value,
            ticket.PreviousPositionEstimate,
            ticket.EvictionTimeMs);

        return SignPayload(TicketDomain, dto);
    }

    public TokenVerificationResult<WaitingRoomTicket> VerifyTicket(
        string? signedToken,
        long nowUnixMs,
        EventSessionKey? expectedEventSessionId = null,
        string? expectedSubject = null)
    {
        var envelope = VerifyAndDecode<TicketPayload>(signedToken, TicketDomain);
        if (!envelope.IsValid)
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(envelope.Error);
        }

        var dto = envelope.Value!;
        if (!string.Equals(dto.Type, TicketTypeTag, StringComparison.Ordinal))
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(TokenVerificationError.WrongTokenType);
        }

        var ticket = new WaitingRoomTicket(
            new TicketIdentifier(dto.Id),
            new EventSessionKey(dto.SessionId),
            dto.Sub ?? string.Empty,
            dto.JoinMs,
            dto.NextRefreshMs,
            dto.ExpMs,
            new NodeId(dto.NodeId),
            dto.PrevPos,
            dto.EvictMs);

        if (!ticket.HasValidStructure())
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(TokenVerificationError.InvalidStructure);
        }

        if (expectedEventSessionId.HasValue && ticket.EventSessionId != expectedEventSessionId.Value)
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(TokenVerificationError.EventSessionMismatch);
        }

        if (expectedSubject is not null && !string.Equals(ticket.Subject, expectedSubject, StringComparison.Ordinal))
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(TokenVerificationError.SubjectMismatch);
        }

        if (ticket.IsExpired(nowUnixMs))
        {
            return TokenVerificationResult<WaitingRoomTicket>.Failure(TokenVerificationError.Expired);
        }

        return TokenVerificationResult<WaitingRoomTicket>.Success(ticket);
    }

    public string SignPass(WaitingRoomPass pass)
    {
        ArgumentNullException.ThrowIfNull(pass);
        if (!pass.HasValidStructure())
        {
            throw new ArgumentException("Pass failed structural validation and cannot be signed.", nameof(pass));
        }

        var dto = new PassPayload(
            PassTypeTag,
            pass.Identifier.Value,
            pass.EventSessionId.Value,
            pass.Subject,
            pass.NodeId.Value,
            pass.QueueJoinTimeMs,
            pass.PassCreationTimeMs,
            pass.ExpiryTimeMs,
            pass.EvictionTimeMs);

        return SignPayload(PassDomain, dto);
    }

    public TokenVerificationResult<WaitingRoomPass> VerifyPass(
        string? signedToken,
        long nowUnixMs,
        EventSessionKey? expectedEventSessionId = null,
        string? expectedSubject = null)
    {
        var envelope = VerifyAndDecode<PassPayload>(signedToken, PassDomain);
        if (!envelope.IsValid)
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(envelope.Error);
        }

        var dto = envelope.Value!;
        if (!string.Equals(dto.Type, PassTypeTag, StringComparison.Ordinal))
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(TokenVerificationError.WrongTokenType);
        }

        var pass = new WaitingRoomPass(
            new TicketIdentifier(dto.Id),
            new EventSessionKey(dto.SessionId),
            dto.Sub ?? string.Empty,
            new NodeId(dto.NodeId),
            dto.JoinMs,
            dto.CreatedMs,
            dto.ExpMs,
            dto.EvictMs);

        if (!pass.HasValidStructure())
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(TokenVerificationError.InvalidStructure);
        }

        if (expectedEventSessionId.HasValue && pass.EventSessionId != expectedEventSessionId.Value)
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(TokenVerificationError.EventSessionMismatch);
        }

        if (expectedSubject is not null && !string.Equals(pass.Subject, expectedSubject, StringComparison.Ordinal))
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(TokenVerificationError.SubjectMismatch);
        }

        if (pass.IsExpired(nowUnixMs))
        {
            return TokenVerificationResult<WaitingRoomPass>.Failure(TokenVerificationError.Expired);
        }

        return TokenVerificationResult<WaitingRoomPass>.Success(pass);
    }

    private string SignPayload<TPayload>(string domain, TPayload payload)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var payloadB64 = Base64UrlEncode(jsonBytes);
        var key = _keys[_activeKeyId];
        var mac = ComputeMac(key, domain, _activeKeyId, payloadB64);
        var macB64 = Base64UrlEncode(mac);

        return $"{VersionPrefix}.{_activeKeyId}.{payloadB64}.{macB64}";
    }

    private TokenVerificationResult<TPayload> VerifyAndDecode<TPayload>(string? signedToken, string domain)
        where TPayload : class
    {
        if (string.IsNullOrWhiteSpace(signedToken))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }

        var parts = signedToken.Split('.');
        if (parts.Length != 4 || !string.Equals(parts[0], VersionPrefix, StringComparison.Ordinal))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }

        var keyId = parts[1];
        var payloadB64 = parts[2];
        var macB64 = parts[3];

        if (string.IsNullOrEmpty(keyId) || string.IsNullOrEmpty(payloadB64) || string.IsNullOrEmpty(macB64))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }

        if (!_keys.TryGetValue(keyId, out var key))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.UnknownKeyId);
        }

        if (!TryBase64UrlDecode(macB64, out var providedMac))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }

        var expectedMac = ComputeMac(key, domain, keyId, payloadB64);
        if (providedMac.Length != expectedMac.Length
            || !CryptographicOperations.FixedTimeEquals(providedMac, expectedMac))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.InvalidSignature);
        }

        if (!TryBase64UrlDecode(payloadB64, out var payloadBytes))
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }

        try
        {
            var decoded = JsonSerializer.Deserialize<TPayload>(payloadBytes, JsonOptions);
            return decoded is null
                ? TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed)
                : TokenVerificationResult<TPayload>.Success(decoded);
        }
        catch (JsonException)
        {
            return TokenVerificationResult<TPayload>.Failure(TokenVerificationError.Malformed);
        }
    }

    private static byte[] ComputeMac(byte[] key, string domain, string keyId, string payloadB64)
    {
        var signingInput = Encoding.ASCII.GetBytes($"{domain}|{VersionPrefix}|{keyId}|{payloadB64}");
        return HMACSHA256.HashData(key, signingInput);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 1)
        {
            bytes = [];
            return false;
        }

        if (mod == 2)
        {
            padded += "==";
        }
        else if (mod == 3)
        {
            padded += "=";
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    private sealed record TicketPayload(
        string Type,
        Guid Id,
        Guid SessionId,
        string? Sub,
        long JoinMs,
        long NextRefreshMs,
        long ExpMs,
        uint NodeId,
        int? PrevPos,
        long? EvictMs);

    private sealed record PassPayload(
        string Type,
        Guid Id,
        Guid SessionId,
        string? Sub,
        uint NodeId,
        long JoinMs,
        long CreatedMs,
        long ExpMs,
        long EvictMs);
}

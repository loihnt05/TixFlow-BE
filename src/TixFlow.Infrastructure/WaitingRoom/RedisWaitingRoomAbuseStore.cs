using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Infrastructure.WaitingRoom;

public sealed class RedisWaitingRoomAbuseStore(IConnectionMultiplexer connection) : IWaitingRoomAbuseStore
{
    private const string JoinScript = """
        local time = redis.call('TIME')
        local minute = math.floor(tonumber(time[1]) / 60)
        local prefix = 'wr:abuse:' .. ARGV[1] .. ':'
        local userKey = prefix .. 'user:' .. ARGV[2] .. ':' .. minute
        local ipKey = prefix .. 'ip:' .. ARGV[3] .. ':' .. minute
        local accountsKey = prefix .. 'accounts:' .. ARGV[3] .. ':' .. minute
        local userCount = redis.call('INCR', userKey)
        local ipCount = redis.call('INCR', ipKey)
        redis.call('PFADD', accountsKey, ARGV[2])
        redis.call('EXPIRE', userKey, 120)
        redis.call('EXPIRE', ipKey, 120)
        redis.call('EXPIRE', accountsKey, 120)
        if userCount > tonumber(ARGV[4]) or ipCount > tonumber(ARGV[5]) then return 'RATE' end
        if ARGV[7] == '1' and redis.call('PFCOUNT', accountsKey) > tonumber(ARGV[6])
            and redis.call('EXISTS', prefix .. 'passed:' .. ARGV[2] .. ':' .. ARGV[3]) == 0 then
            return 'CHALLENGE'
        end
        return 'OK'
        """;

    private const string StatusScript = """
        local time = redis.call('TIME')
        local key = 'wr:abuse:status:' .. ARGV[1] .. ':' .. math.floor(tonumber(time[1]) / 60)
        local count = redis.call('INCR', key)
        redis.call('EXPIRE', key, 120)
        return count <= tonumber(ARGV[2]) and 1 or 0
        """;

    public async Task<WaitingRoomJoinAccess> CheckJoinAsync(Guid sessionId, string subject, string ip,
        WaitingRoomAbuseLimits limits, bool challengeEnabled, CancellationToken ct)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(JoinScript, [],
            [sessionId.ToString("D"), Hash(subject), Hash(ip), limits.SubjectJoinsPerMinute,
                limits.IpJoinsPerMinute, limits.DistinctSubjectsBeforeChallenge,
                challengeEnabled ? 1 : 0]).WaitAsync(ct);
        return result.ToString() switch
        {
            "OK" => WaitingRoomJoinAccess.Allowed,
            "CHALLENGE" => WaitingRoomJoinAccess.ChallengeRequired,
            _ => WaitingRoomJoinAccess.RateLimited
        };
    }

    public async Task<bool> CheckStatusAsync(string subject, int limit, CancellationToken ct)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(StatusScript, [],
            [Hash(subject), limit]).WaitAsync(ct);
        return (long)result == 1;
    }

    public async Task MarkChallengePassedAsync(Guid sessionId, string subject, string ip, CancellationToken ct)
    {
        await connection.GetDatabase().StringSetAsync(
            $"wr:abuse:{sessionId:D}:passed:{Hash(subject)}:{Hash(ip)}", "1", TimeSpan.FromMinutes(10))
            .WaitAsync(ct);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

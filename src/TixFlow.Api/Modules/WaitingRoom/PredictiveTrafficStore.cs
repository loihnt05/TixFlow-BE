using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Modules.WaitingRoom;

// Aggregate counters only. No subject, IP, token, or request body is retained.
public sealed class PredictiveTrafficStore(IConnectionMultiplexer connection,
    ILogger<PredictiveTrafficStore> logger)
{
    private const string RecordScript = """
        local time = redis.call('TIME')
        local key = 'wr:forecast:' .. ARGV[1] .. ':' .. time[1]
        redis.call('HINCRBY', key, ARGV[2], 1)
        redis.call('EXPIRE', key, 90)
        return 1
        """;

    private const string ReadScript = """
        local time = redis.call('TIME')
        local counts = {0, 0, 0, 0}
        for second = tonumber(time[1]) - 59, tonumber(time[1]) do
            local row = redis.call('HMGET', 'wr:forecast:' .. ARGV[1] .. ':' .. second, 'join', 'status')
            local offset = second <= tonumber(time[1]) - 30 and 0 or 2
            counts[offset + 1] = counts[offset + 1] + tonumber(row[1] or '0')
            counts[offset + 2] = counts[offset + 2] + tonumber(row[2] or '0')
        end
        return counts
        """;

    public Task RecordJoinAsync(Guid sessionId, CancellationToken ct) => RecordAsync(sessionId, "join", ct);
    public Task RecordStatusAsync(Guid sessionId, CancellationToken ct) => RecordAsync(sessionId, "status", ct);

    private async Task RecordAsync(Guid sessionId, string kind, CancellationToken ct)
    {
        try
        {
            await connection.GetDatabase().ScriptEvaluateAsync(RecordScript, [], [sessionId.ToString("D"), kind])
                .WaitAsync(ct);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            logger.LogWarning("Predictive traffic sample dropped after {FailureType}", exception.GetType().Name);
        }
    }

    public async Task<(TrafficCounts Previous, TrafficCounts Latest)> ReadAsync(Guid sessionId,
        int previousHolds, int latestHolds, CancellationToken ct)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(ReadScript, [],
            [sessionId.ToString("D")]).WaitAsync(ct);
        RedisResult[] values = (RedisResult[])result!;
        int[] counts = values.Select(value => checked((int)(long)value)).ToArray();
        return (new(counts[0], counts[1], previousHolds), new(counts[2], counts[3], latestHolds));
    }
}

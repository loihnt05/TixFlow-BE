using System.Text.Json;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Infrastructure.WaitingRoom;

public sealed class RedisAdmissionBudgetStore(IConnectionMultiplexer connection) : IAdmissionBudgetStore
{
    private static readonly int[] LatencyUpperBounds = [250, 500, 1000, 2000, 4000, 8000];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string RecordScript = """
        local time = redis.call('TIME')
        local key = 'wr:signal:' .. ARGV[1] .. ':' .. time[1]
        redis.call('HINCRBY', key, 'requests', 1)
        local status = tonumber(ARGV[2])
        if status == 429 then redis.call('HINCRBY', key, 'throttled', 1) end
        if status >= 500 then redis.call('HINCRBY', key, 'errors', 1) end
        local latency = tonumber(ARGV[3])
        if latency >= 0 then
            redis.call('HINCRBY', key, 'latencies', 1)
            local bucket = 5
            if latency < 250 then bucket = 0
            elseif latency < 500 then bucket = 1
            elseif latency < 1000 then bucket = 2
            elseif latency < 2000 then bucket = 3
            elseif latency < 4000 then bucket = 4 end
            redis.call('HINCRBY', key, 'b' .. bucket, 1)
        end
        redis.call('EXPIRE', key, 90)
        return 1
        """;

    private const string WindowScript = """
        local time = redis.call('TIME')
        local result = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0}
        local fields = {'requests', 'latencies', 'throttled', 'errors', 'b0', 'b1', 'b2', 'b3', 'b4', 'b5'}
        for second = tonumber(time[1]) - 29, tonumber(time[1]) do
            local values = redis.call('HMGET', 'wr:signal:' .. ARGV[1] .. ':' .. second, unpack(fields))
            for i = 1, 10 do result[i] = result[i] + tonumber(values[i] or '0') end
        end
        return result
        """;

    private const string DecideScript = """
        local time = redis.call('TIME')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local last = tonumber(redis.call('HGET', KEYS[1], 'updatedAt') or '0')
        local oldMax = tonumber(redis.call('HGET', KEYS[1], 'configuredRate') or '0')
        local oldCap = tonumber(redis.call('HGET', KEYS[1], 'predictiveCap') or '0')
        local maxRate = tonumber(ARGV[1])
        local cap = math.min(maxRate, tonumber(ARGV[5]))
        local oldHealth = redis.call('HGET', KEYS[1], 'health')
        if last > 0 and now - last < 5000 and oldMax == tonumber(ARGV[1])
            and oldCap == cap and oldHealth == ARGV[2] then
            return {redis.call('HGET', KEYS[1], 'configuredRate'),
                redis.call('HGET', KEYS[1], 'budget'),
                redis.call('HGET', KEYS[1], 'health'),
                redis.call('HGET', KEYS[1], 'reason'), last, 0,
                redis.call('HGET', KEYS[1], 'signals')}
        end
        local old = tonumber(redis.call('HGET', KEYS[1], 'budget') or '0')
        local streak = tonumber(redis.call('HGET', KEYS[1], 'healthyStreak') or '0')
        local budget = 0
        if ARGV[2] == 'Stopped' then
            streak = 0
        elseif ARGV[2] == 'Degraded' then
            streak = 0
            if old > 0 then budget = math.max(1, math.floor(old / 2)) end
        else
            streak = streak + 1
            if streak >= 3 then budget = math.min(cap, old + math.max(1, math.ceil(maxRate / 10)))
            else budget = old end
        end
        budget = math.min(budget, cap)
        redis.call('HSET', KEYS[1], 'configuredRate', maxRate, 'budget', budget,
            'predictiveCap', cap,
            'health', ARGV[2], 'reason', ARGV[3], 'updatedAt', now,
            'healthyStreak', streak, 'signals', ARGV[4])
        redis.call('PEXPIRE', KEYS[1], 15000)
        return {maxRate, budget, ARGV[2], ARGV[3], now, 1, ARGV[4]}
        """;

    public async Task RecordOutcomeAsync(Guid sessionId, int statusCode, long latencyMs, CancellationToken ct)
    {
        if (sessionId == Guid.Empty) return;
        await connection.GetDatabase().ScriptEvaluateAsync(RecordScript, [],
            [sessionId.ToString("D"), statusCode, latencyMs]).WaitAsync(ct);
    }

    public async Task<AdmissionTrafficWindow> ReadWindowAsync(Guid sessionId, CancellationToken ct)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(WindowScript, [],
            [sessionId.ToString("D")]).WaitAsync(ct);
        RedisResult[] values = (RedisResult[])result!;
        int[] counts = values.Select(value => checked((int)(long)value)).ToArray();
        int p95 = 0;
        if (counts[1] > 0)
        {
            int target = (int)Math.Ceiling(counts[1] * .95);
            int cumulative = 0;
            for (int index = 0; index < LatencyUpperBounds.Length; index++)
            {
                cumulative += counts[index + 4];
                if (cumulative >= target) { p95 = LatencyUpperBounds[index]; break; }
            }
        }
        return new(counts[0], counts[1], counts[2], counts[3], p95);
    }

    public async Task<AdmissionBudgetDecision> DecideAsync(Guid sessionId, int configuredRate,
        AdmissionAssessment assessment, AdmissionSignals signals, CancellationToken ct,
        int? predictiveCap = null)
    {
        if (configuredRate is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(configuredRate));
        int cap = predictiveCap ?? configuredRate;
        if (cap < 1 || cap > configuredRate) throw new ArgumentOutOfRangeException(nameof(predictiveCap));
        string json = JsonSerializer.Serialize(signals, JsonOptions);
        string reason = cap < configuredRate ? assessment.Reason + "|PREDICTIVE_CAP" : assessment.Reason;
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(DecideScript,
            [Key(sessionId)], [configuredRate, assessment.Health.ToString(), reason, json, cap])
            .WaitAsync(ct);
        RedisResult[] values = (RedisResult[])result!;
        return new((int)(long)values[0], (int)(long)values[1],
            Enum.Parse<AdmissionHealth>(values[2].ToString()!), values[3].ToString()!,
            (long)values[4], (long)values[5] == 1, values[6].ToString()!);
    }

    public async Task<AdmissionBudgetDecision?> CurrentAsync(Guid sessionId, CancellationToken ct)
    {
        RedisValue[] values = await connection.GetDatabase().HashGetAsync(Key(sessionId),
            ["configuredRate", "budget", "health", "reason", "updatedAt", "signals"])
            .WaitAsync(ct);
        if (values[0].IsNull) return null;
        return new((int)values[0], (int)values[1],
            Enum.Parse<AdmissionHealth>(values[2].ToString()), values[3].ToString(),
            (long)values[4], false, values[5].ToString());
    }

    private static RedisKey Key(Guid sessionId) => $"wr:adaptive:{sessionId:D}";
}

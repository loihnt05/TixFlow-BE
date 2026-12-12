using System.Text.Json;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Infrastructure.WaitingRoom;

public sealed class RedisAdmissionBudgetStore(IConnectionMultiplexer connection) : IAdmissionBudgetStore
{
    private static readonly int[] LatencyUpperBounds = [250, 500, 1000, 2000, 4000, 8000];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task RecordOutcomeAsync(Guid sessionId, int statusCode, long latencyMs, CancellationToken ct)
    {
        if (sessionId == Guid.Empty) return;
        await connection.GetDatabase().ScriptEvaluateAsync(RedisAdmissionBudgetScripts.Record, [],
            [sessionId.ToString("D"), statusCode, latencyMs]).WaitAsync(ct);
    }

    public async Task<AdmissionTrafficWindow> ReadWindowAsync(Guid sessionId, CancellationToken ct)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisAdmissionBudgetScripts.Window, [],
            [sessionId.ToString("D")]).WaitAsync(ct);
        RedisResult[] values = (RedisResult[])result!;
        int[] counts = values.Select(value => checked((int)(long)value)).ToArray();
        int p95 = ComputeP95Latency(counts);
        return new(counts[0], counts[1], counts[2], counts[3], p95);
    }

    public async Task<AdmissionBudgetDecision> DecideAsync(
        Guid sessionId,
        int configuredRate,
        AdmissionAssessment assessment,
        AdmissionSignals signals,
        CancellationToken ct,
        int? predictiveCap = null)
    {
        if (configuredRate is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(configuredRate));
        int cap = predictiveCap ?? configuredRate;
        if (cap < 1 || cap > configuredRate) throw new ArgumentOutOfRangeException(nameof(predictiveCap));
        string json = JsonSerializer.Serialize(signals, JsonOptions);
        string reason = cap < configuredRate ? assessment.Reason + "|PREDICTIVE_CAP" : assessment.Reason;
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisAdmissionBudgetScripts.Decide,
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

    private static int ComputeP95Latency(int[] counts)
    {
        if (counts[1] <= 0) return 0;
        int target = (int)Math.Ceiling(counts[1] * .95);
        int cumulative = 0;
        for (int index = 0; index < LatencyUpperBounds.Length; index++)
        {
            cumulative += counts[index + 4];
            if (cumulative >= target) return LatencyUpperBounds[index];
        }
        return 0;
    }

    private static RedisKey Key(Guid sessionId) => $"wr:adaptive:{sessionId:D}";
}

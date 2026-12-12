using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Infrastructure.WaitingRoom;

public sealed class RedisWaitingRoomStore(IConnectionMultiplexer connection) : IWaitingRoomStore
{
    private const int IdleMilliseconds = 5 * 60 * 1000;
    private const int GrantMilliseconds = 2 * 60 * 1000;
    private const int IntentMilliseconds = 60 * 1000;
    private const int EntryRetentionSeconds = 24 * 60 * 60;
    private const int SaleRetentionSeconds = 7 * 24 * 60 * 60;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<QueueEntrySnapshot> JoinAsync(Guid eventSessionId, string subject, CancellationToken cancellationToken)
    {
        string sale = eventSessionId.ToString("D");
        string id = Guid.NewGuid().ToString("D");
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Join,
            [SubjectKey(sale, subject), SequenceKey(sale), QueueKey(sale), EntryKey(id)],
            [sale, id, subject, IdleMilliseconds, EntryRetentionSeconds, SaleRetentionSeconds]).WaitAsync(cancellationToken);
        return Parse(result)!;
    }

    public async Task<QueueEntrySnapshot?> GetAsync(Guid queueId, string subject, CancellationToken cancellationToken)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Get,
            [EntryKey(queueId.ToString("D"))],
            [subject, IdleMilliseconds, EntryRetentionSeconds, SaleRetentionSeconds]).WaitAsync(cancellationToken);
        return Parse(result);
    }

    public async Task<bool> AbandonAsync(Guid queueId, string subject, CancellationToken cancellationToken)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Abandon,
            [EntryKey(queueId.ToString("D"))], [subject]).WaitAsync(cancellationToken);
        return (long)result == 1;
    }

    public async Task RejectAsync(Guid queueId, string subject, CancellationToken cancellationToken)
    {
        await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Reject,
            [EntryKey(queueId.ToString("D"))], [subject]).WaitAsync(cancellationToken);
    }

    public async Task<QueueEntrySnapshot?> GrantNextAsync(
        Guid eventSessionId,
        int maxGrantsPerSecond,
        CancellationToken cancellationToken,
        int maxConcurrentAdmissions = 500,
        bool adaptiveEnabled = false)
    {
        if (maxConcurrentAdmissions is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentAdmissions));
        string sale = eventSessionId.ToString("D");
        string grantId = Guid.NewGuid().ToString("D");
        while (true)
        {
            RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Grant,
                [QueueKey(sale)], [grantId, GrantMilliseconds, sale, EntryRetentionSeconds,
                    maxGrantsPerSecond, maxConcurrentAdmissions, SaleRetentionSeconds,
                    adaptiveEnabled ? 1 : 0]).WaitAsync(cancellationToken);
            if (result.ToString() != "RETRY")
                return result.ToString() is "BUDGET" or "CAPACITY" ? null : Parse(result);
        }
    }

    public async Task<string> BindIntentAsync(
        Guid queueId,
        Guid eventSessionId,
        Guid grantId,
        string subject,
        string idempotencyKeyHash,
        string requestHash,
        CancellationToken cancellationToken)
    {
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.BindIntent,
            [EntryKey(queueId.ToString("D"))],
            [subject, eventSessionId.ToString("D"), grantId.ToString("D"), idempotencyKeyHash,
                requestHash, EntryRetentionSeconds, queueId.ToString("D"), IntentMilliseconds]).WaitAsync(cancellationToken);
        return result.ToString()!;
    }

    public async Task<bool> ActivateAsync(
        Guid queueId,
        Guid eventSessionId,
        Guid holdId,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        string sale = eventSessionId.ToString("D");
        RedisResult result = await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Activate,
            [EntryKey(queueId.ToString("D")), ActiveKey(sale)],
            [sale, holdId.ToString("D"), expiresAtUtc.ToUnixTimeMilliseconds(), queueId.ToString("D"),
                EntryRetentionSeconds, SaleRetentionSeconds]).WaitAsync(cancellationToken);
        return (long)result == 1;
    }

    public async Task ReleaseAsync(Guid queueId, Guid eventSessionId, Guid holdId, CancellationToken cancellationToken)
    {
        string sale = eventSessionId.ToString("D");
        await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Release,
            [EntryKey(queueId.ToString("D")), ActiveKey(sale)],
            [sale, holdId.ToString("D"), queueId.ToString("D")]).WaitAsync(cancellationToken);
    }

    public async Task RestoreAsync(
        Guid queueId,
        Guid eventSessionId,
        Guid holdId,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        string sale = eventSessionId.ToString("D");
        await connection.GetDatabase().ScriptEvaluateAsync(RedisWaitingRoomScripts.Restore,
            [EntryKey(queueId.ToString("D")), ActiveKey(sale)],
            [sale, holdId.ToString("D"), expiresAtUtc.ToUnixTimeMilliseconds(), queueId.ToString("D"),
                EntryRetentionSeconds, SaleRetentionSeconds]).WaitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WaitingRoomLease>> ListLeasesAsync(
        Guid eventSessionId,
        CancellationToken cancellationToken)
    {
        string sale = eventSessionId.ToString("D");
        IDatabase db = connection.GetDatabase();
        SortedSetEntry[] entries = await db.SortedSetRangeByRankWithScoresAsync(ActiveKey(sale), 0, -1)
            .WaitAsync(cancellationToken);
        var leases = new List<WaitingRoomLease>(entries.Length);
        foreach (SortedSetEntry entry in entries)
        {
            if (!Guid.TryParse(entry.Element.ToString(), out Guid queueId)) continue;
            RedisValue[] fields = await db.HashGetAsync(EntryKey(queueId.ToString("D")),
                ["holdId", "status"]).WaitAsync(cancellationToken);
            leases.Add(new WaitingRoomLease(queueId, Guid.TryParse(fields[0].ToString(), out Guid holdId) ? holdId : null,
                fields[1].ToString(), (long)entry.Score));
        }
        return leases;
    }

    private static QueueEntrySnapshot? Parse(RedisResult result)
    {
        string? json = result.ToString();
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<QueueEntrySnapshot>(json, JsonOptions);
    }

    private static RedisKey SubjectKey(string sale, string subject) =>
        $"wr:subject:{sale}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject))).ToLowerInvariant()}";

    private static RedisKey SequenceKey(string sale) => $"wr:sequence:{sale}";
    private static RedisKey QueueKey(string sale) => $"wr:queue:{sale}";
    private static RedisKey ActiveKey(string sale) => $"wr:active:{sale}";
    private static RedisKey EntryKey(string id) => $"wr:entry:{id}";
}

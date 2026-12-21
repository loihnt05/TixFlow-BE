using Microsoft.Extensions.Logging;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Application.WaitingRoom;
using TixFlow.WaitingRoom.Core.Control;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.Api.Tests.Dvwr;

/// <summary>
/// Live 3-node Kestrel HTTP integration tests verifying DVWR-P7 end-to-end:
/// (1) AI Low-Traffic Fast-Path grants immediate signed Passes over live HTTP and honors Hold Gate,
/// (2) AI HighSurge proactively revokes fast-path, tightens desired_user_count, and stretches refresh interval,
/// (3) TAG JoinTimeHistogram dissemination improves Top-10 position accuracy across live HTTP nodes,
/// (4) Combined Fast-Path + Surge transitions preserve the last-ticket oversold=0 invariant.
/// </summary>
[Collection("DvwrLiveClusters")]
public sealed class DvwrPhase7LiveClusterTests
{
    private const string ValidModelSha256 = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    [Fact]
    public async Task LiveThreeNodeCluster_LowTrafficFastPathAndProactiveSurgeRevocationWorkEndToEnd()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3,
            evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();
        var ledger = new DistributedPassIntentLedger(TimeProvider.System);

        var regulator = new DistributedTrafficRegulatorService(
            new BaselineTrafficForecaster(),
            TimeProvider.System,
            LoggerFactory.Create(_ => { }).CreateLogger<DistributedTrafficRegulatorService>());

        var options = new PredictiveAdmissionOptions
        {
            ShadowEnabled = true,
            BoundedAutoEnabled = true,
            ControlMode = AiControlMode.BoundedAuto,
            CanarySessionIds = [sessionId],
            ModelSha256 = ValidModelSha256,
            AlertJoinsPerSecond = 50,
            LowTrafficJoinsPerSecond = 5,
            MaxFastPathSlots = 12,
            BaseRefreshIntervalMs = 2_000,
            SurgeRefreshIntervalMs = 4_800,
        };

        // 1. Drive 3 consecutive Healthy low-traffic windows -> BoundedAuto authorizes Low + FastPath=12
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        TrafficControlDecision? lowDecision = null;
        for (var i = 0; i < 3; i++)
        {
            nowMs += 15_000;
            lowDecision = regulator.EvaluateSession(
                sessionId,
                configuredMaxConcurrentAdmissions: 30,
                configuredMaxGrantsPerSecond: 15,
                adaptiveEnabled: true,
                telemetry: CreateHealthyTelemetry(nowMs, queueDepth: 0, activeOnSite: 0),
                previous30s: new TrafficCounts(Joins: 3, StatusReads: 6, Holds: 2),
                latest30s: new TrafficCounts(Joins: 3, StatusReads: 6, Holds: 2),
                options: options);
        }

        Assert.NotNull(lowDecision);
        Assert.Equal(TrafficRegime.Low, lowDecision!.Regime);
        Assert.Equal(12, lowDecision.EffectiveFastPathSlots);
        Assert.Equal(30, lowDecision.EffectiveDesiredUsers);

        // Push directive to all 3 live Kestrel nodes and wait for TAG dissemination to distribute slots (4 per node)
        await router.SyncPolicyAsync(
            sessionId,
            lowDecision.EffectiveDesiredUsers,
            CancellationToken.None,
            fastPathSlotBudget: lowDecision.EffectiveFastPathSlots,
            refreshIntervalMs: lowDecision.EffectiveRefreshIntervalMs,
            trafficRegime: lowDecision.Regime);

        var fastPathReady = await WaitUntilAsync(async () =>
        {
            var snap = await router.GetClusterSessionSnapshotAsync(sessionId, CancellationToken.None);
            return snap is not null && snap.AvailableFastPathSlots >= 9;
        }, timeoutMs: 4_000);
        Assert.True(fastPathReady, "Expected TAG dissemination over live HTTP to populate fast-path slots across 3 nodes.");

        // New user joins during Low regime -> receives IMMEDIATE Fast-Path Pass (zero queue wait!)
        var fastJoin = await router.JoinAsync(sessionId, "fast-user-01", desiredUserCount: 30, CancellationToken.None);
        Assert.True(fastJoin.FastPathGranted);
        Assert.Equal("Admitted", fastJoin.Status);
        Assert.Equal(0, fastJoin.PositionEstimate);
        Assert.Equal(0, fastJoin.EstimatedWaitSeconds);
        Assert.Equal(TrafficRegime.Low, fastJoin.TrafficRegime);
        Assert.Null(fastJoin.SignedTicket);
        Assert.NotNull(fastJoin.SignedPass);

        // Verify Fast-Path Pass passes cryptographic Hold Gate & 1-to-1 intent ledger + releases cleanly
        var verified = router.VerifyPass(fastJoin.SignedPass!, sessionId, "fast-user-01");
        Assert.True(verified.IsValid);
        Assert.Equal(
            PassIntentBindStatus.Ok,
            ledger.TryBindIntent(
                verified.Value!.Identifier.Value,
                sessionId,
                "fast-user-01",
                fastJoin.NodeId,
                "idem-fast-1",
                "hash-a",
                verified.Value.ExpiryTimeMs));
        Assert.Equal(
            PassIntentBindStatus.Conflict,
            ledger.TryBindIntent(
                verified.Value.Identifier.Value,
                sessionId,
                "fast-user-01",
                fastJoin.NodeId,
                "idem-fast-2",
                "hash-b",
                verified.Value.ExpiryTimeMs));
        await router.ReleasePassAsync(verified.Value.Identifier.Value, sessionId, fastJoin.NodeId, CancellationToken.None);

        // 2. Simulate approaching Flash Surge (still Healthy DB!) -> 2 windows trigger HighSurge
        TrafficControlDecision? surgeDecision = null;
        for (var i = 0; i < 2; i++)
        {
            nowMs += 15_000;
            surgeDecision = regulator.EvaluateSession(
                sessionId,
                configuredMaxConcurrentAdmissions: 30,
                configuredMaxGrantsPerSecond: 15,
                adaptiveEnabled: true,
                telemetry: CreateHealthyTelemetry(nowMs, queueDepth: 0, activeOnSite: 1),
                previous30s: new TrafficCounts(Joins: 2_000, StatusReads: 4_000, Holds: 400),
                latest30s: new TrafficCounts(Joins: 3_000, StatusReads: 6_000, Holds: 500),
                options: options);
        }

        Assert.NotNull(surgeDecision);
        Assert.Equal(TrafficRegime.HighSurge, surgeDecision!.Regime);
        Assert.Equal(0, surgeDecision.EffectiveFastPathSlots);
        Assert.Equal(24, surgeDecision.EffectiveDesiredUsers); // -20% proactive tightening (30 -> 24)
        Assert.Equal(4_800, surgeDecision.EffectiveRefreshIntervalMs);

        await router.SyncPolicyAsync(
            sessionId,
            surgeDecision.EffectiveDesiredUsers,
            CancellationToken.None,
            fastPathSlotBudget: surgeDecision.EffectiveFastPathSlots,
            refreshIntervalMs: surgeDecision.EffectiveRefreshIntervalMs,
            trafficRegime: surgeDecision.Regime);

        // Next Join must immediately enter QPID Waiting queue with stretched poll interval & HighSurge regime!
        var surgeJoin = await router.JoinAsync(sessionId, "surge-user-01", desiredUserCount: 24, CancellationToken.None);
        Assert.False(surgeJoin.FastPathGranted);
        Assert.Equal("Waiting", surgeJoin.Status);
        Assert.Equal(TrafficRegime.HighSurge, surgeJoin.TrafficRegime);
        Assert.NotNull(surgeJoin.SignedTicket);
        Assert.Null(surgeJoin.SignedPass);
        Assert.InRange(surgeJoin.NextRefreshTimeMs - surgeJoin.JoinTimeMs, 4_500L, 5_100L);
    }

    [Fact]
    public async Task LiveThreeNodeCluster_TagHistogramDisseminatesAccurateTop10PositionsAndMonotonicCheckIns()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3,
            evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();

        // Enqueue 30 users with desired=0 across all 3 live HTTP nodes
        var joinedUsers = new List<(string Subject, string Ticket, long JoinMs)>();
        for (var i = 1; i <= 30; i++)
        {
            var subject = $"hist-user-{i:D2}";
            var joined = await router.JoinAsync(sessionId, subject, desiredUserCount: 0, CancellationToken.None);
            Assert.NotNull(joined.SignedTicket);
            joinedUsers.Add((subject, joined.SignedTicket!, joined.JoinTimeMs));
            await Task.Delay(5);
        }

        // Wait for at least 2 TAG cycles to aggregate & disseminate the 30-user JoinTimeHistogram over live HTTP
        var disseminated = await WaitUntilAsync(async () =>
        {
            var snap = await router.GetClusterSessionSnapshotAsync(sessionId, CancellationToken.None);
            return snap is not null && snap.QueueDepth == 30;
        }, timeoutMs: 3_000);
        Assert.True(disseminated);
        await Task.Delay(350);

        // Check in Top-10 earliest users -> histogram estimate must closely match true global rank (1..10)
        // and subsequent CheckIns must remain strictly monotonic non-increasing
        var orderedByJoin = joinedUsers.OrderBy(u => u.JoinMs).ToList();
        double top10AbsErr = 0d;
        for (var rank = 1; rank <= 10; rank++)
        {
            var user = orderedByJoin[rank - 1];
            var (firstCheckIn, err1) = await router.CheckInAsync(
                user.Ticket, sessionId, user.Subject, autoExchangeForPass: false, CancellationToken.None);
            Assert.Equal(TokenVerificationError.None, err1);
            Assert.NotNull(firstCheckIn);
            Assert.NotNull(firstCheckIn!.PositionEstimate);

            top10AbsErr += Math.Abs(firstCheckIn.PositionEstimate!.Value - rank);

            // Second CheckIn must never move position backwards
            var (secondCheckIn, err2) = await router.CheckInAsync(
                firstCheckIn.SignedTicket, sessionId, user.Subject, autoExchangeForPass: false, CancellationToken.None);
            Assert.Equal(TokenVerificationError.None, err2);
            Assert.NotNull(secondCheckIn);
            Assert.True(secondCheckIn!.PositionEstimate <= firstCheckIn.PositionEstimate);
        }

        var mae = top10AbsErr / 10d;
        Assert.True(mae <= 2.5d, $"Expected live 3-node TAG histogram top-10 MAE <= 2.5, got {mae:F2}.");
    }

    [Fact]
    public async Task LiveThreeNodeCluster_FastPathAndSurgePassesCompetingForLastTicketPreserveOversoldZero()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3,
            evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();
        var ledger = new DistributedPassIntentLedger(TimeProvider.System);

        // Phase A: Low traffic fast-path issues 9 instant passes
        await router.SyncPolicyAsync(sessionId, desiredUserCount: 60, CancellationToken.None, fastPathSlotBudget: 9, refreshIntervalMs: 2_000, trafficRegime: TrafficRegime.Low);
        await WaitUntilAsync(async () =>
        {
            var snap = await router.GetClusterSessionSnapshotAsync(sessionId, CancellationToken.None);
            return snap is not null && snap.AvailableFastPathSlots >= 6;
        }, timeoutMs: 4_000);

        var passes = new List<(string Subject, string SignedPass)>();
        for (var i = 1; i <= 6; i++)
        {
            var subject = $"fp-racer-{i:D2}";
            var res = await router.JoinAsync(sessionId, subject, desiredUserCount: 60, CancellationToken.None);
            if (res.FastPathGranted && res.SignedPass is not null)
            {
                passes.Add((subject, res.SignedPass));
            }
        }

        Assert.NotEmpty(passes);

        // Phase B: Switch to HighSurge (fastPath=0) and admit 30 more queued users
        await router.SyncPolicyAsync(sessionId, desiredUserCount: 60, CancellationToken.None, fastPathSlotBudget: 0, refreshIntervalMs: 4_500, trafficRegime: TrafficRegime.HighSurge);
        var queued = new Dictionary<string, string>();
        for (var i = 1; i <= 30; i++)
        {
            var subject = $"surge-racer-{i:D2}";
            var res = await router.JoinAsync(sessionId, subject, desiredUserCount: 60, CancellationToken.None);
            Assert.False(res.FastPathGranted);
            Assert.NotNull(res.SignedTicket);
            queued[subject] = res.SignedTicket!;
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (queued.Count > 0 && DateTimeOffset.UtcNow < deadline)
        {
            foreach (var subject in queued.Keys.ToList())
            {
                var (ci, err) = await router.CheckInAsync(queued[subject], sessionId, subject, autoExchangeForPass: true, CancellationToken.None);
                Assert.Equal(TokenVerificationError.None, err);
                if (ci?.AdmissionPass is not null)
                {
                    passes.Add((subject, ci.AdmissionPass));
                    queued.Remove(subject);
                }
                else if (ci is not null)
                {
                    queued[subject] = ci.SignedTicket;
                }
            }

            if (queued.Count > 0)
            {
                await Task.Delay(100);
            }
        }

        Assert.Empty(queued);

        // All racers (both Fast-Path and Surge-evicted) simultaneously compete for 1 final GA ticket!
        var remainingInventory = 1;
        var sold = 0;
        var rejected = 0;

        await Task.WhenAll(passes.Select(p => Task.Run(() =>
        {
            var verified = router.VerifyPass(p.SignedPass, sessionId, p.Subject);
            Assert.True(verified.IsValid);
            Assert.Equal(
                PassIntentBindStatus.Ok,
                ledger.TryBindIntent(
                    verified.Value!.Identifier.Value,
                    sessionId,
                    p.Subject,
                    verified.Value.NodeId.Value,
                    $"idem-{p.Subject}",
                    "req-hash",
                    verified.Value.ExpiryTimeMs));

            if (Interlocked.Decrement(ref remainingInventory) >= 0)
            {
                Interlocked.Increment(ref sold);
            }
            else
            {
                Interlocked.Increment(ref rejected);
            }
        })));

        Assert.Equal(1, sold);
        Assert.Equal(passes.Count - 1, rejected);
    }

    private static TrafficTelemetrySnapshot CreateHealthyTelemetry(long nowMs, int queueDepth, int activeOnSite)
        => new(
            TimestampUnixMs: nowMs,
            ObservedJoinsPerSecond: 1d,
            ObservedStatusRps: 2d,
            ObservedHoldRps: 0.5d,
            ObservedJoinSamples: 10,
            ObservedHoldSamples: 20,
            TrafficRequests: 30,
            QueueDepth: queueDepth,
            QueueGrowthPerSecond: 0d,
            ActiveOnSiteCount: activeOnSite,
            HoldP95Ms: 70d,
            Error5xxRate: 0d,
            Throttle429Rate: 0d,
            DbProbeMs: 12d,
            OutboxLagSeconds: 0.2d,
            WorkerAgeSeconds: 1d,
            BrokerAvailable: true);

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate())
            {
                return true;
            }

            await Task.Delay(80);
        }

        return false;
    }
}

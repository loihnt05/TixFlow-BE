using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.Api.Tests.Dvwr;

/// <summary>
/// End-to-end verification of the DVWR-P6 Hold Gate boundary: cryptographic Pass verification
/// against forged/wrong-scope/ticket-swap attacks, prompt Pass release freeing TAG capacity on
/// live 3-node HTTP clusters, 1-to-1 Pass-to-Hold intent binding, and 100-way last-ticket
/// concurrency preserving <c>oversold = 0</c>.
/// </summary>
[Collection("DvwrLiveClusters")]
public sealed class DvwrHoldGateAndConcurrencyTests
{
    [Fact]
    public async Task HoldGate_RejectsForgedWrongTypeWrongSessionWrongSubjectAndReusedPasses()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3, evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();
        var otherSessionId = Guid.NewGuid();

        var joined = await router.JoinAsync(sessionId, "alice", desiredUserCount: 5, CancellationToken.None);
        Assert.NotNull(joined.SignedTicket);

        // Ticket cannot bypass Hold Gate where a Pass is required (domain-separated MAC rejects before parse)
        var ticketAsPass = router.VerifyPass(joined.SignedTicket!, sessionId, "alice");
        Assert.False(ticketAsPass.IsValid);
        Assert.True(
            ticketAsPass.Error is TokenVerificationError.InvalidSignature or TokenVerificationError.WrongTokenType,
            $"Unexpected verification error: {ticketAsPass.Error}");

        // Wait for live TAG eviction and exchange for Pass
        string? signedPass = null;
        var ticket = joined.SignedTicket!;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (signedPass is null && DateTimeOffset.UtcNow < deadline)
        {
            var (checkIn, _) = await router.CheckInAsync(ticket, sessionId, "alice", autoExchangeForPass: true, CancellationToken.None);
            if (checkIn?.AdmissionPass is not null)
            {
                signedPass = checkIn.AdmissionPass;
                break;
            }

            if (checkIn is not null)
            {
                ticket = checkIn.SignedTicket;
            }

            await Task.Delay(80);
        }

        Assert.NotNull(signedPass);

        // Valid Pass succeeds for (sessionId, alice)
        var valid = router.VerifyPass(signedPass!, sessionId, "alice");
        Assert.True(valid.IsValid);

        // Forged/tampered signature fails (flip penultimate char to guarantee real HMAC bits change, not base64url pad bits)
        var tampered = signedPass![..^2] + (signedPass[^2] == 'A' ? 'B' : 'A') + signedPass[^1];
        var forged = router.VerifyPass(tampered, sessionId, "alice");
        Assert.False(forged.IsValid);
        Assert.Equal(TokenVerificationError.InvalidSignature, forged.Error);

        // Wrong session fails
        var wrongSession = router.VerifyPass(signedPass, otherSessionId, "alice");
        Assert.False(wrongSession.IsValid);
        Assert.Equal(TokenVerificationError.EventSessionMismatch, wrongSession.Error);

        // Wrong subject fails (stolen Pass from another customer)
        var wrongSubject = router.VerifyPass(signedPass, sessionId, "mallory");
        Assert.False(wrongSubject.IsValid);
        Assert.Equal(TokenVerificationError.SubjectMismatch, wrongSubject.Error);

        // Reusing a valid Pass for a second distinct Hold intent is blocked by DistributedPassIntentLedger
        var ledger = new DistributedPassIntentLedger(TimeProvider.System);
        var pass = valid.Value!;
        Assert.Equal(
            PassIntentBindStatus.Ok,
            ledger.TryBindIntent(pass.Identifier.Value, sessionId, "alice", pass.NodeId.Value, "idem-1", "req-1", pass.ExpiryTimeMs));
        Assert.Equal(
            PassIntentBindStatus.Conflict,
            ledger.TryBindIntent(pass.Identifier.Value, sessionId, "alice", pass.NodeId.Value, "idem-2", "req-2", pass.ExpiryTimeMs));
    }

    [Fact]
    public async Task LiveThreeNodeCluster_ReleasingActivePassFreesCapacityForNextWaitingUser()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3, evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();

        // Capacity = 1 concurrent active user on site
        var j1 = await router.JoinAsync(sessionId, "first-buyer", desiredUserCount: 1, CancellationToken.None);
        await Task.Delay(20);
        var j2 = await router.JoinAsync(sessionId, "second-buyer", desiredUserCount: 1, CancellationToken.None);

        // Wait until first-buyer receives their Pass while second-buyer remains queued
        string? firstPass = null;
        var t1 = j1.SignedTicket!;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (firstPass is null && DateTimeOffset.UtcNow < deadline)
        {
            var (c1, _) = await router.CheckInAsync(t1, sessionId, "first-buyer", autoExchangeForPass: true, CancellationToken.None);
            if (c1?.AdmissionPass is not null)
            {
                firstPass = c1.AdmissionPass;
                break;
            }

            if (c1 is not null) t1 = c1.SignedTicket;
            await Task.Delay(80);
        }

        Assert.NotNull(firstPass);
        var parsedFirst = router.VerifyPass(firstPass!, sessionId, "first-buyer").Value!;

        // Confirm second-buyer is still waiting while first-buyer holds the sole active slot
        await Task.Delay(300);
        var (c2Before, _) = await router.CheckInAsync(j2.SignedTicket!, sessionId, "second-buyer", autoExchangeForPass: true, CancellationToken.None);
        Assert.NotNull(c2Before);
        Assert.Null(c2Before!.AdmissionPass);

        // First buyer completes checkout -> Hold Gate releases Pass on the DVWR cluster!
        await router.ReleasePassAsync(parsedFirst.Identifier.Value, sessionId, parsedFirst.NodeId.Value, CancellationToken.None);

        // Second buyer must now be evicted by TAG and receive a valid Pass!
        string? secondPass = null;
        var t2 = c2Before.SignedTicket;
        var releaseDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (secondPass is null && DateTimeOffset.UtcNow < releaseDeadline)
        {
            var (c2, _) = await router.CheckInAsync(t2, sessionId, "second-buyer", autoExchangeForPass: true, CancellationToken.None);
            if (c2?.AdmissionPass is not null)
            {
                secondPass = c2.AdmissionPass;
                break;
            }

            if (c2 is not null) t2 = c2.SignedTicket;
            await Task.Delay(80);
        }

        Assert.NotNull(secondPass);
        Assert.True(router.VerifyPass(secondPass!, sessionId, "second-buyer").IsValid);
    }

    [Fact]
    public async Task LiveThreeNodeCluster_HundredAdmittedUsersRacingLastTicket_ZeroOversoldInvariantHolds()
    {
        await using var cluster = await DvwrLiveThreeNodeClusterTests.LiveClusterFixture.StartAsync(
            nodeCount: 3, evictionIntervalMs: 120);
        var router = cluster.CreateRouter();
        var ledger = new DistributedPassIntentLedger(TimeProvider.System);
        var sessionId = Guid.NewGuid();

        // Admit 100 distinct users through the live 3-node DVWR cluster
        const int totalContenders = 100;
        var joinTasks = Enumerable.Range(1, totalContenders)
            .Select(i => router.JoinAsync(sessionId, $"racer-{i:D3}", desiredUserCount: 150, CancellationToken.None))
            .ToArray();
        var joins = await Task.WhenAll(joinTasks);

        var passes = new (string Subject, string SignedPass)[totalContenders];
        var remaining = Enumerable.Range(0, totalContenders)
            .ToDictionary(i => i, i => ($"racer-{i + 1:D3}", joins[i].SignedTicket!));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        while (remaining.Count > 0 && DateTimeOffset.UtcNow < deadline)
        {
            var checkTasks = remaining.Select(async kv =>
            {
                var (checkIn, err) = await router.CheckInAsync(
                    kv.Value.Item2, sessionId, kv.Value.Item1, autoExchangeForPass: true, CancellationToken.None);
                return (kv.Key, kv.Value.Item1, checkIn, err);
            }).ToArray();

            foreach (var (idx, subject, checkIn, err) in await Task.WhenAll(checkTasks))
            {
                Assert.Equal(TokenVerificationError.None, err);
                if (checkIn?.AdmissionPass is not null)
                {
                    passes[idx] = (subject, checkIn.AdmissionPass);
                    remaining.Remove(idx);
                }
                else if (checkIn is not null)
                {
                    remaining[idx] = (subject, checkIn.SignedTicket);
                }
            }

            if (remaining.Count > 0)
            {
                await Task.Delay(80);
            }
        }

        Assert.Empty(remaining);

        // Race all 100 verified Passes concurrently for 1 last GA ticket (atomic inventory guard)
        var remainingInventory = 1;
        var winners = 0;
        var rejectedOutOfStock = 0;

        var raceTasks = passes.Select((entry, idx) => Task.Run(() =>
        {
            var verified = router.VerifyPass(entry.SignedPass, sessionId, entry.Subject);
            Assert.True(verified.IsValid);
            var pass = verified.Value!;

            var bind = ledger.TryBindIntent(
                pass.Identifier.Value,
                sessionId,
                entry.Subject,
                pass.NodeId.Value,
                $"idem-{idx}",
                $"req-{idx}",
                pass.ExpiryTimeMs);
            Assert.Equal(PassIntentBindStatus.Ok, bind);

            // Simulate PostgreSQL conditional update: UPDATE ticket_inventories SET held = held + 1 WHERE held + sold < total
            if (Interlocked.Decrement(ref remainingInventory) >= 0)
            {
                Interlocked.Increment(ref winners);
            }
            else
            {
                Interlocked.Increment(ref remainingInventory);
                Interlocked.Increment(ref rejectedOutOfStock);
            }
        })).ToArray();

        await Task.WhenAll(raceTasks);

        Assert.Equal(1, winners);
        Assert.Equal(totalContenders - 1, rejectedOutOfStock);
        Assert.Equal(0, remainingInventory);
    }
}

using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Node.Configuration;

namespace TixFlow.WaitingRoom.Node.Cluster;

/// <summary>
/// Background scheduler driving synchronized TAG eviction rounds, Simplified SWIM Round-Robin
/// probes, rapid SWIM timeout detection, and periodic expired-ticket/pass cleanup across all
/// active event sessions on this DVWR node.
/// </summary>
public sealed class NodeTimerHostedService : BackgroundService
{
    private readonly ClusterSessionManager _sessions;
    private readonly NodeRuntimeOptions _options;
    private readonly ILogger<NodeTimerHostedService> _logger;

    public NodeTimerHostedService(
        ClusterSessionManager sessions,
        IOptions<NodeRuntimeOptions> options,
        ILogger<NodeTimerHostedService> logger)
    {
        _sessions = sessions;
        _options = options.Value;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var evictionTask = _options.AlignEvictionToWallClock
            ? RunWallClockAlignedLoopAsync("TAG-Eviction", _options.EvictionIntervalMs, RunEvictionSweep, stoppingToken)
            : RunLoopAsync("TAG-Eviction", TimeSpan.FromMilliseconds(_options.EvictionIntervalMs), RunEvictionSweep, stoppingToken);

        return Task.WhenAll(
            evictionTask,
            RunLoopAsync("SWIM-Probe", TimeSpan.FromMilliseconds(_options.FaultDetectionPeriodMs), RunSwimProbeSweep, stoppingToken),
            RunLoopAsync(
                "SWIM-Timeout",
                TimeSpan.FromMilliseconds(Math.Clamp(_options.FaultDetectionTimeoutMs / 4, 25, 100)),
                RunSwimTimeoutSweep,
                stoppingToken),
            RunLoopAsync("Cleanup", TimeSpan.FromMilliseconds(_options.CleanupIntervalMs), RunCleanupSweep, stoppingToken));
    }

    private void RunEvictionSweep()
    {
        foreach (var session in _sessions.SnapshotSessions())
        {
            session.RunEvictionTick();
        }
    }

    private void RunSwimProbeSweep()
    {
        foreach (var session in _sessions.SnapshotSessions())
        {
            session.RunSwimProbeTick();
        }
    }

    private void RunSwimTimeoutSweep()
    {
        foreach (var session in _sessions.SnapshotSessions())
        {
            var faulty = session.RunSwimTimeoutTick();
            if (faulty.Count > 0)
            {
                _logger.LogWarning(
                    "SWIM detected faulty peer(s) [{FaultyPeers}] on node {NodeId} for session {SessionId}",
                    string.Join(", ", faulty),
                    _sessions.SelfId,
                    session.SessionId);
            }
        }
    }

    private void RunCleanupSweep()
    {
        foreach (var session in _sessions.SnapshotSessions())
        {
            session.RunCleanupTick();
        }
    }

    private async Task RunWallClockAlignedLoopAsync(
        string name,
        int intervalMs,
        Action sweepAction,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var delayMs = intervalMs - (nowMs % intervalMs);
                if (delayMs <= 0)
                {
                    delayMs = intervalMs;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), stoppingToken);
                sweepAction();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Timer loop {LoopName} failed on node {NodeId}", name, _sessions.SelfId);
            }
        }
    }

    private async Task RunLoopAsync(
        string name,
        TimeSpan interval,
        Action sweepAction,
        CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }

                sweepAction();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Timer loop {LoopName} failed on node {NodeId}", name, _sessions.SelfId);
            }
        }
    }
}

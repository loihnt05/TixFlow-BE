using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Online 1ms-tick invariant monitor modeled after Koopmans (2024, Sec. 6.1.3).
/// Enforces at-most-one QPID root on every tick outside crash/join recovery windows,
/// verifies all three Membership + QPID Eq. 1 invariants whenever the network reaches
/// structural quiescence, and bounds recovery window duration after dynamic churn.
/// </summary>
public sealed class SimulationInvariantMonitor
{
    private readonly long _maxAllowedRecoveryWindowMs;
    private readonly long _postMembershipSettleWindowMs;
    private readonly List<string> _violations = [];
    private readonly Dictionary<NodeId, MembershipEngine> _membershipScratch = new();
    private readonly Dictionary<NodeId, QpidNodeEngine> _qpidScratch = new();

    private bool _inRecoveryGraceWindow;
    private long _recoveryStartTickMs;
    private long? _stableSingleRootSinceTickMs;
    private long _lastQuiescentCheckTickMs = -1;

    public SimulationInvariantMonitor(long maxAllowedRecoveryWindowMs, long postMembershipSettleWindowMs = 200)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAllowedRecoveryWindowMs);
        ArgumentOutOfRangeException.ThrowIfNegative(postMembershipSettleWindowMs);
        _maxAllowedRecoveryWindowMs = maxAllowedRecoveryWindowMs;
        _postMembershipSettleWindowMs = postMembershipSettleWindowMs;
    }

    public IReadOnlyList<string> Violations => _violations;

    public long TotalTickChecks { get; private set; }

    public long TotalQuiescentChecks { get; private set; }

    public long MaxObservedRecoveryWindowMs { get; private set; }

    public int MaxObservedRootCount { get; private set; }

    public int MaxConcurrentActivePasses { get; private set; }

    public bool InRecoveryGraceWindow => _inRecoveryGraceWindow;

    /// <summary>
    /// Marks the start of a crash/join recovery window (Koopmans Sec. 6.1.3: skip strict
    /// invariant failures until the cluster converges and passes its first quiescent check).
    /// </summary>
    public void NotifyClusterChurn(long currentTickMs)
    {
        if (!_inRecoveryGraceWindow)
        {
            _inRecoveryGraceWindow = true;
            _recoveryStartTickMs = currentTickMs;
        }

        _stableSingleRootSinceTickMs = null;
    }

    /// <summary>
    /// Runs per-tick invariant checks and full quiescent checks when no QPID or Membership
    /// messages are currently in flight.
    /// </summary>
    public void OnTick(
        long currentTickMs,
        IReadOnlyDictionary<NodeId, SimulatedNode> liveNodes,
        SimulatedNetwork network)
    {
        ArgumentNullException.ThrowIfNull(liveNodes);
        ArgumentNullException.ThrowIfNull(network);

        TotalTickChecks++;

        var rootCount = 0;
        var activePasses = 0;
        var allInitialized = true;

        foreach (var node in liveNodes.Values)
        {
            if (node.Qpid.IsRoot)
            {
                rootCount++;
            }

            activePasses += node.Passes.CountActive(currentTickMs);
            if (!node.Membership.IsInitialized)
            {
                allInitialized = false;
            }
        }

        if (rootCount > MaxObservedRootCount)
        {
            MaxObservedRootCount = rootCount;
        }

        if (activePasses > MaxConcurrentActivePasses)
        {
            MaxConcurrentActivePasses = activePasses;
        }

        if (!_inRecoveryGraceWindow && rootCount > 1)
        {
            RecordViolation(
                $"Tick {currentTickMs}ms: multiple QPID roots ({rootCount}) detected outside recovery window.");
        }

        if (_inRecoveryGraceWindow)
        {
            if (allInitialized && rootCount <= 1 && HasMembershipConverged(liveNodes))
            {
                _stableSingleRootSinceTickMs ??= currentTickMs;

                // Wait for post-membership FindRoot/Update propagation across the spanning tree
                // (Koopmans Sec. 4.7.3) before closing the recovery grace window.
                if (!network.HasInFlightStructuralMessages
                    || (currentTickMs - _stableSingleRootSinceTickMs.Value) >= _postMembershipSettleWindowMs)
                {
                    var recoveryDuration = currentTickMs - _recoveryStartTickMs;
                    if (recoveryDuration > MaxObservedRecoveryWindowMs)
                    {
                        MaxObservedRecoveryWindowMs = recoveryDuration;
                    }

                    _inRecoveryGraceWindow = false;
                    _stableSingleRootSinceTickMs = null;
                }
            }
            else
            {
                _stableSingleRootSinceTickMs = null;
                var elapsed = currentTickMs - _recoveryStartTickMs;
                if (elapsed > _maxAllowedRecoveryWindowMs)
                {
                    RecordViolation(
                        $"Tick {currentTickMs}ms: cluster failed to recover within {_maxAllowedRecoveryWindowMs}ms grace window (elapsed={elapsed}ms).");
                    _inRecoveryGraceWindow = false;
                }
            }
        }

        // Run full Membership + QPID Eq. 1 verification whenever structurally quiescent.
        // Throttle repeated identical checks when nothing moved to keep 100k+ tick runs fast.
        if (!network.HasInFlightStructuralMessages && allInitialized && liveNodes.Count > 0)
        {
            if (_inRecoveryGraceWindow || _lastQuiescentCheckTickMs < 0 || currentTickMs - _lastQuiescentCheckTickMs >= 50)
            {
                var report = RunFullMembershipCheck(liveNodes);
                _lastQuiescentCheckTickMs = currentTickMs;
                TotalQuiescentChecks++;

                if (report.IsValid)
                {
                    if (_inRecoveryGraceWindow)
                    {
                        var recoveryDuration = currentTickMs - _recoveryStartTickMs;
                        if (recoveryDuration > MaxObservedRecoveryWindowMs)
                        {
                            MaxObservedRecoveryWindowMs = recoveryDuration;
                        }

                        _inRecoveryGraceWindow = false;
                    }
                }
                else if (!_inRecoveryGraceWindow)
                {
                    foreach (var violation in report.Violations)
                    {
                        RecordViolation($"Tick {currentTickMs}ms (quiescent): {violation}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Final strict invariant gate after the simulation completes and all in-flight messages drain.
    /// </summary>
    public void VerifyFinalQuiescence(
        long finalTickMs,
        IReadOnlyDictionary<NodeId, SimulatedNode> liveNodes)
    {
        ArgumentNullException.ThrowIfNull(liveNodes);

        if (_inRecoveryGraceWindow)
        {
            var elapsed = finalTickMs - _recoveryStartTickMs;
            if (elapsed > MaxObservedRecoveryWindowMs)
            {
                MaxObservedRecoveryWindowMs = elapsed;
            }

            _inRecoveryGraceWindow = false;
        }

        var report = RunFullMembershipCheck(liveNodes);
        TotalQuiescentChecks++;

        if (!report.IsValid)
        {
            foreach (var violation in report.Violations)
            {
                RecordViolation($"Final tick {finalTickMs}ms: {violation}");
            }
        }
    }

    private static bool HasMembershipConverged(IReadOnlyDictionary<NodeId, SimulatedNode> liveNodes)
    {
        if (liveNodes.Count == 0)
        {
            return true;
        }

        var orderedIds = liveNodes.Keys.OrderBy(n => n).ToList();
        var referenceTree = liveNodes[orderedIds[0]].Membership.CurrentTree;

        if (!referenceTree.IsValidSpanningTree() || !referenceTree.Nodes.SequenceEqual(orderedIds))
        {
            return false;
        }

        foreach (var nodeId in orderedIds)
        {
            var membership = liveNodes[nodeId].Membership;
            if (!membership.IsInitialized
                || membership.IsWaitingForParentElection
                || membership.CurrentTree.IterationNumber != referenceTree.IterationNumber
                || !membership.CurrentTree.HasSameTopology(referenceTree))
            {
                return false;
            }
        }

        return true;
    }

    private MembershipInvariantReport RunFullMembershipCheck(
        IReadOnlyDictionary<NodeId, SimulatedNode> liveNodes)
    {
        _membershipScratch.Clear();
        _qpidScratch.Clear();

        foreach (var (nodeId, node) in liveNodes)
        {
            _membershipScratch[nodeId] = node.Membership;
            _qpidScratch[nodeId] = node.Qpid;
        }

        return MembershipInvariantChecker.CheckAllInvariants(_membershipScratch, _qpidScratch);
    }

    private void RecordViolation(string message)
    {
        // Cap stored messages to prevent unbounded memory growth if a run stays broken
        if (_violations.Count < 50)
        {
            _violations.Add(message);
        }
    }
}

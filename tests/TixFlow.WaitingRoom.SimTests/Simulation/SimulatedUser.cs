using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

public enum SimulatedUserState
{
    NotJoined = 0,
    Waiting = 1,
    Completed = 2,
    DroppedOut = 3,
}

/// <summary>
/// Stateful virtual user client for the 1ms-tick DST harness (Koopmans Sec. 4.2 &amp; 6.1.3).
/// Tracks signed Ticket/Pass rotation, sticky NodeId routing, failover re-queues, monotonic
/// position estimates, optional mid-queue abandonment (dropouts), and fairness timestamps.
/// </summary>
public sealed class SimulatedUser
{
    public SimulatedUser(ScheduledUserArrival arrival)
    {
        ArgumentNullException.ThrowIfNull(arrival);
        UserId = arrival.UserId;
        Subject = arrival.Subject;
        ScheduledJoinTickMs = arrival.JoinTickMs;
        WillDropOut = arrival.WillDropOut;
        DropoutTickMs = arrival.DropoutTickMs;
    }

    public int UserId { get; }

    public string Subject { get; }

    public long ScheduledJoinTickMs { get; }

    public bool WillDropOut { get; }

    public long? DropoutTickMs { get; }

    public SimulatedUserState State { get; private set; } = SimulatedUserState.NotJoined;

    public string? SignedTicket { get; private set; }

    public WaitingRoomTicket? CurrentTicket { get; private set; }

    public string? SignedPass { get; private set; }

    public WaitingRoomPass? IssuedPass { get; private set; }

    public NodeId? StickyNodeId => CurrentTicket?.NodeId;

    public long NextCheckInTickMs { get; private set; } = long.MaxValue;

    public long? ActualJoinTickMs { get; private set; }

    public long? ActualEvictedTickMs { get; private set; }

    public long? ActualLeaveTickMs { get; private set; }

    public long? EvictionSequence { get; set; }

    public int CheckInCount { get; private set; }

    public int FailoverRequeueCount { get; private set; }

    public int MonotonicPositionViolations { get; private set; }

    public int? LastDisplayedPosition { get; private set; }

    public bool ShouldDropOutAt(long nowUnixMs)
        => State == SimulatedUserState.Waiting
           && WillDropOut
           && DropoutTickMs.HasValue
           && nowUnixMs >= DropoutTickMs.Value;

    public void RecordJoined(JoinResponse response, long nowUnixMs)
    {
        ArgumentNullException.ThrowIfNull(response);

        ActualJoinTickMs = nowUnixMs;
        if (response.FastPathGranted && response.Pass is not null && response.SignedPass is not null)
        {
            SignedPass = response.SignedPass;
            IssuedPass = response.Pass;
            ActualEvictedTickMs = response.Pass.EvictionTimeMs;
            ActualLeaveTickMs = nowUnixMs;
            NextCheckInTickMs = long.MaxValue;
            State = SimulatedUserState.Completed;
            return;
        }

        if (response.Ticket is null || response.SignedTicket is null)
        {
            throw new InvalidOperationException("Non-fast-path JoinResponse must include a signed ticket.");
        }

        SignedTicket = response.SignedTicket;
        CurrentTicket = response.Ticket;
        NextCheckInTickMs = response.Ticket.NextRefreshTimeMs;
        LastDisplayedPosition = response.PositionEstimate ?? response.Ticket.PreviousPositionEstimate;
        State = SimulatedUserState.Waiting;
    }

    public void RecordCheckIn(CheckInResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        CheckInCount++;
        if (response.RequeuedOnFailover)
        {
            FailoverRequeueCount++;
        }

        var nextPosition = response.PositionEstimate ?? response.Ticket.PreviousPositionEstimate;
        if (!response.CanLeave
            && LastDisplayedPosition.HasValue
            && nextPosition.HasValue
            && nextPosition.Value > LastDisplayedPosition.Value)
        {
            MonotonicPositionViolations++;
        }

        if (nextPosition.HasValue)
        {
            LastDisplayedPosition = nextPosition;
        }

        SignedTicket = response.SignedTicket;
        CurrentTicket = response.Ticket;
        NextCheckInTickMs = response.Ticket.NextRefreshTimeMs;

        if (response.Ticket.EvictionTimeMs.HasValue)
        {
            ActualEvictedTickMs ??= response.Ticket.EvictionTimeMs.Value;
        }
    }

    public void RecordLeft(LeaveResponse response, long nowUnixMs)
    {
        ArgumentNullException.ThrowIfNull(response);

        SignedPass = response.SignedPass;
        IssuedPass = response.Pass;
        ActualEvictedTickMs ??= response.Pass.EvictionTimeMs;
        ActualLeaveTickMs = nowUnixMs;
        NextCheckInTickMs = long.MaxValue;
        State = SimulatedUserState.Completed;
    }

    public void RecordEvicted(long evictionSequence, long evictedTickMs)
    {
        EvictionSequence = evictionSequence;
        ActualEvictedTickMs = evictedTickMs;
    }

    public void MarkDroppedOut()
    {
        NextCheckInTickMs = long.MaxValue;
        State = SimulatedUserState.DroppedOut;
    }
}

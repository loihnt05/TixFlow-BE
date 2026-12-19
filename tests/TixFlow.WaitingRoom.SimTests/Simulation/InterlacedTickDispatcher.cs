using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Deterministic within-tick event interleaver for Advanced DST (Koopmans 2024, Sec. 9.4).
/// Randomizes the execution order of inter-node cluster messages, user CheckIns/Leaves, and
/// new user Joins arriving on the same 1ms tick using the run's seeded PRNG to expose subtle
/// ordering races that fixed-order tick loops cannot reach.
/// </summary>
public static class InterlacedTickDispatcher
{
    private const byte KindClusterMessage = 0;
    private const byte KindUserCheckIn = 1;
    private const byte KindUserJoin = 2;

    public static void Dispatch(
        IDeterministicRandom random,
        IReadOnlyList<ScheduledClusterMessage> dueMessages,
        IReadOnlyList<SimulatedUser>? dueCheckIns,
        IReadOnlyList<ScheduledUserArrival> dueArrivals,
        long absoluteTickMs,
        Action<ScheduledClusterMessage> onClusterMessage,
        Action<SimulatedUser, long> onCheckIn,
        Action<ScheduledUserArrival, long> onJoin)
    {
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(dueMessages);
        ArgumentNullException.ThrowIfNull(dueArrivals);
        ArgumentNullException.ThrowIfNull(onClusterMessage);
        ArgumentNullException.ThrowIfNull(onCheckIn);
        ArgumentNullException.ThrowIfNull(onJoin);

        var checkInCount = dueCheckIns?.Count ?? 0;
        var total = dueMessages.Count + checkInCount + dueArrivals.Count;
        if (total == 0)
        {
            return;
        }

        var items = new (byte Kind, int Index)[total];
        var pos = 0;

        for (var i = 0; i < dueMessages.Count; i++)
        {
            items[pos++] = (KindClusterMessage, i);
        }

        for (var i = 0; i < checkInCount; i++)
        {
            items[pos++] = (KindUserCheckIn, i);
        }

        for (var i = 0; i < dueArrivals.Count; i++)
        {
            items[pos++] = (KindUserJoin, i);
        }

        if (total > 1)
        {
            random.Shuffle(items.AsSpan());
        }

        for (var i = 0; i < items.Length; i++)
        {
            var (kind, index) = items[i];
            switch (kind)
            {
                case KindClusterMessage:
                    onClusterMessage(dueMessages[index]);
                    break;
                case KindUserCheckIn:
                    onCheckIn(dueCheckIns![index], absoluteTickMs);
                    break;
                default:
                    onJoin(dueArrivals[index], absoluteTickMs);
                    break;
            }
        }
    }
}

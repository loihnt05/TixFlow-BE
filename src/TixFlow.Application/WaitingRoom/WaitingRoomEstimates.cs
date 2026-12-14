namespace TixFlow.Application.WaitingRoom;

/// <summary>
/// Helpers for user-facing queue position clamping and wait-time (ETA) estimation
/// based on Koopmans (2024, Section 9.1 &amp; Appendix A.1.1).
/// </summary>
public static class WaitingRoomEstimates
{
    public const int MaxEstimatedWaitSeconds = 86_400;

    /// <summary>
    /// Prevents a waiting user's displayed position from moving backwards (increasing),
    /// matching Koopmans' previous_position_estimate guarantee.
    /// </summary>
    public static long? ClampMonotonicPosition(long? currentPosition, long? previousPosition)
    {
        if (currentPosition is null or <= 0)
            return previousPosition is > 0 ? previousPosition : null;
        if (previousPosition is null or <= 0)
            return currentPosition;
        return Math.Min(currentPosition.Value, previousPosition.Value);
    }
}
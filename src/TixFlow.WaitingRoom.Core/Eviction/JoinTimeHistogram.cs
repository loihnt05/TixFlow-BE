namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Compact, associative, deterministic join-time histogram piggybacked onto TAG aggregation
/// (Koopmans 2024, Sec. 9.1). Combines an exact sorted head sample (for near-zero error near
/// the front of the queue, e.g. top-10) with fixed-count range buckets covering the full queue.
/// </summary>
public sealed class JoinTimeHistogram
{
    public const int DefaultBucketCount = 16;
    public const int DefaultHeadSampleSize = 16;

    public static JoinTimeHistogram Empty { get; } = new(0, 0, 0, Array.Empty<int>(), Array.Empty<long>());

    private readonly int[] _buckets;
    private readonly long[] _headJoinTimesMs;

    public JoinTimeHistogram(
        long minJoinTimeMs,
        long maxJoinTimeMs,
        int totalCount,
        IEnumerable<int> buckets,
        IEnumerable<long> headJoinTimesMs)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        ArgumentNullException.ThrowIfNull(headJoinTimesMs);
        ArgumentOutOfRangeException.ThrowIfNegative(totalCount);

        var bucketArray = buckets as int[] ?? buckets.ToArray();
        var headArray = headJoinTimesMs as long[] ?? headJoinTimesMs.ToArray();

        if (totalCount == 0)
        {
            MinJoinTimeMs = 0;
            MaxJoinTimeMs = 0;
            TotalCount = 0;
            _buckets = Array.Empty<int>();
            _headJoinTimesMs = Array.Empty<long>();
            return;
        }

        if (maxJoinTimeMs < minJoinTimeMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxJoinTimeMs),
                maxJoinTimeMs,
                "Histogram max join time cannot precede min join time.");
        }

        if (bucketArray.Length == 0)
        {
            throw new ArgumentException("Non-empty histogram requires at least one bucket.", nameof(buckets));
        }

        MinJoinTimeMs = minJoinTimeMs;
        MaxJoinTimeMs = maxJoinTimeMs;
        TotalCount = totalCount;
        _buckets = (int[])bucketArray.Clone();
        _headJoinTimesMs = (long[])headArray.Clone();
        Array.Sort(_headJoinTimesMs);
    }

    public long MinJoinTimeMs { get; }

    public long MaxJoinTimeMs { get; }

    public int TotalCount { get; }

    public IReadOnlyList<int> Buckets => _buckets;

    public IReadOnlyList<long> HeadJoinTimesMs => _headJoinTimesMs;

    public bool IsEmpty => TotalCount == 0;

    /// <summary>
    /// Builds a histogram from a sequence of join timestamps already ordered ascending.
    /// </summary>
    public static JoinTimeHistogram FromSortedJoinTimes(
        IReadOnlyList<long> sortedJoinTimesMs,
        int bucketCount = DefaultBucketCount,
        int headSampleSize = DefaultHeadSampleSize)
    {
        ArgumentNullException.ThrowIfNull(sortedJoinTimesMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(headSampleSize, 1);

        var total = sortedJoinTimesMs.Count;
        if (total == 0)
        {
            return Empty;
        }

        var min = sortedJoinTimesMs[0];
        var max = sortedJoinTimesMs[total - 1];
        var buckets = new int[bucketCount];

        if (min == max)
        {
            buckets[0] = total;
        }
        else
        {
            double span = max - min;
            for (var i = 0; i < total; i++)
            {
                var fraction = (sortedJoinTimesMs[i] - min) / span;
                var index = Math.Clamp((int)(fraction * bucketCount), 0, bucketCount - 1);
                buckets[index]++;
            }
        }

        var headLength = Math.Min(total, headSampleSize);
        var head = new long[headLength];
        for (var i = 0; i < headLength; i++)
        {
            head[i] = sortedJoinTimesMs[i];
        }

        return new JoinTimeHistogram(min, max, total, buckets, head);
    }

    /// <summary>
    /// Deterministically merges two subtree histograms during TAG fan-in while preserving exact
    /// <see cref="TotalCount"/> and retaining the earliest global head timestamps.
    /// </summary>
    public static JoinTimeHistogram Merge(
        JoinTimeHistogram? left,
        JoinTimeHistogram? right,
        int bucketCount = DefaultBucketCount,
        int headSampleSize = DefaultHeadSampleSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(headSampleSize, 1);

        if (left is null || left.IsEmpty)
        {
            return right is null || right.IsEmpty ? Empty : right;
        }

        if (right is null || right.IsEmpty)
        {
            return left;
        }

        var mergedMin = Math.Min(left.MinJoinTimeMs, right.MinJoinTimeMs);
        var mergedMax = Math.Max(left.MaxJoinTimeMs, right.MaxJoinTimeMs);
        var mergedTotal = checked(left.TotalCount + right.TotalCount);
        var mergedBuckets = new int[bucketCount];

        ProjectInto(left, mergedMin, mergedMax, mergedBuckets);
        ProjectInto(right, mergedMin, mergedMax, mergedBuckets);

        var mergedHead = MergeHeadSamples(left._headJoinTimesMs, right._headJoinTimesMs, headSampleSize);
        return new JoinTimeHistogram(mergedMin, mergedMax, mergedTotal, mergedBuckets, mergedHead);
    }

    /// <summary>
    /// Estimates the 1-based global FIFO position of a ticket with the given <paramref name="joinTimeMs"/>.
    /// </summary>
    public int EstimatePosition(long joinTimeMs)
    {
        if (IsEmpty)
        {
            return 1;
        }

        // Exact global rank when within the disseminated earliest head sample.
        if (_headJoinTimesMs.Length > 0
            && (TotalCount <= _headJoinTimesMs.Length || joinTimeMs <= _headJoinTimesMs[^1]))
        {
            var strictlyEarlier = 0;
            var equalCount = 0;
            for (var i = 0; i < _headJoinTimesMs.Length; i++)
            {
                var sample = _headJoinTimesMs[i];
                if (sample < joinTimeMs)
                {
                    strictlyEarlier++;
                }
                else if (sample == joinTimeMs)
                {
                    equalCount++;
                }
                else
                {
                    break;
                }
            }

            var tieOffset = equalCount > 1 ? (equalCount + 1) / 2 : 1;
            return Math.Clamp(strictlyEarlier + tieOffset, 1, TotalCount);
        }

        if (joinTimeMs <= MinJoinTimeMs)
        {
            return 1;
        }

        if (joinTimeMs >= MaxJoinTimeMs || MinJoinTimeMs == MaxJoinTimeMs)
        {
            return TotalCount;
        }

        var bucketCount = _buckets.Length;
        double span = MaxJoinTimeMs - MinJoinTimeMs;
        double bucketWidth = span / bucketCount;
        var ahead = 0;

        for (var i = 0; i < bucketCount; i++)
        {
            var count = _buckets[i];
            if (count <= 0)
            {
                continue;
            }

            double bucketStart = MinJoinTimeMs + (i * bucketWidth);
            double bucketEnd = i == bucketCount - 1
                ? MaxJoinTimeMs
                : MinJoinTimeMs + ((i + 1) * bucketWidth);

            if (joinTimeMs >= bucketEnd)
            {
                ahead += count;
            }
            else if (joinTimeMs > bucketStart)
            {
                var proportion = (joinTimeMs - bucketStart) / Math.Max(1e-9, bucketEnd - bucketStart);
                ahead += (int)Math.Round(count * proportion, MidpointRounding.AwayFromZero);
                break;
            }
            else
            {
                break;
            }
        }

        var lowerFloor = _headJoinTimesMs.Length > 0 && TotalCount > _headJoinTimesMs.Length
            ? _headJoinTimesMs.Length + 1
            : 1;

        return Math.Clamp(ahead + 1, Math.Min(lowerFloor, TotalCount), TotalCount);
    }

    private static void ProjectInto(
        JoinTimeHistogram source,
        long targetMin,
        long targetMax,
        int[] targetBuckets)
    {
        var targetCount = targetBuckets.Length;
        if (targetMin == targetMax)
        {
            targetBuckets[0] = checked(targetBuckets[0] + source.TotalCount);
            return;
        }

        double targetSpan = targetMax - targetMin;
        if (source.MinJoinTimeMs == source.MaxJoinTimeMs)
        {
            var frac = (source.MinJoinTimeMs - targetMin) / targetSpan;
            var dst = Math.Clamp((int)(frac * targetCount), 0, targetCount - 1);
            targetBuckets[dst] = checked(targetBuckets[dst] + source.TotalCount);
            return;
        }

        var srcCount = source._buckets.Length;
        double srcSpan = source.MaxJoinTimeMs - source.MinJoinTimeMs;
        double srcWidth = srcSpan / srcCount;
        double dstWidth = targetSpan / targetCount;
        Span<int> floorsBuffer = targetCount <= 64 ? stackalloc int[targetCount] : new int[targetCount];
        Span<double> remaindersBuffer = targetCount <= 64 ? stackalloc double[targetCount] : new double[targetCount];

        for (var i = 0; i < srcCount; i++)
        {
            var count = source._buckets[i];
            if (count <= 0)
            {
                continue;
            }

            double srcStart = source.MinJoinTimeMs + (i * srcWidth);
            double srcEnd = i == srcCount - 1
                ? source.MaxJoinTimeMs
                : source.MinJoinTimeMs + ((i + 1) * srcWidth);

            var firstDst = Math.Clamp((int)((srcStart - targetMin) / dstWidth), 0, targetCount - 1);
            var lastDst = Math.Clamp((int)((srcEnd - targetMin) / dstWidth), firstDst, targetCount - 1);

            if (firstDst == lastDst)
            {
                targetBuckets[firstDst] = checked(targetBuckets[firstDst] + count);
                continue;
            }

            // Proportional overlap distribution with largest-remainder rounding to preserve exact TotalCount.
            var sliceLen = lastDst - firstDst + 1;
            var floors = floorsBuffer[..sliceLen];
            var remainders = remaindersBuffer[..sliceLen];
            double totalOverlap = srcEnd - srcStart;
            var assigned = 0;

            for (var d = 0; d < sliceLen; d++)
            {
                var dstIdx = firstDst + d;
                double dstStart = targetMin + (dstIdx * dstWidth);
                double dstEnd = dstIdx == targetCount - 1
                    ? targetMax
                    : targetMin + ((dstIdx + 1) * dstWidth);

                double overlap = Math.Max(0d, Math.Min(srcEnd, dstEnd) - Math.Max(srcStart, dstStart));
                double exact = totalOverlap > 0 ? count * (overlap / totalOverlap) : 0d;
                var floor = (int)Math.Floor(exact);
                floors[d] = floor;
                remainders[d] = exact - floor;
                assigned += floor;
            }

            var remaining = count - assigned;
            while (remaining > 0)
            {
                var bestIdx = 0;
                var bestRem = -1d;
                for (var d = 0; d < sliceLen; d++)
                {
                    if (remainders[d] > bestRem)
                    {
                        bestRem = remainders[d];
                        bestIdx = d;
                    }
                }

                floors[bestIdx]++;
                remainders[bestIdx] = -1d;
                remaining--;
            }

            for (var d = 0; d < sliceLen; d++)
            {
                targetBuckets[firstDst + d] = checked(targetBuckets[firstDst + d] + floors[d]);
            }
        }
    }

    private static long[] MergeHeadSamples(long[] left, long[] right, int maxSize)
    {
        var resultLen = Math.Min(maxSize, left.Length + right.Length);
        var result = new long[resultLen];
        int i = 0, j = 0, k = 0;

        while (k < resultLen)
        {
            if (i < left.Length && (j >= right.Length || left[i] <= right[j]))
            {
                result[k++] = left[i++];
            }
            else if (j < right.Length)
            {
                result[k++] = right[j++];
            }
            else
            {
                break;
            }
        }

        return result;
    }
}

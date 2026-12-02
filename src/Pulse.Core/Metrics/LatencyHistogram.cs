namespace Pulse.Core.Metrics;

/// <summary>
/// A latency histogram with logarithmic buckets: four per doubling, from 1 ms to
/// 2^20 ms (≈ 17.5 minutes), plus one bucket below and one above. Histograms of
/// separate batches merge by element-wise addition — which percentiles cannot —
/// and a percentile read from a bucket's geometric midpoint is within ≈ 9 % of
/// the true value.
/// </summary>
public static class LatencyHistogram
{
    /// <summary>Buckets per doubling of latency.</summary>
    public const int BucketsPerOctave = 4;

    /// <summary>Doublings covered above 1 ms.</summary>
    public const int Octaves = 20;

    /// <summary>Bucket 0 (&lt; 1 ms), the log buckets, and an overflow bucket.</summary>
    public const int BucketCount = 1 + (Octaves * BucketsPerOctave) + 1;

    /// <summary>Durations from here on (2^20 ms) go to the overflow bucket.</summary>
    private const double OverflowThreshold = 1 << Octaves;

    /// <summary>The bucket a duration falls into.</summary>
    public static int BucketOf(double milliseconds)
    {
        if (!(milliseconds >= 1))
        {
            return 0; // also NaN and negatives
        }

        // Checked before the cast: (int) of an infinite or huge value would wrap negative.
        if (milliseconds >= OverflowThreshold)
        {
            return BucketCount - 1;
        }

        return 1 + (int)Math.Floor(Math.Log2(milliseconds) * BucketsPerOctave);
    }

    /// <summary>Inclusive lower bound of a bucket, in milliseconds.</summary>
    public static double LowerBound(int bucket) => bucket <= 0 ? 0 : Math.Pow(2, (bucket - 1) / (double)BucketsPerOctave);

    /// <summary>Exclusive upper bound of a bucket, in milliseconds (infinite for the overflow bucket).</summary>
    public static double UpperBound(int bucket) =>
        bucket >= BucketCount - 1 ? double.PositiveInfinity : Math.Pow(2, bucket / (double)BucketsPerOctave);

    /// <summary>Builds a histogram from durations.</summary>
    public static int[] Create(IEnumerable<double> durations)
    {
        ArgumentNullException.ThrowIfNull(durations);
        var histogram = new int[BucketCount];
        foreach (var duration in durations)
        {
            histogram[BucketOf(duration)]++;
        }

        return histogram;
    }

    /// <summary>Element-wise sum; the same operation PostgreSQL's <c>pulse_merge_histograms</c> performs.</summary>
    public static int[] Merge(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var merged = new int[Math.Max(left.Count, right.Count)];
        for (var i = 0; i < merged.Length; i++)
        {
            merged[i] = (i < left.Count ? left[i] : 0) + (i < right.Count ? right[i] : 0);
        }

        return merged;
    }

    /// <summary>
    /// Approximate percentile (<paramref name="quantile"/> in 0–1), or <c>null</c> for
    /// an empty histogram. Returns the geometric midpoint of the bucket that holds it.
    /// </summary>
    public static double? Percentile(IReadOnlyList<int> histogram, double quantile)
    {
        ArgumentNullException.ThrowIfNull(histogram);
        ArgumentOutOfRangeException.ThrowIfLessThan(quantile, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantile, 1);

        long total = 0;
        foreach (var count in histogram)
        {
            total += count;
        }

        if (total == 0)
        {
            return null;
        }

        var rank = Math.Max(1, (long)Math.Ceiling(quantile * total));
        long seen = 0;
        for (var bucket = 0; bucket < histogram.Count; bucket++)
        {
            seen += histogram[bucket];
            if (seen >= rank)
            {
                return Representative(bucket);
            }
        }

        return Representative(histogram.Count - 1);
    }

    private static double Representative(int bucket) => bucket switch
    {
        0 => 0.5,
        _ when bucket >= BucketCount - 1 => LowerBound(bucket),
        _ => Math.Sqrt(LowerBound(bucket) * UpperBound(bucket)),
    };
}

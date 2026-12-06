namespace WinDFIR.Core.Timeline;

/// <summary>One time bucket of the Timeline overview: event counts per series, plus marker counts.</summary>
public sealed class TimelineBucket
{
    internal TimelineBucket(DateTime start, DateTime end)
    {
        Start = start;
        End = end;
    }

    public DateTime Start { get; }
    public DateTime End { get; }

    /// <summary>Counts indexed by <see cref="TimelineGroup"/> for the series groups.</summary>
    public int[] Counts { get; } = new int[TimelineGroups.SeriesCount];

    public int Total { get; internal set; }
    public int Detections { get; internal set; }
    public int Anomalies { get; internal set; }
}

/// <summary>
/// Event counts over time for the Timeline overview chart. Times are whatever clock the caller displays (local or
/// UTC); the builder only buckets them. Bucket sizes are "nice" (1 s, 5 min, 1 h, 1 day, …) so axis labels read
/// naturally. A few far-off timestamps (1601 FILETIME zeros, clock skew) would squash everything else into one
/// bar, so when the full span is dominated by such outliers the domain is trimmed to the central 99% and the
/// trimmed events are counted in <see cref="EarlierCount"/> / <see cref="LaterCount"/>.
/// </summary>
public sealed class TimelineHistogram
{
    private static readonly TimeSpan[] NiceSizes =
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6),
        TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7),
        TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(91), TimeSpan.FromDays(182),
        TimeSpan.FromDays(365), TimeSpan.FromDays(365 * 5), TimeSpan.FromDays(365 * 25), TimeSpan.FromDays(365 * 100)
    };

    private static readonly DateTime SafeMax = new(9000, 1, 1);

    /// <summary>Full span larger than this multiple of the central-99% span counts as outlier-dominated.</summary>
    private const double OutlierSpanRatio = 20;

    private TimelineHistogram(DateTime start, TimeSpan bucketSize, IReadOnlyList<TimelineBucket> buckets,
        int earlier, int later, bool trimmed)
    {
        Start = start;
        BucketSize = bucketSize;
        Buckets = buckets;
        EarlierCount = earlier;
        LaterCount = later;
        IsTrimmed = trimmed;
        MaxTotal = buckets.Count == 0 ? 0 : buckets.Max(b => b.Total);
    }

    public DateTime Start { get; }
    public DateTime End => Start + BucketSize * Buckets.Count;
    public TimeSpan BucketSize { get; }
    public IReadOnlyList<TimelineBucket> Buckets { get; }
    public int MaxTotal { get; }

    /// <summary>Events before <see cref="Start"/> that the outlier trim left out of the chart.</summary>
    public int EarlierCount { get; }

    /// <summary>Events after <see cref="End"/> that the outlier trim left out of the chart.</summary>
    public int LaterCount { get; }

    public bool IsTrimmed { get; }

    /// <param name="points">Display time and group of each event, in any order.</param>
    /// <param name="targetBuckets">Most buckets wanted; the nice size giving at most this many is used.</param>
    /// <param name="domainStart">Chart this span instead of the data's own (zoom to a selected range); points
    /// outside it are counted in <see cref="EarlierCount"/> / <see cref="LaterCount"/>. Both ends or neither.</param>
    /// <returns>Null when there are no points.</returns>
    public static TimelineHistogram? Build(IReadOnlyList<(DateTime Time, TimelineGroup Group)> points, int targetBuckets = 120,
        DateTime? domainStart = null, DateTime? domainEnd = null)
    {
        if (points.Count == 0)
            return null;
        targetBuckets = Math.Max(1, targetBuckets);

        DateTime from, to;
        bool trimmed;
        if (domainStart is { } ds && domainEnd is { } de && ds < de)
            (from, to, trimmed) = (ds, de, false);
        else
            (from, to, trimmed) = Domain(points);

        // Keep bucket arithmetic clear of DateTime's limits (a corrupt timestamp near year 9999 would overflow).
        if (to > SafeMax) to = SafeMax;
        if (from > to) from = to;

        var size = PickSize(to - from, targetBuckets);
        var start = Floor(from, size);
        var count = (int)Math.Max(1, Math.Ceiling((to - start).Ticks / (double)size.Ticks));
        if (to >= start + size * count)
            count++; // 'to' exactly on a bucket boundary belongs to the next bucket
        var buckets = new TimelineBucket[count];
        for (var i = 0; i < count; i++)
            buckets[i] = new TimelineBucket(start + size * i, start + size * (i + 1));

        var earlier = 0;
        var later = 0;
        foreach (var (time, group) in points)
        {
            if (time < start) { earlier++; continue; }
            // Compare as long before narrowing: a far-future outlier with small buckets overflows int.
            var offset = (time - start).Ticks / size.Ticks;
            if (offset >= count) { later++; continue; }
            var bucket = buckets[(int)offset];
            switch (group)
            {
                case TimelineGroup.Detection: bucket.Detections++; break;
                case TimelineGroup.Anomaly: bucket.Anomalies++; break;
                default:
                    bucket.Counts[(int)group]++;
                    bucket.Total++;
                    break;
            }
        }

        return new TimelineHistogram(start, size, buckets, earlier, later, trimmed);
    }

    /// <summary>Index of the bucket holding <paramref name="time"/>, or -1 when outside the chart.</summary>
    public int BucketIndexOf(DateTime time)
    {
        if (time < Start || time >= End)
            return -1;
        var offset = (time - Start).Ticks / BucketSize.Ticks;
        return offset < Buckets.Count ? (int)offset : -1;
    }

    private static (DateTime From, DateTime To, bool Trimmed) Domain(IReadOnlyList<(DateTime Time, TimelineGroup Group)> points)
    {
        // Only the extremes and two percentiles are needed: select them in linear time instead of sorting (this
        // runs on every live refresh over up to the whole index).
        var times = new long[points.Count];
        long minTicks = long.MaxValue, maxTicks = long.MinValue;
        for (var i = 0; i < points.Count; i++)
        {
            var t = points[i].Time.Ticks;
            times[i] = t;
            if (t < minTicks) minTicks = t;
            if (t > maxTicks) maxTicks = t;
        }

        var min = new DateTime(minTicks);
        var max = new DateTime(maxTicks);
        if (times.Length < 50)
            return (min, max, false);

        var lo = new DateTime(Select(times, (int)(times.Length * 0.005)));
        var hi = new DateTime(Select(times, (int)Math.Min(times.Length - 1, times.Length * 0.995)));
        var central = Math.Max((hi - lo).Ticks, TimeSpan.TicksPerSecond);
        return (max - min).Ticks > central * OutlierSpanRatio ? (lo, hi, true) : (min, max, false);
    }

    /// <summary>
    /// The value that would be at index <paramref name="k"/> if <paramref name="values"/> were sorted (quickselect,
    /// median-of-three pivots; reorders the array). Expected linear time.
    /// </summary>
    internal static long Select(long[] values, int k)
    {
        int left = 0, right = values.Length - 1;
        while (left < right)
        {
            var mid = left + (right - left) / 2;
            // Median of three as pivot, which keeps already-sorted input (common for timelines) linear.
            if (values[mid] < values[left]) (values[mid], values[left]) = (values[left], values[mid]);
            if (values[right] < values[left]) (values[right], values[left]) = (values[left], values[right]);
            if (values[right] < values[mid]) (values[right], values[mid]) = (values[mid], values[right]);
            var pivot = values[mid];

            int i = left, j = right;
            while (i <= j)
            {
                while (values[i] < pivot) i++;
                while (values[j] > pivot) j--;
                if (i <= j)
                {
                    (values[i], values[j]) = (values[j], values[i]);
                    i++;
                    j--;
                }
            }
            if (k <= j) right = j;
            else if (k >= i) left = i;
            else return values[k];
        }
        return values[k];
    }

    private static TimeSpan PickSize(TimeSpan span, int targetBuckets)
    {
        foreach (var size in NiceSizes)
        {
            if (span.Ticks / (double)size.Ticks <= targetBuckets)
                return size;
        }
        return NiceSizes[^1];
    }

    private static DateTime Floor(DateTime time, TimeSpan size) => new(time.Ticks - time.Ticks % size.Ticks, time.Kind);
}

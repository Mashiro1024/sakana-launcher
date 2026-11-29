namespace Sakana.Domain;

public sealed record DownloadTelemetrySnapshot(
    double BytesPerSecond,
    int ActiveConnections,
    int MaxConcurrency,
    long TotalBytesTransferred);

/// <summary>
/// Thread-safe sliding-window throughput and active-connection tracker shared across all download workers.
/// </summary>
public sealed class DownloadTelemetryTracker
{
    private const int BucketCount = 25; // 2.5 second rolling window at 100ms resolution
    private const long BucketDurationMs = 100;

    private readonly object _sync = new();
    private readonly long[] _bucketIds = new long[BucketCount];
    private readonly long[] _bucketBytes = new long[BucketCount];
    private int _activeConnections;
    private long _totalBytesTransferred;

    public int ActiveConnections => Volatile.Read(ref _activeConnections);
    public long TotalBytesTransferred => Interlocked.Read(ref _totalBytesTransferred);

    public IDisposable TrackConnection()
    {
        Interlocked.Increment(ref _activeConnections);
        return new ConnectionScope(this);
    }

    public void RecordBytes(long bytes)
    {
        if (bytes <= 0) return;
        Interlocked.Add(ref _totalBytesTransferred, bytes);

        lock (_sync)
        {
            var nowBucket = Environment.TickCount64 / BucketDurationMs;
            var slot = (int)(nowBucket % BucketCount);
            if (_bucketIds[slot] != nowBucket)
            {
                _bucketIds[slot] = nowBucket;
                _bucketBytes[slot] = bytes;
            }
            else
            {
                _bucketBytes[slot] += bytes;
            }
        }
    }

    public double GetCurrentBytesPerSecond()
    {
        const int windowBuckets = 20; // last 2.0 seconds
        long nowBucket;
        long sumBytes = 0;
        long earliestActiveBucket = long.MaxValue;
        long latestActiveBucket = long.MinValue;

        lock (_sync)
        {
            nowBucket = Environment.TickCount64 / BucketDurationMs;
            var minBucket = nowBucket - windowBuckets + 1;
            for (var i = 0; i < BucketCount; i++)
            {
                var id = _bucketIds[i];
                if (id >= minBucket && id <= nowBucket && _bucketBytes[i] > 0)
                {
                    sumBytes += _bucketBytes[i];
                    if (id < earliestActiveBucket) earliestActiveBucket = id;
                    if (id > latestActiveBucket) latestActiveBucket = id;
                }
            }
        }

        if (sumBytes <= 0 || (ActiveConnections == 0 && nowBucket - latestActiveBucket > 5))
        {
            return 0d;
        }

        // Require at least a 1.0s denominator so multi-connection OS socket-buffer bursts never
        // report artificially inflated instantaneous speeds.
        var spanBuckets = Math.Clamp((int)(nowBucket - earliestActiveBucket + 1), 10, windowBuckets);
        var seconds = spanBuckets * (BucketDurationMs / 1000d);
        return sumBytes / seconds;
    }

    public DownloadTelemetrySnapshot GetSnapshot(int maxConcurrency) =>
        new(
            GetCurrentBytesPerSecond(),
            ActiveConnections,
            maxConcurrency,
            TotalBytesTransferred);

    private void ReleaseConnection() => Interlocked.Decrement(ref _activeConnections);

    private sealed class ConnectionScope(DownloadTelemetryTracker tracker) : IDisposable
    {
        private DownloadTelemetryTracker? _tracker = tracker;
        public void Dispose() => Interlocked.Exchange(ref _tracker, null)?.ReleaseConnection();
    }
}

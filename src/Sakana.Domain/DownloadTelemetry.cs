namespace Sakana.Domain;

public enum DownloadConnectionSource
{
    Official,
    Mirror
}

public sealed record DownloadTelemetrySnapshot(
    double BytesPerSecond,
    int ActiveConnections,
    int MaxConcurrency,
    long TotalBytesTransferred,
    int OfficialConnections = 0,
    int MirrorConnections = 0);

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
    private int _officialConnections;
    private int _mirrorConnections;
    private long _totalBytesTransferred;

    public int ActiveConnections => Volatile.Read(ref _activeConnections);
    public long TotalBytesTransferred => Interlocked.Read(ref _totalBytesTransferred);

    public ConnectionScope TrackConnection()
    {
        lock (_sync)
        {
            _activeConnections++;
        }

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

    public DownloadTelemetrySnapshot GetSnapshot(int maxConcurrency)
    {
        var speed = GetCurrentBytesPerSecond();
        lock (_sync)
        {
            return new DownloadTelemetrySnapshot(speed, _activeConnections, maxConcurrency, TotalBytesTransferred,
                _officialConnections, _mirrorConnections);
        }
    }

    private void AdjustSourceCount(DownloadConnectionSource? source, int change)
    {
        if (source == DownloadConnectionSource.Official) _officialConnections += change;
        if (source == DownloadConnectionSource.Mirror) _mirrorConnections += change;
    }

    public sealed class ConnectionScope : IDisposable
    {
        private readonly DownloadTelemetryTracker _tracker;
        private DownloadConnectionSource? _source;
        private bool _disposed;

        internal ConnectionScope(DownloadTelemetryTracker tracker) => _tracker = tracker;

        public void SetSource(DownloadConnectionSource? source)
        {
            lock (_tracker._sync)
            {
                if (_disposed || _source == source) return;

                _tracker.AdjustSourceCount(_source, -1);
                _source = source;
                _tracker.AdjustSourceCount(source, 1);
            }
        }

        public void Dispose()
        {
            lock (_tracker._sync)
            {
                if (_disposed) return;

                _disposed = true;
                _tracker._activeConnections--;
                _tracker.AdjustSourceCount(_source, -1);
            }
        }
    }
}

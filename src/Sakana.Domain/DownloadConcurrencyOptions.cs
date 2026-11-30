namespace Sakana.Domain;

/// <summary>
/// Shared runtime limits for download connections. A single instance is used by all download services,
/// so the configured limit is honored even when more than one download batch is active.
/// </summary>
public sealed class DownloadConcurrencyOptions
{
    public const int DefaultMaxConcurrentDownloads = 32;
    public const int DefaultConnectionsPerFile = 4;
    public const int MaximumConnectionsPerFile = 8;

    private readonly object _sync = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private int _maxConcurrentDownloads;
    private int _maxConnectionsPerFile = DefaultConnectionsPerFile;
    private int _activeDownloads;

    public DownloadConcurrencyOptions(int maxConcurrentDownloads = DefaultMaxConcurrentDownloads)
    {
        Validate(maxConcurrentDownloads);
        _maxConcurrentDownloads = maxConcurrentDownloads;
    }

    public DownloadTelemetryTracker Telemetry { get; } = new();

    public DownloadTelemetrySnapshot GetTelemetrySnapshot() => Telemetry.GetSnapshot(MaxConcurrentDownloads);

    public int MaxConcurrentDownloads
    {
        get
        {
            lock (_sync)
            {
                return _maxConcurrentDownloads;
            }
        }
        set
        {
            Validate(value);
            List<Waiter> granted;
            lock (_sync)
            {
                _maxConcurrentDownloads = value;
                granted = GrantAvailableSlotsLocked();
            }

            CompleteGrantedWaiters(granted);
        }
    }

    public int MaxConnectionsPerFile
    {
        get => Volatile.Read(ref _maxConnectionsPerFile);
        set => Volatile.Write(ref _maxConnectionsPerFile, Math.Clamp(value, 1, MaximumConnectionsPerFile));
    }

    public bool TryAcquire(out IDisposable? lease)
    {
        lock (_sync)
        {
            if (_activeDownloads < _maxConcurrentDownloads && _waiters.Count == 0)
            {
                _activeDownloads++;
                lease = new DownloadLease(this);
                return true;
            }
        }

        lease = null;
        return false;
    }

    public ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        lock (_sync)
        {
            if (_activeDownloads < _maxConcurrentDownloads && _waiters.Count == 0)
            {
                _activeDownloads++;
                return ValueTask.FromResult<IDisposable>(new DownloadLease(this));
            }

            waiter = new Waiter(cancellationToken);
            waiter.Node = _waiters.AddLast(waiter);
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(
                static state =>
                {
                    var (options, queuedWaiter) = ((DownloadConcurrencyOptions, Waiter))state!;
                    options.CancelWaiter(queuedWaiter);
                },
                (this, waiter));

            var disposeImmediately = false;
            lock (_sync)
            {
                waiter.Registration = registration;
                waiter.HasRegistration = true;
                disposeImmediately = waiter.IsCompleted;
            }

            if (disposeImmediately)
            {
                registration.Dispose();
            }
        }

        return new ValueTask<IDisposable>(AwaitLeaseAsync(waiter));
    }

    private async Task<IDisposable> AwaitLeaseAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            CancellationTokenRegistration registration = default;
            var hasRegistration = false;
            lock (_sync)
            {
                if (waiter.HasRegistration)
                {
                    registration = waiter.Registration;
                    hasRegistration = true;
                }
            }

            if (hasRegistration)
            {
                registration.Dispose();
            }
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        var canceled = false;
        lock (_sync)
        {
            if (waiter.Node is not null)
            {
                _waiters.Remove(waiter.Node);
                waiter.Node = null;
                waiter.IsCompleted = true;
                canceled = true;
            }
        }

        if (canceled)
        {
            waiter.Completion.TrySetCanceled(waiter.CancellationToken);
        }
    }

    private void Release()
    {
        List<Waiter> granted;
        lock (_sync)
        {
            if (_activeDownloads <= 0)
            {
                throw new InvalidOperationException("A download concurrency slot was released more than once.");
            }

            _activeDownloads--;
            granted = GrantAvailableSlotsLocked();
        }

        CompleteGrantedWaiters(granted);
    }

    private List<Waiter> GrantAvailableSlotsLocked()
    {
        var granted = new List<Waiter>();
        while (_activeDownloads < _maxConcurrentDownloads && _waiters.First is { } first)
        {
            _waiters.RemoveFirst();
            var waiter = first.Value;
            waiter.Node = null;
            if (waiter.IsCompleted)
            {
                continue;
            }

            waiter.IsCompleted = true;
            _activeDownloads++;
            granted.Add(waiter);
        }

        return granted;
    }

    private void CompleteGrantedWaiters(IEnumerable<Waiter> granted)
    {
        foreach (var waiter in granted)
        {
            waiter.Completion.TrySetResult(new DownloadLease(this));
        }
    }

    private static void Validate(int value)
    {
        if (value is < 1 or > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "下载并发数必须在 1 到 256 之间。");
        }
    }

    private sealed class Waiter(CancellationToken cancellationToken)
    {
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<IDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
        public bool HasRegistration { get; set; }
        public bool IsCompleted { get; set; }
    }

    private sealed class DownloadLease(DownloadConcurrencyOptions options) : IDisposable
    {
        private DownloadConcurrencyOptions? _options = options;

        public void Dispose() => Interlocked.Exchange(ref _options, null)?.Release();
    }
}

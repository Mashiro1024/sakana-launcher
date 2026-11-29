using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Manages buffered JSONL console log persistence, log rotation, and recent-output ring buffer per instance.
/// </summary>
internal sealed class InstanceLogBufferManager(
    Func<Guid, string> logPathResolver,
    Func<Guid, bool> isInstanceRunning)
{
    public const int MaxRecentGameOutputLines = 500;
    private const long MaximumLogBytes = 4 * 1024 * 1024;

    private readonly ConcurrentQueue<MinecraftGameProcessOutput> _recentOutput = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _logLocks = new();
    private readonly ConcurrentDictionary<Guid, BufferedGameLogWriter> _logWriters = new();
    private int _recentOutputCount;

    public IReadOnlyList<MinecraftGameProcessOutput> GetRecentOutput(int limit = 250)
    {
        if (limit is < 1 or > MaxRecentGameOutputLines)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), $"Output page size must be between 1 and {MaxRecentGameOutputLines}.");
        }

        return _recentOutput.ToArray().TakeLast(limit).ToArray();
    }

    public void RecordLiveOutput(MinecraftGameProcessOutput entry)
    {
        _recentOutput.Enqueue(entry);
        Interlocked.Increment(ref _recentOutputCount);
        while (Volatile.Read(ref _recentOutputCount) > MaxRecentGameOutputLines &&
               _recentOutput.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _recentOutputCount);
        }
    }

    public async Task PersistAsync(MinecraftGameProcessOutput entry)
    {
        var gate = _logLocks.GetOrAdd(entry.InstanceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = logPathResolver(entry.InstanceId);
            if (_logWriters.TryGetValue(entry.InstanceId, out var writer) &&
                (!string.Equals(writer.Path, path, StringComparison.OrdinalIgnoreCase) || writer.CurrentBytes >= MaximumLogBytes))
            {
                await CloseWriterLockedAsync(entry.InstanceId).ConfigureAwait(false);
                if (File.Exists(path) && new FileInfo(path).Length >= MaximumLogBytes)
                {
                    File.Move(path, path + ".previous", overwrite: true);
                }

                writer = null;
            }

            if (writer is null)
            {
                var directory = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length >= MaximumLogBytes)
                {
                    File.Move(path, path + ".previous", overwrite: true);
                }

                writer = BufferedGameLogWriter.Open(path);
                _logWriters[entry.InstanceId] = writer;
            }

            var line = JsonSerializer.Serialize(entry);
            var flushImmediately = !isInstanceRunning(entry.InstanceId);
            await writer.WriteLineAsync(line, flushImmediately).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<MinecraftGameProcessOutput>> ReadLogAsync(
        Guid instanceId,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("An instance ID is required.", nameof(instanceId));
        }

        if (limit is < 1 or > 20000)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "The log page size must be between 1 and 20,000 lines.");
        }

        var path = logPathResolver(instanceId);
        if (!File.Exists(path))
        {
            return Array.Empty<MinecraftGameProcessOutput>();
        }

        var gate = _logLocks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_logWriters.TryGetValue(instanceId, out var activeWriter))
            {
                await activeWriter.FlushAsync().ConfigureAwait(false);
            }

            if (!File.Exists(path))
            {
                return Array.Empty<MinecraftGameProcessOutput>();
            }

            var tail = new Queue<MinecraftGameProcessOutput>(Math.Min(limit, 2048));
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<MinecraftGameProcessOutput>(line);
                    if (entry?.InstanceId != instanceId)
                    {
                        continue;
                    }

                    if (tail.Count == limit)
                    {
                        tail.Dequeue();
                    }

                    tail.Enqueue(entry);
                }
                catch (JsonException)
                {
                    // Ignore a partially written final line and preserve the rest of the log.
                }
            }

            return tail.ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ClearLogAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("An instance ID is required.", nameof(instanceId));
        }

        var gate = _logLocks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseWriterLockedAsync(instanceId).ConfigureAwait(false);
            var path = logPathResolver(instanceId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            var previousPath = path + ".previous";
            if (File.Exists(previousPath))
            {
                File.Delete(previousPath);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task FlushAndCloseAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var gate = _logLocks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseWriterLockedAsync(instanceId).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public void RemoveInstanceState(Guid instanceId) =>
        _logLocks.TryRemove(instanceId, out _);

    private async Task CloseWriterLockedAsync(Guid instanceId)
    {
        if (_logWriters.TryRemove(instanceId, out var writer))
        {
            await writer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class BufferedGameLogWriter : IAsyncDisposable
    {
        private const int FlushLineThreshold = 64;
        private const long FlushIntervalMs = 250;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private readonly StreamWriter _writer;
        private int _pendingLines;
        private long _lastFlushTick;

        private BufferedGameLogWriter(string path, StreamWriter writer, long initialBytes)
        {
            Path = path;
            _writer = writer;
            CurrentBytes = initialBytes;
            _lastFlushTick = Environment.TickCount64;
        }

        public string Path { get; }
        public long CurrentBytes { get; private set; }

        public static BufferedGameLogWriter Open(string path)
        {
            var initialBytes = File.Exists(path) ? new FileInfo(path).Length : 0L;
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 32 * 1024, useAsync: true);
            var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 32 * 1024);
            return new BufferedGameLogWriter(path, writer, initialBytes);
        }

        public async Task WriteLineAsync(string line, bool forceFlush)
        {
            await _writer.WriteLineAsync(line).ConfigureAwait(false);
            CurrentBytes += Utf8NoBom.GetByteCount(line) + Environment.NewLine.Length;
            _pendingLines++;

            var now = Environment.TickCount64;
            if (forceFlush || _pendingLines >= FlushLineThreshold || now - _lastFlushTick >= FlushIntervalMs)
            {
                await _writer.FlushAsync().ConfigureAwait(false);
                _pendingLines = 0;
                _lastFlushTick = now;
            }
        }

        public async Task FlushAsync()
        {
            await _writer.FlushAsync().ConfigureAwait(false);
            _pendingLines = 0;
            _lastFlushTick = Environment.TickCount64;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _writer.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                await _writer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class DownloadConnectionTests
{
    private static readonly Type DownloaderType =
        typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.ParallelArtifactDownloader", throwOnError: true)!;
    private static readonly Type ArtifactType =
        typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.InstallArtifact", throwOnError: true)!;

    public static async Task RunAllAsync(TestRunner runner)
    {
        var root = Path.Combine(Path.GetTempPath(), "sakana-connection-caps-" + Guid.NewGuid().ToString("N"));
        var body = new byte[5 * 1024 * 1024];
        new Random(147).NextBytes(body);
        var sha1 = Convert.ToHexString(SHA1.HashData(body));
        Directory.CreateDirectory(root);
        try
        {
            await runner.CheckAsync("Download sources follow live official and mirror requests through fallback and cancellation", async () =>
            {
                byte[] payload = [7, 25, 88, 34];
                var hash = Convert.ToHexString(SHA1.HashData(payload));
                var options = new DownloadConcurrencyOptions { MaxConcurrentDownloads = 2 };
                using var transport = new SourceSwitchTransport(payload);
                using var client = new HttpClient(new SakanaNetworkHandler(new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.Auto }, transport));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var stopParallel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var switching = DownloadAsync(client, options, root, payload.Length, hash, timeout.Token, "source-switch.jar");
                Task? parallel = null;
                try
                {
                    await transport.OfficialAttempt.WaitAsync(timeout.Token);
                    TestRunner.Assert(options.GetTelemetrySnapshot() is { ActiveConnections: 1, OfficialConnections: 1, MirrorConnections: 0 },
                        "The default route should report the official source while connecting.");
                    transport.FailOfficialAttempt();
                    await transport.MirrorAttempt.WaitAsync(timeout.Token);
                    TestRunner.Assert(options.GetTelemetrySnapshot() is { ActiveConnections: 1, OfficialConnections: 0, MirrorConnections: 1 },
                        "Fallback should replace the official count for the same connection with a mirror count.");

                    parallel = DownloadAsync(client, options, root, payload.Length, hash, stopParallel.Token, "source-parallel.jar");
                    await transport.ParallelAttempt.WaitAsync(timeout.Token);
                    TestRunner.Assert(options.GetTelemetrySnapshot() is { ActiveConnections: 2, OfficialConnections: 1, MirrorConnections: 1 },
                        "Parallel requests should report both active sources together.");

                    stopParallel.Cancel();
                    try { await parallel; }
                    catch (OperationCanceledException) when (stopParallel.IsCancellationRequested) { }
                    TestRunner.Assert(options.GetTelemetrySnapshot() is { ActiveConnections: 1, OfficialConnections: 0, MirrorConnections: 1 },
                        "Canceling a request should clear only its current source.");
                }
                finally
                {
                    transport.ReleaseBodies();
                    await switching;
                    if (parallel is not null)
                    {
                        try { await parallel; }
                        catch (OperationCanceledException) when (stopParallel.IsCancellationRequested) { }
                    }
                }

                TestRunner.Assert(options.GetTelemetrySnapshot() is { ActiveConnections: 0, OfficialConnections: 0, MirrorConnections: 0 },
                    "Idle telemetry should have no active source after the transfer ends.");
            });

            await runner.CheckAsync("Per-file connection setting controls concurrent ranges and clamps to 1–8", async () =>
            {
                var options = new DownloadConcurrencyOptions { MaxConcurrentDownloads = 16 };
                TestRunner.Assert(options.MaxConnectionsPerFile == 4, "The default should allow four connections per file.");
                options.MaxConnectionsPerFile = 0;
                TestRunner.Assert(options.MaxConnectionsPerFile == 1, "Values below the minimum should clamp to one.");
                options.MaxConnectionsPerFile = 9;
                TestRunner.Assert(options.MaxConnectionsPerFile == 8, "Values above the maximum should clamp to eight.");

                foreach (var maximum in new[] { 2, 8 })
                {
                    options.MaxConnectionsPerFile = maximum;
                    var transport = new HeldResponseTransport(body);
                    using var client = new HttpClient(transport);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var task = DownloadAsync(client, options, root, body.Length, sha1, timeout.Token, $"cap-{maximum}.jar");
                    try
                    {
                        await transport.WaitForPeakAsync(maximum, timeout.Token);
                    }
                    finally
                    {
                        transport.ReleaseBodies();
                        await task;
                    }

                    TestRunner.Assert(transport.Peak == maximum && transport.RangeRequests > 1,
                        $"An uncontended large file should reach exactly {maximum} active range connections.");
                }
            });

            await runner.CheckAsync("A per-file cap of one uses a single stream without limiting separate files to one", async () =>
            {
                var options = new DownloadConcurrencyOptions { MaxConnectionsPerFile = 1, MaxConcurrentDownloads = 3 };
                var transport = new HeldResponseTransport(body);
                using var client = new HttpClient(transport);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var task = DownloadAsync(client, options, root, body.Length, sha1, timeout.Token,
                    "single-a.jar", "single-b.jar", "single-c.jar", "single-d.jar");
                try
                {
                    await transport.WaitForPeakAsync(3, timeout.Token);
                }
                finally
                {
                    transport.ReleaseBodies();
                    await task;
                }

                TestRunner.Assert(transport.Peak == 3 && transport.RangeRequests == 0,
                    "Four large input files must share three single-stream connections without range probes.");
            });

            await runner.CheckAsync("Segments and simultaneous batches share the overall connection cap", async () =>
            {
                var options = new DownloadConcurrencyOptions { MaxConnectionsPerFile = 3, MaxConcurrentDownloads = 4 };
                var transport = new HeldResponseTransport(body);
                using var client = new HttpClient(transport);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var batches = new List<Task>
                {
                    DownloadAsync(client, options, root, body.Length, sha1, timeout.Token, "segmented.jar")
                };
                try
                {
                    await transport.WaitForPeakAsync(3, timeout.Token);
                    batches.Add(DownloadAsync(client, options, root, body.Length, sha1, timeout.Token,
                        "parallel-a.jar", "parallel-b.jar"));
                    await transport.WaitForPeakAsync(4, timeout.Token);
                }
                finally
                {
                    transport.ReleaseBodies();
                    await Task.WhenAll(batches);
                }

                TestRunner.Assert(transport.Peak == 4 && transport.RangeRequests > 1,
                    "Active responses from segmented and other transfers must share the four overall slots.");
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Task DownloadAsync(
        HttpClient client, DownloadConcurrencyOptions options, string root, int size, string sha1,
        CancellationToken cancellationToken, params string[] names)
    {
        var downloader = Activator.CreateInstance(DownloaderType, client, options)!;
        var artifacts = Array.CreateInstance(ArtifactType, names.Length);
        for (var index = 0; index < names.Length; index++)
        {
            var name = names[index];
            var artifact = Activator.CreateInstance(ArtifactType,
                name, "https://libraries.minecraft.net/" + name, sha1, (long)size, null, null, null, null, false);
            artifacts.SetValue(artifact, index);
        }

        return (Task)DownloaderType.GetMethod("DownloadAllAsync")!.Invoke(
            downloader, [Guid.NewGuid(), root, artifacts, null, cancellationToken, false])!;
    }

    private sealed class SourceSwitchTransport(byte[] body) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _officialAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _failOfficial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _mirrorAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _parallelAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseBodies = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OfficialAttempt => _officialAttempt.Task;
        public Task MirrorAttempt => _mirrorAttempt.Task;
        public Task ParallelAttempt => _parallelAttempt.Task;
        public void FailOfficialAttempt() => _failOfficial.TrySetResult();
        public void ReleaseBodies()
        {
            FailOfficialAttempt();
            _releaseBodies.TrySetResult();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri)
            {
                case { IdnHost: "libraries.minecraft.net", AbsolutePath: "/source-switch.jar" }:
                    _officialAttempt.TrySetResult();
                    await _failOfficial.Task.WaitAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
                case { IdnHost: "bmclapi2.bangbang93.com", AbsolutePath: "/maven/source-switch.jar" }:
                    _mirrorAttempt.TrySetResult();
                    break;
                case { IdnHost: "libraries.minecraft.net", AbsolutePath: "/source-parallel.jar" }:
                    _parallelAttempt.TrySetResult();
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected test request {request.RequestUri}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new HeldBodyStream(body, 0, body.Length, _releaseBodies.Task, static () => { }))
            };
        }
    }

    private sealed class HeldResponseTransport(byte[] body) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _arrivals = new(0);
        private readonly TaskCompletionSource _releaseBodies = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _peak;
        private int _rangeRequests;

        public int Peak => Volatile.Read(ref _peak);
        public int RangeRequests => Volatile.Read(ref _rangeRequests);

        public async Task WaitForPeakAsync(int minimum, CancellationToken cancellationToken)
        {
            while (Peak < minimum)
            {
                await _arrivals.WaitAsync(cancellationToken);
            }
        }

        public void ReleaseBodies() => _releaseBodies.TrySetResult();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            var start = checked((int)(range?.From ?? 0));
            var end = checked((int)(range?.To ?? (body.LongLength - 1)));
            var length = end - start + 1;
            var firstRead = range is not null && length == 1 ? Task.CompletedTask : _releaseBodies.Task;
            lock (_gate)
            {
                _active++;
                Volatile.Write(ref _peak, Math.Max(_peak, _active));
            }
            _arrivals.Release();

            var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new StreamContent(new HeldBodyStream(body, start, length, firstRead, ReleaseConnection))
            };
            response.Content.Headers.ContentLength = length;
            if (range is not null)
            {
                Interlocked.Increment(ref _rangeRequests);
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, body.LongLength);
            }

            return Task.FromResult(response);
        }

        private void ReleaseConnection()
        {
            lock (_gate)
            {
                _active--;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _arrivals.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class HeldBodyStream(byte[] body, int start, int length, Task firstRead, Action release)
        : MemoryStream(body, start, length, writable: false)
    {
        private Action? _release = release;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await firstRead.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
            }

            base.Dispose(disposing);
        }
    }
}

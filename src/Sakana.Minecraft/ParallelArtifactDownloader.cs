using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Sakana.Domain;

namespace Sakana.Minecraft;

internal sealed record InstallArtifact(
    string RelativePath,
    string Url,
    string? Sha1,
    long? Size,
    IReadOnlyList<string>? NativeExclusions = null,
    string? Sha512 = null,
    IReadOnlyList<string>? FallbackUrls = null,
    IReadOnlyList<string>? AllowedHosts = null,
    bool IsContentAddressed = false)
{
    public bool RequireMirror { get; init; }
    public bool AllowSegmentedDownload { get; init; } = true;
    public int AttemptsPerUrl { get; init; } = 3;
    public Func<string, CancellationToken, Task>? VerifyFileAsync { get; init; }
}

internal sealed class ParallelArtifactDownloader(HttpClient httpClient, DownloadConcurrencyOptions? concurrencyOptions = null)
{
    private const int BufferSize = 128 * 1024;
    private const long MaximumUnknownSize = 512L * 1024 * 1024;
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DownloadConcurrencyOptions, ConcurrentDictionary<HttpClient, ParallelArtifactDownloader>> SharedPool = new();
    // Cap CPU-heavy local disk SHA-1/SHA-512 verification threads independently from network sockets
    // so validating thousands of assets or hundreds of mod JARs stays fast without spiking CPU fans to 100%.
    private static readonly SemaphoreSlim LocalHashGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    private readonly object _pathLockSync = new();
    private readonly Dictionary<string, PathLockEntry> _pathLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly DownloadConcurrencyOptions _concurrencyOptions = concurrencyOptions ?? new DownloadConcurrencyOptions();

    public static ParallelArtifactDownloader GetOrCreateShared(HttpClient httpClient, DownloadConcurrencyOptions? concurrencyOptions)
    {
        if (concurrencyOptions is null)
        {
            return new ParallelArtifactDownloader(httpClient, null);
        }

        var perClient = SharedPool.GetOrCreateValue(concurrencyOptions);
        return perClient.GetOrAdd(httpClient, client => new ParallelArtifactDownloader(client, concurrencyOptions));
    }

    private sealed class PathLockEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int RefCount;
    }

    private PathLockEntry RentPathLock(string path)
    {
        lock (_pathLockSync)
        {
            if (!_pathLocks.TryGetValue(path, out var entry))
            {
                entry = new PathLockEntry();
                _pathLocks[path] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReturnPathLock(string path, PathLockEntry entry)
    {
        var shouldDispose = false;
        lock (_pathLockSync)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                _pathLocks.Remove(path);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Gate.Dispose();
        }
    }

    public async Task DownloadAllAsync(
        Guid instanceId,
        string rootDirectory,
        IReadOnlyCollection<InstallArtifact> artifacts,
        IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken,
        bool forceRevalidation = false,
        InstallationDownloadKind downloadKind = InstallationDownloadKind.GameFiles)
    {
        var uniqueArtifacts = artifacts
            .GroupBy(artifact => artifact.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        var fileTracker = progress as InstallationFileTracker;
        fileTracker?.Plan(rootDirectory, uniqueArtifacts);

        var totalBytes = uniqueArtifacts.Sum(artifact => Math.Max(artifact.Size ?? 0, 0));
        var batchBytes = 0L;
        var filesCompleted = 0;
        var reportingGate = new object();
        var lastReportedAt = 0L;
        var lastFileShownAt = 0L;
        string? lastFileShown = null;
        string? latestDownloadFile = null;
        var hasDownloads = false;

        ReportProgress(force: true, currentFile: null);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _concurrencyOptions.MaxConcurrentDownloads,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(uniqueArtifacts, parallelOptions, async (artifact, ct) =>
        {
            PathLockEntry? pathLockEntry = null;
            string? targetPath = null;
            var pathGateAcquired = false;
            var fileActiveBytes = 0L;
            try
            {
                targetPath = GetSafeTargetPath(rootDirectory, artifact.RelativePath);
                pathLockEntry = RentPathLock(targetPath);
                await pathLockEntry.Gate.WaitAsync(ct);
                pathGateAcquired = true;

                ReportProgress(force: false, artifact.RelativePath);
                var existingLength = await GetValidExistingLengthAsync(
                    targetPath,
                    artifact,
                    forceRevalidation,
                    ct);
                if (existingLength.HasValue)
                {
                    Interlocked.Add(ref batchBytes, existingLength.Value);
                    fileTracker?.Complete(targetPath);
                    var done = Interlocked.Increment(ref filesCompleted);
                    ReportProgress(done == uniqueArtifacts.Length, artifact.RelativePath);
                    return;
                }

                using var connectionLease = await _concurrencyOptions.AcquireAsync(ct);
                await DownloadWithRetryAsync(
                    targetPath,
                    artifact,
                    bytes =>
                    {
                        var delta = bytes - Interlocked.Exchange(ref fileActiveBytes, bytes);
                        if (delta != 0)
                        {
                            Interlocked.Add(ref batchBytes, delta);
                        }

                        ReportProgress(force: false, artifact.RelativePath, downloading: true);
                    },
                    ct);

                var downloadedLength = new FileInfo(targetPath).Length;
                // Reconcile the file's contribution without counting its active bytes twice.
                Interlocked.Add(ref batchBytes, downloadedLength - Interlocked.Exchange(ref fileActiveBytes, 0));
                fileTracker?.Complete(targetPath);
                var completed = Interlocked.Increment(ref filesCompleted);
                ReportProgress(completed == uniqueArtifacts.Length, artifact.RelativePath);
            }
            finally
            {
                var leftover = Interlocked.Exchange(ref fileActiveBytes, 0);
                if (leftover != 0)
                {
                    Interlocked.Add(ref batchBytes, -leftover);
                }

                if (pathGateAcquired)
                {
                    pathLockEntry!.Gate.Release();
                }

                if (pathLockEntry is not null && targetPath is not null)
                {
                    ReturnPathLock(targetPath, pathLockEntry);
                }
            }
        });

        void ReportProgress(bool force, string? currentFile, bool downloading = false)
        {
            if (progress is null) return;
            if (downloading) Volatile.Write(ref latestDownloadFile, currentFile);

            var now = Environment.TickCount64;
            if (!force && !(downloading && !Volatile.Read(ref hasDownloads)) &&
                now - Volatile.Read(ref lastReportedAt) < 300)
            {
                return;
            }

            lock (reportingGate)
            {
                var startingDownload = downloading && !hasDownloads;
                if (!force && !startingDownload && now - lastReportedAt < 300) return;

                Volatile.Write(ref lastReportedAt, Math.Max(lastReportedAt, now));
                if (startingDownload) Volatile.Write(ref hasDownloads, true);
                var sample = hasDownloads ? Volatile.Read(ref latestDownloadFile) : currentFile;
                if (sample is not null && (startingDownload || lastFileShown is null || now - lastFileShownAt >= 1_000))
                {
                    lastFileShownAt = now;
                    lastFileShown = sample;
                }

                // Workers verify individual files during a transfer. Only a batch with no
                // downloads stays in verification, so its stage and transfer metrics stay stable.
                var stage = hasDownloads ? InstallationStage.Downloading : InstallationStage.Verifying;
                var bytes = Math.Clamp(Interlocked.Read(ref batchBytes), 0, totalBytes);
                progress.Report(new InstallationProgress(
                    instanceId,
                    stage,
                    bytes,
                    totalBytes,
                    Volatile.Read(ref filesCompleted),
                    uniqueArtifacts.Length,
                    lastFileShown,
                    downloadKind == InstallationDownloadKind.ModpackFiles &&
                        (lastFileShown?.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) == true ||
                         lastFileShown?.StartsWith("mods\\", StringComparison.OrdinalIgnoreCase) == true)
                        ? InstallationDownloadKind.Mods
                        : downloadKind));
            }
        }
    }

    private async Task<long?> GetValidExistingLengthAsync(
        string targetPath,
        InstallArtifact artifact,
        bool forceRevalidation,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath))
        {
            return null;
        }

        var fileInfo = new FileInfo(targetPath);
        if (artifact.Size is long expectedSize && fileInfo.Length != expectedSize)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(artifact.Sha1) && string.IsNullOrWhiteSpace(artifact.Sha512) &&
            artifact.Size is null && artifact.VerifyFileAsync is null)
        {
            return null;
        }

        // Mojang asset paths are their SHA-1. Routine installs use that immutable cache key
        // plus the declared size as a fast check; Repair bypasses this shortcut and hashes it.
        if (!forceRevalidation && artifact.VerifyFileAsync is null && CanReuseContentAddressedFile(targetPath, fileInfo, artifact))
        {
            return fileInfo.Length;
        }

        if (!await HasValidHashesAsync(targetPath, artifact, cancellationToken))
        {
            return null;
        }

        if (artifact.VerifyFileAsync is { } verify)
        {
            try
            {
                await verify(targetPath, cancellationToken);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        return fileInfo.Length;
    }

    private static bool CanReuseContentAddressedFile(
        string targetPath,
        FileInfo fileInfo,
        InstallArtifact artifact) =>
        artifact.IsContentAddressed &&
        artifact.Size is long expectedSize && fileInfo.Length == expectedSize &&
        !string.IsNullOrWhiteSpace(artifact.Sha1) &&
        string.Equals(Path.GetFileName(targetPath), artifact.Sha1, StringComparison.OrdinalIgnoreCase);

    private async Task DownloadWithRetryAsync(
        string targetPath,
        InstallArtifact artifact,
        Action<long> progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var temporaryPath = $"{targetPath}.{Guid.NewGuid():N}.part";
        Exception? lastFailure = null;
        var urls = new[] { artifact.Url }
            .Concat(artifact.FallbackUrls ?? [])
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (urls.Length == 0)
        {
            throw new InvalidDataException($"No download URL was provided for {artifact.RelativePath}.");
        }

        var allowedUrls = new List<string>(urls.Length);
        Exception? firstInvalidUrlError = null;
        foreach (var candidateUrl in urls)
        {
            try
            {
                EnsureAllowedUrl(candidateUrl, artifact.AllowedHosts, artifact.RelativePath);
                allowedUrls.Add(candidateUrl);
            }
            catch (InvalidDataException ex)
            {
                firstInvalidUrlError ??= ex;
            }
        }

        if (allowedUrls.Count == 0)
        {
            throw firstInvalidUrlError ?? new InvalidDataException($"No supported download URL was provided for {artifact.RelativePath}.");
        }

        foreach (var url in allowedUrls)
        {
            for (var attempt = 1; attempt <= artifact.AttemptsPerUrl; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mirrorTransfers = new ConcurrentQueue<Action<bool?>>();
                try
                {
                    TryDeleteFile(temporaryPath);

                    progress(0);
                    // On retry after failure (e.g., hash mismatch or broken stream on mirror), bypass mirror to hit official upstream
                    // and fall back to reliable single-stream GET if segmented download failed on attempt 1.
                    var verifyHash = !string.IsNullOrWhiteSpace(artifact.Sha1) || !string.IsNullOrWhiteSpace(artifact.Sha512);
                    var bypassMirror = attempt >= 2 || !verifyHash;
                    var usedSegmented = false;
                    if (artifact.AllowSegmentedDownload && attempt == 1 && verifyHash &&
                        artifact.Size is long knownSize &&
                        knownSize >= 4L * 1024 * 1024 &&
                        _concurrencyOptions.MaxConcurrentDownloads > 1 && _concurrencyOptions.MaxConnectionsPerFile > 1)
                    {
                        usedSegmented = await TryDownloadSegmentedAsync(
                            url,
                            temporaryPath,
                            knownSize,
                            artifact,
                            bypassMirror,
                            progress,
                            mirrorTransfers,
                            cancellationToken);
                        if (!usedSegmented && !mirrorTransfers.IsEmpty)
                        {
                            FinishMirrorTransfers(mirrorTransfers, false);
                            bypassMirror = true;
                        }
                    }

                    var hashesVerifiedInFlight = false;
                    if (!usedSegmented)
                    {
                        using var connectionScope = _concurrencyOptions.Telemetry.TrackConnection();
                        using var request = CreateArtifactRequest(url, artifact, bypassMirror, connectionScope);
                        using var response = await SendArtifactRequestAsync(request, mirrorTransfers, cancellationToken);
                        response.EnsureSuccessStatusCode();
                        var finalUri = response.RequestMessage?.RequestUri;
                        if (finalUri is null || finalUri.Scheme != Uri.UriSchemeHttps ||
                            (artifact.AllowedHosts is not null && !IsAllowedHost(finalUri.Host, artifact.AllowedHosts)))
                        {
                            throw new InvalidDataException($"The download redirected to an unsupported host for {artifact.RelativePath}.");
                        }

                        var needSha1 = !string.IsNullOrWhiteSpace(artifact.Sha1);
                        var needSha512 = !string.IsNullOrWhiteSpace(artifact.Sha512);
                        using var sha1 = needSha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
                        using var sha512 = needSha512 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;

                        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                        var maximumSize = artifact.Size ?? MaximumUnknownSize;
                        long totalRead = 0;
                        try
                        {
                            await using (var destination = new FileStream(
                                temporaryPath,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None,
                                BufferSize,
                                FileOptions.Asynchronous | FileOptions.SequentialScan))
                            {
                                while (true)
                                {
                                    var read = await ReadWithIdleTimeoutAsync(source, buffer.AsMemory(0, BufferSize), cancellationToken);
                                    if (read == 0)
                                    {
                                        break;
                                    }

                                    _concurrencyOptions.Telemetry.RecordBytes(read);
                                    totalRead += read;
                                    if (totalRead > maximumSize)
                                    {
                                        throw new InvalidDataException($"Downloaded file exceeded its size limit: {artifact.RelativePath}");
                                    }

                                    sha1?.AppendData(buffer, 0, read);
                                    sha512?.AppendData(buffer, 0, read);
                                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                                    progress(totalRead);
                                }
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }

                        progress(totalRead);
                        if (artifact.Size is long expectedSingleSize && totalRead != expectedSingleSize)
                        {
                            throw new InvalidDataException($"Downloaded file size did not match the official metadata: {artifact.RelativePath}");
                        }

                        if (sha1 is not null &&
                            !Convert.ToHexString(sha1.GetHashAndReset()).Equals(artifact.Sha1, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"Downloaded file failed its hash verification: {artifact.RelativePath}");
                        }

                        if (sha512 is not null &&
                            !Convert.ToHexString(sha512.GetHashAndReset()).Equals(artifact.Sha512, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"Downloaded file failed its hash verification: {artifact.RelativePath}");
                        }

                        hashesVerifiedInFlight = true;
                    }

                    if (!hashesVerifiedInFlight)
                    {
                        var fileInfo = new FileInfo(temporaryPath);
                        progress(fileInfo.Length);
                        if (artifact.Size is long expectedSize && fileInfo.Length != expectedSize)
                        {
                            throw new InvalidDataException($"Downloaded file size did not match the official metadata: {artifact.RelativePath}");
                        }

                        if (!await HasValidHashesAsync(temporaryPath, artifact, cancellationToken))
                        {
                            throw new InvalidDataException($"Downloaded file failed its hash verification: {artifact.RelativePath}");
                        }
                    }

                    if (artifact.VerifyFileAsync is { } verify)
                    {
                        await verify(temporaryPath, cancellationToken);
                    }

                    FinishMirrorTransfers(mirrorTransfers, true);
                    File.Move(temporaryPath, targetPath, overwrite: true);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TryDeleteFile(temporaryPath);
                    throw;
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    FinishMirrorTransfers(mirrorTransfers, false);
                    lastFailure = exception;
                    progress(0);
                    TryDeleteFile(temporaryPath);

                    if (attempt < artifact.AttemptsPerUrl)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), cancellationToken);
                    }
                }
                catch
                {
                    TryDeleteFile(temporaryPath);
                    throw;
                }
                finally
                {
                    FinishMirrorTransfers(mirrorTransfers, null);
                }
            }
        }

        throw new IOException($"Could not download {artifact.RelativePath} from any of its {urls.Length} URLs after retries.", lastFailure);
    }

    private async Task<bool> TryDownloadSegmentedAsync(
        string url,
        string temporaryPath,
        long expectedSize,
        InstallArtifact artifact,
        bool bypassMirror,
        Action<long> progress,
        ConcurrentQueue<Action<bool?>> mirrorTransfers,
        CancellationToken cancellationToken)
    {
        // The file already holds one slot. Borrow idle slots without waiting so
        // other downloads can make progress when all primary slots are occupied.
        var targetExtraLeases = Math.Min(
            _concurrencyOptions.MaxConnectionsPerFile, _concurrencyOptions.MaxConcurrentDownloads) - 1;
        var extraLeases = new List<IDisposable>(targetExtraLeases);
        try
        {
            for (var i = 0; i < targetExtraLeases; i++)
            {
                if (_concurrencyOptions.TryAcquire(out var extraLease) && extraLease is not null)
                {
                    extraLeases.Add(extraLease);
                }
                else
                {
                    break;
                }
            }

            if (extraLeases.Count == 0)
            {
                // All concurrency slots are busy with other files; fall back cleanly to single-stream download.
                return false;
            }

            // Probe with a 1-byte Range request first so servers without 206 support fall back immediately.
            using (var connectionScope = _concurrencyOptions.Telemetry.TrackConnection())
            using (var probeReq = CreateArtifactRequest(url, artifact, bypassMirror, connectionScope, new RangeHeaderValue(0, 0)))
            {
                using var probeResp = await SendArtifactRequestAsync(probeReq, mirrorTransfers, cancellationToken);
                if (probeResp.StatusCode != HttpStatusCode.PartialContent)
                {
                    FinishMirrorTransfers(mirrorTransfers, null);
                    return false;
                }

                var probeUri = probeResp.RequestMessage?.RequestUri;
                if (probeUri is null || probeUri.Scheme != Uri.UriSchemeHttps ||
                    (artifact.AllowedHosts is not null && !IsAllowedHost(probeUri.Host, artifact.AllowedHosts)) ||
                    !MatchesRange(probeResp, 0, 0, expectedSize))
                {
                    return false;
                }

                // The 1-byte probe checks headers only. The artifact transfer reports the body result.
                FinishMirrorTransfers(mirrorTransfers, null);
            }

            var segmentCount = extraLeases.Count + 1;
            var chunkSize = (expectedSize + segmentCount - 1) / segmentCount;
            var ranges = new List<(long Start, long End)>(segmentCount);
            for (long start = 0; start < expectedSize; start += chunkSize)
            {
                ranges.Add((start, Math.Min(expectedSize - 1, start + chunkSize - 1)));
            }

            using var handle = File.OpenHandle(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous,
                preallocationSize: expectedSize);
            RandomAccess.SetLength(handle, expectedSize);

            long totalRead = 0;
            using var segmentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var segToken = segmentCts.Token;
            var segmentTasks = ranges.Select(async range =>
            {
                try
                {
                    using var connectionScope = _concurrencyOptions.Telemetry.TrackConnection();
                    using var segReq = CreateArtifactRequest(url, artifact, bypassMirror, connectionScope, new RangeHeaderValue(range.Start, range.End));
                    using var segResp = await SendArtifactRequestAsync(segReq, mirrorTransfers, segToken);

                    if (segResp.StatusCode != HttpStatusCode.PartialContent || !MatchesRange(segResp, range.Start, range.End, expectedSize))
                    {
                        throw new HttpRequestException($"Server did not return the requested byte range {range.Start}-{range.End}.");
                    }

                    var segUri = segResp.RequestMessage?.RequestUri;
                    if (segUri is null || segUri.Scheme != Uri.UriSchemeHttps ||
                        (artifact.AllowedHosts is not null && !IsAllowedHost(segUri.Host, artifact.AllowedHosts)))
                    {
                        throw new InvalidDataException($"Segment redirected to an unsupported host for {artifact.RelativePath}.");
                    }

                    var expectedSegmentLen = range.End - range.Start + 1;
                    await using var stream = await segResp.Content.ReadAsStreamAsync(segToken);
                    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                    try
                    {
                        long writeOffset = range.Start;
                        long segmentRead = 0;
                        while (true)
                        {
                            var read = await ReadWithIdleTimeoutAsync(stream, buffer.AsMemory(0, BufferSize), segToken);
                            if (read == 0)
                            {
                                break;
                            }

                            _concurrencyOptions.Telemetry.RecordBytes(read);
                            segmentRead += read;
                            if (segmentRead > expectedSegmentLen)
                            {
                                throw new InvalidDataException($"Segment overflow for {artifact.RelativePath}.");
                            }

                            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), writeOffset, segToken);
                            writeOffset += read;
                            var aggregate = Interlocked.Add(ref totalRead, read);
                            progress(aggregate);
                        }

                        if (segmentRead != expectedSegmentLen)
                        {
                            throw new IOException($"Incomplete segment {range.Start}-{range.End} for {artifact.RelativePath}.");
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                catch
                {
                    segmentCts.Cancel();
                    throw;
                }
            });

            await Task.WhenAll(segmentTasks);
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            TryDeleteFile(temporaryPath);
            progress(0);
            return false;
        }
        finally
        {
            foreach (var lease in extraLeases)
            {
                lease.Dispose();
            }
        }
    }

    private async Task<HttpResponseMessage> SendArtifactRequestAsync(
        HttpRequestMessage request, ConcurrentQueue<Action<bool?>> mirrorTransfers, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        finally
        {
            if (request.Options.TryGetValue(SakanaNetworkHandler.FinishMirrorTransferOptionKey, out var finish))
            {
                mirrorTransfers.Enqueue(finish);
            }
        }
    }

    private static void FinishMirrorTransfers(ConcurrentQueue<Action<bool?>> transfers, bool? result)
    {
        while (transfers.TryDequeue(out var finish))
        {
            finish(result);
            // A segmented artifact is one logical failure, regardless of the number of mirror requests.
            if (result == false) result = null;
        }
    }

    private static HttpRequestMessage CreateArtifactRequest(
        string url, InstallArtifact artifact, bool bypassMirror, DownloadTelemetryTracker.ConnectionScope connection, RangeHeaderValue? range = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(SakanaNetworkHandler.DownloadConnectionOptionKey, connection);
        request.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, bypassMirror && !artifact.RequireMirror);
        if (artifact.RequireMirror)
        {
            request.Options.Set(SakanaNetworkHandler.MirrorOnlyOptionKey, true);
        }


        request.Options.Set(SakanaNetworkHandler.TrackMirrorTransferOptionKey, true);
        if (artifact.AllowedHosts is not null)
        {
            request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, artifact.AllowedHosts);
        }

        if (range is not null)
        {
            request.Headers.Range = range;
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }

        return request;
    }

    private static bool MatchesRange(HttpResponseMessage response, long start, long end, long fullLength)
    {
        var headers = response.Content.Headers;
        return headers.ContentRange is { } range &&
               range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
               range.From == start && range.To == end && range.Length == fullLength &&
               (headers.ContentLength is null || headers.ContentLength == end - start + 1) &&
               headers.ContentEncoding.All(encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));
    }

    private static async ValueTask<int> ReadWithIdleTimeoutAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadIdleTimeout);
        try
        {
            return await stream.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("The download stopped receiving data.", exception);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static async Task<bool> HasValidHashesAsync(string filePath, InstallArtifact artifact, CancellationToken cancellationToken)
    {
        var needSha1 = !string.IsNullOrWhiteSpace(artifact.Sha1);
        var needSha512 = !string.IsNullOrWhiteSpace(artifact.Sha512);
        if (!needSha1 && !needSha512)
        {
            return true;
        }

        await LocalHashGate.WaitAsync(cancellationToken);
        try
        {
            using var sha1 = needSha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
            using var sha512 = needSha512 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                while (true)
                {
                    var read = await file.ReadAsync(buffer.AsMemory(0, 64 * 1024), cancellationToken);
                    if (read == 0) break;
                    sha1?.AppendData(buffer, 0, read);
                    sha512?.AppendData(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (sha1 is not null &&
                !Convert.ToHexString(sha1.GetHashAndReset()).Equals(artifact.Sha1, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (sha512 is not null &&
                !Convert.ToHexString(sha512.GetHashAndReset()).Equals(artifact.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }
        finally
        {
            LocalHashGate.Release();
        }
    }

    private static string GetSafeTargetPath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("The official metadata contained an invalid file path.");
        }

        var normalizedRelativePath = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (normalizedRelativePath.Split(Path.DirectorySeparatorChar).Any(segment => segment is ".." or "."))
        {
            throw new InvalidDataException("The official metadata contained a path traversal entry.");
        }

        var fullRoot = Path.GetFullPath(rootDirectory);
        var fullTarget = Path.GetFullPath(normalizedRelativePath, fullRoot);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The official metadata attempted to write outside the Sakana data directory.");
        }

        return fullTarget;
    }

    private static void EnsureAllowedUrl(string url, IReadOnlyList<string>? allowedHosts, string relativePath)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            (allowedHosts is not null && !IsAllowedHost(uri.Host, allowedHosts)))
        {
            throw new InvalidDataException($"The download URL is not an allowed HTTPS URL for {relativePath}.");
        }
    }

    private static bool IsAllowedHost(string host, IReadOnlyList<string> allowedHosts) =>
        allowedHosts.Any(allowedHost => string.Equals(host, allowedHost, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith($".{allowedHost}", StringComparison.OrdinalIgnoreCase));
}

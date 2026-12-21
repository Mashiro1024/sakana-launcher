using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed partial class CurseForgeModpackService
{
    private const string CurseForgeEdgeHost = "edge.forgecdn.net";
    private const string CurseForgeMediaHost = "mediafilez.forgecdn.net";
    private const long MaximumMirroredModBytes = 1L << 30;
    private readonly HttpClient? _httpClient;
    private readonly NetworkRuntimeOptions? _network;
    private readonly ParallelArtifactDownloader? _downloader;

    public CurseForgeModpackService(
        HttpClient? httpClient = null,
        NetworkRuntimeOptions? network = null,
        DownloadConcurrencyOptions? downloadConcurrencyOptions = null)
    {
        _httpClient = httpClient;
        _network = network;
        _downloader = httpClient is null ? null : ParallelArtifactDownloader.GetOrCreateShared(httpClient, downloadConcurrencyOptions);
    }

    private async Task<IReadOnlyList<CurseForgeManualDownload>> DownloadAllowedModsAsync(
        IReadOnlyList<CurseForgeManualDownload> files,
        Guid profileId,
        string gameDirectory,
        string stagingRoot,
        IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var source = _network?.DownloadSource ?? DownloadSourcePreference.Official;
        if (source == DownloadSourcePreference.Official ||
            _httpClient is null || _downloader is null || files.Count == 0)
        {
            return files;
        }

        var modsDirectory = Path.Combine(gameDirectory, "mods");
        EnsureDirectoryNotReparsePoint(gameDirectory, modsDirectory);
        Directory.CreateDirectory(modsDirectory);
        EnsureDirectoryNotReparsePoint(gameDirectory, modsDirectory);
        var fileTracker = progress as InstallationFileTracker;
        var complete = new bool[files.Count];
        var progressGate = new object();
        var considered = 0;

        void Report(string? currentFile) => progress?.Report(
            new InstallationProgress(profileId, InstallationStage.Downloading, 0, 0, considered, files.Count, currentFile, InstallationDownloadKind.Mods));

        Report(null);
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = 3,
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            var file = files[index];
            var candidate = await ResolveMirroredModAsync(_httpClient, file, token);
            if (candidate is not null)
            {
                complete[index] = await TryInstallMirroredModAsync(
                    _downloader, candidate, file, profileId, gameDirectory, modsDirectory, stagingRoot,
                    mirrorFirst: source == DownloadSourcePreference.BmclApi, token);
            }

            lock (progressGate)
            {
                if (complete[index]) fileTracker?.Complete(TrackFile(file));
                considered++;
                Report(candidate?.FileName);
            }
        });

        return files.Where((_, index) => !complete[index]).ToArray();
    }

    private static async Task<MirroredMod?> ResolveMirroredModAsync(
        HttpClient httpClient, CurseForgeManualDownload requested, CancellationToken cancellationToken)
    {
        if (await CurseForgeMirrorMetadata.TryGetAsync(httpClient, requested.ProjectId, fileId: null, cancellationToken, reportNetworkFailures: true) is not { } project ||
            !SakanaNetworkHandler.HasFreshMcimTimestamp(project) ||
            !CurseForgeMirrorMetadata.ReadTrue(project, "allowModDistribution"))
        {
            return null;
        }

        if (await CurseForgeMirrorMetadata.TryGetAsync(httpClient, requested.ProjectId, requested.FileId, cancellationToken, reportNetworkFailures: true) is not { } file ||
            CurseForgeMirrorMetadata.ReadInteger(file, "id") != requested.FileId ||
            CurseForgeMirrorMetadata.ReadInteger(file, "modId") != requested.ProjectId ||
            (file.TryGetProperty("checked_at", out _) && !SakanaNetworkHandler.HasFreshMcimTimestamp(file)) ||
            !CurseForgeMirrorMetadata.ReadTrue(file, "isAvailable") ||
            CurseForgeMirrorMetadata.ReadInteger(file, "fileLength") is not long size ||
            size is <= 0 or > MaximumMirroredModBytes ||
            CurseForgeMirrorMetadata.ReadString(file, "fileName") is not { } fileName ||
            fileName.Length > 255 || !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
            fileName.Intersect(Path.GetInvalidFileNameChars()).Any() || IsWindowsDeviceName(fileName) ||
            !Uri.TryCreate(CurseForgeMirrorMetadata.ReadString(file, "downloadUrl"), UriKind.Absolute, out var download) ||
            download.Scheme != Uri.UriSchemeHttps || !download.IsDefaultPort || download.UserInfo.Length != 0 ||
            download.IdnHost is not (CurseForgeEdgeHost or CurseForgeMediaHost) ||
            !MatchesCurseForgeCdnFilePath(download, requested.FileId, fileName) ||
            download.Query.Length != 0 || download.Fragment.Length != 0 ||
            !file.TryGetProperty("hashes", out var hashes) || hashes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sha1 = hashes.EnumerateArray().Where(hash => hash.ValueKind == JsonValueKind.Object &&
                CurseForgeMirrorMetadata.ReadInteger(hash, "algo") == 1)
            .Select(hash => CurseForgeMirrorMetadata.ReadString(hash, "value"))
            .FirstOrDefault(hash => hash?.Length == 40 && hash.All(Uri.IsHexDigit));
        if (sha1 is null)
        {
            return null;
        }

        var mirror = download.IdnHost == CurseForgeEdgeHost
            ? new Uri($"https://{SakanaNetworkHandler.McimHost}{download.AbsolutePath}")
            : download;
        return new MirroredMod(fileName, sha1, size, mirror, download);
    }

    private static bool MatchesCurseForgeCdnFilePath(Uri download, long expectedFileId, string expectedFileName)
    {
        if (expectedFileId <= 0 || download.Segments.Length != 5)
        {
            return false;
        }

        if (!string.Equals(download.Segments[0], "/", StringComparison.Ordinal) ||
            !string.Equals(download.Segments[1], "files/", StringComparison.Ordinal))
        {
            return false;
        }

        var highSegment = download.Segments[2].TrimEnd('/');
        var lowSegment = download.Segments[3].TrimEnd('/');
        if (!long.TryParse(highSegment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var high) ||
            !long.TryParse(lowSegment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var low) ||
            low >= 1000 || high > long.MaxValue / 1000)
        {
            return false;
        }

        return (high * 1000L) + low == expectedFileId &&
               string.Equals(Uri.UnescapeDataString(download.Segments[4]), expectedFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> TryInstallMirroredModAsync(
        ParallelArtifactDownloader downloader,
        MirroredMod mod,
        CurseForgeManualDownload file,
        Guid profileId,
        string gameDirectory,
        string modsDirectory,
        string stagingRoot,
        bool mirrorFirst,
        CancellationToken cancellationToken)
    {
        var destination = Path.Combine(modsDirectory, mod.FileName);
        try
        {
            EnsureNoReparsePoints(gameDirectory, destination);
            if (File.Exists(destination))
            {
                return await MatchesExistingAsync(destination, mod, cancellationToken);
            }

            // Keep partial transfers away from the instance and leave user files intact on a filename conflict.
            var relativePath = Path.Combine("mod-downloads", $"{file.ProjectId}-{file.FileId}.jar");
            var firstUrl = mirrorFirst ? mod.Mirror : mod.OfficialCdn;
            var fallbackUrl = mirrorFirst ? mod.OfficialCdn : mod.Mirror;
            var artifact = new InstallArtifact(relativePath, firstUrl.AbsoluteUri, mod.Sha1, mod.Size,
                FallbackUrls: firstUrl == fallbackUrl ? null : [fallbackUrl.AbsoluteUri],
                AllowedHosts: [SakanaNetworkHandler.McimHost, CurseForgeEdgeHost, CurseForgeMediaHost])
            {
                AllowSegmentedDownload = false,
                AttemptsPerUrl = 1
            };
            await downloader.DownloadAllAsync(profileId, stagingRoot, [artifact], progress: null, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoints(gameDirectory, destination);
            try
            {
                File.Move(Path.Combine(stagingRoot, relativePath), destination);
                return true;
            }
            catch (IOException) when (File.Exists(destination))
            {
                EnsureNoReparsePoints(gameDirectory, destination);
                return await MatchesExistingAsync(destination, mod, cancellationToken);
            }
        }
        catch (IOException exception) when (exception.InnerException is HttpRequestException
            { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone })
        {
            return false;
        }
    }

    private static async Task<bool> MatchesExistingAsync(string path, MirroredMod mod, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return stream.Length == mod.Size &&
               string.Equals(Convert.ToHexString(await SHA1.HashDataAsync(stream, cancellationToken)), mod.Sha1, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record MirroredMod(string FileName, string Sha1, long Size, Uri Mirror, Uri OfficialCdn);
}

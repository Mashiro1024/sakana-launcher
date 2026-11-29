using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed class ForgeNeoForgeMetaClient(
    HttpClient httpClient,
    string? dataDirectory = null,
    NetworkRuntimeOptions? networkOptions = null) : IForgeNeoForgeLoaderCatalog
{
    private const string ForgeMetadataUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml";
    private const string NeoForgeMetadataUrl = "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";
    private const string BmclForgeVersionsUrlTemplate = "https://bmclapi2.bangbang93.com/forge/minecraft/{0}";
    private const string BmclNeoForgeVersionsUrlTemplate = "https://bmclapi2.bangbang93.com/neoforge/list/{0}";

    private static readonly TimeSpan FreshCacheDuration = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan StaleDiskCacheDuration = TimeSpan.FromHours(24);

    private readonly string? _cacheDirectory = string.IsNullOrWhiteSpace(dataDirectory)
        ? null
        : Path.Combine(dataDirectory, "cache", "meta");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (IReadOnlyList<MinecraftLoaderVersion> Versions, DateTimeOffset FetchedAt)> _perVersionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _backgroundRefreshes = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<string>? _forgeVersions;
    private IReadOnlyList<string>? _neoForgeVersions;
    private DateTimeOffset _forgeFetchedAt;
    private DateTimeOffset _neoForgeFetchedAt;

    public async Task<IReadOnlyList<MinecraftLoaderVersion>> GetVersionsAsync(
        MinecraftLoaderType loaderType,
        string minecraftVersionId,
        CancellationToken cancellationToken = default)
    {
        ValidateGameVersion(minecraftVersionId);
        if (loaderType is not (MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge))
        {
            throw new ArgumentOutOfRangeException(nameof(loaderType), "Forge metadata is only available for Forge and NeoForge.");
        }

        var cacheKey = $"{loaderType}:{minecraftVersionId}";
        if (_perVersionCache.TryGetValue(cacheKey, out var memCached))
        {
            var age = DateTimeOffset.UtcNow - memCached.FetchedAt;
            if (age < FreshCacheDuration)
            {
                return memCached.Versions;
            }

            if (age < StaleDiskCacheDuration)
            {
                TriggerBackgroundPerVersionRefresh(loaderType, minecraftVersionId, cacheKey);
                return memCached.Versions;
            }
        }

        // Fast path 1: If full Maven catalog is already fresh in memory, filter in <1ms without network.
        if (TryGetFreshFullCatalogInMemory(loaderType, out var memCatalog))
        {
            var filtered = FilterAndOrderVersions(loaderType, minecraftVersionId, memCatalog);
            _perVersionCache[cacheKey] = (filtered, DateTimeOffset.UtcNow);
            return filtered;
        }

        // Fast path 2: Persistent disk cache for this MC version (stale-while-revalidate).
        var perVersionDiskPath = GetPerVersionCachePath(loaderType, minecraftVersionId);
        if (TryReadDiskCache(perVersionDiskPath, out var diskRawVersions, out var diskWrittenAt))
        {
            var age = DateTimeOffset.UtcNow - diskWrittenAt;
            if (age < StaleDiskCacheDuration)
            {
                var ordered = OrderRawVersions(diskRawVersions);
                _perVersionCache[cacheKey] = (ordered, diskWrittenAt);
                if (age >= FreshCacheDuration)
                {
                    TriggerBackgroundPerVersionRefresh(loaderType, minecraftVersionId, cacheKey);
                }

                return ordered;
            }
        }

        // Fast path 3: Persistent disk cache for the full Maven catalog (stale-while-revalidate).
        var fullCatalogDiskPath = GetFullCatalogCachePath(loaderType);
        if (TryReadDiskCache(fullCatalogDiskPath, out var diskFullCatalog, out var fullCatalogWrittenAt))
        {
            var age = DateTimeOffset.UtcNow - fullCatalogWrittenAt;
            if (age < StaleDiskCacheDuration)
            {
                SetInMemoryFullCatalog(loaderType, diskFullCatalog, fullCatalogWrittenAt);
                var filtered = FilterAndOrderVersions(loaderType, minecraftVersionId, diskFullCatalog);
                _perVersionCache[cacheKey] = (filtered, fullCatalogWrittenAt);
                if (age >= FreshCacheDuration)
                {
                    TriggerBackgroundFullCatalogRefresh(loaderType);
                }

                return filtered;
            }
        }

        // Fast path 4: BMCLAPI per-MC-version JSON API (~100-600ms instead of multi-MB XML).
        if (ShouldUseBmclFastApi())
        {
            var bmclVersions = await TryFetchBmclPerVersionAsync(loaderType, minecraftVersionId, cancellationToken);
            if (bmclVersions is { Count: > 0 })
            {
                var ordered = OrderRawVersions(bmclVersions);
                _perVersionCache[cacheKey] = (ordered, DateTimeOffset.UtcNow);
                await TryWriteDiskCacheAsync(perVersionDiskPath, bmclVersions, cancellationToken);
                return ordered;
            }
        }

        // Authoritative path: Official Maven maven-metadata.xml (automatically mirror-rewritten when BMCLAPI is active).
        var allVersions = await GetAllVersionsAsync(loaderType, cancellationToken);
        var result = FilterAndOrderVersions(loaderType, minecraftVersionId, allVersions);
        _perVersionCache[cacheKey] = (result, DateTimeOffset.UtcNow);
        if (result.Count > 0)
        {
            await TryWriteDiskCacheAsync(perVersionDiskPath, result.Select(item => item.Version).ToArray(), cancellationToken);
        }

        return result;
    }

    private bool ShouldUseBmclFastApi()
    {
        if (networkOptions is null || networkOptions.IsMirrorCircuitOpen)
        {
            return false;
        }

        if (networkOptions.DownloadSource == DownloadSourcePreference.BmclApi)
        {
            return true;
        }

        return networkOptions.DownloadSource == DownloadSourcePreference.Auto &&
               networkOptions.ResolvedAutoSource != DownloadSourcePreference.Official;
    }

    private async Task<IReadOnlyList<string>?> TryFetchBmclPerVersionAsync(
        MinecraftLoaderType loaderType,
        string minecraftVersionId,
        CancellationToken cancellationToken)
    {
        var template = loaderType == MinecraftLoaderType.Forge
            ? BmclForgeVersionsUrlTemplate
            : BmclNeoForgeVersionsUrlTemplate;
        var url = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Uri.EscapeDataString(minecraftVersionId));
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var versions = new List<string>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("version", out var versionProp) ||
                    versionProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var version = versionProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(version) && version.Length <= 120 && IsSafeVersion(version))
                {
                    if (loaderType == MinecraftLoaderType.Forge)
                    {
                        var prefix = $"{minecraftVersionId}-";
                        if (version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && version.Length > prefix.Length)
                        {
                            version = version[prefix.Length..];
                        }
                    }

                    versions.Add(version);
                }
            }

            return versions.Count > 0
                ? versions.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> GetAllVersionsAsync(
        MinecraftLoaderType loaderType,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var isForge = loaderType == MinecraftLoaderType.Forge;
            var cached = isForge ? _forgeVersions : _neoForgeVersions;
            var fetchedAt = isForge ? _forgeFetchedAt : _neoForgeFetchedAt;
            if (cached is not null && DateTimeOffset.UtcNow - fetchedAt < FreshCacheDuration)
            {
                return cached;
            }

            var url = isForge ? ForgeMetadataUrl : NeoForgeMetadataUrl;
            await using var stream = await httpClient.GetStreamAsync(url, cancellationToken);
            var document = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken);
            var versions = document.Descendants("version")
                .Select(element => element.Value.Trim())
                .Where(version => version.Length is > 0 and <= 120 && IsSafeVersion(version))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (versions.Length == 0)
            {
                throw new InvalidDataException($"The official {loaderType} Maven metadata did not contain any loader versions.");
            }

            var now = DateTimeOffset.UtcNow;
            SetInMemoryFullCatalog(loaderType, versions, now);
            await TryWriteDiskCacheAsync(GetFullCatalogCachePath(loaderType), versions, cancellationToken);
            return versions;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryGetFreshFullCatalogInMemory(MinecraftLoaderType loaderType, out IReadOnlyList<string> catalog)
    {
        var isForge = loaderType == MinecraftLoaderType.Forge;
        var cached = isForge ? _forgeVersions : _neoForgeVersions;
        var fetchedAt = isForge ? _forgeFetchedAt : _neoForgeFetchedAt;
        if (cached is not null && DateTimeOffset.UtcNow - fetchedAt < FreshCacheDuration)
        {
            catalog = cached;
            return true;
        }

        catalog = Array.Empty<string>();
        return false;
    }

    private void SetInMemoryFullCatalog(MinecraftLoaderType loaderType, IReadOnlyList<string> versions, DateTimeOffset fetchedAt)
    {
        if (loaderType == MinecraftLoaderType.Forge)
        {
            _forgeVersions = versions;
            _forgeFetchedAt = fetchedAt;
        }
        else
        {
            _neoForgeVersions = versions;
            _neoForgeFetchedAt = fetchedAt;
        }
    }

    private void TriggerBackgroundPerVersionRefresh(MinecraftLoaderType loaderType, string minecraftVersionId, string cacheKey)
    {
        if (!_backgroundRefreshes.TryAdd(cacheKey, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                IReadOnlyList<string>? refreshed = null;
                if (ShouldUseBmclFastApi())
                {
                    refreshed = await TryFetchBmclPerVersionAsync(loaderType, minecraftVersionId, cts.Token);
                }

                if (refreshed is { Count: > 0 })
                {
                    _perVersionCache[cacheKey] = (OrderRawVersions(refreshed), DateTimeOffset.UtcNow);
                    await TryWriteDiskCacheAsync(GetPerVersionCachePath(loaderType, minecraftVersionId), refreshed, cts.Token);
                }
            }
            catch
            {
                // Keep stale cached list on transient background refresh error.
            }
            finally
            {
                _backgroundRefreshes.TryRemove(cacheKey, out _);
            }
        });
    }

    private void TriggerBackgroundFullCatalogRefresh(MinecraftLoaderType loaderType)
    {
        var key = $"full:{loaderType}";
        if (!_backgroundRefreshes.TryAdd(key, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await GetAllVersionsAsync(loaderType, cts.Token);
            }
            catch
            {
                // Keep stale cached catalog on transient background refresh error.
            }
            finally
            {
                _backgroundRefreshes.TryRemove(key, out _);
            }
        });
    }

    private string? GetFullCatalogCachePath(MinecraftLoaderType loaderType) =>
        _cacheDirectory is null
            ? null
            : Path.Combine(_cacheDirectory, $"{loaderType.ToString().ToLowerInvariant()}-all-versions.json");

    private string? GetPerVersionCachePath(MinecraftLoaderType loaderType, string minecraftVersionId) =>
        _cacheDirectory is null
            ? null
            : Path.Combine(_cacheDirectory, $"{loaderType.ToString().ToLowerInvariant()}-{minecraftVersionId}.json");

    private static bool TryReadDiskCache(string? path, out IReadOnlyList<string> versions, out DateTimeOffset writtenAtUtc)
    {
        versions = Array.Empty<string>();
        writtenAtUtc = default;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var parsed = JsonSerializer.Deserialize<string[]>(bytes);
            if (parsed is null || parsed.Length == 0)
            {
                return false;
            }

            var filtered = parsed
                .Where(version => !string.IsNullOrWhiteSpace(version) && version.Length <= 120 && IsSafeVersion(version))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (filtered.Length == 0)
            {
                return false;
            }

            versions = filtered;
            writtenAtUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static async Task TryWriteDiskCacheAsync(string? path, IReadOnlyList<string> versions, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || versions.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.SerializeToUtf8Bytes(versions);
            await File.WriteAllBytesAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cache write failures are non-fatal.
        }
    }

    private static IReadOnlyList<MinecraftLoaderVersion> FilterAndOrderVersions(
        MinecraftLoaderType loaderType,
        string minecraftVersionId,
        IReadOnlyList<string> allVersions)
    {
        var prefix = loaderType == MinecraftLoaderType.Forge
            ? $"{minecraftVersionId}-"
            : GetNeoForgePrefix(minecraftVersionId);
        var matched = allVersions
            .Where(version => version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(version => loaderType == MinecraftLoaderType.Forge ? version[prefix.Length..] : version);
        return OrderRawVersions(matched);
    }

    private static IReadOnlyList<MinecraftLoaderVersion> OrderRawVersions(IEnumerable<string> rawVersions) =>
        rawVersions
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(GetNumericVersion)
            .Select(version => new MinecraftLoaderVersion(version, IsStable(version)))
            .OrderByDescending(version => version.IsStable)
            .ThenByDescending(version => GetNumericVersion(version.Version))
            .ToArray();

    public static string GetNeoForgePrefix(string minecraftVersionId)
    {
        var components = minecraftVersionId.Split('.');
        if (components.Length < 2 || !int.TryParse(components[0], out var gameMajor) || !int.TryParse(components[1], out var gameMinor))
        {
            return "unsupported-version-";
        }

        var patch = components.Length >= 3 && !string.IsNullOrWhiteSpace(components[2])
            ? components[2]
            : "0";

        // NeoForge kept the legacy Minecraft-prefixed scheme for the 1.20.1 branch.
        if (gameMajor == 1 && gameMinor == 20 && patch == "1")
        {
            return "1.20.1-";
        }

        // Standard NeoForge scheme for 1.x drops the leading "1." -> <minor>.<patch>.<build>
        // (e.g., MC 1.21.1 -> "21.1.", MC 1.21 -> "21.0.", MC 1.20.4 -> "20.4.").
        if (gameMajor == 1)
        {
            return $"{gameMinor}.{patch}.";
        }

        // Year-based Minecraft releases (26.1+) keep <year>.<minor>.<patch>.
        return $"{gameMajor}.{gameMinor}.{patch}.";
    }

    private static string GetNumericVersion(string version)
    {
        var numbers = Regex.Matches(version, "[0-9]+", RegexOptions.CultureInvariant)
            .Select(match => long.TryParse(match.Value, out var value) ? value : 0)
            .ToArray();
        return string.Join('.', numbers.Select(number => number.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static bool IsStable(string version) =>
        !Regex.IsMatch(version, "(?:^|[-+.])(alpha|beta|rc|pre|snapshot|preview)(?:[-+.0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsSafeVersion(string version) =>
        version.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');

    private static void ValidateGameVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (version.Length > 80 || !version.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))
        {
            throw new ArgumentException("The Minecraft version contains unsupported characters.", nameof(version));
        }
    }
}

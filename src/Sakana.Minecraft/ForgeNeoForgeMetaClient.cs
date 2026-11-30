using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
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
    private const string LegacyNeoForgeMetadataUrl = "https://maven.neoforged.net/releases/net/neoforged/forge/maven-metadata.xml";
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

    private enum MavenCatalog
    {
        Forge,
        NeoForge,
        LegacyNeoForge
    }

    private readonly ConcurrentDictionary<MavenCatalog, (IReadOnlyList<string> Versions, DateTimeOffset FetchedAt)> _fullCatalogs = new();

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

        IReadOnlyList<string> archived = loaderType == MinecraftLoaderType.NeoForge
            ? NeoForgeInstallerSignature.GetArchivedVersions(minecraftVersionId)
            : Array.Empty<string>();
        try
        {
            var versions = await ReadVersionsAsync(loaderType, minecraftVersionId, cancellationToken);
            return archived.Count > 0
                ? OrderRawVersions(versions.Select(version => version.Version).Concat(archived))
                : versions;
        }
        catch (Exception exception) when (archived.Count > 0 && IsCatalogUnavailable(exception, cancellationToken))
        {
            return OrderRawVersions(archived);
        }
    }

    private async Task<IReadOnlyList<MinecraftLoaderVersion>> ReadVersionsAsync(
        MinecraftLoaderType loaderType, string minecraftVersionId, CancellationToken cancellationToken)
    {
        var catalog = SelectMavenCatalog(loaderType, minecraftVersionId);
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
        if (TryGetFreshFullCatalogInMemory(catalog, out var memCatalog))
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
                var ordered = OrderRawVersions(diskRawVersions.Select(version => NormalizePerVersionEntry(loaderType, minecraftVersionId, version)));
                _perVersionCache[cacheKey] = (ordered, diskWrittenAt);
                if (age >= FreshCacheDuration)
                {
                    TriggerBackgroundPerVersionRefresh(loaderType, minecraftVersionId, cacheKey);
                }

                return ordered;
            }
        }

        // Fast path 3: Persistent disk cache for the full Maven catalog (stale-while-revalidate).
        var fullCatalogDiskPath = GetFullCatalogCachePath(catalog);
        if (TryReadDiskCache(fullCatalogDiskPath, out var diskFullCatalog, out var fullCatalogWrittenAt))
        {
            var age = DateTimeOffset.UtcNow - fullCatalogWrittenAt;
            if (age < StaleDiskCacheDuration)
            {
                _fullCatalogs[catalog] = (diskFullCatalog, fullCatalogWrittenAt);
                var filtered = FilterAndOrderVersions(loaderType, minecraftVersionId, diskFullCatalog);
                _perVersionCache[cacheKey] = (filtered, fullCatalogWrittenAt);
                if (age >= FreshCacheDuration)
                {
                    TriggerBackgroundFullCatalogRefresh(catalog);
                }

                return filtered;
            }
        }

        // The small legacy Maven catalog includes releases missing from BMCLAPI's per-game list.
        var useBmclFastApi = IsBmclSelected();
        IReadOnlyList<MinecraftLoaderVersion> result;
        if (catalog != MavenCatalog.LegacyNeoForge && useBmclFastApi &&
            await TryFetchBmclPerVersionAsync(loaderType, minecraftVersionId, cancellationToken) is { Count: > 0 } bmclVersions)
        {
            result = OrderRawVersions(bmclVersions);
        }
        else
        {
            try
            {
                var allVersions = await GetAllVersionsAsync(catalog, cancellationToken);
                result = FilterAndOrderVersions(loaderType, minecraftVersionId, allVersions);
            }
            catch (Exception exception) when ((networkOptions?.DownloadSource is DownloadSourcePreference.Auto or DownloadSourcePreference.BmclApi) &&
                IsCatalogUnavailable(exception, cancellationToken))
            {
                var fallback = await TryFetchBmclPerVersionAsync(loaderType, minecraftVersionId, cancellationToken);
                if (fallback is not { Count: > 0 })
                {
                    throw;
                }

                result = OrderRawVersions(fallback);
            }
        }
        _perVersionCache[cacheKey] = (result, DateTimeOffset.UtcNow);
        if (result.Count > 0)
        {
            await TryWriteDiskCacheAsync(perVersionDiskPath, result.Select(item => item.Version).ToArray(), cancellationToken);
        }

        return result;
    }

    private static bool IsCatalogUnavailable(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        exception is HttpRequestException or IOException or InvalidDataException or XmlException or OperationCanceledException;

    private bool IsBmclSelected() => networkOptions?.DownloadSource == DownloadSourcePreference.BmclApi;

    private static MavenCatalog SelectMavenCatalog(MinecraftLoaderType loaderType, string minecraftVersionId) =>
        loaderType == MinecraftLoaderType.Forge
            ? MavenCatalog.Forge
            : minecraftVersionId == "1.20.1" ? MavenCatalog.LegacyNeoForge : MavenCatalog.NeoForge;

    private static string NormalizePerVersionEntry(MinecraftLoaderType loaderType, string minecraftVersionId, string version)
    {
        var prefix = $"{minecraftVersionId}-";
        return SelectMavenCatalog(loaderType, minecraftVersionId) is not MavenCatalog.NeoForge &&
               version.Length > prefix.Length && version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? version[prefix.Length..]
            : version;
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
            request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [request.RequestUri!.Host]);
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
                    versions.Add(NormalizePerVersionEntry(loaderType, minecraftVersionId, version));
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
        MavenCatalog catalog,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (TryGetFreshFullCatalogInMemory(catalog, out var cached))
            {
                return cached;
            }

            var url = catalog switch
            {
                MavenCatalog.Forge => ForgeMetadataUrl,
                MavenCatalog.LegacyNeoForge => LegacyNeoForgeMetadataUrl,
                _ => NeoForgeMetadataUrl
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (IsBmclSelected())
            {
                request.Options.Set(SakanaNetworkHandler.MirrorOnlyOptionKey, true);
            }

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var document = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken);
            var versions = document.Descendants("version")
                .Select(element => element.Value.Trim())
                .Where(version => version.Length is > 0 and <= 120 && IsSafeVersion(version))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (versions.Length == 0)
            {
                throw new InvalidDataException("The Maven metadata did not contain any loader versions.");
            }

            _fullCatalogs[catalog] = (versions, DateTimeOffset.UtcNow);
            await TryWriteDiskCacheAsync(GetFullCatalogCachePath(catalog), versions, cancellationToken);
            return versions;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryGetFreshFullCatalogInMemory(MavenCatalog catalog, out IReadOnlyList<string> versions)
    {
        if (_fullCatalogs.TryGetValue(catalog, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < FreshCacheDuration)
        {
            versions = cached.Versions;
            return true;
        }

        versions = Array.Empty<string>();
        return false;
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
                if (IsBmclSelected())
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

    private void TriggerBackgroundFullCatalogRefresh(MavenCatalog catalog)
    {
        var key = $"full:{catalog}";
        if (!_backgroundRefreshes.TryAdd(key, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await GetAllVersionsAsync(catalog, cts.Token);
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

    private string? GetFullCatalogCachePath(MavenCatalog catalog) =>
        _cacheDirectory is null
            ? null
            : Path.Combine(_cacheDirectory, $"{catalog.ToString().ToLowerInvariant()}-all-versions.json");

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
            .Select(version => NormalizePerVersionEntry(loaderType, minecraftVersionId, version));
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

using System.IO.Compression;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed class MinecraftInstaller : IMinecraftInstaller
{
    private readonly HttpClient _httpClient;
    private readonly string _dataDirectory;
    private readonly MojangMetadataClient _metadataClient;
    private readonly IFabricLoaderCatalog _fabricLoaderCatalog;
    private readonly IQuiltLoaderCatalog _quiltLoaderCatalog;
    private readonly IForgeNeoForgeLoaderCatalog _forgeNeoForgeLoaderCatalog;
    private readonly ParallelArtifactDownloader _downloader;
    private readonly MojangJavaRuntimeManager _javaRuntimeManager;
    private readonly IModrinthModpackService _modrinthModpackService;
    private readonly ICurseForgeModpackService _curseForgeModpackService;
    private readonly NetworkRuntimeOptions? _networkRuntimeOptions;

    public MinecraftInstaller(
        HttpClient httpClient,
        string dataDirectory,
        MojangMetadataClient metadataClient,
        IFabricLoaderCatalog fabricLoaderCatalog,
        IQuiltLoaderCatalog quiltLoaderCatalog,
        IForgeNeoForgeLoaderCatalog forgeNeoForgeLoaderCatalog,
        MojangJavaRuntimeManager javaRuntimeManager,
        IModrinthModpackService modrinthModpackService,
        ICurseForgeModpackService curseForgeModpackService,
        DownloadConcurrencyOptions? downloadConcurrencyOptions = null,
        NetworkRuntimeOptions? networkRuntimeOptions = null)
    {
        _httpClient = httpClient;
        _dataDirectory = dataDirectory;
        _metadataClient = metadataClient;
        _fabricLoaderCatalog = fabricLoaderCatalog;
        _quiltLoaderCatalog = quiltLoaderCatalog;
        _forgeNeoForgeLoaderCatalog = forgeNeoForgeLoaderCatalog;
        _downloader = ParallelArtifactDownloader.GetOrCreateShared(httpClient, downloadConcurrencyOptions);
        _javaRuntimeManager = javaRuntimeManager;
        _modrinthModpackService = modrinthModpackService;
        _curseForgeModpackService = curseForgeModpackService;
        _networkRuntimeOptions = networkRuntimeOptions;
    }

    public async Task<IReadOnlyList<CurseForgeManualDownload>> InstallAsync(
        InstanceProfile profile,
        IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceRevalidation = false)
    {
        var safeVersionId = GetSafeSegment(profile.VersionId);
        var instanceDirectoryName = InstanceDirectoryName.ForProfile(profile);
        var instanceDirectory = Path.Combine(_dataDirectory, "instances", instanceDirectoryName);
        var gameDirectory = Path.Combine(instanceDirectory, "game");
        var versionDirectory = Path.Combine(gameDirectory, "versions", safeVersionId);
        var sharedDirectory = Path.Combine(_dataDirectory, "shared");
        var assetsDirectory = Path.Combine(sharedDirectory, "assets");
        var librariesDirectory = Path.Combine(gameDirectory, "libraries");
        var nativesDirectory = Path.Combine(gameDirectory, "natives");

        Directory.CreateDirectory(versionDirectory);
        Directory.CreateDirectory(librariesDirectory);
        Directory.CreateDirectory(assetsDirectory);

        var fileTracker = new InstallationFileTracker(progress);
        progress = fileTracker;
        Report(InstallationStage.Resolving, 0, 0, 0, 0, safeVersionId);
        var (vanillaMetadata, metadataJson) = await _metadataClient.GetVersionMetadataAsync(safeVersionId, cancellationToken);
        var metadata = vanillaMetadata;
        MojangVersionMetadata? loaderProfile = null;
        var isForgeFamily = profile.LoaderType is MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge;
        if (profile.LoaderType is MinecraftLoaderType.Fabric or MinecraftLoaderType.Quilt)
        {
            if (string.IsNullOrWhiteSpace(profile.LoaderVersion))
            {
                throw new InvalidDataException($"The {profile.LoaderType} instance does not specify a loader version.");
            }

            var loaderProfileJson = profile.LoaderType == MinecraftLoaderType.Fabric
                ? await _fabricLoaderCatalog.GetProfileJsonAsync(safeVersionId, profile.LoaderVersion, cancellationToken)
                : await _quiltLoaderCatalog.GetProfileJsonAsync(safeVersionId, profile.LoaderVersion, cancellationToken);
            loaderProfile = MojangMetadataClient.DeserializeLoaderProfile(
                loaderProfileJson,
                profile.LoaderType,
                profile.LoaderVersion,
                safeVersionId);
            metadata = MergeLoaderProfile(vanillaMetadata, loaderProfile, profile.LoaderType);
            var loaderProfilePath = Path.Combine(instanceDirectory, "loader", $"{profile.LoaderType.ToString().ToLowerInvariant()}-profile.json");
            await WriteAtomicallyAsync(loaderProfilePath, loaderProfileJson, cancellationToken);
        }
        else if (profile.LoaderType is not (MinecraftLoaderType.Vanilla or MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge))
        {
            throw new NotSupportedException($"The {profile.LoaderType} loader is not supported yet.");
        }
        if (isForgeFamily && string.IsNullOrWhiteSpace(profile.LoaderVersion))
        {
            throw new InvalidDataException($"The {profile.LoaderType} instance does not specify a loader version.");
        }
        if (!metadata.Downloads.TryGetValue("client", out var clientJar))
        {
            throw new InvalidDataException($"Minecraft {safeVersionId} does not provide a client download.");
        }

        var assetIndex = metadata.AssetIndex
            ?? throw new InvalidDataException($"Minecraft {safeVersionId} does not provide an asset index.");
        var assetIndexId = GetSafeSegment(assetIndex.Id ?? metadata.Assets ?? safeVersionId);
        var modrinthPlan = _modrinthModpackService is ModrinthModpackService
            ? await ModrinthModpackService.PlanInstallAsync(profile, _dataDirectory, cancellationToken)
            : null;
        if (modrinthPlan is not null) fileTracker.Plan(modrinthPlan.GameDirectory, modrinthPlan.ClientFiles);

        var curseForgePlan = _curseForgeModpackService is CurseForgeModpackService
            ? await CurseForgeModpackService.PlanInstallAsync(profile, _dataDirectory, cancellationToken)
            : null;
        if (curseForgePlan is not null) fileTracker.Plan(curseForgePlan.RequestedDownloads.Select(CurseForgeModpackService.TrackFile));

        var assetIndexPath = Path.Combine(assetsDirectory, "indexes", $"{assetIndexId}.json");
        await _downloader.DownloadAllAsync(
            profile.Id,
            _dataDirectory,
            [ToArtifact(assetIndex, Path.GetRelativePath(_dataDirectory, assetIndexPath))],
            progress,
            cancellationToken);

        var assetIndexBytes = await File.ReadAllBytesAsync(assetIndexPath, cancellationToken);
        var parsedAssetIndex = MojangMetadataClient.DeserializeAssetIndex(assetIndexBytes);
        await WriteAtomicallyAsync(Path.Combine(versionDirectory, $"{safeVersionId}.json"), metadataJson, cancellationToken);

        var artifacts = new List<InstallArtifact>
        {
            ToArtifact(clientJar, Path.Combine("instances", instanceDirectoryName, "game", "versions", safeVersionId, $"{safeVersionId}.jar"))
        };
        var nativeArtifacts = new List<InstallArtifact>();

        AddLibraryArtifacts(
            isForgeFamily ? vanillaMetadata.Libraries : metadata.Libraries,
            artifacts,
            nativeArtifacts,
            instanceDirectoryName);

        if (profile.LoaderType == MinecraftLoaderType.Fabric)
        {
            await AddFabricLibraryChecksumsAsync(artifacts, cancellationToken);
        }

        if (metadata.Logging?.Client?.File is { } loggingFile)
        {
            var loggingId = GetSafeSegment(loggingFile.Id ?? "client-logging.xml");
            artifacts.Add(ToArtifact(loggingFile, Path.Combine("shared", "assets", "log_configs", loggingId)));
        }

        foreach (var asset in parsedAssetIndex.Objects)
        {
            var hash = asset.Value.Hash;
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException($"The asset index contains an invalid hash for {asset.Key}.");
            }

            var hashPrefix = hash[..2].ToLowerInvariant();
            var normalizedHash = hash.ToLowerInvariant();
            artifacts.Add(new InstallArtifact(
                Path.Combine("shared", "assets", "objects", hashPrefix, normalizedHash),
                $"https://resources.download.minecraft.net/{hashPrefix}/{normalizedHash}",
                hash,
                asset.Value.Size,
                IsContentAddressed: true));
        }

        fileTracker.Plan(_dataDirectory, artifacts);

        var requiredJavaMajor = metadata.JavaVersion?.MajorVersion ?? 8;
        MojangJavaRuntimeManager.RuntimePlan? javaPlan = null;
        if (!isForgeFamily)
        {
            javaPlan = await PlanInitialJavaAsync();
            fileTracker.Plan(_dataDirectory, javaPlan.Files);
            fileTracker.CompletePlanning();
        }

        await _downloader.DownloadAllAsync(
            profile.Id,
            _dataDirectory,
            artifacts,
            progress,
            cancellationToken,
            forceRevalidation);

        javaPlan ??= await PlanInitialJavaAsync();
        var javaExecutablePath = await _javaRuntimeManager.InstallRuntimeAsync(
            profile.Id, javaPlan, progress, cancellationToken, forceRevalidation);

        if (nativeArtifacts.Count > 0)
        {
            Report(InstallationStage.Extracting, 0, 0, 0, nativeArtifacts.Count, null);
            Directory.CreateDirectory(nativesDirectory);
            foreach (var nativeArtifact in nativeArtifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var archivePath = Path.GetFullPath(nativeArtifact.RelativePath, _dataDirectory);
                ExtractNatives(archivePath, nativesDirectory, nativeArtifact.NativeExclusions ?? [], cancellationToken);
            }
        }

        if (isForgeFamily)
        {
            var forgeFamilyInstall = await InstallForgeFamilyAsync(
                profile,
                safeVersionId,
                vanillaMetadata.Downloads.GetValueOrDefault("client_mappings"),
                instanceDirectory,
                javaExecutablePath,
                progress,
                cancellationToken,
                forceRevalidation);
            loaderProfile = forgeFamilyInstall.Profile;
            metadata = MergeLoaderProfile(vanillaMetadata, loaderProfile, profile.LoaderType);
            if ((metadata.JavaVersion?.MajorVersion ?? 8) > requiredJavaMajor)
            {
                await _javaRuntimeManager.EnsureRuntimeAsync(
                    profile.Id, metadata.JavaVersion, progress, cancellationToken, forceRevalidation,
                    profile.JavaExecutablePath, allowFallbackOnVersionMismatch: profile.UseGlobalLaunchSettings);
            }

            var loaderArtifacts = new List<InstallArtifact>();
            var loaderNativeArtifacts = new List<InstallArtifact>();
            IEnumerable<MojangLibrary> loaderLibraries = forgeFamilyInstall.HasEmbeddedLegacyForgeLibrary
                ? loaderProfile.Libraries.Where(library =>
                    !string.Equals(library.Name, $"net.minecraftforge:forge:{safeVersionId}-{profile.LoaderVersion}", StringComparison.Ordinal))
                : loaderProfile.Libraries;
            AddLibraryArtifacts(loaderLibraries, loaderArtifacts, loaderNativeArtifacts, instanceDirectoryName);
            fileTracker.Plan(_dataDirectory, loaderArtifacts);
            fileTracker.CompletePlanning();
            await _downloader.DownloadAllAsync(
                profile.Id,
                _dataDirectory,
                loaderArtifacts,
                progress,
                cancellationToken,
                forceRevalidation,
                InstallationDownloadKind.LoaderFiles);
            if (loaderNativeArtifacts.Count > 0)
            {
                Directory.CreateDirectory(nativesDirectory);
                foreach (var nativeArtifact in loaderNativeArtifacts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var archivePath = Path.GetFullPath(nativeArtifact.RelativePath, _dataDirectory);
                    ExtractNatives(archivePath, nativesDirectory, nativeArtifact.NativeExclusions ?? [], cancellationToken);
                }
            }
            artifacts.AddRange(loaderArtifacts);
        }

        if (_modrinthModpackService is ModrinthModpackService modrinth && modrinthPlan is not null)
        {
            await modrinth.InstallAsync(modrinthPlan, progress, cancellationToken);
        }
        else if (_modrinthModpackService is not ModrinthModpackService)
        {
            await _modrinthModpackService.InstallAsync(profile, _dataDirectory, progress, cancellationToken);
        }

        var manualDownloads = _curseForgeModpackService is CurseForgeModpackService curseForge
            ? curseForgePlan is null ? [] : await curseForge.InstallAsync(profile, curseForgePlan, progress, cancellationToken)
            : await _curseForgeModpackService.InstallAsync(profile, _dataDirectory, progress, cancellationToken);

        fileTracker.CompletePlanning();
        Report(InstallationStage.Completed, 1, 1, artifacts.Count, artifacts.Count, null);
        return manualDownloads;

        Task<MojangJavaRuntimeManager.RuntimePlan> PlanInitialJavaAsync()
        {
            Report(InstallationStage.Resolving, 0, 0, 0, 0, $"Java {requiredJavaMajor}");
            return _javaRuntimeManager.PlanRuntimeAsync(metadata.JavaVersion, cancellationToken, forceRevalidation,
                profile.JavaExecutablePath, allowFallbackOnVersionMismatch: profile.UseGlobalLaunchSettings);
        }

        void Report(InstallationStage stage, long bytes, long totalBytes, int completedFiles, int totalFiles, string? currentFile) =>
            progress?.Report(new InstallationProgress(profile.Id, stage, bytes, totalBytes, completedFiles, totalFiles, currentFile));
    }

    private async Task<(MojangVersionMetadata Profile, bool HasEmbeddedLegacyForgeLibrary)> InstallForgeFamilyAsync(
        InstanceProfile profile,
        string minecraftVersionId,
        DownloadArtifact? clientMappings,
        string instanceDirectory,
        string javaExecutablePath,
        IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken,
        bool forceRevalidation)
    {
        var loaderType = profile.LoaderType;
        var loaderVersion = profile.LoaderVersion
            ?? throw new InvalidDataException($"The {loaderType} instance does not specify a loader version.");
        var gameDirectory = Path.Combine(instanceDirectory, "game");
        var loaderProfilePath = Path.Combine(instanceDirectory, "loader", $"{loaderType.ToString().ToLowerInvariant()}-profile.json");
        if (File.Exists(loaderProfilePath))
        {
            var existingJson = await File.ReadAllBytesAsync(loaderProfilePath, cancellationToken);
            try
            {
                var existingProfile = MojangMetadataClient.DeserializeForgeFamilyProfile(existingJson, loaderType, loaderVersion, minecraftVersionId);
                if (HasInstalledForgeFamilyArtifacts(_dataDirectory, gameDirectory, existingProfile, loaderType, minecraftVersionId, loaderVersion))
                {
                    return (existingProfile, IsEmbeddedLegacyForgeProfile(existingProfile, minecraftVersionId, loaderVersion));
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
            {
                // An incomplete or stale generated profile is rebuilt from the official installer.
            }
        }

        var source = _networkRuntimeOptions?.DownloadSource ?? DownloadSourcePreference.Official;
        var useBmclMirror = source == DownloadSourcePreference.BmclApi;
        var installerFileName = $"{loaderType.ToString().ToLowerInvariant()}-{minecraftVersionId}-{loaderVersion}-installer.jar";
        var installerRelativePath = Path.Combine("cache", "loaders", loaderType.ToString().ToLowerInvariant(), installerFileName);
        var installerPath = Path.Combine(_dataDirectory, installerRelativePath);
        try
        {
            await DownloadForgeFamilyInstallerAsync(
                profile, minecraftVersionId, installerRelativePath, useBmclMirror, progress, cancellationToken, forceRevalidation);
        }
        catch (Exception exception) when (source == DownloadSourcePreference.Auto &&
            !cancellationToken.IsCancellationRequested && exception is HttpRequestException or IOException or InvalidDataException)
        {
            useBmclMirror = true;
            await DownloadForgeFamilyInstallerAsync(
                profile, minecraftVersionId, installerRelativePath, useBmclMirror, progress, cancellationToken, forceRevalidation);
        }

        ValidateInstallerJarStructure(installerPath, loaderType);

        Directory.CreateDirectory(gameDirectory);
        var launcherProfilesPath = Path.Combine(gameDirectory, "launcher_profiles.json");
        if (!File.Exists(launcherProfilesPath))
        {
            // Forge and NeoForge's official client installers use this file as a marker
            // that the target directory is a launcher-managed Minecraft installation.
            // In an isolated Sakana instance, an empty profiles object is sufficient;
            // the installer will add its own launcher profile after generating the files.
            await WriteAtomicallyAsync(launcherProfilesPath, Encoding.UTF8.GetBytes("{\"profiles\":{}}"), cancellationToken);
        }

        var offlineInputs = source != DownloadSourcePreference.Official
            ? await ForgeFamilyOfflineInputs.TryCreateAsync(
                installerPath, Path.GetRelativePath(_dataDirectory, gameDirectory), minecraftVersionId,
                clientMappings, cancellationToken, requireMirror: useBmclMirror)
            : null;
        if (offlineInputs is not null)
        {
            await _downloader.DownloadAllAsync(
                profile.Id, _dataDirectory, offlineInputs.Artifacts, progress, cancellationToken, forceRevalidation, InstallationDownloadKind.LoaderFiles);
        }

        var installerLabel = $"安装 {loaderType} {loaderVersion}";
        void ReportInstallerProgress(string? line) => progress?.Report(
            new InstallationProgress(profile.Id, InstallationStage.Resolving, 0, 0, 0, 0,
                line is null ? installerLabel : $"{installerLabel} · {line}"));

        ReportInstallerProgress(null);
        var installedProfile = loaderType == MinecraftLoaderType.Forge
            ? await LegacyForgeInstaller.TryInstallAsync(
                installerPath, gameDirectory, minecraftVersionId, loaderVersion, cancellationToken)
            : null;
        var hasEmbeddedLegacyForgeLibrary = installedProfile is not null;
        if (installedProfile is null)
        {
            var (exitCode, details) = await RunForgeFamilyInstallerAsync(
                javaExecutablePath, installerPath, gameDirectory, offlineInputs is not null,
                offlineInputs?.InstallProfileOverlay, useBmclMirror ? "https://bmclapi2.bangbang93.com/maven/" : null,
                ReportInstallerProgress, cancellationToken);
            if (exitCode != 0 && source != DownloadSourcePreference.Official && offlineInputs is null)
            {
                (exitCode, details) = await RunForgeFamilyInstallerAsync(
                    javaExecutablePath, installerPath, gameDirectory, offline: false,
                    installProfileOverlay: null, "https://mirrors.cernet.edu.cn/bmclapi/",
                    ReportInstallerProgress, cancellationToken);
            }

            if (exitCode != 0)
            {
                throw new InvalidOperationException($"The official {loaderType} installer failed with exit code {exitCode}. {details}");
            }

            installedProfile = FindInstalledLoaderProfile(gameDirectory, loaderType, loaderVersion, minecraftVersionId);
        }

        if (!HasInstalledForgeFamilyArtifacts(_dataDirectory, gameDirectory, installedProfile, loaderType, minecraftVersionId, loaderVersion))
        {
            var installedJarPath = FindLoaderClientJar(gameDirectory, installedProfile.Id);
            throw new InvalidDataException($"The {loaderType} installer completed without producing its client artifacts ({Path.GetFileName(installedJarPath)}).");
        }

        var installedProfileJsonPath = Path.Combine(gameDirectory, "versions", installedProfile.Id, $"{installedProfile.Id}.json");
        var installedProfileJson = await File.ReadAllBytesAsync(installedProfileJsonPath, cancellationToken);
        await WriteAtomicallyAsync(loaderProfilePath, installedProfileJson, cancellationToken);
        return (installedProfile, hasEmbeddedLegacyForgeLibrary);
    }

    private async Task DownloadForgeFamilyInstallerAsync(
        InstanceProfile profile,
        string minecraftVersionId,
        string relativePath,
        bool useBmclMirror,
        IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken,
        bool forceRevalidation)
    {
        var loaderVersion = profile.LoaderVersion!;
        var installerUrl = BuildInstallerUrl(profile.LoaderType, minecraftVersionId, loaderVersion);
        try
        {
            var uri = new Uri(installerUrl);
            var isMirroredNeoForge = useBmclMirror && profile.LoaderType == MinecraftLoaderType.NeoForge;
            var releaseKey = new Lazy<Task<PgpPublicKey>>(
                () => NeoForgeInstallerSignature.ResolveReleaseKeyAsync(_httpClient, cancellationToken));
            var archivedDigest = isMirroredNeoForge ? NeoForgeInstallerSignature.GetArchivedDigest(uri) : null;
            var signature = isMirroredNeoForge && archivedDigest is null
                ? await TryFetchMirrorSignatureAsync(uri, cancellationToken)
                : null;
            InstallArtifact artifact;
            if (archivedDigest is not null)
            {
                var alternateSignature = new Lazy<Task<byte[]?>>(() => TryFetchMirrorSignatureAsync(uri, cancellationToken));
                artifact = new InstallArtifact(relativePath, installerUrl, Sha1: null, Size: null)
                {
                    RequireMirror = true,
                    VerifyFileAsync = (path, token) => VerifyArchivedNeoForgeInstallerAsync(
                        path, archivedDigest, alternateSignature, minecraftVersionId, loaderVersion, token, releaseKey)
                };
            }
            else if (signature is not null)
            {
                artifact = new InstallArtifact(relativePath, installerUrl, Sha1: null, Size: null)
                {
                    RequireMirror = true,
                    VerifyFileAsync = (path, token) =>
                        NeoForgeInstallerSignature.VerifyAsync(path, signature, minecraftVersionId, loaderVersion, token, releaseKey)
                };
            }
            else if (isMirroredNeoForge)
            {
                // Never downgrade a mirrored NeoForge installer to an unsigned mirror sidecar digest.
                throw new InvalidDataException("无法获取经 NeoForge 官方发布密钥认证的 PGP 签名，已拒绝执行未签名镜像安装器。");
            }
            else
            {
                var checksums = useBmclMirror
                    ? await FetchBmclInstallerChecksumsAsync(uri, profile.LoaderType, minecraftVersionId, cancellationToken)
                    : await FetchInstallerChecksumsAsync(installerUrl, cancellationToken);
                artifact = new InstallArtifact(relativePath, installerUrl, checksums.Sha1, Size: null, Sha512: checksums.Sha512)
                {
                    RequireMirror = useBmclMirror
                };
            }

            try
            {
                await _downloader.DownloadAllAsync(
                    profile.Id, _dataDirectory, [artifact], progress, cancellationToken, forceRevalidation, InstallationDownloadKind.LoaderFiles);
            }
            catch (Exception mirrorFailure) when (isMirroredNeoForge && !cancellationToken.IsCancellationRequested &&
                mirrorFailure is IOException or HttpRequestException or InvalidDataException)
            {
                // Fall back to NeoForged's ForgeCDN mirror (accessible from Mainland China) only when
                // the downloaded installer is authenticated by our bundled Ed25519 release key or pinned SHA-512.
                const string forgeCdnHost = "neoforged.forgecdn.net";
                var forgeCdnArtifact = new InstallArtifact(relativePath,
                    $"https://{forgeCdnHost}{uri.AbsolutePath}",
                    Sha1: null, Size: null,
                    Sha512: null,
                    AllowedHosts: [forgeCdnHost])
                {
                    VerifyFileAsync = artifact.VerifyFileAsync
                };
                try
                {
                    await _downloader.DownloadAllAsync(
                        profile.Id, _dataDirectory, [forgeCdnArtifact], progress, cancellationToken, forceRevalidation, InstallationDownloadKind.LoaderFiles);
                }
                catch (Exception forgeCdnFailure) when (archivedDigest is not null && !cancellationToken.IsCancellationRequested &&
                    forgeCdnFailure is IOException or HttpRequestException or InvalidDataException)
                {
                    // Older BMCLAPI copies can predate a publisher rebuild. Try a second public repository
                    // only when the exact expected SHA-512 is bundled, with redirects confined to that repository.
                    const string archiveHost = "repo.stellardrift.ca";
                    var mirroredPath = uri.AbsolutePath["/releases/".Length..];
                    var backupArtifact = new InstallArtifact(relativePath,
                        $"https://{archiveHost}/maven/internal/{mirroredPath}",
                        Sha1: null, Size: null, Sha512: archivedDigest, AllowedHosts: [archiveHost]);
                    try
                    {
                        await _downloader.DownloadAllAsync(
                            profile.Id, _dataDirectory, [backupArtifact], progress, cancellationToken, forceRevalidation, InstallationDownloadKind.LoaderFiles);
                    }
                    catch (IOException archiveFailure) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new IOException("Neither mirror supplied an authenticated historical NeoForge installer.",
                            new AggregateException(mirrorFailure, forgeCdnFailure, archiveFailure));
                    }
                }
            }
        }
        catch (Exception exception) when (useBmclMirror && !cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            throw new HttpRequestException($"无法通过 BMCLAPI 下载并校验安装器 · {profile.LoaderType} {loaderVersion}", exception);
        }
    }

    private static async Task VerifyArchivedNeoForgeInstallerAsync(
        string path,
        string digest,
        Lazy<Task<byte[]?>> alternateSignature,
        string minecraftVersionId,
        string loaderVersion,
        CancellationToken cancellationToken,
        Lazy<Task<PgpPublicKey>> releaseKey)
    {
        byte[] actualDigest;
        await using (var file = File.OpenRead(path))
        {
            actualDigest = await SHA512.HashDataAsync(file, cancellationToken);
        }

        if (Convert.ToHexString(actualDigest).Equals(digest, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var signature = await alternateSignature.Value;
        if (signature is null)
        {
            throw new InvalidDataException("The mirrored historical NeoForge installer differs from the authenticated release.");
        }

        await NeoForgeInstallerSignature.VerifyAsync(path, signature, minecraftVersionId, loaderVersion, cancellationToken, releaseKey);
    }

    private async Task<byte[]?> TryFetchMirrorSignatureAsync(Uri installerUri, CancellationToken cancellationToken)
    {
        var bmclSignature = await TryFetchSingleSignatureAsync(
            $"{installerUri.AbsoluteUri}.asc",
            mirrorOnly: true,
            allowedRedirectHosts: null,
            cancellationToken);
        if (bmclSignature is not null)
        {
            return bmclSignature;
        }

        // If BMCLAPI has not synced the .asc signature sidecar, fetch it from NeoForged's ForgeCDN mirror.
        // Because the signature is verified locally against our bundled Ed25519 release key, this adds no trust surface.
        if (installerUri.IdnHost.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase) &&
            installerUri.AbsolutePath.StartsWith("/releases/", StringComparison.OrdinalIgnoreCase))
        {
            const string forgeCdnHost = "neoforged.forgecdn.net";
            return await TryFetchSingleSignatureAsync(
                $"https://{forgeCdnHost}{installerUri.AbsolutePath}.asc",
                mirrorOnly: false,
                allowedRedirectHosts: [forgeCdnHost],
                cancellationToken);
        }

        return null;
    }

    private async Task<byte[]?> TryFetchSingleSignatureAsync(
        string signatureUrl,
        bool mirrorOnly,
        IReadOnlyList<string>? allowedRedirectHosts,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, signatureUrl);
        if (mirrorOnly)
        {
            request.Options.Set(SakanaNetworkHandler.MirrorOnlyOptionKey, true);
        }
        else
        {
            request.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
        }

        if (allowedRedirectHosts is not null)
        {
            request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, allowedRedirectHosts);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(22));
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(16 * 1024, timeout.Token);
            var signature = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            return NeoForgeInstallerSignature.HasSupportedSigner(signature) ? signature : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<(string? Sha1, string? Sha512)> FetchBmclInstallerChecksumsAsync(
        Uri installerUri,
        MinecraftLoaderType loaderType,
        string minecraftVersionId,
        CancellationToken cancellationToken)
    {
        var bmclUri = SakanaNetworkHandler.TryRewriteToBmclApi(installerUri)
            ?? throw new InvalidDataException("The installer has no BMCLAPI Maven route.");
        var failures = new List<Exception>(2);
        // Only BMCLAPI's authority may supply an unsigned digest. The JAR may come from a mirror node.
        var checksums = await TryFetchMavenChecksumsAsync(bmclUri, failures, cancellationToken);
        if (checksums != default)
        {
            return checksums;
        }

        if (loaderType == MinecraftLoaderType.Forge)
        {
            var indexUri = new Uri(bmclUri, $"/forge/minecraft/{Uri.EscapeDataString(minecraftVersionId)}");
            using var request = new HttpRequestMessage(HttpMethod.Get, indexUri);
            request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [bmclUri.IdnHost]);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var catalog = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            if (catalog.RootElement.ValueKind == JsonValueKind.Array)
            {
                var installerName = Path.GetFileName(installerUri.AbsolutePath);
                foreach (var build in catalog.RootElement.EnumerateArray())
                {
                    var branch = ReadString(build, "branch");
                    var suffix = string.IsNullOrEmpty(branch) ? "" : $"-{branch}";
                    var publishedName = $"forge-{ReadString(build, "mcversion")}-{ReadString(build, "version")}{suffix}-installer.jar";
                    if (publishedName != installerName ||
                        !build.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var file in files.EnumerateArray())
                    {
                        var hash = ReadString(file, "hash");
                        if (ReadString(file, "category") == "installer" && ReadString(file, "format") == "jar" &&
                            hash is { Length: 40 } && hash.All(Uri.IsHexDigit))
                        {
                            return (hash.ToLowerInvariant(), null);
                        }
                    }
                }
            }
        }

        throw new HttpRequestException("BMCLAPI did not supply a trusted digest for this installer.", new AggregateException(failures));

        static string? ReadString(JsonElement entry, string property) =>
            entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private async Task<(string? Sha1, string? Sha512)> FetchInstallerChecksumsAsync(
        string installerUrl,
        CancellationToken cancellationToken)
    {
        var installerUri = new Uri(installerUrl);
        var failures = new List<Exception>(2);
        var checksums = await TryFetchMavenChecksumsAsync(installerUri, failures, cancellationToken);
        if (checksums != default)
        {
            return checksums;
        }

        throw new HttpRequestException(
            $"无法从官方 Maven 获取有效的安装器校验值 · {installerUri.IdnHost}",
            new AggregateException(failures));
    }

    private async Task AddFabricLibraryChecksumsAsync(List<InstallArtifact> artifacts, CancellationToken cancellationToken)
    {
        if (_networkRuntimeOptions?.DownloadSource is not (DownloadSourcePreference.Auto or DownloadSourcePreference.BmclApi))
        {
            return;
        }

        var pending = new List<(int Index, Task<(string? Sha1, string? Sha512)> Digest)>();
        for (var i = 0; i < artifacts.Count; i++)
        {
            var artifact = artifacts[i];
            if (!string.IsNullOrWhiteSpace(artifact.Sha1) || !string.IsNullOrWhiteSpace(artifact.Sha512) ||
                !Uri.TryCreate(artifact.Url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.IdnHost != "maven.fabricmc.net" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                uri.AbsolutePath.Split('/') is not ["", "net", "fabricmc", var artifactId, var version, var fileName] ||
                artifactId is not ("fabric-loader" or "intermediary") ||
                fileName != $"{artifactId}-{version}.jar")
            {
                continue;
            }

            // Fabric's launcher profile can omit the digests for these two libraries.
            pending.Add((i, TryFetchMavenChecksumsAsync(uri, failures: null, cancellationToken)));
        }

        var resolved = await Task.WhenAll(pending.Select(item => item.Digest));
        for (var i = 0; i < resolved.Length; i++)
        {
            if (resolved[i] != default)
            {
                var index = pending[i].Index;
                artifacts[index] = artifacts[index] with { Sha1 = resolved[i].Sha1, Sha512 = resolved[i].Sha512 };
            }
        }
    }

    private async Task<(string? Sha1, string? Sha512)> TryFetchMavenChecksumsAsync(
        Uri artifactUri,
        List<Exception>? failures,
        CancellationToken cancellationToken)
    {
        foreach (var (extension, hexLength) in new[] { ("sha512", 128), ("sha1", 40) })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // The download may use a mirror, but the expected digest comes from upstream.
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{artifactUri.AbsoluteUri}.{extension}");
                req.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
                req.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [artifactUri.IdnHost]);

                using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, attemptTimeout.Token);
                resp.EnsureSuccessStatusCode();
                await resp.Content.LoadIntoBufferAsync(4096, attemptTimeout.Token);
                var checksumText = await resp.Content.ReadAsStringAsync(attemptTimeout.Token);
                var digest = checksumText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (digest is null || digest.Length != hexLength || !digest.All(Uri.IsHexDigit))
                {
                    throw new InvalidDataException($"The {extension} endpoint did not return a {hexLength}-digit hexadecimal checksum.");
                }

                var checksum = digest.ToLowerInvariant();
                return extension == "sha512" ? (null, checksum) : (checksum, null);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                failures?.Add(exception);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return default;
    }

    private static void ValidateInstallerJarStructure(string installerPath, MinecraftLoaderType loaderType)
    {
        try
        {
            using var archive = ZipFile.OpenRead(installerPath);
            var hasInstallProfile = archive.GetEntry("install_profile.json") is not null;
            if (!hasInstallProfile)
            {
                throw new InvalidDataException($"The downloaded {loaderType} installer archive is missing install_profile.json.");
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidDataException($"The downloaded {loaderType} installer archive is corrupted.", exception);
        }
    }

    private async Task<(int ExitCode, string Details)> RunForgeFamilyInstallerAsync(
        string javaExecutablePath,
        string installerPath,
        string gameDirectory,
        bool offline,
        byte[]? installProfileOverlay,
        string? mirrorUrl,
        Action<string> reportLine,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = javaExecutablePath,
            WorkingDirectory = gameDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-Djava.awt.headless=true");
        startInfo.ArgumentList.Add("-Dsun.net.client.defaultConnectTimeout=10000");
        startInfo.ArgumentList.Add("-Dsun.net.client.defaultReadTimeout=30000");
        if (!offline)
        {
            AddInstallerProxyJvmArgs(startInfo.ArgumentList, _networkRuntimeOptions?.ProxyAddress);
        }

        string? profileResources = null;
        try
        {
            if (installProfileOverlay is not null)
            {
                // The verified mapping already exists at the processor output path.
                // Put the derived profile first on the classpath without rewriting the signed JAR.
                profileResources = Path.GetTempFileName();
                using (var resources = ZipFile.Open(profileResources, ZipArchiveMode.Update))
                {
                    var entry = resources.CreateEntry(ForgeFamilyOfflineInputs.ProfileEntryName);
                    await using var stream = entry.Open();
                    await stream.WriteAsync(installProfileOverlay, cancellationToken);
                }

                startInfo.ArgumentList.Add("-cp");
                startInfo.ArgumentList.Add($"{profileResources}{Path.PathSeparator}{installerPath}");
                startInfo.ArgumentList.Add(ForgeFamilyOfflineInputs.MainClass);
            }
            else
            {
                startInfo.ArgumentList.Add("-jar");
                startInfo.ArgumentList.Add(installerPath);
            }

            startInfo.ArgumentList.Add("--installClient");
            startInfo.ArgumentList.Add(gameDirectory);
            if (offline)
            {
                startInfo.ArgumentList.Add("--offline");
            }
            else if (!string.IsNullOrWhiteSpace(mirrorUrl))
            {
                startInfo.ArgumentList.Add("--mirror");
                startInfo.ArgumentList.Add(mirrorUrl);
            }

            return await ForgeFamilyInstallerProcess.RunAsync(startInfo, reportLine, cancellationToken);
        }
        finally
        {
            if (profileResources is not null)
            {
                try { File.Delete(profileResources); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void AddInstallerProxyJvmArgs(IList<string> args, string? proxyAddress)
    {
        if (string.IsNullOrWhiteSpace(proxyAddress) ||
            string.Equals(proxyAddress, ProxyAddressHelper.DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!Uri.TryCreate(proxyAddress, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host) || uri.Port <= 0)
        {
            return;
        }

        if (uri.Scheme is "http" or "https")
        {
            args.Add($"-Dhttp.proxyHost={uri.Host}");
            args.Add($"-Dhttp.proxyPort={uri.Port}");
            args.Add($"-Dhttps.proxyHost={uri.Host}");
            args.Add($"-Dhttps.proxyPort={uri.Port}");
        }
        else if (uri.Scheme is "socks5" or "socks4" or "socks4a")
        {
            args.Add($"-DsocksProxyHost={uri.Host}");
            args.Add($"-DsocksProxyPort={uri.Port}");
        }
    }

    internal static bool HasInstalledForgeFamilyArtifacts(
        string dataDirectory,
        string gameDirectory,
        MojangVersionMetadata installedProfile,
        MinecraftLoaderType loaderType,
        string minecraftVersionId,
        string loaderVersion)
    {
        // 1. Legacy Forge (1.7–1.16) produces versions/<id>/<id>.jar.
        var installedJarPath = FindLoaderClientJar(gameDirectory, installedProfile.Id);
        if (File.Exists(installedJarPath))
        {
            return true;
        }

        var instanceLibraries = Path.Combine(gameDirectory, "libraries");
        var sharedLibraries = Path.Combine(dataDirectory, "shared", "libraries");
        var instanceRoot = Path.GetFullPath(instanceLibraries) + Path.DirectorySeparatorChar;
        var sharedRoot = Path.GetFullPath(sharedLibraries) + Path.DirectorySeparatorChar;

        // 2. Profiles that explicitly reference net.minecraftforge:forge:* or net.neoforged:neoforge:* in libraries.
        foreach (var library in installedProfile.Libraries.Where(library =>
                     library.Name.StartsWith("net.minecraftforge:forge:", StringComparison.OrdinalIgnoreCase) ||
                     library.Name.StartsWith("net.neoforged:neoforge:", StringComparison.OrdinalIgnoreCase) ||
                     library.Name.StartsWith("net.neoforged:forge:", StringComparison.OrdinalIgnoreCase)))
        {
            var relativePath = library.Downloads?.Artifact?.Path ?? BuildMavenPath(library.Name);
            var instanceLibraryPath = Path.GetFullPath(relativePath, instanceLibraries);
            var sharedLibraryPath = Path.GetFullPath(relativePath, sharedLibraries);
            if ((instanceLibraryPath.StartsWith(instanceRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(instanceLibraryPath)) ||
                (sharedLibraryPath.StartsWith(sharedRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(sharedLibraryPath)))
            {
                return true;
            }
        }

        // 3. Modern Forge (1.17+) and all NeoForge versions run processor pipelines that emit
        //    patched *-client.jar / *-universal.jar under game/libraries/ instead of versions/<id>/<id>.jar.
        var candidateLoaderDirs = loaderType == MinecraftLoaderType.Forge
            ? new[]
            {
                Path.Combine(instanceLibraries, "net", "minecraftforge", "forge", $"{minecraftVersionId}-{loaderVersion}"),
                Path.Combine(instanceLibraries, "net", "minecraftforge", "forge", loaderVersion)
            }
            : new[]
            {
                Path.Combine(instanceLibraries, "net", "neoforged", "neoforge", loaderVersion),
                Path.Combine(instanceLibraries, "net", "neoforged", "forge", loaderVersion),
                Path.Combine(instanceLibraries, "net", "neoforged", "forge", $"{minecraftVersionId}-{loaderVersion}")
            };

        foreach (var dir in candidateLoaderDirs)
        {
            if (Directory.Exists(dir) &&
                Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly)
                    .Any(path => new FileInfo(path).Length > 0))
            {
                return true;
            }
        }

        // 4. Modern BootstrapLauncher / ModLauncher profile with patched net/minecraft/client/*-srg.jar or *-extra.jar.
        var isModernBootstrap = installedProfile.MainClass?.Contains("bootstraplauncher", StringComparison.OrdinalIgnoreCase) == true ||
                                installedProfile.MainClass?.Contains("modlauncher", StringComparison.OrdinalIgnoreCase) == true;
        if (isModernBootstrap)
        {
            var patchedClientRoot = Path.Combine(instanceLibraries, "net", "minecraft", "client");
            if (Directory.Exists(patchedClientRoot) &&
                Directory.EnumerateFiles(patchedClientRoot, "*.jar", SearchOption.AllDirectories)
                    .Any(path => (path.EndsWith("-srg.jar", StringComparison.OrdinalIgnoreCase) ||
                                  path.EndsWith("-extra.jar", StringComparison.OrdinalIgnoreCase)) &&
                                 new FileInfo(path).Length > 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEmbeddedLegacyForgeProfile(MojangVersionMetadata profile, string minecraftVersionId, string loaderVersion) =>
        profile.Id.Equals($"{minecraftVersionId}-Forge{loaderVersion}", StringComparison.OrdinalIgnoreCase) &&
        profile.Libraries.Any(library => library.Name.Equals(
            $"net.minecraftforge:forge:{minecraftVersionId}-{loaderVersion}", StringComparison.OrdinalIgnoreCase));

    private static string BuildInstallerUrl(MinecraftLoaderType loaderType, string minecraftVersionId, string loaderVersion) => loaderType switch
    {
        MinecraftLoaderType.Forge => $"https://maven.minecraftforge.net/net/minecraftforge/forge/{minecraftVersionId}-{loaderVersion}/forge-{minecraftVersionId}-{loaderVersion}-installer.jar",
        MinecraftLoaderType.NeoForge when minecraftVersionId == "1.20.1" =>
            BuildLegacyNeoForgeInstallerUrl(loaderVersion),
        MinecraftLoaderType.NeoForge => $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar",
        _ => throw new ArgumentOutOfRangeException(nameof(loaderType))
    };

    internal static string NormalizeLegacyNeoForgeVersion(string loaderVersion)
    {
        const string prefix = "1.20.1-";
        return loaderVersion.StartsWith(prefix + "forge-", StringComparison.Ordinal)
            ? loaderVersion[(prefix.Length + "forge-".Length)..]
            : loaderVersion.StartsWith(prefix, StringComparison.Ordinal) ? loaderVersion[prefix.Length..] : loaderVersion;
    }

    private static string BuildLegacyNeoForgeInstallerUrl(string loaderVersion)
    {
        var coordinate = $"1.20.1-{NormalizeLegacyNeoForgeVersion(loaderVersion)}";
        return $"https://maven.neoforged.net/releases/net/neoforged/forge/{coordinate}/forge-{coordinate}-installer.jar";
    }

    private static MojangVersionMetadata FindInstalledLoaderProfile(
        string instanceDirectory,
        MinecraftLoaderType loaderType,
        string loaderVersion,
        string minecraftVersionId)
    {
        var versionsDirectory = Path.Combine(instanceDirectory, "versions");
        foreach (var profilePath in Directory.EnumerateFiles(versionsDirectory, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var json = File.ReadAllBytes(profilePath);
                var profile = MojangMetadataClient.DeserializeForgeFamilyProfile(json, loaderType, loaderVersion, minecraftVersionId);
                if (string.Equals(Path.GetFileNameWithoutExtension(profilePath), profile.Id, StringComparison.Ordinal))
                {
                    return profile;
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
            {
                // Other installed versions are not candidates for the selected loader profile.
            }
        }

        throw new InvalidDataException($"The official installer did not generate a {loaderType} profile for Minecraft {minecraftVersionId} / {loaderVersion}.");
    }

    private static string FindLoaderClientJar(string gameDirectory, string profileId) =>
        Path.Combine(gameDirectory, "versions", profileId, $"{profileId}.jar");

    private void AddLibraryArtifacts(
        IEnumerable<MojangLibrary> libraries,
        List<InstallArtifact> artifacts,
        List<InstallArtifact> nativeArtifacts,
        string instanceDirectoryName)
    {
        var libraryRoot = Path.Combine("instances", InstanceDirectoryName.Validate(instanceDirectoryName), "game", "libraries");
        foreach (var library in libraries)
        {
            if (!IsAllowedOnWindows(library.Rules))
            {
                continue;
            }

            if (library.Downloads?.Artifact is { } artifact)
            {
                var relativePath = artifact.Path ?? BuildMavenPath(library.Name);
                var targetRelativePath = Path.Combine(libraryRoot, relativePath);
                if (string.IsNullOrWhiteSpace(artifact.Url) && string.IsNullOrWhiteSpace(library.Url))
                {
                    // Modern Forge/NeoForge installers emit locally patched jars with an empty download URL.
                    var existingLocalPath = Path.GetFullPath(targetRelativePath, _dataDirectory);
                    if (File.Exists(existingLocalPath))
                    {
                        continue;
                    }
                }

                artifacts.Add(ToArtifact(WithResolvedUrl(artifact, library.Url, relativePath), targetRelativePath));
            }
            else if (library.Downloads is null)
            {
                var relativePath = BuildMavenPath(library.Name);
                var legacyUrl = BuildLegacyLibraryUrl(library.Url, relativePath);
                artifacts.Add(new InstallArtifact(
                    Path.Combine(libraryRoot, relativePath),
                    legacyUrl,
                    Sha1: library.Sha1,
                    Size: library.Size));
            }

            var nativeClassifier = GetWindowsNativeClassifier(library.Natives);
            if (nativeClassifier is not null && library.Downloads?.Classifiers?.TryGetValue(nativeClassifier, out var nativeArtifact) == true)
            {
                var relativePath = nativeArtifact.Path ?? BuildMavenPath(library.Name, nativeClassifier);
                var exclusions = library.Extract?.Exclude ?? [];
                var installArtifact = ToArtifact(WithResolvedUrl(nativeArtifact, library.Url, relativePath), Path.Combine(libraryRoot, relativePath), exclusions);
                artifacts.Add(installArtifact);
                nativeArtifacts.Add(installArtifact);
            }
            else if (nativeClassifier is not null && library.Downloads is null)
            {
                var relativePath = BuildMavenPath(library.Name, nativeClassifier);
                var installArtifact = new InstallArtifact(
                    Path.Combine(libraryRoot, relativePath),
                    BuildLegacyLibraryUrl(library.Url, relativePath),
                    Sha1: null,
                    Size: null,
                    library.Extract?.Exclude ?? []);
                artifacts.Add(installArtifact);
                nativeArtifacts.Add(installArtifact);
            }
        }
    }

    internal static MojangVersionMetadata MergeLoaderProfile(
        MojangVersionMetadata vanilla,
        MojangVersionMetadata loader,
        MinecraftLoaderType loaderType)
    {
        if (!string.Equals(loader.InheritsFrom, vanilla.Id, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{loaderType}'s profile does not inherit from Minecraft {vanilla.Id}.");
        }

        if (string.IsNullOrWhiteSpace(loader.MainClass))
        {
            throw new InvalidDataException($"{loaderType}'s launcher profile does not specify a main class.");
        }

        return new MojangVersionMetadata
        {
            Id = vanilla.Id,
            Assets = vanilla.Assets,
            AssetIndex = vanilla.AssetIndex,
            Downloads = vanilla.Downloads,
            Libraries = [.. vanilla.Libraries, .. loader.Libraries],
            Logging = vanilla.Logging,
            JavaVersion = MojangJavaRuntimeManager.SelectRequiredJavaVersion(vanilla.JavaVersion, loader.JavaVersion),
            MainClass = loader.MainClass,
            Arguments = vanilla.Arguments,
            MinecraftArguments = string.IsNullOrWhiteSpace(loader.MinecraftArguments)
                ? vanilla.MinecraftArguments
                : loader.MinecraftArguments,
            VersionType = vanilla.VersionType
        };
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private static InstallArtifact ToArtifact(DownloadArtifact artifact, string relativePath, IReadOnlyList<string>? nativeExclusions = null)
    {
        if (string.IsNullOrWhiteSpace(artifact.Url))
        {
            throw new InvalidDataException($"The official metadata did not provide a URL for {relativePath}.");
        }

        return new InstallArtifact(relativePath, artifact.Url, artifact.Sha1, artifact.Size, nativeExclusions);
    }

    private static DownloadArtifact WithResolvedUrl(DownloadArtifact artifact, string? baseUrl, string relativePath)
    {
        if (!string.IsNullOrWhiteSpace(artifact.Url))
        {
            return artifact;
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidDataException($"The official metadata did not provide a library URL for {relativePath}.");
        }

        return new DownloadArtifactProxy(artifact, $"{baseUrl.TrimEnd('/')}/{relativePath.Replace('\\', '/')}").ToArtifact();
    }

    internal static bool IsAllowedOnWindows(
        System.Text.Json.JsonElement rules,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        if (rules.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null)
        {
            return true;
        }

        if (rules.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return false;
        }

        var allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (!RuleMatchesWindows(rule, features))
            {
                continue;
            }

            allowed = string.Equals(rule.TryGetProperty("action", out var action) ? action.GetString() : null, "allow", StringComparison.OrdinalIgnoreCase);
        }

        return allowed;
    }

    private static bool RuleMatchesWindows(System.Text.Json.JsonElement rule, IReadOnlyDictionary<string, bool>? features)
    {
        if (rule.TryGetProperty("os", out var operatingSystem) && operatingSystem.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (operatingSystem.TryGetProperty("name", out var name) &&
                !string.Equals(name.GetString(), "windows", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (operatingSystem.TryGetProperty("arch", out var arch))
            {
                var expression = arch.GetString();
                if (!string.IsNullOrWhiteSpace(expression) && !MatchesArchitecture(expression, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture))
                {
                    return false;
                }
            }

            if (operatingSystem.TryGetProperty("version", out var version))
            {
                var expression = version.GetString();
                if (!string.IsNullOrWhiteSpace(expression) && !Regex.IsMatch(Environment.OSVersion.Version.ToString(), expression, RegexOptions.CultureInvariant))
                {
                    return false;
                }
            }
        }

        if (rule.TryGetProperty("features", out var requiredFeatures) && requiredFeatures.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var feature in requiredFeatures.EnumerateObject())
            {
                if (feature.Value.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                {
                    return false;
                }

                var expected = feature.Value.GetBoolean();
                var actual = features is not null && features.TryGetValue(feature.Name, out var enabled) && enabled;
                if (actual != expected)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static bool MatchesArchitecture(string ruleArch, System.Runtime.InteropServices.Architecture osArch)
    {
        var normalized = ruleArch.Trim().TrimStart('^').TrimEnd('$');
        return osArch switch
        {
            System.Runtime.InteropServices.Architecture.X86 =>
                string.Equals(normalized, "x86", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "i386", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "i686", StringComparison.OrdinalIgnoreCase),
            System.Runtime.InteropServices.Architecture.Arm64 =>
                string.Equals(normalized, "arm64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "aarch64", StringComparison.OrdinalIgnoreCase),
            _ =>
                string.Equals(normalized, "x86_64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "amd64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "x64", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string? GetWindowsNativeClassifier(IReadOnlyDictionary<string, string>? natives)
    {
        if (natives is null || !natives.TryGetValue("windows", out var classifier))
        {
            return null;
        }

        var architecture = Environment.Is64BitOperatingSystem ? "64" : "32";
        return classifier.Replace("${arch}", architecture, StringComparison.Ordinal);
    }

    internal static string BuildMavenPath(string coordinate, string? classifier = null)
    {
        var versionAndExtension = coordinate.Split('@', 2);
        var extension = versionAndExtension.Length == 2 ? versionAndExtension[1] : "jar";
        var parts = versionAndExtension[0].Split(':');
        if (parts.Length is < 3 or > 4)
        {
            throw new InvalidDataException($"The library coordinate '{coordinate}' is invalid.");
        }

        var resolvedClassifier = classifier ?? (parts.Length == 4 ? parts[3] : null);
        var fileName = $"{parts[1]}-{parts[2]}{(string.IsNullOrWhiteSpace(resolvedClassifier) ? string.Empty : $"-{resolvedClassifier}")}.{extension}";
        return Path.Combine(parts[0].Replace('.', Path.DirectorySeparatorChar), parts[1], parts[2], fileName);
    }

    private static string BuildLegacyLibraryUrl(string? baseUrl, string relativePath)
    {
        var repository = string.IsNullOrWhiteSpace(baseUrl) ? "https://libraries.minecraft.net/" : baseUrl;
        return $"{repository.TrimEnd('/')}/{relativePath.Replace('\\', '/')}";
    }

    private static string GetSafeSegment(string value)
    {
        if (value.Length == 0 || value.Any(character =>
                !char.IsLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new InvalidDataException("The official metadata contained an invalid version or asset ID.");
        }

        return value;
    }

    private static void ExtractNatives(string archivePath, string targetDirectory, IReadOnlyList<string> exclusions, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entryPath = entry.FullName.Replace('\\', '/');
            if (entryPath.Length == 0 || entryPath.EndsWith('/') ||
                entryPath.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) ||
                exclusions.Any(exclusion => entryPath.StartsWith(exclusion.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(entryPath.Replace('/', Path.DirectorySeparatorChar), targetDirectory);
            var targetPrefix = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!destinationPath.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A native archive attempted to write outside its extraction directory.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    private sealed class DownloadArtifactProxy(DownloadArtifact source, string url)
    {
        public DownloadArtifact ToArtifact() => new()
        {
            Id = source.Id,
            Url = url,
            Sha1 = source.Sha1,
            Size = source.Size,
            TotalSize = source.TotalSize,
            Path = source.Path
        };
    }
}

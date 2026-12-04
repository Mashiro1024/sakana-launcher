using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Application;

public sealed partial class LauncherService
{
    private const string InstanceArchiveManifestFileName = "sakana-instance.json";
    private const int InstanceArchiveSchemaVersion = 1;
    private const long MaxInstanceArchiveUncompressedBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxInstanceArchiveEntries = 50_000;

    public IReadOnlyList<LauncherDownloadTask> GetDownloadTasks() => _downloadTaskRegistry.GetAll();

    public DownloadTelemetrySnapshot GetDownloadTelemetry() =>
        downloadConcurrencyOptions?.GetTelemetrySnapshot()
        ?? new DownloadTelemetrySnapshot(0, 0, LauncherSettings.Default.MaxConcurrentDownloads, 0);

    public void ClearCompletedDownloadTasks() => _downloadTaskRegistry.ClearCompleted();

    public void CancelDownloadTask(Guid taskId) => _downloadTaskRegistry.TryCancelTask(taskId, CancelInstall);

    public Task SaveNetworkSettingsAsync(
        DownloadSourcePreference downloadSource,
        string proxyAddress,
        CancellationToken cancellationToken = default) =>
        SaveNetworkSettingsAsync(
            downloadSource,
            proxyAddress,
            proxyUsername: null,
            proxyPassword: null,
            clearProxyCredentials: false,
            cancellationToken: cancellationToken);

    public async Task SaveNetworkSettingsAsync(
        DownloadSourcePreference downloadSource,
        string proxyAddress,
        string? proxyUsername,
        string? proxyPassword,
        bool clearProxyCredentials = false,
        CancellationToken cancellationToken = default)
    {
        var (sanitizedProxy, embeddedCreds) = ProxyAddressHelper.SplitAndSanitize(proxyAddress);

        ProxyCredentials? effectiveCredentials = null;
        if (proxyCredentialStore is not null)
        {
            if (sanitizedProxy.Length == 0 || clearProxyCredentials)
            {
                await proxyCredentialStore.ClearAsync(cancellationToken);
                effectiveCredentials = null;
            }
            else if (embeddedCreds is not null)
            {
                await proxyCredentialStore.WriteAsync(embeddedCreds, cancellationToken);
                effectiveCredentials = embeddedCreds;
            }
            else if (proxyUsername is not null || proxyPassword is not null)
            {
                var trimmedUser = proxyUsername?.Trim() ?? string.Empty;
                var rawPassword = proxyPassword ?? string.Empty;
                if (trimmedUser.Length == 0 && rawPassword.Length == 0)
                {
                    // Preserve existing credentials only if caller passed null (not explicitly cleared);
                    // explicit empty strings clear credentials.
                    await proxyCredentialStore.ClearAsync(cancellationToken);
                    effectiveCredentials = null;
                }
                else
                {
                    var existing = await proxyCredentialStore.ReadAsync(cancellationToken);
                    var finalPassword = rawPassword.Length > 0 ? rawPassword : (existing?.Password ?? string.Empty);
                    effectiveCredentials = new ProxyCredentials(trimmedUser, finalPassword);
                    await proxyCredentialStore.WriteAsync(effectiveCredentials, cancellationToken);
                }
            }
            else
            {
                effectiveCredentials = await proxyCredentialStore.ReadAsync(cancellationToken);
            }
        }
        else if (embeddedCreds is not null)
        {
            effectiveCredentials = embeddedCreds;
        }

        await store.UpdateSettingsAsync(
            settings => settings with { DownloadSource = downloadSource, ProxyAddress = sanitizedProxy },
            cancellationToken);

        if (networkRuntimeOptions is not null)
        {
            networkRuntimeOptions.DownloadSource = downloadSource;
            networkRuntimeOptions.ProxyAddress = sanitizedProxy;
            networkRuntimeOptions.SetProxyCredentials(effectiveCredentials);
        }
    }

    public async Task<ProxyCredentialStatus> GetProxyCredentialStatusAsync(CancellationToken cancellationToken = default)
    {
        if (proxyCredentialStore is null)
        {
            return new ProxyCredentialStatus(false, string.Empty);
        }

        var creds = await proxyCredentialStore.ReadAsync(cancellationToken);
        return creds is null
            ? new ProxyCredentialStatus(false, string.Empty)
            : new ProxyCredentialStatus(true, creds.Username);
    }

    private async Task MigrateAndLoadProxyCredentialsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await store.GetSettingsAsync(cancellationToken);
            ProxyCredentials? activeCreds = proxyCredentialStore is not null
                ? await proxyCredentialStore.ReadAsync(cancellationToken)
                : null;

            if (!string.IsNullOrWhiteSpace(settings.ProxyAddress))
            {
                try
                {
                    var (sanitized, embedded) = ProxyAddressHelper.SplitAndSanitize(settings.ProxyAddress);
                    if (embedded is not null)
                    {
                        if (proxyCredentialStore is not null)
                        {
                            await proxyCredentialStore.WriteAsync(embedded, cancellationToken);
                        }

                        activeCreds = embedded;
                        await store.UpdateSettingsAsync(current => current with { ProxyAddress = sanitized }, cancellationToken);
                        settings = settings with { ProxyAddress = sanitized };
                    }
                }
                catch
                {
                    // Ignore malformed legacy proxy string during startup.
                }
            }

            if (networkRuntimeOptions is not null)
            {
                networkRuntimeOptions.DownloadSource = settings.DownloadSource;
                networkRuntimeOptions.ProxyAddress = settings.ProxyAddress;
                networkRuntimeOptions.SetProxyCredentials(activeCreds);
            }
        }
        catch (Exception exception)
        {
            await TryLogErrorAsync("network.proxy_credential_init_failed", "Could not initialize encrypted proxy credentials.", exception);
        }
    }

    public async Task SaveAfterLaunchBehaviorAsync(
        AfterLaunchBehavior behavior,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(behavior))
        {
            throw new ArgumentOutOfRangeException(nameof(behavior));
        }

        await store.UpdateSettingsAsync(settings => settings with { AfterLaunchBehavior = behavior }, cancellationToken);
    }

    public Task<IReadOnlyList<MinecraftGameVersion>> GetGameVersionsAsync(
        bool includeSnapshots = false,
        bool includeHistorical = false,
        CancellationToken cancellationToken = default) =>
        versionCatalog.GetVersionsAsync(includeSnapshots, includeHistorical, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, InstancePlaytimeStats>> GetInstancePlaytimeStatsAsync(
        CancellationToken cancellationToken = default) =>
        store.GetPlaytimeStatsAsync(cancellationToken);

    public async Task<InstanceProfile> UpdateProfileVersionAndLoaderAsync(
        Guid profileId,
        string versionId,
        MinecraftLoaderType loaderType,
        string? loaderVersion,
        CancellationToken cancellationToken = default)
    {
        ReserveContentChanges(profileId);
        try
        {
            using var installationLease = InstanceInstallationLease.TryAcquire(store.DataDirectory, profileId)
                ?? throw new InvalidOperationException("请先停止游戏并等待其他操作完成后再更改游戏版本或加载器。");
            var existing = await store.GetProfileAsync(profileId, cancellationToken)
                ?? throw new KeyNotFoundException("找不到所选的实例配置。");
            if (_activeLaunches.ContainsKey(profileId) || _activeInstalls.ContainsKey(profileId))
            {
                throw new InvalidOperationException("请先停止游戏并等待其他操作完成后再更改游戏版本或加载器。");
            }

            var normalizedVersion = NormalizeRequired(versionId, "Minecraft 版本", 80);
            if (normalizedVersion.Any(character =>
                    !char.IsLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
            {
                throw new ArgumentException("Minecraft 版本号包含不支持的字符。", nameof(versionId));
            }

            if (!Enum.IsDefined(loaderType))
            {
                throw new ArgumentOutOfRangeException(nameof(loaderType));
            }

            string? normalizedLoaderVersion = null;
            if (loaderType is MinecraftLoaderType.Fabric or MinecraftLoaderType.Quilt or MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge)
            {
                var loaderName = loaderType.ToString();
                normalizedLoaderVersion = NormalizeRequired(loaderVersion ?? string.Empty, $"{loaderName} 加载器版本", 100);
                if (normalizedLoaderVersion.Any(character =>
                        !char.IsLetterOrDigit(character) && character is not '.' and not '_' and not '-' and not '+'))
                {
                    throw new ArgumentException($"{loaderName} 加载器版本包含不支持的字符。", nameof(loaderVersion));
                }
            }

            await store.UpdateProfileVersionAndLoaderAsync(
                profileId,
                normalizedVersion,
                loaderType,
                normalizedLoaderVersion,
                cancellationToken);
            _downloadTaskRegistry.RemoveRecoveryTasksForProfile(profileId);

            var updated = await store.GetProfileAsync(profileId, cancellationToken)
                ?? existing with
                {
                    VersionId = normalizedVersion,
                    LoaderType = loaderType,
                    LoaderVersion = normalizedLoaderVersion,
                    State = InstanceProfileState.ProfileOnly,
                    LastError = null
                };
            WriteInstanceMetadataSidecar(updated, _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(updated)));
            return updated;
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public Task<bool> UninstallManagedJavaRuntimeAsync(
        string executablePath,
        CancellationToken cancellationToken = default) =>
        javaRuntimeCatalog.UninstallManagedRuntimeAsync(executablePath, cancellationToken);

    public Task<ModrinthProjectDetails> GetModrinthProjectDetailsAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        modrinthModCatalog.GetProjectDetailsAsync(projectId, cancellationToken);

    public async Task<ModrinthModIdentificationResult> IdentifyLocalModsOnModrinthAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        return await modrinthModCatalog.IdentifyLocalModsAsync(profile, cancellationToken);
    }

    public async Task<ModDependencyInstallResult> ResolveAndInstallMissingModDependenciesAsync(
        Guid profileId,
        IReadOnlyCollection<string> missingModIds,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await modrinthModCatalog.ResolveAndInstallMissingDependenciesAsync(profile, missingModIds, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<IReadOnlyList<ModrinthTrackedModInfo>> GetTrackedModrinthModsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken);
        if (profile is null)
        {
            return [];
        }

        return await modrinthModCatalog.GetTrackedInstalledModsAsync(profile, cancellationToken);
    }

    public async Task<string> ReadInstanceNotesAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("找不到所选的实例配置。");
        var dirName = _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(profile));
        var notesPath = Path.Combine(DataDirectory, "instances", dirName, "notes.txt");
        if (!File.Exists(notesPath))
        {
            return string.Empty;
        }

        var info = new FileInfo(notesPath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 256 * 1024)
        {
            return string.Empty;
        }

        return await File.ReadAllTextAsync(notesPath, cancellationToken);
    }

    public async Task SaveInstanceNotesAsync(
        Guid profileId,
        string notes,
        CancellationToken cancellationToken = default)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("找不到所选的实例配置。");
        var normalized = (notes ?? string.Empty).Replace("\r\n", "\n");
        if (normalized.Length > 32_768)
        {
            throw new ArgumentException("实例备注长度不能超过 32768 个字符。", nameof(notes));
        }

        var dirName = _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(profile));
        var instanceDir = Path.Combine(DataDirectory, "instances", dirName);
        Directory.CreateDirectory(instanceDir);
        var notesPath = Path.Combine(instanceDir, "notes.txt");
        if (string.IsNullOrWhiteSpace(normalized))
        {
            if (File.Exists(notesPath))
            {
                File.Delete(notesPath);
            }
        }
        else
        {
            await File.WriteAllTextAsync(notesPath, normalized, cancellationToken);
        }

        WriteInstanceMetadataSidecar(profile, dirName);
    }

    private void WriteInstanceMetadataSidecar(InstanceProfile profile, string directoryName)
    {
        try
        {
            var instanceDir = Path.Combine(DataDirectory, "instances", directoryName);
            Directory.CreateDirectory(instanceDir);
            var sidecarPath = Path.Combine(instanceDir, "instance.json");
            var payload = new
            {
                schemaVersion = 1,
                id = profile.Id,
                name = profile.Name,
                minecraftVersion = profile.VersionId,
                loaderType = profile.LoaderType.ToString(),
                loaderVersion = profile.LoaderVersion,
                gameDirectory = "game",
                createdAtUtc = profile.CreatedAtUtc
            };
            File.WriteAllText(sidecarPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Non-critical human-readable sidecar file; ignore IO failures.
        }
    }

    public async Task<IReadOnlyList<CrashReportSummary>> ListInstanceCrashReportsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("找不到所选的实例配置。");
        var instanceDirName = _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(profile));
        var crashDir = Path.GetFullPath(Path.Combine(DataDirectory, "instances", instanceDirName, "game", "crash-reports"));
        return await Task.Run<IReadOnlyList<CrashReportSummary>>(() =>
        {
            if (!Directory.Exists(crashDir))
            {
                return [];
            }

            try
            {
                if ((File.GetAttributes(crashDir) & FileAttributes.ReparsePoint) != 0)
                {
                    return [];
                }
            }
            catch (IOException)
            {
                return [];
            }

            var results = new List<CrashReportSummary>();
            foreach (var filePath in Directory.EnumerateFiles(crashDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(filePath);
                if (!ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    results.Add(new CrashReportSummary(
                        info.Name,
                        info.FullName,
                        new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                        info.Length));
                }
                catch (IOException)
                {
                }
            }

            return results
                .OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, cancellationToken);
    }

    public async Task<string> ReadInstanceCrashReportAsync(
        Guid profileId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var trimmed = fileName.Trim();
        if (trimmed != Path.GetFileName(trimmed) || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new ArgumentException("无效的崩溃报告文件名。", nameof(fileName));
        }

        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("找不到所选的实例配置。");
        var instanceDirName = _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(profile));
        var crashDir = Path.GetFullPath(Path.Combine(DataDirectory, "instances", instanceDirName, "game", "crash-reports"));
        var targetPath = Path.GetFullPath(Path.Combine(crashDir, trimmed));
        var prefix = crashDir.EndsWith(Path.DirectorySeparatorChar) ? crashDir : crashDir + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(targetPath))
        {
            throw new FileNotFoundException("找不到所选的崩溃报告文件。", trimmed);
        }

        var info = new FileInfo(targetPath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("不允许读取符号链接崩溃报告。");
        }

        const int maxBytes = 512 * 1024;
        await using var stream = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var buffer = new char[Math.Min(maxBytes, (int)Math.Min(info.Length + 1024, maxBytes))];
        var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        var text = SensitiveDataRedactor.Redact(new string(buffer, 0, read));
        if (info.Length > maxBytes)
        {
            text += "\r\n\r\n---（文件内容过长，已截断显示前 512 KB）---";
        }

        return text;
    }

    public Task<LocalStorageSummary> GetLocalStorageSummaryAsync(CancellationToken cancellationToken = default) =>
        LocalStorageMaintenanceService.GetSummaryAsync(DataDirectory, cancellationToken);

    public Task<LocalDataCleanupResult> CleanupLocalDataAsync(
        bool clearDownloadCache = true,
        bool clearOrphanPartFiles = true,
        bool clearOldLogs = true,
        CancellationToken cancellationToken = default)
    {
        if (IsDataDirectoryInUse)
        {
            throw new InvalidOperationException("当前有游戏进程、下载或实例操作正在运行，请等待完成后再执行清理。");
        }

        return LocalStorageMaintenanceService.CleanupAsync(
            DataDirectory,
            clearDownloadCache,
            clearOrphanPartFiles,
            clearOldLogs,
            cancellationToken);
    }

    public async Task<InstanceBackupExportResult> ExportInstanceArchiveAsync(
        Guid profileId,
        string destinationPath,
        InstanceCopyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var copyOptions = options ?? InstanceCopyOptions.All;
        ReserveContentChanges(profileId);
        var fullDestination = Path.GetFullPath(destinationPath.Trim());
        var tempArchivePath = $"{fullDestination}.{Guid.NewGuid():N}.tmp";

        try
        {
            var profile = await store.GetProfileAsync(profileId, cancellationToken)
                ?? throw new KeyNotFoundException("找不到所选的实例配置。");
            if (_activeLaunches.ContainsKey(profileId) || _activeInstalls.ContainsKey(profileId))
            {
                throw new InvalidOperationException("请先停止游戏并等待其他操作完成后再导出完整实例备份。");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);

            var instanceDirName = _instanceDirectoryNames.GetValueOrDefault(profileId, InstanceDirectoryName.ForProfile(profile));
            var instanceDir = Path.GetFullPath(Path.Combine(DataDirectory, "instances", instanceDirName));
            var gameDir = Path.Combine(instanceDir, "game");

            // Never export host-specific JVM flags or shell lifecycle hook commands in portable archives.
            var manifest = new PortableInstanceManifest(
                InstanceArchiveSchemaVersion,
                profile.Name,
                profile.VersionId,
                profile.LoaderType,
                profile.LoaderVersion,
                profile.UseAutomaticMemory,
                profile.MinMemoryMb,
                profile.MaxMemoryMb,
                string.Empty,
                profile.Fullscreen,
                profile.WindowWidth,
                profile.WindowHeight,
                profile.GroupName,
                profile.TagsJson,
                string.Empty,
                string.Empty);

            var filesIncluded = 0;
            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(tempArchivePath, ZipArchiveMode.Create);
                var manifestEntry = archive.CreateEntry(InstanceArchiveManifestFileName, CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open()))
                {
                    writer.Write(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                }

                if (Directory.Exists(gameDir))
                {
                    foreach (var filePath in LocalStorageMaintenanceService.EnumerateSafeFiles(gameDir, cancellationToken))
                    {
                        var relFromGame = Path.GetRelativePath(gameDir, filePath).Replace('\\', '/');
                        if (ShouldExcludeFromPortableBackup(relFromGame, copyOptions))
                        {
                            continue;
                        }

                        archive.CreateEntryFromFile(filePath, "game/" + relFromGame, CompressionLevel.Fastest);
                        filesIncluded++;
                    }
                }
            }, cancellationToken);

            File.Move(tempArchivePath, fullDestination, overwrite: true);
            var sizeBytes = new FileInfo(fullDestination).Length;
            return new InstanceBackupExportResult(fullDestination, filesIncluded, sizeBytes);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
            if (File.Exists(tempArchivePath))
            {
                try { File.Delete(tempArchivePath); } catch (IOException) { }
            }
        }
    }

    public Task<InstanceBackupDescription> InspectInstanceArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
            var fullPath = Path.GetFullPath(archivePath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("找不到所选的实例备份文件。", fullPath);
            }

            using var archive = ZipFile.OpenRead(fullPath);
            if (archive.Entries.Count > MaxInstanceArchiveEntries + 1)
            {
                throw new InvalidDataException("实例备份文件数量超过安全上限。");
            }

            var manifestEntry = archive.GetEntry(InstanceArchiveManifestFileName)
                ?? throw new InvalidDataException("此压缩包不是 Sakana 实例备份（缺少 sakana-instance.json 清单）。");
            ExternalArchiveAnalyzer.RejectArchiveLink(manifestEntry);
            PortableInstanceManifest manifest;
            using (var stream = ArchiveMetadataReader.Read(manifestEntry, 4 * 1024 * 1024))
            {
                manifest = JsonSerializer.Deserialize<PortableInstanceManifest>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("实例备份清单为空或格式无效。");
            }

            if (manifest.SchemaVersion != InstanceArchiveSchemaVersion || string.IsNullOrWhiteSpace(manifest.MinecraftVersion))
            {
                throw new InvalidDataException("实例备份清单版本不受支持或缺少 Minecraft 版本信息。");
            }

            int fileCount = 0;
            long uncompressedBytes = 0;
            bool hasWorlds = false, hasMods = false, hasResourcePacks = false, hasShaderPacks = false;

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExternalArchiveAnalyzer.RejectArchiveLink(entry);
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var normalized = entry.FullName.Replace('\\', '/');
                if (normalized.Equals(InstanceArchiveManifestFileName, StringComparison.OrdinalIgnoreCase)) continue;
                ValidateSafeArchiveEntryPath(normalized);

                if (entry.Length < 0 || entry.Length > MaxInstanceArchiveUncompressedBytes - uncompressedBytes)
                {
                    throw new InvalidDataException("实例备份文件数量或解压体积超过安全上限。");
                }

                fileCount++;
                uncompressedBytes += entry.Length;
                if (fileCount > MaxInstanceArchiveEntries)
                {
                    throw new InvalidDataException("实例备份文件数量或解压体积超过安全上限。");
                }

                if (normalized.StartsWith("game/saves/", StringComparison.OrdinalIgnoreCase)) hasWorlds = true;
                else if (normalized.StartsWith("game/mods/", StringComparison.OrdinalIgnoreCase)) hasMods = true;
                else if (normalized.StartsWith("game/resourcepacks/", StringComparison.OrdinalIgnoreCase)) hasResourcePacks = true;
                else if (normalized.StartsWith("game/shaderpacks/", StringComparison.OrdinalIgnoreCase)) hasShaderPacks = true;
            }

            return new InstanceBackupDescription(
                string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileNameWithoutExtension(fullPath) : manifest.Name.Trim(),
                manifest.MinecraftVersion.Trim(),
                manifest.LoaderType,
                string.IsNullOrWhiteSpace(manifest.LoaderVersion) ? null : manifest.LoaderVersion.Trim(),
                fileCount,
                uncompressedBytes,
                hasWorlds,
                hasMods,
                hasResourcePacks,
                hasShaderPacks);
        }, cancellationToken);

    public async Task<InstanceProfile> ImportInstanceArchiveAsync(
        string archivePath,
        string instanceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        var fullArchivePath = Path.GetFullPath(archivePath.Trim());
        var normalizedName = InstanceDirectoryName.ValidateNewName(NormalizeRequired(instanceName, "实例名称", 64));
        using var storageScope = ReserveStorageActivityScope();
        await EnsureUniqueProfileNameAsync(normalizedName, exceptProfileId: null, cancellationToken: cancellationToken);
        EnsureInstanceDirectoryAvailable(normalizedName);

        PortableInstanceManifest manifest;
        using (var archive = ZipFile.OpenRead(fullArchivePath))
        {
            if (archive.Entries.Count > MaxInstanceArchiveEntries + 1)
            {
                throw new InvalidDataException("实例备份文件数量超过安全上限。");
            }

            var manifestEntry = archive.GetEntry(InstanceArchiveManifestFileName)
                ?? throw new InvalidDataException("此压缩包不是 Sakana 实例备份。");
            ExternalArchiveAnalyzer.RejectArchiveLink(manifestEntry);
            using var stream = ArchiveMetadataReader.Read(manifestEntry, 4 * 1024 * 1024);
            manifest = JsonSerializer.Deserialize<PortableInstanceManifest>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("实例备份清单无效。");
        }

        if (manifest.SchemaVersion != InstanceArchiveSchemaVersion || string.IsNullOrWhiteSpace(manifest.MinecraftVersion))
        {
            throw new InvalidDataException("实例备份清单版本不受支持或缺少 Minecraft 版本信息。");
        }

        var instanceRoot = Path.GetFullPath(Path.Combine(DataDirectory, "instances"));
        Directory.CreateDirectory(instanceRoot);
        EnsureNotReparsePoint(instanceRoot);
        var destinationDir = Path.GetFullPath(Path.Combine(instanceRoot, normalizedName));
        EnsureSafeInstanceDirectory(instanceRoot, destinationDir);
        var stagingDir = Path.GetFullPath(Path.Combine(instanceRoot, $".staging-{Guid.NewGuid():N}"));

        var published = false;
        var profileSaved = false;
        try
        {
            Directory.CreateDirectory(stagingDir);
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(fullArchivePath);
                long extractedBytes = 0;
                int extractedCount = 0;
                var fullStagingPrefix = stagingDir.EndsWith(Path.DirectorySeparatorChar)
                    ? stagingDir
                    : stagingDir + Path.DirectorySeparatorChar;

                var copyBuffer = new byte[64 * 1024];
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ExternalArchiveAnalyzer.RejectArchiveLink(entry);
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var normalized = entry.FullName.Replace('\\', '/');
                    LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);
                    if (!normalized.StartsWith("game/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ExternalArchiveAnalyzer.ShouldExcludeGenericGameFile(normalized["game/".Length..])) continue;

                    extractedCount++;
                    if (extractedCount > MaxInstanceArchiveEntries)
                    {
                        throw new InvalidDataException("实例备份文件数量超过安全上限。");
                    }

                    var targetPath = Path.GetFullPath(Path.Combine(stagingDir, normalized.Replace('/', Path.DirectorySeparatorChar)));
                    if (!targetPath.StartsWith(fullStagingPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("实例备份包含越界文件路径。");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    using var sourceStream = entry.Open();
                    using var destStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                    int bytesRead;
                    while ((bytesRead = sourceStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        extractedBytes += bytesRead;
                        if (extractedBytes > MaxInstanceArchiveUncompressedBytes)
                        {
                            throw new InvalidDataException("实例备份实际解压体积超过安全上限。");
                        }

                        destStream.Write(copyBuffer, 0, bytesRead);
                    }
                }
            }, cancellationToken);

            var clampedMinMem = Math.Clamp(manifest.MinMemoryMb, MinimumMemoryLimitMb, MaximumMemoryLimitMb);
            var clampedMaxMem = Math.Clamp(manifest.MaxMemoryMb, clampedMinMem, MaximumMemoryLimitMb);
            var (groupName, tagsJson) = NormalizeImportedOrganization(manifest);
            var profile = (await CreateProfileRecordAsync(
                normalizedName,
                manifest.MinecraftVersion,
                manifest.LoaderType,
                manifest.LoaderVersion,
                modrinthPackPath: null,
                modrinthSelectedOptionalFilesJson: "[]",
                cancellationToken,
                validateLoaderAvailability: false)) with
            {
                UseAutomaticMemory = manifest.UseAutomaticMemory,
                MinMemoryMb = clampedMinMem,
                MaxMemoryMb = clampedMaxMem,
                CustomJavaArguments = string.Empty,
                Fullscreen = manifest.Fullscreen,
                WindowWidth = Math.Clamp(manifest.WindowWidth, 640, 16384),
                WindowHeight = Math.Clamp(manifest.WindowHeight, 480, 16384),
                UseGlobalLaunchSettings = false,
                GroupName = groupName,
                TagsJson = tagsJson,
                // Archive-provided launch commands and JVM arguments require local setup.
                PreLaunchCommand = string.Empty,
                PostExitCommand = string.Empty
            };

            EnsureInstanceDirectoryAvailable(normalizedName);
            Directory.Move(stagingDir, destinationDir);
            published = true;

            if (!await store.TryCreateProfileAsync(profile, cancellationToken))
            {
                throw new ProfileNameInUseException(normalizedName);
            }

            profileSaved = true;
            _instanceDirectoryNames[profile.Id] = normalizedName;
            WriteInstanceMetadataSidecar(profile, normalizedName);
            return profile;
        }
        catch
        {
            if (published && !profileSaved && Directory.Exists(destinationDir))
            {
                await Task.Run(() => DeleteDirectoryTreeWithoutFollowingLinks(destinationDir), CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                await Task.Run(() => DeleteDirectoryTreeWithoutFollowingLinks(stagingDir), CancellationToken.None);
            }
        }
    }

    private static (string? GroupName, string TagsJson) NormalizeImportedOrganization(PortableInstanceManifest manifest)
    {
        var group = manifest.GroupName?.Trim();
        if (group is not { Length: > 0 and <= 40 } || group.Any(char.IsControl))
        {
            group = null;
        }

        string?[]? tags;
        try
        {
            tags = string.IsNullOrWhiteSpace(manifest.TagsJson)
                ? null
                : JsonSerializer.Deserialize<string?[]>(manifest.TagsJson);
        }
        catch (JsonException)
        {
            tags = null;
        }

        var normalizedTags = (tags ?? [])
            .Select(tag => tag?.Trim())
            .Where(tag => tag is { Length: > 0 and <= 32 } && !tag.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20);
        return (group, JsonSerializer.Serialize(normalizedTags));
    }

    private void UpsertDownloadTask(LauncherDownloadTask task) => _downloadTaskRegistry.Upsert(task);

    public Task CheckpointDatabaseAsync(CancellationToken cancellationToken = default) =>
        store.CheckpointDatabaseAsync(cancellationToken);

    public bool IsDataDirectoryInUse =>
        !_activeInstalls.IsEmpty || _downloadTaskRegistry.HasActiveCancellations ||
        !_launchReservations.IsEmpty || !_contentReservations.IsEmpty ||
        !_deletingProfiles.IsEmpty || !_activeLaunches.IsEmpty ||
        Volatile.Read(ref _activeStorageOperations) > 0;

    private IDisposable ReserveStorageActivityScope()
    {
        TryReserveStorageActivity(() =>
        {
            Interlocked.Increment(ref _activeStorageOperations);
            return true;
        });
        return new StorageActivityScope(this);
    }

    private sealed class StorageActivityScope(LauncherService owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._activeStorageOperations);
            }
        }
    }

    public Task BackupDatabaseToAsync(string targetPath, CancellationToken cancellationToken = default) =>
        store.BackupDatabaseToAsync(targetPath, cancellationToken);

    public async Task RunDataDirectoryChangeAsync(Func<Task> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_storageActivityLock)
        {
            if (_changingDataDirectory || IsDataDirectoryInUse)
            {
                throw new InvalidOperationException("当前有游戏、下载或实例操作正在运行，请等待完成后再切换数据目录。");
            }

            _changingDataDirectory = true;
        }

        try
        {
            await change();
        }
        finally
        {
            lock (_storageActivityLock)
            {
                _changingDataDirectory = false;
            }
        }
    }

    private bool TryReserveStorageActivity(Func<bool> reserve)
    {
        lock (_storageActivityLock)
        {
            if (_changingDataDirectory)
            {
                throw new InvalidOperationException("正在切换数据目录，请等待操作完成。");
            }

            return reserve();
        }
    }

    private void RegisterDownloadTask(Guid taskId, CancellationTokenSource cancellation)
    {
        TryReserveStorageActivity(() =>
        {
            _downloadTaskRegistry.RegisterCancellation(taskId, cancellation);
            return true;
        });
    }

    private async Task RunLifecycleHookCommandAsync(
        InstanceProfile profile,
        MinecraftLaunchPlan plan,
        string commandTemplate,
        bool isPreLaunch,
        CancellationToken cancellationToken)
    {
        var instanceDir = Path.GetFullPath(Path.Combine(DataDirectory, "instances", InstanceDirectoryName.ForProfile(profile)));
        // Delayed expansion keeps substituted paths from becoming cmd.exe syntax.
        var usesPlaceholders = new[] { "$INST_NAME", "$INST_DIR", "$INST_MC_DIR", "$INST_JAVA", "$INST_VER" }
            .Any(variable => commandTemplate.Contains(variable, StringComparison.OrdinalIgnoreCase));
        var expanded = usesPlaceholders
            ? commandTemplate
                .Replace("!", "!SAKANA_HOOK_BANG!", StringComparison.Ordinal)
                .Replace("$INST_NAME", "!INST_NAME!", StringComparison.OrdinalIgnoreCase)
                .Replace("$INST_DIR", "!INST_DIR!", StringComparison.OrdinalIgnoreCase)
                .Replace("$INST_MC_DIR", "!INST_MC_DIR!", StringComparison.OrdinalIgnoreCase)
                .Replace("$INST_JAVA", "!INST_JAVA!", StringComparison.OrdinalIgnoreCase)
                .Replace("$INST_VER", "!INST_VER!", StringComparison.OrdinalIgnoreCase)
            : commandTemplate;

        var phaseLabel = isPreLaunch ? "Pre-launch" : "Post-exit";
        await EmitSyntheticOutputAsync(
            profile.Id,
            profile.VersionId,
            MinecraftOutputStream.StandardOutput,
            $"[Sakana {phaseLabel}] 执行命令：{SensitiveDataRedactor.Redact(commandTemplate, plan.SensitiveValues)}");

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /v:{(usesPlaceholders ? "on" : "off")} /s /c \"{expanded}\"",
            WorkingDirectory = Directory.Exists(plan.WorkingDirectory) ? plan.WorkingDirectory : instanceDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var (name, value) in plan.EnvironmentVariables)
        {
            startInfo.Environment[name] = value;
        }

        startInfo.Environment["SAKANA_HOOK_BANG"] = "!";
        startInfo.Environment["INST_NAME"] = profile.Name;
        startInfo.Environment["INST_DIR"] = instanceDir;
        startInfo.Environment["INST_MC_DIR"] = plan.WorkingDirectory;
        startInfo.Environment["INST_JAVA"] = plan.JavaExecutablePath;
        startInfo.Environment["INST_VER"] = profile.VersionId;

        cancellationToken.ThrowIfCancellationRequested();
        using var hookProcess = new Process { StartInfo = startInfo };
        if (!hookProcess.Start())
        {
            throw new InvalidOperationException($"{phaseLabel} 命令无法启动。");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

        using var outputCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var outputTask = Task.WhenAll(
            ReadHookOutputAsync(hookProcess.StandardOutput, outputCts.Token),
            ReadHookOutputAsync(hookProcess.StandardError, outputCts.Token));
        string[] output;
        try
        {
            await hookProcess.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            outputCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                output = await outputTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A descendant may still hold a copy of the hook process's pipe handles.
                output = [string.Empty, string.Empty];
            }
        }
        catch (OperationCanceledException)
        {
            outputCts.Cancel();
            if (!hookProcess.HasExited)
            {
                try { hookProcess.Kill(entireProcessTree: true); } catch { }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{phaseLabel} 命令执行超过 60 秒已超时终止。");
            }

            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var stdout = output[0];
        var stderr = output[1];
        foreach (var line in stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await EmitSyntheticOutputAsync(
                profile.Id,
                profile.VersionId,
                MinecraftOutputStream.StandardOutput,
                $"[{phaseLabel}] {SensitiveDataRedactor.Redact(line, plan.SensitiveValues)}");
        }

        foreach (var line in stderr.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await EmitSyntheticOutputAsync(
                profile.Id,
                profile.VersionId,
                MinecraftOutputStream.StandardError,
                $"[{phaseLabel}] {SensitiveDataRedactor.Redact(line, plan.SensitiveValues)}");
        }

        if (isPreLaunch && hookProcess.ExitCode != 0)
        {
            throw new InvalidOperationException($"启动前命令返回非零退出码（{hookProcess.ExitCode}），已取消启动 Minecraft。");
        }
    }

    private static async Task<string> ReadHookOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        const int maximumCharacters = 1024 * 1024 / sizeof(char);
        var output = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var complete = false;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                output.Append(buffer, 0, Math.Min(read, maximumCharacters - output.Length));
            }

            complete = output.Length < maximumCharacters;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        if (complete) return output.ToString();

        // Drop a clipped final line so a partial secret cannot evade redaction.
        var lastCompleteLine = output.ToString().LastIndexOf('\n');
        return lastCompleteLine < 0 ? string.Empty : output.ToString(0, lastCompleteLine + 1);
    }

    private async Task EmitSyntheticOutputAsync(Guid instanceId, string versionId, MinecraftOutputStream stream, string text)
    {
        var entry = new MinecraftGameProcessOutput(instanceId, versionId, new MinecraftProcessOutput(DateTimeOffset.UtcNow, stream, text));
        try
        {
            await PersistGameOutputAsync(entry).ConfigureAwait(false);
        }
        catch
        {
        }

        GameOutputReceived?.Invoke(entry);
    }

    private static bool ShouldExcludeFromPortableBackup(string relFromGame, InstanceCopyOptions options)
    {
        // Always omit proprietary Mojang core files, extracted natives, and transient logs/locks.
        if (IsPathOrChild(relFromGame, "versions") ||
            IsPathOrChild(relFromGame, "libraries") ||
            IsPathOrChild(relFromGame, "natives") ||
            IsPathOrChild(relFromGame, "logs") ||
            IsPathOrChild(relFromGame, "crash-reports") ||
            relFromGame.EndsWith("/session.lock", StringComparison.OrdinalIgnoreCase) ||
            relFromGame.Equals("session.lock", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ShouldSkipCopyEntry("game/" + relFromGame, isDirectory: false, options);
    }

    private static void ValidateSafeArchiveEntryPath(string normalizedPath) =>
        LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalizedPath);

    private sealed record PortableInstanceManifest(
        int SchemaVersion,
        string Name,
        string MinecraftVersion,
        MinecraftLoaderType LoaderType,
        string? LoaderVersion,
        bool UseAutomaticMemory,
        int MinMemoryMb,
        int MaxMemoryMb,
        string CustomJavaArguments,
        bool Fullscreen,
        int WindowWidth,
        int WindowHeight,
        string? GroupName,
        string TagsJson,
        string PreLaunchCommand,
        string PostExitCommand);
}

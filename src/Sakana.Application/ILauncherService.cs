using Sakana.Domain;

namespace Sakana.Application;

public interface ILauncherService
{
    string DataDirectory { get; }
    bool IsDataDirectoryInUse => false;

    event Action<InstallationProgress>? InstallationProgressChanged;
    event Action<MinecraftGameProcessStatus>? GameProcessStatusChanged;
    event Action<MinecraftGameProcessOutput>? GameOutputReceived;
    event Action<LauncherDownloadTask>? DownloadTaskChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<LauncherSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveThemeAsync(ThemePreference theme, CancellationToken cancellationToken = default);
    Task SaveAfterLaunchBehaviorAsync(AfterLaunchBehavior behavior, CancellationToken cancellationToken = default);
    Task SaveMaxConcurrentDownloadsAsync(int maxConcurrentDownloads, CancellationToken cancellationToken = default);
    Task SaveDownloadConcurrencyAsync(int maxConcurrentDownloads, int maxConnectionsPerFile, CancellationToken cancellationToken = default);
    Task SaveNetworkSettingsAsync(DownloadSourcePreference downloadSource, string proxyAddress, CancellationToken cancellationToken = default);
    Task SaveNetworkSettingsAsync(
        DownloadSourcePreference downloadSource,
        string proxyAddress,
        string? proxyUsername,
        string? proxyPassword,
        bool clearProxyCredentials = false,
        CancellationToken cancellationToken = default);
    Task<ProxyCredentialStatus> GetProxyCredentialStatusAsync(CancellationToken cancellationToken = default);
    Task SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings settings, CancellationToken cancellationToken = default);
    Task SaveLibraryViewPresetsAsync(IReadOnlyList<LibraryViewPreset> presets, CancellationToken cancellationToken = default);
    IReadOnlyList<LauncherDownloadTask> GetDownloadTasks();
    DownloadTelemetrySnapshot GetDownloadTelemetry();
    void ClearCompletedDownloadTasks();
    void CancelDownloadTask(Guid taskId);
    Task<LocalStorageSummary> GetLocalStorageSummaryAsync(CancellationToken cancellationToken = default);
    Task<LocalDataCleanupResult> CleanupLocalDataAsync(bool clearDownloadCache = true, bool clearOrphanPartFiles = true, bool clearOldLogs = true, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<JavaInstallation>> DetectJavaInstallationsAsync(CancellationToken cancellationToken = default);
    Task<JavaInstallation> InstallJavaRuntimeAsync(
        int majorVersion,
        IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<bool> UninstallManagedJavaRuntimeAsync(
        string executablePath,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<InstanceProfile>> ListProfilesAsync(CancellationToken cancellationToken = default);
    Task<InstanceProfile> DuplicateProfileAsync(
        Guid profileId,
        string name,
        IProgress<InstanceCopyProgress>? progress = null,
        CancellationToken cancellationToken = default,
        InstanceCopyOptions? options = null);
    Task<InstanceBackupExportResult> ExportInstanceArchiveAsync(
        Guid profileId,
        string destinationPath,
        InstanceCopyOptions? options = null,
        CancellationToken cancellationToken = default);
    Task<InstanceBackupDescription> InspectInstanceArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> ImportInstanceArchiveAsync(
        string archivePath,
        string instanceName,
        CancellationToken cancellationToken = default);
    Task<LocalArchiveFormat> DetectLocalArchiveFormatAsync(
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<GenericModpackArchiveDescription> InspectGenericModpackArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> ImportGenericModpackArchiveAsync(
        string archivePath,
        string instanceName,
        string minecraftVersion,
        MinecraftLoaderType loaderType,
        string? loaderVersion,
        CancellationToken cancellationToken = default);
    Task<PrismArchiveDescription> InspectPrismArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> ImportPrismArchiveAsync(
        string archivePath,
        string instanceName,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ExternalMinecraftVersionCandidate>> ScanExternalMinecraftDirectoryAsync(
        string minecraftRootDirectory,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> ImportExternalMinecraftVersionAsync(
        ExternalMinecraftVersionCandidate candidate,
        string instanceName,
        bool copyWorlds = true,
        bool copyMods = true,
        bool copyConfigAndPacks = true,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> RenameProfileAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task<InstanceProfile> SetInstanceOrganizationAsync(Guid profileId, string? groupName, IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default);
    Task<InstanceProfile> SetProfileIconAsync(Guid profileId, string? iconSourcePath, CancellationToken cancellationToken = default);
    Task<InstanceProfile> UpdateProfileVersionAndLoaderAsync(Guid profileId, string versionId, MinecraftLoaderType loaderType, string? loaderVersion, CancellationToken cancellationToken = default);
    Task<bool> DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftLaunchHistoryEntry>> GetLaunchHistoryAsync(int limit = 20, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, InstancePlaytimeStats>> GetInstancePlaytimeStatsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftGameVersion>> GetReleaseVersionsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftGameVersion>> GetGameVersionsAsync(bool includeSnapshots = false, bool includeHistorical = false, CancellationToken cancellationToken = default);
    Task<bool> SupportsQuickPlayAsync(string minecraftVersionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftLoaderVersion>> GetFabricLoaderVersionsAsync(string minecraftVersionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftLoaderVersion>> GetQuiltLoaderVersionsAsync(string minecraftVersionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftLoaderVersion>> GetForgeNeoForgeLoaderVersionsAsync(MinecraftLoaderType loaderType, string minecraftVersionId, CancellationToken cancellationToken = default);
    Task<ModrinthModpackDescription> InspectModrinthPackAsync(string archivePath, CancellationToken cancellationToken = default);
    Task<CurseForgeModpackDescription> InspectCurseForgePackAsync(string archivePath, CancellationToken cancellationToken = default);
    Task<ModrinthModpackUpdatePreview> PreviewModrinthPackUpdateAsync(Guid profileId, string newArchivePath, string newVersionNumber, CancellationToken cancellationToken = default);
    Task<ModrinthModpackUpdateResult> ApplyModrinthPackUpdateAsync(Guid profileId, string newArchivePath, string newVersionId, string newVersionNumber, IReadOnlyCollection<string> replaceConflictPaths, CancellationToken cancellationToken = default);
    Task<ModrinthModpackExportResult> ExportModrinthPackAsync(Guid profileId, string destinationPath, CancellationToken cancellationToken = default);
    Task<InstanceProfile> ImportModrinthPackAsync(
        string archivePath,
        string instanceName,
        IReadOnlyCollection<string> selectedOptionalFiles,
        CancellationToken cancellationToken = default,
        string? modrinthProjectId = null,
        string? modrinthVersionId = null,
        string? modrinthVersionNumber = null);
    Task<InstanceProfile> ImportCurseForgePackAsync(
        string archivePath,
        string instanceName,
        IReadOnlyCollection<string> selectedOptionalFiles,
        CancellationToken cancellationToken = default);
    Task<ModrinthProjectSearchPage> SearchModrinthModpacksAsync(
        string query,
        string sortOrder,
        int offset,
        CancellationToken cancellationToken = default,
        string? gameVersion = null,
        string? loader = null);
    Task<IReadOnlyList<ModrinthModRelease>> GetSupportedModrinthModpackVersionsAsync(string projectId, CancellationToken cancellationToken = default);
    Task<string> DownloadModrinthModpackVersionAsync(string versionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftModFile>> ListLocalModsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<LocalModImportResult> ImportLocalModsAsync(Guid profileId, IReadOnlyCollection<string> sourcePaths, CancellationToken cancellationToken = default);
    Task<ModrinthProjectSearchPage> SearchModrinthModsAsync(Guid profileId, string query, string sortOrder, int offset, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModrinthModRelease>> GetCompatibleModrinthVersionsAsync(Guid profileId, string projectId, CancellationToken cancellationToken = default);
    Task<ModrinthModInstallResult> InstallModrinthVersionAsync(Guid profileId, string versionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModrinthModUpdate>> CheckInstalledModUpdatesAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<ModrinthModInstallResult> UpdateInstalledModAsync(Guid profileId, string fileName, string versionId, CancellationToken cancellationToken = default);
    Task<ModrinthModIdentificationResult> IdentifyLocalModsOnModrinthAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<ModDependencyInstallResult> ResolveAndInstallMissingModDependenciesAsync(Guid profileId, IReadOnlyCollection<string> missingModIds, CancellationToken cancellationToken = default);
    Task<ModrinthProjectSearchPage> SearchModrinthContentAsync(Guid profileId, ModrinthContentKind kind, string query, string sortOrder, int offset, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModrinthModRelease>> GetCompatibleModrinthContentVersionsAsync(Guid profileId, ModrinthContentKind kind, string projectId, CancellationToken cancellationToken = default);
    Task<ModrinthContentInstallResult> InstallModrinthContentVersionAsync(Guid profileId, ModrinthContentKind kind, string versionId, string? worldName = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListMinecraftWorldsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftWorldSummary>> ListMinecraftWorldDetailsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<string> RenameMinecraftWorldAsync(Guid profileId, string currentWorldName, string newWorldName, CancellationToken cancellationToken = default);
    Task<string> DuplicateMinecraftWorldAsync(Guid profileId, string sourceWorldName, string targetWorldName, CancellationToken cancellationToken = default);
    Task DeleteMinecraftWorldAsync(Guid profileId, string worldName, CancellationToken cancellationToken = default);
    Task ExportWorldBackupAsync(Guid profileId, string worldName, string destinationPath, CancellationToken cancellationToken = default);
    Task<string> ImportWorldBackupAsync(Guid profileId, string archivePath, string worldName, CancellationToken cancellationToken = default);
    Task<MinecraftWorldBackupInfo> CreateManagedWorldBackupAsync(Guid profileId, string worldName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftWorldBackupInfo>> ListManagedWorldBackupsAsync(Guid profileId, string? worldName = null, CancellationToken cancellationToken = default);
    Task<string> RestoreManagedWorldBackupAsync(Guid profileId, string backupFileName, string targetWorldName, bool backupCurrentFirst, CancellationToken cancellationToken = default);
    Task DeleteManagedWorldBackupAsync(Guid profileId, string backupFileName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftLocalPack>> ListLocalPacksAsync(Guid profileId, MinecraftLocalPackKind kind, string? worldName = null, CancellationToken cancellationToken = default);
    Task<LocalPackImportResult> ImportLocalPacksAsync(Guid profileId, MinecraftLocalPackKind kind, IReadOnlyCollection<string> sourcePaths, string? worldName = null, CancellationToken cancellationToken = default);
    Task SetLocalPackEnabledAsync(Guid profileId, MinecraftLocalPackKind kind, string fileName, bool isEnabled, string? worldName = null, CancellationToken cancellationToken = default);
    Task RemoveLocalPackAsync(Guid profileId, MinecraftLocalPackKind kind, string fileName, string? worldName = null, CancellationToken cancellationToken = default);
    Task<InstanceAppearancePresetCatalog> ListAppearancePresetsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task SaveAppearancePresetAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task<InstanceAppearancePresetPreview> PreviewAppearancePresetAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task ApplyAppearancePresetAsync(Guid profileId, string name, InstanceAppearancePresetPreview confirmedPreview, CancellationToken cancellationToken = default);
    Task<InstanceAppearancePresetPreview?> PreviewAppearancePresetRestoreAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task RestoreAppearancePresetAsync(Guid profileId, InstanceAppearancePresetPreview confirmedPreview, CancellationToken cancellationToken = default);
    Task DeleteAppearancePresetAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task SetLocalModEnabledAsync(Guid profileId, string fileName, bool isEnabled, CancellationToken cancellationToken = default);
    Task RemoveLocalModAsync(Guid profileId, string fileName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftServerBookmark>> ListServerBookmarksAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<MinecraftServerStatus> GetServerBookmarkStatusAsync(Guid profileId, Guid bookmarkId, CancellationToken cancellationToken = default);
    Task<MinecraftServerBookmark> AddServerBookmarkAsync(Guid profileId, string name, string address, CancellationToken cancellationToken = default);
    Task<MinecraftServerBookmark> UpdateServerBookmarkAsync(Guid profileId, Guid bookmarkId, string name, string address, CancellationToken cancellationToken = default);
    Task SetServerBookmarkPinnedAsync(Guid profileId, Guid bookmarkId, bool isPinned, CancellationToken cancellationToken = default);
    Task RemoveServerBookmarkAsync(Guid profileId, Guid bookmarkId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DiscoveredMinecraftServer>> DiscoverInstanceServersAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<int> ImportDiscoveredServersAsync(Guid profileId, IReadOnlyCollection<(string Name, string Address)> servers, CancellationToken cancellationToken = default);
    Task<InstanceProfile> CreateProfileAsync(
        string name,
        string versionId,
        MinecraftLoaderType loaderType,
        string? loaderVersion,
        CancellationToken cancellationToken = default);
    Task<InstanceProfile> SaveInstanceMemoryAsync(Guid profileId, int minMemoryMb, int maxMemoryMb, CancellationToken cancellationToken = default);
    Task<InstanceProfile> SaveInstanceLaunchSettingsAsync(Guid profileId, InstanceLaunchSettings settings, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CurseForgeManualDownload>> InstallProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CurseForgeManualDownload>> RepairProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CurseForgeManualDownload>> GetPendingCurseForgeDownloadsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task ImportCurseForgeManualDownloadAsync(Guid profileId, CurseForgeManualDownload file, string sourcePath, CancellationToken cancellationToken = default);
    Task<MinecraftLaunchPlan> PrepareLaunchPlanAsync(Guid profileId, MinecraftAccountSession session, CancellationToken cancellationToken = default, MinecraftQuickPlayTarget? quickPlayTarget = null);
    Task<IMinecraftGameProcess> LaunchGameAsync(Guid profileId, MinecraftAccountSession session, CancellationToken cancellationToken = default,
        MinecraftQuickPlayTarget? quickPlayTarget = null, LaunchMemoryConfirmation? confirmMemory = null);
    Task StopGameAsync(Guid profileId, CancellationToken cancellationToken = default);
    IReadOnlyList<MinecraftGameProcessStatus> GetActiveGameProcesses();
    IReadOnlyList<MinecraftGameProcessOutput> GetRecentGameOutput(int limit = 250);
    Task<IReadOnlyList<MinecraftGameProcessOutput>> ReadInstanceGameOutputLogAsync(Guid instanceId, int limit = 5000, CancellationToken cancellationToken = default);
    Task ClearInstanceGameOutputLogAsync(Guid instanceId, CancellationToken cancellationToken = default);
    Task<ModrinthProjectDetails> GetModrinthProjectDetailsAsync(string projectId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModrinthTrackedModInfo>> GetTrackedModrinthModsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<string> ReadInstanceNotesAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task SaveInstanceNotesAsync(Guid profileId, string notes, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CrashReportSummary>> ListInstanceCrashReportsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<string> ReadInstanceCrashReportAsync(Guid profileId, string fileName, CancellationToken cancellationToken = default);
    void CancelInstall(Guid profileId);
    Task CheckpointDatabaseAsync(CancellationToken cancellationToken = default);
    Task RunDataDirectoryChangeAsync(Func<Task> change);
    Task BackupDatabaseToAsync(string targetPath, CancellationToken cancellationToken = default);
}

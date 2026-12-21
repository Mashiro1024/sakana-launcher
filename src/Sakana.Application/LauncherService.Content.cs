using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Instance content facade: mods, Modrinth content catalog, worlds, backups, servers, and resource/shader/data packs.
/// </summary>
public sealed partial class LauncherService
{
    public async Task<IReadOnlyList<MinecraftModFile>> ListLocalModsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        return await localModService.ListAsync(InstanceDirectoryName.ForProfile(profile), profile.LoaderType, cancellationToken);
    }

    public async Task<LocalModImportResult> ImportLocalModsAsync(
        Guid profileId,
        IReadOnlyCollection<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await localModService.ImportAsync(InstanceDirectoryName.ForProfile(profile), sourcePaths, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task SetLocalModEnabledAsync(
        Guid profileId,
        string fileName,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            await localModService.SetEnabledAsync(InstanceDirectoryName.ForProfile(profile), fileName, isEnabled, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<ModrinthProjectSearchPage> SearchModrinthModsAsync(
        Guid profileId,
        string query,
        string sortOrder,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        return await modrinthModCatalog.SearchModsAsync(profile, query, sortOrder, offset, cancellationToken);
    }

    public async Task<IReadOnlyList<ModrinthModRelease>> GetCompatibleModrinthVersionsAsync(
        Guid profileId,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        return await modrinthModCatalog.GetCompatibleVersionsAsync(profile, projectId, cancellationToken);
    }

    public async Task<ModrinthModInstallResult> InstallModrinthVersionAsync(
        Guid profileId,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await modrinthModCatalog.InstallVersionAsync(profile, versionId, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<IReadOnlyList<ModrinthModUpdate>> CheckInstalledModUpdatesAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        return await modrinthModCatalog.CheckInstalledModUpdatesAsync(profile, cancellationToken);
    }

    public async Task<ModrinthModInstallResult> UpdateInstalledModAsync(
        Guid profileId,
        string fileName,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await modrinthModCatalog.UpdateInstalledModAsync(profile, fileName, versionId, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<ModrinthProjectSearchPage> SearchModrinthContentAsync(
        Guid profileId,
        ModrinthContentKind kind,
        string query,
        string sortOrder,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await modrinthModCatalog.SearchContentAsync(profile, kind, query, sortOrder, offset, cancellationToken);
    }

    public async Task<IReadOnlyList<ModrinthModRelease>> GetCompatibleModrinthContentVersionsAsync(
        Guid profileId,
        ModrinthContentKind kind,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await modrinthModCatalog.GetCompatibleContentVersionsAsync(profile, kind, projectId, cancellationToken);
    }

    public async Task<ModrinthContentInstallResult> InstallModrinthContentVersionAsync(
        Guid profileId,
        ModrinthContentKind kind,
        string versionId,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await modrinthModCatalog.InstallContentVersionAsync(profile, kind, versionId, worldName, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<IReadOnlyList<string>> ListMinecraftWorldsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localPackService.ListWorldsAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public async Task<IReadOnlyList<MinecraftWorldSummary>> ListMinecraftWorldDetailsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localMinecraftWorldService.ListWorldDetailsAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public Task<string> RenameMinecraftWorldAsync(
        Guid profileId,
        string currentWorldName,
        string newWorldName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftWorldService.RenameWorldAsync(dir, currentWorldName, newWorldName, cancellationToken),
            cancellationToken);

    public Task<string> DuplicateMinecraftWorldAsync(
        Guid profileId,
        string sourceWorldName,
        string targetWorldName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftWorldService.DuplicateWorldAsync(dir, sourceWorldName, targetWorldName, cancellationToken),
            cancellationToken);

    public Task DeleteMinecraftWorldAsync(
        Guid profileId,
        string worldName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            async dir =>
            {
                await localMinecraftWorldService.DeleteWorldAsync(dir, worldName, cancellationToken);
                return true;
            },
            cancellationToken);

    public Task ExportWorldBackupAsync(
        Guid profileId,
        string worldName,
        string destinationPath,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            async dir =>
            {
                await localMinecraftWorldService.ExportBackupAsync(dir, worldName, destinationPath, cancellationToken);
                return true;
            },
            cancellationToken);

    public Task<string> ImportWorldBackupAsync(
        Guid profileId,
        string archivePath,
        string worldName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftWorldService.ImportBackupAsync(dir, archivePath, worldName, cancellationToken),
            cancellationToken);

    public Task<MinecraftWorldBackupInfo> CreateManagedWorldBackupAsync(
        Guid profileId,
        string worldName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftWorldService.CreateManagedBackupAsync(dir, worldName, cancellationToken),
            cancellationToken);

    public async Task<IReadOnlyList<MinecraftWorldBackupInfo>> ListManagedWorldBackupsAsync(
        Guid profileId,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localMinecraftWorldService.ListManagedBackupsAsync(InstanceDirectoryName.ForProfile(profile), worldName, cancellationToken);
    }

    public Task<string> RestoreManagedWorldBackupAsync(
        Guid profileId,
        string backupFileName,
        string targetWorldName,
        bool backupCurrentFirst,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftWorldService.RestoreManagedBackupAsync(dir, backupFileName, targetWorldName, backupCurrentFirst, cancellationToken),
            cancellationToken);

    public Task DeleteManagedWorldBackupAsync(
        Guid profileId,
        string backupFileName,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            async dir =>
            {
                await localMinecraftWorldService.DeleteManagedBackupAsync(dir, backupFileName, cancellationToken);
                return true;
            },
            cancellationToken);

    private async Task<T> RunProfileContentChangeAsync<T>(
        Guid profileId,
        Func<string, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await action(InstanceDirectoryName.ForProfile(profile));
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<IReadOnlyList<MinecraftServerBookmark>> ListServerBookmarksAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localMinecraftServerService.ListAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public async Task<MinecraftServerStatus> GetServerBookmarkStatusAsync(Guid profileId, Guid bookmarkId, CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        var bookmarks = await localMinecraftServerService.ListAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
        var bookmark = bookmarks.FirstOrDefault(item => item.Id == bookmarkId)
            ?? throw new KeyNotFoundException("This saved server no longer exists. Refresh the list and try again.");
        return await minecraftServerStatusService.PingAsync(bookmark.Address, cancellationToken);
    }

    public async Task<MinecraftServerBookmark> AddServerBookmarkAsync(Guid profileId, string name, string address, CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await localMinecraftServerService.AddAsync(InstanceDirectoryName.ForProfile(profile), name, address, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<MinecraftServerBookmark> UpdateServerBookmarkAsync(
        Guid profileId,
        Guid bookmarkId,
        string name,
        string address,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await localMinecraftServerService.UpdateAsync(InstanceDirectoryName.ForProfile(profile), bookmarkId, name, address, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task RemoveServerBookmarkAsync(Guid profileId, Guid bookmarkId, CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            await localMinecraftServerService.RemoveAsync(InstanceDirectoryName.ForProfile(profile), bookmarkId, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public Task SetServerBookmarkPinnedAsync(Guid profileId, Guid bookmarkId, bool isPinned, CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            async dir =>
            {
                await localMinecraftServerService.SetPinnedAsync(dir, bookmarkId, isPinned, cancellationToken);
                return true;
            },
            cancellationToken);

    public async Task<IReadOnlyList<DiscoveredMinecraftServer>> DiscoverInstanceServersAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localMinecraftServerService.DiscoverGameServersAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public Task<int> ImportDiscoveredServersAsync(
        Guid profileId,
        IReadOnlyCollection<(string Name, string Address)> servers,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(
            profileId,
            dir => localMinecraftServerService.ImportServersAsync(dir, servers, cancellationToken),
            cancellationToken);

    public async Task<IReadOnlyList<MinecraftLocalPack>> ListLocalPacksAsync(
        Guid profileId,
        MinecraftLocalPackKind kind,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localPackService.ListAsync(InstanceDirectoryName.ForProfile(profile), kind, worldName, cancellationToken);
    }

    public async Task<LocalPackImportResult> ImportLocalPacksAsync(
        Guid profileId,
        MinecraftLocalPackKind kind,
        IReadOnlyCollection<string> sourcePaths,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            return await localPackService.ImportAsync(InstanceDirectoryName.ForProfile(profile), kind, sourcePaths, worldName, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task SetLocalPackEnabledAsync(
        Guid profileId,
        MinecraftLocalPackKind kind,
        string fileName,
        bool isEnabled,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            await localPackService.SetEnabledAsync(InstanceDirectoryName.ForProfile(profile), kind, fileName, isEnabled, worldName, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task RemoveLocalPackAsync(
        Guid profileId,
        MinecraftLocalPackKind kind,
        string fileName,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            await localPackService.RemoveAsync(InstanceDirectoryName.ForProfile(profile), kind, fileName, worldName, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    public async Task<InstanceAppearancePresetCatalog> ListAppearancePresetsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localPackService.ListAppearancePresetsAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public Task SaveAppearancePresetAsync(
        Guid profileId,
        string name,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(profileId, async dir =>
        {
            await localPackService.SaveAppearancePresetAsync(dir, name, cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<InstanceAppearancePresetPreview> PreviewAppearancePresetAsync(
        Guid profileId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localPackService.PreviewAppearancePresetAsync(InstanceDirectoryName.ForProfile(profile), name, cancellationToken);
    }

    public Task ApplyAppearancePresetAsync(
        Guid profileId,
        string name,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(profileId, async dir =>
        {
            await localPackService.ApplyAppearancePresetAsync(dir, name, confirmedPreview, cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<InstanceAppearancePresetPreview?> PreviewAppearancePresetRestoreAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledProfileForContentAsync(profileId, cancellationToken);
        return await localPackService.PreviewAppearancePresetRestoreAsync(InstanceDirectoryName.ForProfile(profile), cancellationToken);
    }

    public Task RestoreAppearancePresetAsync(
        Guid profileId,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(profileId, async dir =>
        {
            await localPackService.RestoreAppearancePresetAsync(dir, confirmedPreview, cancellationToken);
            return true;
        }, cancellationToken);

    public Task DeleteAppearancePresetAsync(
        Guid profileId,
        string name,
        CancellationToken cancellationToken = default) =>
        RunProfileContentChangeAsync(profileId, async dir =>
        {
            await localPackService.DeleteAppearancePresetAsync(dir, name, cancellationToken);
            return true;
        }, cancellationToken);

    public async Task RemoveLocalModAsync(
        Guid profileId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
        ReserveContentChanges(profileId);
        try
        {
            await localModService.RemoveAsync(InstanceDirectoryName.ForProfile(profile), fileName, cancellationToken);
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    private async Task<InstanceProfile> GetInstalledModLoaderProfileForModsAsync(
        Guid profileId,
        CancellationToken cancellationToken)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("The selected instance profile no longer exists.");
        if (profile.LoaderType is not (MinecraftLoaderType.Fabric or MinecraftLoaderType.Quilt or MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge))
        {
            throw new NotSupportedException("Local mod management is available for Fabric, Quilt, Forge, and NeoForge instances.");
        }

        if (profile.State != InstanceProfileState.Installed)
        {
            throw new InvalidOperationException($"Install this {profile.LoaderType} instance before managing its mods.");
        }

        return profile;
    }

    private async Task<InstanceProfile> GetInstalledProfileForContentAsync(
        Guid profileId,
        CancellationToken cancellationToken)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("The selected instance profile no longer exists.");
        if (profile.State != InstanceProfileState.Installed)
        {
            throw new InvalidOperationException("Install this instance before managing resource or shader packs.");
        }

        return profile;
    }
}

using Sakana.Domain;

namespace Sakana.Application;

public interface ILocalMinecraftWorldService
{
    Task<IReadOnlyList<MinecraftWorldSummary>> ListWorldDetailsAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default);

    Task<string> RenameWorldAsync(
        string instanceDirectoryName,
        string currentWorldName,
        string newWorldName,
        CancellationToken cancellationToken = default);

    Task<string> DuplicateWorldAsync(
        string instanceDirectoryName,
        string sourceWorldName,
        string targetWorldName,
        CancellationToken cancellationToken = default);

    Task DeleteWorldAsync(
        string instanceDirectoryName,
        string worldName,
        CancellationToken cancellationToken = default);

    Task ExportBackupAsync(
        string instanceDirectoryName,
        string worldName,
        string destinationPath,
        CancellationToken cancellationToken = default);

    Task<string> ImportBackupAsync(
        string instanceDirectoryName,
        string archivePath,
        string worldName,
        CancellationToken cancellationToken = default);

    Task<MinecraftWorldBackupInfo> CreateManagedBackupAsync(
        string instanceDirectoryName,
        string worldName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MinecraftWorldBackupInfo>> ListManagedBackupsAsync(
        string instanceDirectoryName,
        string? worldName = null,
        CancellationToken cancellationToken = default);

    Task<string> RestoreManagedBackupAsync(
        string instanceDirectoryName,
        string backupFileName,
        string targetWorldName,
        bool backupCurrentFirst,
        CancellationToken cancellationToken = default);

    Task DeleteManagedBackupAsync(
        string instanceDirectoryName,
        string backupFileName,
        CancellationToken cancellationToken = default);
}

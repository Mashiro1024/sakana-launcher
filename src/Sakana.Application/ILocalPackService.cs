using Sakana.Domain;

namespace Sakana.Application;

public interface ILocalPackService
{
    Task<IReadOnlyList<string>> ListWorldsAsync(string instanceDirectoryName, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MinecraftLocalPack>> ListAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string? worldName,
        CancellationToken cancellationToken = default);

    Task<LocalPackImportResult> ImportAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        IReadOnlyCollection<string> sourcePaths,
        string? worldName,
        CancellationToken cancellationToken = default);

    Task SetEnabledAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string fileName,
        bool isEnabled,
        string? worldName,
        CancellationToken cancellationToken = default);

    Task RemoveAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string fileName,
        string? worldName,
        CancellationToken cancellationToken = default);

    Task<InstanceAppearancePresetCatalog> ListAppearancePresetsAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default);

    Task SaveAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default);

    Task<InstanceAppearancePresetPreview> PreviewAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default);

    Task ApplyAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default);

    Task<InstanceAppearancePresetPreview?> PreviewAppearancePresetRestoreAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default);

    Task RestoreAppearancePresetAsync(
        string instanceDirectoryName,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default);

    Task DeleteAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default);
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed partial class LocalMinecraftPackService
{
    private const int MaximumPresetPackNames = 10_000;
    private const int MaximumAppearancePresetStoreBytes = 4 * 1024 * 1024;
    private const string AppearancePresetStoreFileName = "appearance-presets.json";

    private static readonly JsonSerializerOptions AppearancePresetJsonOptions = new()
    {
        WriteIndented = true,
        MaxDepth = 12,
        PropertyNameCaseInsensitive = false
    };

    public async Task<InstanceAppearancePresetCatalog> ListAppearancePresetsAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default)
    {
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken);
        var presets = store?.Presets
            .OrderByDescending(preset => preset.SavedAtUtc)
            .Select(ToPublicPreset)
            .ToArray() ?? [];
        return new InstanceAppearancePresetCatalog(presets, store?.RestorePoint is not null);
    }

    public async Task SaveAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAppearancePresetName(name);
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken) ?? new AppearancePresetStore();
        if (store.Presets.Any(preset => string.Equals(preset.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("An appearance preset with this name already exists.");
        }

        if (store.Presets.Count >= InstanceAppearancePreset.MaximumCount)
        {
            throw new InvalidOperationException($"An instance can store up to {InstanceAppearancePreset.MaximumCount} appearance presets.");
        }

        var resourcePacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ResourcePack, cancellationToken);
        var shaderPacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ShaderPack, cancellationToken);
        store.Presets.Add(new AppearancePresetEntry
        {
            Name = normalizedName,
            SavedAtUtc = DateTimeOffset.UtcNow,
            EnabledResourcePacks = GetEnabledNames(resourcePacks),
            EnabledShaderPacks = GetEnabledNames(shaderPacks)
        });
        await WriteAppearancePresetStoreAsync(instanceDirectoryName, store, cancellationToken);
    }

    public async Task<InstanceAppearancePresetPreview> PreviewAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAppearancePresetName(name);
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken);
        var preset = store?.Presets.FirstOrDefault(item =>
            string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            throw new KeyNotFoundException("The selected appearance preset could not be found.");
        }

        return await BuildAppearancePresetPreviewAsync(
            instanceDirectoryName,
            preset.Name,
            preset.EnabledResourcePacks,
            preset.EnabledShaderPacks,
            cancellationToken);
    }

    public async Task ApplyAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAppearancePresetName(name);
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken);
        var preset = store?.Presets.FirstOrDefault(item =>
            string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            throw new KeyNotFoundException("The selected appearance preset could not be found.");
        }

        await ApplyAppearanceStateAsync(
            instanceDirectoryName, store!,
            preset.EnabledResourcePacks,
            preset.EnabledShaderPacks,
            confirmedPreview,
            preset.Name,
            cancellationToken);
    }

    public async Task<InstanceAppearancePresetPreview?> PreviewAppearancePresetRestoreAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default)
    {
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken);
        if (store?.RestorePoint is not { } restorePoint)
        {
            return null;
        }

        return await BuildAppearancePresetPreviewAsync(
            instanceDirectoryName,
            "Restore previous appearance",
            restorePoint.EnabledResourcePacks,
            restorePoint.EnabledShaderPacks,
            cancellationToken);
    }

    public async Task RestoreAppearancePresetAsync(
        string instanceDirectoryName,
        InstanceAppearancePresetPreview confirmedPreview,
        CancellationToken cancellationToken = default)
    {
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken);
        if (store?.RestorePoint is not { } restorePoint)
        {
            throw new InvalidOperationException("There is no saved appearance state to restore.");
        }

        await ApplyAppearanceStateAsync(
            instanceDirectoryName, store!,
            restorePoint.EnabledResourcePacks,
            restorePoint.EnabledShaderPacks,
            confirmedPreview,
            "Restore previous appearance",
            cancellationToken);
    }

    public async Task DeleteAppearancePresetAsync(
        string instanceDirectoryName,
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAppearancePresetName(name);
        var store = await ReadAppearancePresetStoreAsync(instanceDirectoryName, cancellationToken)
            ?? throw new KeyNotFoundException("The selected appearance preset could not be found.");
        var preset = store.Presets.FirstOrDefault(item =>
            string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            throw new KeyNotFoundException("The selected appearance preset could not be found.");
        }

        store.Presets.Remove(preset);
        await WriteAppearancePresetStoreAsync(instanceDirectoryName, store, cancellationToken);
    }

    private async Task<InstanceAppearancePresetPreview> BuildAppearancePresetPreviewAsync(
        string instanceDirectoryName,
        string name,
        IReadOnlyCollection<string> targetResourcePacks,
        IReadOnlyCollection<string> targetShaderPacks,
        CancellationToken cancellationToken)
    {
        var currentResourcePacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ResourcePack, cancellationToken);
        var currentShaderPacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ShaderPack, cancellationToken);
        return CreateAppearancePresetPreview(
            name,
            currentResourcePacks,
            currentShaderPacks,
            targetResourcePacks,
            targetShaderPacks);
    }

    private async Task ApplyAppearanceStateAsync(
        string instanceDirectoryName,
        AppearancePresetStore store,
        IReadOnlyCollection<string> targetResourcePacks,
        IReadOnlyCollection<string> targetShaderPacks,
        InstanceAppearancePresetPreview confirmedPreview,
        string expectedPreviewName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmedPreview);
        cancellationToken.ThrowIfCancellationRequested();
        var previousResourcePacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ResourcePack, cancellationToken);
        var previousShaderPacks = await ListAppearancePacksAsync(instanceDirectoryName, MinecraftLocalPackKind.ShaderPack, cancellationToken);
        var currentPreview = CreateAppearancePresetPreview(
            expectedPreviewName,
            previousResourcePacks,
            previousShaderPacks,
            targetResourcePacks,
            targetShaderPacks);
        if (!AppearancePreviewsEqual(currentPreview, confirmedPreview))
        {
            throw new AppearancePreviewChangedException();
        }

        var operations = BuildAppearanceOperations(currentPreview);
        if (operations.Count == 0)
        {
            return;
        }

        // Persist recovery before the first rename in case the process is interrupted.
        var previousRestorePoint = store.RestorePoint;
        store.RestorePoint = new AppearanceRestorePoint
        {
            SavedAtUtc = DateTimeOffset.UtcNow,
            EnabledResourcePacks = GetEnabledNames(previousResourcePacks),
            EnabledShaderPacks = GetEnabledNames(previousShaderPacks)
        };
        await WriteAppearancePresetStoreAsync(instanceDirectoryName, store, cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SetAppearancePackEnabled(instanceDirectoryName, operation, operation.ShouldEnable);
                operation.Applied = true;
            }
        }
        catch (Exception applyException)
        {
            var rollbackFailures = RollbackAppearanceOperations(instanceDirectoryName, operations);
            if (rollbackFailures.Count == 0)
            {
                try
                {
                    store.RestorePoint = previousRestorePoint;
                    await WriteAppearancePresetStoreAsync(instanceDirectoryName, store, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    rollbackFailures.Add(exception);
                }
            }

            if (rollbackFailures.Count > 0)
            {
                throw new AggregateException(
                    "Applying the appearance preset failed. Sakana attempted to restore the previous pack states; the saved restore point remains available if manual recovery is needed.",
                    [applyException, .. rollbackFailures]);
            }

            throw;
        }
    }

    private List<Exception> RollbackAppearanceOperations(
        string instanceDirectoryName, IReadOnlyList<AppearanceOperation> operations)
    {
        var failures = new List<Exception>();
        foreach (var operation in operations.Reverse().Where(operation => operation.Applied))
        {
            try
            {
                SetAppearancePackEnabled(instanceDirectoryName, operation, operation.WasEnabled);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        return failures;
    }

    private void SetAppearancePackEnabled(
        string instanceDirectoryName,
        AppearanceOperation operation,
        bool isEnabled)
    {
        var directory = GetPackDirectory(instanceDirectoryName, operation.Kind, null);
        EnsureNotReparsePoint(directory);
        var enabledPath = Path.Combine(directory, operation.FileName);
        var disabledPath = enabledPath + DisabledSuffix;
        var sourcePath = isEnabled ? disabledPath : enabledPath;
        var destinationPath = isEnabled ? enabledPath : disabledPath;

        // Neither Move API overwrites a destination that appeared after preview.
        EnsureNotReparsePoint(sourcePath);
        if (Directory.Exists(sourcePath)) Directory.Move(sourcePath, destinationPath);
        else File.Move(sourcePath, destinationPath, overwrite: false);
    }

    // No archive reads or recursive size scans are needed to capture pack switches.
    private Task<IReadOnlyList<PackSwitch>> ListAppearancePacksAsync(
        string instanceDirectoryName, MinecraftLocalPackKind kind, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<PackSwitch>>(() =>
        {
            var directory = GetPackDirectory(instanceDirectoryName, kind, null);
            if (!Directory.Exists(directory)) return [];
            EnsureNotReparsePoint(directory);
            var packs = new List<PackSwitch>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var diskName = Path.GetFileName(path);
                var disabled = diskName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
                var name = disabled ? diskName[..^DisabledSuffix.Length] : diskName;
                var isFolder = Directory.Exists(path);
                if (!TryNormalizeEntryName(name, !isFolder, out _) || (isFolder && name.StartsWith('.'))) continue;
                EnsureNotReparsePoint(path);
                if (isFolder && !IsDirectoryPack(path, kind)) continue;
                if (!seen.Add(name)) throw new InvalidOperationException($"Conflicting enabled and disabled packs: {name}");
                packs.Add(new PackSwitch(name, !disabled));
            }
            return packs;
        }, cancellationToken);

    private readonly record struct PackSwitch(string FileName, bool IsEnabled);

    private static InstanceAppearancePresetPreview CreateAppearancePresetPreview(
        string name,
        IReadOnlyList<PackSwitch> currentResourcePacks,
        IReadOnlyList<PackSwitch> currentShaderPacks,
        IReadOnlyCollection<string> targetResourcePacks,
        IReadOnlyCollection<string> targetShaderPacks)
    {
        var resourceChanges = BuildPackChanges(currentResourcePacks, targetResourcePacks);
        var shaderChanges = BuildPackChanges(currentShaderPacks, targetShaderPacks);
        return new InstanceAppearancePresetPreview(
            name,
            resourceChanges.Enable,
            resourceChanges.Disable,
            resourceChanges.Missing,
            shaderChanges.Enable,
            shaderChanges.Disable,
            shaderChanges.Missing);
    }

    private static bool AppearancePreviewsEqual(
        InstanceAppearancePresetPreview current,
        InstanceAppearancePresetPreview confirmed) =>
        string.Equals(current.Name, confirmed.Name, StringComparison.OrdinalIgnoreCase) &&
        SetEquals(current.EnableResourcePacks, confirmed.EnableResourcePacks) &&
        SetEquals(current.DisableResourcePacks, confirmed.DisableResourcePacks) &&
        SetEquals(current.MissingResourcePacks, confirmed.MissingResourcePacks) &&
        SetEquals(current.EnableShaderPacks, confirmed.EnableShaderPacks) &&
        SetEquals(current.DisableShaderPacks, confirmed.DisableShaderPacks) &&
        SetEquals(current.MissingShaderPacks, confirmed.MissingShaderPacks);

    private static bool SetEquals(IReadOnlyCollection<string> left, IReadOnlyCollection<string> right) =>
        left.Count == right.Count && new HashSet<string>(left, StringComparer.OrdinalIgnoreCase).SetEquals(right);

    private static List<AppearanceOperation> BuildAppearanceOperations(InstanceAppearancePresetPreview preview)
    {
        var operations = new List<AppearanceOperation>(
            preview.EnableResourcePacks.Count + preview.DisableResourcePacks.Count +
            preview.EnableShaderPacks.Count + preview.DisableShaderPacks.Count);
        operations.AddRange(preview.EnableResourcePacks.Select(name => new AppearanceOperation(MinecraftLocalPackKind.ResourcePack, name, true)));
        operations.AddRange(preview.DisableResourcePacks.Select(name => new AppearanceOperation(MinecraftLocalPackKind.ResourcePack, name, false)));
        operations.AddRange(preview.EnableShaderPacks.Select(name => new AppearanceOperation(MinecraftLocalPackKind.ShaderPack, name, true)));
        operations.AddRange(preview.DisableShaderPacks.Select(name => new AppearanceOperation(MinecraftLocalPackKind.ShaderPack, name, false)));
        return operations;
    }

    private static (IReadOnlyList<string> Enable, IReadOnlyList<string> Disable, IReadOnlyList<string> Missing) BuildPackChanges(
        IReadOnlyList<PackSwitch> currentPacks,
        IReadOnlyCollection<string> targetNames)
    {
        var target = new HashSet<string>(targetNames, StringComparer.OrdinalIgnoreCase);
        var available = new HashSet<string>(currentPacks.Select(pack => pack.FileName), StringComparer.OrdinalIgnoreCase);
        // Preserve the category if every requested pack is missing. An intentional empty set still disables all.
        var allMissing = target.Count > 0 && !target.Overlaps(available);
        var enabled = currentPacks.Where(pack => !pack.IsEnabled && target.Contains(pack.FileName))
            .Select(pack => pack.FileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var disabled = allMissing
            ? Array.Empty<string>()
            : currentPacks.Where(pack => pack.IsEnabled && !target.Contains(pack.FileName))
            .Select(pack => pack.FileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var missing = target.Where(name => !available.Contains(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        return (enabled, disabled, missing);
    }

    private async Task<AppearancePresetStore?> ReadAppearancePresetStoreAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetAppearancePresetStorePath(instanceDirectoryName, createDirectory: false);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        EnsureNotReparsePoint(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumAppearancePresetStoreBytes) throw new InvalidDataException("The appearance preset file exceeds 4 MB.");
        try
        {
            var store = await JsonSerializer.DeserializeAsync<AppearancePresetStore>(stream, AppearancePresetJsonOptions, cancellationToken)
                ?? throw new InvalidDataException("The appearance preset file is invalid.");
            ValidateAppearancePresetStore(store);
            return store;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The appearance preset file is invalid.", ex);
        }
    }

    private async Task WriteAppearancePresetStoreAsync(
        string instanceDirectoryName,
        AppearancePresetStore store,
        CancellationToken cancellationToken)
    {
        ValidateAppearancePresetStore(store);
        var path = GetAppearancePresetStorePath(instanceDirectoryName, createDirectory: true)!;
        if (File.Exists(path))
        {
            EnsureNotReparsePoint(path);
        }
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, store, AppearancePresetJsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                if (stream.Length > MaximumAppearancePresetStoreBytes)
                {
                    throw new InvalidDataException("The appearance preset file exceeds 4 MB.");
                }
            }

            if (File.Exists(path))
            {
                EnsureNotReparsePoint(path);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private string? GetAppearancePresetStorePath(string instanceDirectoryName, bool createDirectory)
    {
        var dataRoot = Path.GetFullPath(dataDirectory);
        if (!Directory.Exists(dataRoot))
        {
            if (!createDirectory) return null;
            Directory.CreateDirectory(dataRoot);
        }

        EnsureNotReparsePoint(dataRoot);
        var instancesDirectory = Path.Combine(dataRoot, "instances");
        if (!Directory.Exists(instancesDirectory))
        {
            if (!createDirectory) return null;
            Directory.CreateDirectory(instancesDirectory);
        }

        EnsureNotReparsePoint(instancesDirectory);
        var instanceDirectory = Path.Combine(instancesDirectory, InstanceDirectoryName.Validate(instanceDirectoryName));
        if (!Directory.Exists(instanceDirectory))
        {
            throw new DirectoryNotFoundException("The selected instance directory could not be found.");
        }

        EnsureNotReparsePoint(instanceDirectory);
        var gameDirectory = Path.Combine(instanceDirectory, "game");
        if (!Directory.Exists(gameDirectory))
        {
            throw new DirectoryNotFoundException("The installed instance game directory could not be found.");
        }

        EnsureNotReparsePoint(gameDirectory);
        var metadataDirectory = Path.Combine(instanceDirectory, ".sakana");
        if (!Directory.Exists(metadataDirectory))
        {
            if (!createDirectory) return null;
            Directory.CreateDirectory(metadataDirectory);
        }

        EnsureNotReparsePoint(metadataDirectory);
        return Path.Combine(metadataDirectory, AppearancePresetStoreFileName);
    }

    private static List<string> GetEnabledNames(IReadOnlyList<PackSwitch> packs) =>
        packs.Where(pack => pack.IsEnabled)
            .Select(pack => pack.FileName)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static InstanceAppearancePreset ToPublicPreset(AppearancePresetEntry entry) =>
        new(entry.Name, entry.SavedAtUtc, entry.EnabledResourcePacks.ToArray(), entry.EnabledShaderPacks.ToArray());

    private static string ValidateAppearancePresetName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is < 1 or > InstanceAppearancePreset.MaximumNameLength ||
            !string.Equals(name, name.Trim(), StringComparison.Ordinal) ||
            name.Any(char.IsControl))
        {
            throw new ArgumentException($"Preset names must contain 1–{InstanceAppearancePreset.MaximumNameLength} characters, cannot start or end with whitespace, and cannot contain control characters.", nameof(name));
        }

        return name;
    }

    private static void ValidateAppearancePresetStore(AppearancePresetStore store)
    {
        if (store.SchemaVersion != 1 || store.Presets is null || store.Presets.Count > InstanceAppearancePreset.MaximumCount)
        {
            throw new InvalidDataException("The appearance preset file has an unsupported format.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in store.Presets)
        {
            if (preset is null) throw new InvalidDataException("Missing appearance preset entry.");
            ValidateAppearancePresetName(preset.Name);
            if (!names.Add(preset.Name))
            {
                throw new InvalidDataException("The appearance preset file contains duplicate names.");
            }

            ValidatePresetPackNames(preset.EnabledResourcePacks);
            ValidatePresetPackNames(preset.EnabledShaderPacks);
        }

        if (store.RestorePoint is { } restorePoint)
        {
            ValidatePresetPackNames(restorePoint.EnabledResourcePacks);
            ValidatePresetPackNames(restorePoint.EnabledShaderPacks);
        }
    }

    private static void ValidatePresetPackNames(IReadOnlyCollection<string>? names)
    {
        if (names is null || names.Count > MaximumPresetPackNames)
        {
            throw new InvalidDataException("The appearance preset file contains too many pack entries.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 255 ||
                name is "." or ".." || name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal) ||
                name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character)) ||
                !seen.Add(name))
            {
                throw new InvalidDataException("The appearance preset file contains an invalid or duplicate pack name.");
            }
        }
    }

    private sealed class AppearancePresetStore
    {
        [JsonRequired] public int SchemaVersion { get; set; } = 1;
        [JsonRequired] public List<AppearancePresetEntry> Presets { get; set; } = [];
        public AppearanceRestorePoint? RestorePoint { get; set; }
    }

    private sealed class AppearancePresetEntry
    {
        public string Name { get; set; } = string.Empty;
        public DateTimeOffset SavedAtUtc { get; set; }
        [JsonRequired] public List<string> EnabledResourcePacks { get; set; } = [];
        [JsonRequired] public List<string> EnabledShaderPacks { get; set; } = [];
    }

    private sealed class AppearanceRestorePoint
    {
        public DateTimeOffset SavedAtUtc { get; set; }
        [JsonRequired] public List<string> EnabledResourcePacks { get; set; } = [];
        [JsonRequired] public List<string> EnabledShaderPacks { get; set; } = [];
    }

    private sealed class AppearanceOperation(MinecraftLocalPackKind kind, string fileName, bool shouldEnable)
    {
        public MinecraftLocalPackKind Kind { get; } = kind;
        public string FileName { get; } = fileName;
        public bool ShouldEnable { get; } = shouldEnable;
        public bool WasEnabled => !ShouldEnable;
        public bool Applied { get; set; }
    }
}

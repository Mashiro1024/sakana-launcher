using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed class LocalFabricModService(string dataDirectory) : ILocalModService
{
    private const string DisabledSuffix = ".disabled";
    private const int MaximumFabricMetadataBytes = 1024 * 1024;
    private const int MaximumNestedJarBytes = 32 * 1024 * 1024;
    private const int MaximumManifestBytes = 128 * 1024;
    private const int MaximumMetadataCacheEntries = 4096;

    private readonly record struct ModMetadataCacheKey(
        string ModsDirectory,
        string NormalizedFileName,
        long Length,
        long LastWriteUtcTicks,
        MinecraftLoaderType? PreferredLoaderType);

    private readonly ConcurrentDictionary<ModMetadataCacheKey, MinecraftModFile> _metadataCache = new();

    public Task<IReadOnlyList<MinecraftModFile>> ListAsync(string instanceDirectoryName, CancellationToken cancellationToken = default) =>
        ListAsync(instanceDirectoryName, preferredLoaderType: null, cancellationToken);

    public Task<IReadOnlyList<MinecraftModFile>> ListAsync(
        string instanceDirectoryName,
        MinecraftLoaderType? preferredLoaderType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var modsDirectory = GetModsDirectory(instanceDirectoryName);

        return Task.Run<IReadOnlyList<MinecraftModFile>>(() =>
        {
            Directory.CreateDirectory(modsDirectory);
            var candidates = new Dictionary<string, (string Path, string NormalizedName, bool IsEnabled)>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var diskName = Path.GetFileName(path);
                var isEnabled = diskName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                var fileName = isEnabled
                    ? diskName
                    : diskName.EndsWith($".jar{DisabledSuffix}", StringComparison.OrdinalIgnoreCase)
                        ? diskName[..^DisabledSuffix.Length]
                        : null;
                if (fileName is null || !TryNormalizeFileName(fileName, out var normalizedName))
                {
                    continue;
                }

                if (!candidates.TryGetValue(normalizedName, out var current) || (!current.IsEnabled && isEnabled))
                {
                    candidates[normalizedName] = (path, normalizedName, isEnabled);
                }
            }

            if (candidates.Count == 0)
            {
                return [];
            }

            if (_metadataCache.Count > MaximumMetadataCacheEntries)
            {
                _metadataCache.Clear();
            }

            var candidateArray = candidates.Values.ToArray();
            var results = new MinecraftModFile[candidateArray.Length];
            var parallelOptions = new ParallelOptions
            {
                // Gentle CPU-friendly parallelism so scanning 250+ mod JARs finishes fast without spiking CPU fans.
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                CancellationToken = cancellationToken
            };

            Parallel.For(0, candidateArray.Length, parallelOptions, index =>
            {
                var item = candidateArray[index];
                results[index] = ReadModFileCached(modsDirectory, item.Path, item.NormalizedName, item.IsEnabled, preferredLoaderType);
            });

            return results
                .OrderBy(file => file.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(file => file.FileName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);
    }

    private MinecraftModFile ReadModFileCached(
        string modsDirectory,
        string path,
        string normalizedName,
        bool isEnabled,
        MinecraftLoaderType? preferredLoaderType)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return ReadModFile(path, normalizedName, isEnabled, preferredLoaderType);
            }

            var key = new ModMetadataCacheKey(modsDirectory, normalizedName, info.Length, info.LastWriteTimeUtc.Ticks, preferredLoaderType);
            if (_metadataCache.TryGetValue(key, out var cached))
            {
                return cached.IsEnabled == isEnabled ? cached : cached with { IsEnabled = isEnabled };
            }

            var parsed = ReadModFile(path, normalizedName, isEnabled, preferredLoaderType, info.Length);
            _metadataCache[key] = parsed;
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReadModFile(path, normalizedName, isEnabled, preferredLoaderType);
        }
    }

    public async Task<LocalModImportResult> ImportAsync(
        string instanceDirectoryName,
        IReadOnlyCollection<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count == 0)
        {
            return new LocalModImportResult(0, 0);
        }

        var sources = sourcePaths
            .Select(path =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                var fullPath = Path.GetFullPath(path);
                if (!File.Exists(fullPath))
                {
                    throw new FileNotFoundException("A selected mod file could not be found.", fullPath);
                }

                var fileName = Path.GetFileName(fullPath);
                if (!TryNormalizeFileName(fileName, out var normalizedName))
                {
                    throw new InvalidDataException($"Select a .jar mod file: {fileName}");
                }

                return (Path: fullPath, FileName: normalizedName);
            })
            .ToArray();

        var modsDirectory = GetModsDirectory(instanceDirectoryName);
        Directory.CreateDirectory(modsDirectory);
        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var diskPath in Directory.EnumerateFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var diskName = Path.GetFileName(diskPath);
            if (diskName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                knownNames.Add(diskName);
            }
            else if (diskName.EndsWith($".jar{DisabledSuffix}", StringComparison.OrdinalIgnoreCase))
            {
                knownNames.Add(diskName[..^DisabledSuffix.Length]);
            }
        }

        var importedCount = 0;
        var skippedCount = 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!knownNames.Add(source.FileName))
            {
                skippedCount++;
                continue;
            }

            var destination = Path.Combine(modsDirectory, source.FileName);
            var temporaryPath = Path.Combine(modsDirectory, $".{Guid.NewGuid():N}.part");
            try
            {
                await using (var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                }

                File.Move(temporaryPath, destination, overwrite: false);
                importedCount++;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        return new LocalModImportResult(importedCount, skippedCount);
    }

    public async Task ImportManualDownloadAsync(string instanceDirectoryName, string sourcePath, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var fileName = NormalizeFileName(Path.GetFileName(source));
        await using var input = File.OpenRead(source);
        using (var jar = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (jar.Entries.Count == 0)
            {
                throw new InvalidDataException("请选择已下载的 Minecraft 模组 JAR 文件。");
            }
        }

        var result = await ImportAsync(instanceDirectoryName, [source], cancellationToken);
        if (result.ImportedCount == 1)
        {
            return;
        }

        // A retry can find the JAR already copied if Sakana closed before saving the checklist.
        var installed = Path.Combine(GetModsDirectory(instanceDirectoryName), fileName);
        if (File.Exists(installed) && (File.GetAttributes(installed) & FileAttributes.ReparsePoint) == 0)
        {
            input.Position = 0;
            await using var current = File.OpenRead(installed);
            if (input.Length == current.Length)
            {
                var expected = await SHA256.HashDataAsync(input, cancellationToken);
                var actual = await SHA256.HashDataAsync(current, cancellationToken);
                if (expected.AsSpan().SequenceEqual(actual)) return;
            }
        }

        throw new InvalidDataException("实例中已有同名模组，无法确认与所选 JAR 一致。");
    }

    public Task SetEnabledAsync(
        string instanceDirectoryName,
        string fileName,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedName = NormalizeFileName(fileName);
        var modsDirectory = GetModsDirectory(instanceDirectoryName);
        Directory.CreateDirectory(modsDirectory);
        var enabledPath = Path.Combine(modsDirectory, normalizedName);
        var disabledPath = enabledPath + DisabledSuffix;

        if (isEnabled)
        {
            if (File.Exists(enabledPath))
            {
                return Task.CompletedTask;
            }

            if (!File.Exists(disabledPath))
            {
                throw new FileNotFoundException("The mod file no longer exists in this instance.", disabledPath);
            }

            File.Move(disabledPath, enabledPath, overwrite: false);
        }
        else
        {
            if (File.Exists(disabledPath))
            {
                return Task.CompletedTask;
            }

            if (!File.Exists(enabledPath))
            {
                throw new FileNotFoundException("The mod file no longer exists in this instance.", enabledPath);
            }

            File.Move(enabledPath, disabledPath, overwrite: false);
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string instanceDirectoryName, string fileName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedName = NormalizeFileName(fileName);
        var modsDirectory = GetModsDirectory(instanceDirectoryName);
        var enabledPath = Path.Combine(modsDirectory, normalizedName);
        var disabledPath = enabledPath + DisabledSuffix;
        var removed = false;
        if (File.Exists(enabledPath))
        {
            File.Delete(enabledPath);
            removed = true;
        }

        if (File.Exists(disabledPath))
        {
            File.Delete(disabledPath);
            removed = true;
        }

        if (!removed)
        {
            throw new FileNotFoundException("The mod file no longer exists in this instance.", enabledPath);
        }

        return Task.CompletedTask;
    }

    private string GetModsDirectory(string instanceDirectoryName) =>
        Path.Combine(dataDirectory, "instances", InstanceDirectoryName.Validate(instanceDirectoryName), "game", "mods");

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        MaxDepth = 32,
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly HashSet<string> BuiltinRuntimeModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft",
        "java",
        "fabricloader",
        "fabric-loader",
        "quilt_loader",
        "quilt-loader",
        "forge",
        "neoforge",
        "fml",
        "fmlcore",
        "javafml",
        "javafmllanguage",
        "lowcodelanguage",
        "mclanguage",
        "mcp"
    };

    private static MinecraftModFile ReadModFile(
        string path,
        string fileName,
        bool isEnabled,
        MinecraftLoaderType? preferredLoaderType = null,
        long? knownLength = null)
    {
        var displayName = Path.GetFileNameWithoutExtension(fileName);
        string? modId = null;
        string? version = null;
        string? description = null;
        string? authors = null;
        string? homepageUrl = null;
        IReadOnlyList<string>? requiredDeps = null;
        var providedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var jar = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var archive = new ZipArchive(jar, ZipArchiveMode.Read);
            var fabricEntry = archive.GetEntry("fabric.mod.json") ?? archive.GetEntry("quilt.mod.json");
            var tomlEntry = archive.GetEntry("META-INF/neoforge.mods.toml") ?? archive.GetEntry("META-INF/mods.toml");
            var preferForgeMetadata = preferredLoaderType is MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge;

            if (preferForgeMetadata && tomlEntry is not null && tomlEntry.Length <= MaximumFabricMetadataBytes)
            {
                ReadForgeTomlIntoFields(archive, tomlEntry, ref displayName, ref modId, ref version, ref description, ref authors, ref homepageUrl, ref requiredDeps);
            }
            else if (fabricEntry is not null && fabricEntry.Length <= MaximumFabricMetadataBytes)
            {
                ReadFabricOrQuiltIntoFields(fabricEntry, ref displayName, ref modId, ref version, ref description, ref authors, ref homepageUrl, ref requiredDeps, providedIds);
            }
            else if (tomlEntry is not null && tomlEntry.Length <= MaximumFabricMetadataBytes)
            {
                ReadForgeTomlIntoFields(archive, tomlEntry, ref displayName, ref modId, ref version, ref description, ref authors, ref homepageUrl, ref requiredDeps);
            }
            else if (archive.GetEntry("mcmod.info") is { } mcmodEntry && mcmodEntry.Length <= MaximumFabricMetadataBytes)
            {
                using var stream = ArchiveMetadataReader.Read(mcmodEntry, MaximumFabricMetadataBytes);
                using var document = JsonDocument.Parse(stream, LenientJsonOptions);
                JsonElement? firstMod = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                    ? document.RootElement[0]
                    : document.RootElement.ValueKind == JsonValueKind.Object &&
                      document.RootElement.TryGetProperty("modList", out var list) &&
                      list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
                        ? list[0]
                        : null;
                if (firstMod is { ValueKind: JsonValueKind.Object } modObj)
                {
                    modId = ReadString(modObj, "modid");
                    version = ReadString(modObj, "version");
                    displayName = ReadString(modObj, "name") ?? displayName;
                    description = ReadString(modObj, "description");
                    homepageUrl = ReadString(modObj, "url");
                    if (modObj.TryGetProperty("authorList", out var authorList) && authorList.ValueKind == JsonValueKind.Array)
                    {
                        var names = authorList.EnumerateArray()
                            .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                            .Select(e => e.GetString()!.Trim())
                            .Take(4)
                            .ToArray();
                        if (names.Length > 0) authors = string.Join(", ", names);
                    }
                }
            }

            var nestedPrimary = CollectNestedJarProvidedModIds(archive, providedIds, preferForgeMetadata);
            if (string.IsNullOrWhiteSpace(modId))
            {
                // Language providers / Jar-in-Jar fat wrappers (such as Kotlin for Forge) often declare metadata
                // in an embedded jar or META-INF/MANIFEST.MF rather than a top-level mods.toml.
                if (nestedPrimary is { ModId: not null })
                {
                    modId = nestedPrimary.ModId;
                    if (!string.IsNullOrWhiteSpace(nestedPrimary.DisplayName)) displayName = nestedPrimary.DisplayName;
                    version ??= nestedPrimary.Version;
                    description ??= nestedPrimary.Description;
                    authors ??= nestedPrimary.Authors;
                    homepageUrl ??= nestedPrimary.HomepageUrl;
                }

                var (manifestTitle, manifestVersion) = ReadManifestTitleAndVersion(archive);
                version ??= manifestVersion;
                if (string.IsNullOrWhiteSpace(modId) && !string.IsNullOrWhiteSpace(manifestTitle))
                {
                    displayName = manifestTitle;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // Keep unreadable archives visible by their filename so users can remove them.
        }

        if (!string.IsNullOrWhiteSpace(modId))
        {
            providedIds.Remove(modId);
        }

        return new MinecraftModFile(
            fileName,
            displayName,
            modId,
            version,
            knownLength ?? (File.Exists(path) ? new FileInfo(path).Length : 0),
            isEnabled,
            TrimDescription(description),
            authors,
            NormalizeHttpUrl(homepageUrl),
            requiredDeps is { Count: > 0 } ? requiredDeps : null,
            providedIds.Count > 0 ? providedIds.ToArray() : null);
    }

    private static void ReadFabricOrQuiltIntoFields(
        ZipArchiveEntry fabricEntry,
        ref string displayName,
        ref string? modId,
        ref string? version,
        ref string? description,
        ref string? authors,
        ref string? homepageUrl,
        ref IReadOnlyList<string>? requiredDeps,
        HashSet<string> providedIds)
    {
        using var stream = ArchiveMetadataReader.Read(fabricEntry, MaximumFabricMetadataBytes);
        using var document = JsonDocument.Parse(stream, LenientJsonOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("quilt_loader", out var quiltLoader) && quiltLoader.ValueKind == JsonValueKind.Object)
        {
            modId = ReadString(quiltLoader, "id");
            version = ReadString(quiltLoader, "version");
            if (quiltLoader.TryGetProperty("metadata", out var qMeta) && qMeta.ValueKind == JsonValueKind.Object)
            {
                displayName = ReadString(qMeta, "name") ?? displayName;
                description = ReadString(qMeta, "description");
                authors = ReadQuiltAuthors(qMeta);
                if (qMeta.TryGetProperty("contact", out var qContact) && qContact.ValueKind == JsonValueKind.Object)
                {
                    homepageUrl = ReadString(qContact, "homepage") ?? ReadString(qContact, "sources");
                }
            }

            CollectProvides(quiltLoader, providedIds);
            requiredDeps = ReadQuiltDependencies(quiltLoader);
        }
        else
        {
            modId = ReadString(root, "id");
            version = ReadString(root, "version");
            displayName = ReadString(root, "name") ?? displayName;
            description = ReadString(root, "description");
            authors = ReadFabricAuthors(root);
            if (root.TryGetProperty("contact", out var contact) && contact.ValueKind == JsonValueKind.Object)
            {
                homepageUrl = ReadString(contact, "homepage") ?? ReadString(contact, "sources");
            }

            CollectProvides(root, providedIds);
            requiredDeps = ReadFabricDependencies(root);
        }
    }

    private static void ReadForgeTomlIntoFields(
        ZipArchive archive,
        ZipArchiveEntry tomlEntry,
        ref string displayName,
        ref string? modId,
        ref string? version,
        ref string? description,
        ref string? authors,
        ref string? homepageUrl,
        ref IReadOnlyList<string>? requiredDeps)
    {
        using var reader = new StreamReader(ArchiveMetadataReader.Read(tomlEntry, MaximumFabricMetadataBytes));
        var tomlText = reader.ReadToEnd();
        var rich = ParseForgeModsTomlRich(tomlText);
        modId = rich.ModId;
        if (!string.IsNullOrWhiteSpace(rich.DisplayName))
        {
            displayName = rich.DisplayName;
        }

        version = string.Equals(rich.Version, "${file.jarVersion}", StringComparison.OrdinalIgnoreCase)
            ? ReadManifestImplementationVersion(archive) ?? rich.Version
            : rich.Version;
        description = rich.Description;
        authors = rich.Authors;
        homepageUrl = rich.HomepageUrl;
        requiredDeps = rich.RequiredDependencies;
    }

    private static void CollectProvides(JsonElement container, HashSet<string> providedIds)
    {
        if (!container.TryGetProperty("provides", out var provides) || provides.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in provides.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var id = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(id)) providedIds.Add(id);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var id = ReadString(item, "id")?.Trim();
                if (!string.IsNullOrWhiteSpace(id)) providedIds.Add(id);
            }
        }
    }

    private sealed record NestedPrimaryMetadata(
        string? ModId,
        string? DisplayName,
        string? Version,
        string? Description,
        string? Authors,
        string? HomepageUrl);

    private static NestedPrimaryMetadata? CollectNestedJarProvidedModIds(ZipArchive archive, HashSet<string> providedIds, bool preferForgeMetadata)
    {
        NestedPrimaryMetadata? primaryNested = null;
        var nestedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if ((normalized.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("META-INF/jarjar/", StringComparison.OrdinalIgnoreCase)) &&
                normalized.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                entry.Length is > 0 and <= MaximumNestedJarBytes)
            {
                nestedPaths.Add(entry.FullName);
            }
        }

        if (archive.GetEntry("META-INF/jarjar/metadata.json") is { Length: > 0 and <= MaximumFabricMetadataBytes } jarJarMeta)
        {
            try
            {
                using var stream = ArchiveMetadataReader.Read(jarJarMeta, MaximumFabricMetadataBytes);
                using var doc = JsonDocument.Parse(stream, LenientJsonOptions);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("jars", out var jars) &&
                    jars.ValueKind == JsonValueKind.Array)
                {
                    foreach (var jar in jars.EnumerateArray())
                    {
                        if (jar.ValueKind != JsonValueKind.Object) continue;
                        if (jar.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                        {
                            var p = pEl.GetString()?.Replace('\\', '/');
                            if (!string.IsNullOrWhiteSpace(p)) nestedPaths.Add(p);
                        }

                        if (jar.TryGetProperty("identifier", out var idEl) && idEl.ValueKind == JsonValueKind.Object)
                        {
                            var artifact = ReadString(idEl, "artifact")?.Trim();
                            if (!string.IsNullOrWhiteSpace(artifact)) providedIds.Add(artifact);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        var inspected = 0;
        foreach (var nestedPath in nestedPaths)
        {
            if (++inspected > 40) break;
            var nestedEntry = archive.GetEntry(nestedPath)
                ?? archive.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), nestedPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (nestedEntry is null || nestedEntry.Length is <= 0 or > MaximumNestedJarBytes) continue;
            try
            {
                using var mem = ArchiveMetadataReader.Read(nestedEntry, MaximumNestedJarBytes);
                using var nestedZip = new ZipArchive(mem, ZipArchiveMode.Read, leaveOpen: false);
                var innerToml = nestedZip.GetEntry("META-INF/neoforge.mods.toml") ?? nestedZip.GetEntry("META-INF/mods.toml");
                var innerFabric = nestedZip.GetEntry("fabric.mod.json") ?? nestedZip.GetEntry("quilt.mod.json");

                if (preferForgeMetadata && innerToml is { Length: <= MaximumFabricMetadataBytes })
                {
                    using var sr = new StreamReader(ArchiveMetadataReader.Read(innerToml, MaximumFabricMetadataBytes));
                    var rich = ParseForgeModsTomlRich(sr.ReadToEnd());
                    if (!string.IsNullOrWhiteSpace(rich.ModId))
                    {
                        providedIds.Add(rich.ModId);
                        var innerVer = string.Equals(rich.Version, "${file.jarVersion}", StringComparison.OrdinalIgnoreCase)
                            ? ReadManifestImplementationVersion(nestedZip) ?? ReadManifestImplementationVersion(archive)
                            : rich.Version;
                        primaryNested ??= new NestedPrimaryMetadata(rich.ModId, rich.DisplayName, innerVer, rich.Description, rich.Authors, rich.HomepageUrl);
                    }
                }
                else if (innerFabric is { Length: <= MaximumFabricMetadataBytes })
                {
                    using var fs = ArchiveMetadataReader.Read(innerFabric, MaximumFabricMetadataBytes);
                    using var fdoc = JsonDocument.Parse(fs, LenientJsonOptions);
                    if (fdoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var container = fdoc.RootElement.TryGetProperty("quilt_loader", out var ql) && ql.ValueKind == JsonValueKind.Object
                            ? ql
                            : fdoc.RootElement;
                        var innerId = ReadString(container, "id")?.Trim();
                        if (!string.IsNullOrWhiteSpace(innerId))
                        {
                            providedIds.Add(innerId);
                            primaryNested ??= new NestedPrimaryMetadata(innerId, ReadString(container, "name"), ReadString(container, "version"), ReadString(container, "description"), null, null);
                        }
                        CollectProvides(container, providedIds);
                    }
                }
                else if (innerToml is { Length: <= MaximumFabricMetadataBytes })
                {
                    using var sr = new StreamReader(ArchiveMetadataReader.Read(innerToml, MaximumFabricMetadataBytes));
                    var rich = ParseForgeModsTomlRich(sr.ReadToEnd());
                    if (!string.IsNullOrWhiteSpace(rich.ModId))
                    {
                        providedIds.Add(rich.ModId);
                        var innerVer = string.Equals(rich.Version, "${file.jarVersion}", StringComparison.OrdinalIgnoreCase)
                            ? ReadManifestImplementationVersion(nestedZip) ?? ReadManifestImplementationVersion(archive)
                            : rich.Version;
                        primaryNested ??= new NestedPrimaryMetadata(rich.ModId, rich.DisplayName, innerVer, rich.Description, rich.Authors, rich.HomepageUrl);
                    }
                }
            }
            catch
            {
            }
        }

        return primaryNested;
    }

    internal sealed record ForgeTomlMetadata(
        string? ModId,
        string? DisplayName,
        string? Version,
        string? Description,
        string? Authors,
        string? HomepageUrl,
        IReadOnlyList<string> RequiredDependencies);

    internal static ForgeTomlMetadata ParseForgeModsTomlRich(string toml)
    {
        var (modId, displayName, version) = ParseForgeModsToml(toml);
        string? description = null;
        string? authors = null;
        string? homepageUrl = null;
        var deps = new List<string>();
        var inModsSection = false;
        var seenFirstModsBlock = false;
        var inDepsSection = false;
        string? currentDepModId = null;
        bool currentDepMandatory = true;
        string? currentDepSide = null;
        string? activeMultilineDelim = null;

        void FlushDep()
        {
            var isServerOnly = string.Equals(currentDepSide, "SERVER", StringComparison.OrdinalIgnoreCase);
            if (inDepsSection &&
                currentDepMandatory &&
                !isServerOnly &&
                !string.IsNullOrWhiteSpace(currentDepModId) &&
                !BuiltinRuntimeModIds.Contains(currentDepModId) &&
                !string.Equals(currentDepModId, modId, StringComparison.OrdinalIgnoreCase) &&
                !deps.Contains(currentDepModId, StringComparer.OrdinalIgnoreCase))
            {
                deps.Add(currentDepModId);
            }

            currentDepModId = null;
            currentDepMandatory = true;
            currentDepSide = null;
        }

        foreach (var rawLine in toml.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (activeMultilineDelim is not null)
            {
                if (rawLine.Contains(activeMultilineDelim, StringComparison.Ordinal))
                {
                    activeMultilineDelim = null;
                }

                continue;
            }

            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("[[", StringComparison.Ordinal) && line.EndsWith("]]", StringComparison.Ordinal))
            {
                FlushDep();
                var section = line[2..^2].Trim();
                if (string.Equals(section, "mods", StringComparison.OrdinalIgnoreCase))
                {
                    inModsSection = !seenFirstModsBlock;
                    seenFirstModsBlock = true;
                    inDepsSection = false;
                }
                else if (section.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                {
                    inModsSection = false;
                    inDepsSection = true;
                }
                else
                {
                    inModsSection = false;
                    inDepsSection = false;
                }

                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                FlushDep();
                inModsSection = false;
                inDepsSection = false;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var rawVal = line[(eq + 1)..].Trim();

            if (rawVal.StartsWith("'''", StringComparison.Ordinal) || rawVal.StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                var delim = rawVal[..3];
                var rest = rawVal[3..];
                var endIdx = rest.IndexOf(delim, StringComparison.Ordinal);
                if (endIdx >= 0)
                {
                    var singleLineVal = rest[..endIdx].Trim();
                    if (inModsSection && key.Equals("description", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(singleLineVal))
                    {
                        description ??= singleLineVal;
                    }
                }
                else
                {
                    activeMultilineDelim = delim;
                    var firstLine = rest.Trim();
                    if (inModsSection && key.Equals("description", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(firstLine))
                    {
                        description ??= firstLine;
                    }
                }

                continue;
            }

            var value = UnquoteTomlValue(rawVal);
            if (string.IsNullOrWhiteSpace(value)) continue;

            if (inModsSection)
            {
                if (key.Equals("authors", StringComparison.OrdinalIgnoreCase)) authors ??= value;
                else if (key.Equals("displayURL", StringComparison.OrdinalIgnoreCase)) homepageUrl ??= value;
                else if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) description ??= value.Trim('\'', '"', ' ');
            }
            else if (inDepsSection)
            {
                if (key.Equals("modId", StringComparison.OrdinalIgnoreCase)) currentDepModId = value;
                else if (key.Equals("mandatory", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out var mand)) currentDepMandatory = mand;
                else if (key.Equals("type", StringComparison.OrdinalIgnoreCase)) currentDepMandatory = value.Equals("required", StringComparison.OrdinalIgnoreCase);
                else if (key.Equals("side", StringComparison.OrdinalIgnoreCase)) currentDepSide = value;
            }
        }

        FlushDep();
        return new ForgeTomlMetadata(modId, displayName, version, description, authors, homepageUrl, deps);
    }

    private static string? ReadFabricAuthors(JsonElement root)
    {
        if (!root.TryGetProperty("authors", out var authorsEl) || authorsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in authorsEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                list.Add(item.GetString()!.Trim());
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var name = ReadString(item, "name");
                if (!string.IsNullOrWhiteSpace(name)) list.Add(name.Trim());
            }

            if (list.Count >= 4) break;
        }

        return list.Count > 0 ? string.Join(", ", list) : null;
    }

    private static string? ReadQuiltAuthors(JsonElement metadata)
    {
        if (!metadata.TryGetProperty("contributors", out var contrib) || contrib.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var names = contrib.EnumerateObject().Select(p => p.Name.Trim()).Where(n => n.Length > 0).Take(4).ToArray();
        return names.Length > 0 ? string.Join(", ", names) : null;
    }

    private static IReadOnlyList<string> ReadFabricDependencies(JsonElement root)
    {
        if (!root.TryGetProperty("depends", out var depends) || depends.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return depends.EnumerateObject()
            .Select(p => p.Name.Trim())
            .Where(id => id.Length > 0 && !BuiltinRuntimeModIds.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> ReadQuiltDependencies(JsonElement quiltLoader)
    {
        if (!quiltLoader.TryGetProperty("depends", out var depends) || depends.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<string>();
        foreach (var dep in depends.EnumerateArray())
        {
            if (dep.ValueKind == JsonValueKind.String)
            {
                var id = dep.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(id) && !BuiltinRuntimeModIds.Contains(id)) list.Add(id);
            }
            else if (dep.ValueKind == JsonValueKind.Object)
            {
                var optional = dep.TryGetProperty("optional", out var opt) && opt.ValueKind == JsonValueKind.True;
                if (optional) continue;
                var id = ReadString(dep, "id")?.Trim();
                if (!string.IsNullOrWhiteSpace(id) && !BuiltinRuntimeModIds.Contains(id)) list.Add(id);
            }
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? TrimDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var compact = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return compact.Length > 180 ? compact[..177] + "…" : compact;
    }

    private static string? NormalizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.ToString()
            : null;
    }

    internal static (string? ModId, string? DisplayName, string? Version) ParseForgeModsToml(string toml)
    {
        string? modId = null;
        string? displayName = null;
        string? version = null;
        var inModsSection = false;
        var seenFirstModsBlock = false;

        foreach (var rawLine in toml.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("[[", StringComparison.Ordinal) && line.EndsWith("]]", StringComparison.Ordinal))
            {
                var section = line[2..^2].Trim();
                if (string.Equals(section, "mods", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenFirstModsBlock)
                    {
                        break;
                    }

                    inModsSection = true;
                    seenFirstModsBlock = true;
                }
                else
                {
                    inModsSection = false;
                }

                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inModsSection = false;
                continue;
            }

            if (!inModsSection) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = UnquoteTomlValue(line[(eq + 1)..].Trim());
            if (string.IsNullOrWhiteSpace(value)) continue;

            if (key.Equals("modId", StringComparison.OrdinalIgnoreCase)) modId ??= value;
            else if (key.Equals("displayName", StringComparison.OrdinalIgnoreCase)) displayName ??= value;
            else if (key.Equals("version", StringComparison.OrdinalIgnoreCase)) version ??= value;
        }

        return (modId, displayName, version);
    }

    private static string StripTomlComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && !inSingle && (i == 0 || line[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '#' && !inDouble && !inSingle) return line[..i];
        }

        return line;
    }

    private static string UnquoteTomlValue(string raw)
    {
        if (raw.Length >= 2 && ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\'')))
        {
            return raw[1..^1].Trim();
        }

        return raw.Trim();
    }

    private static string? ReadManifestImplementationVersion(ZipArchive archive) =>
        ReadManifestTitleAndVersion(archive).Version;

    private static (string? Title, string? Version) ReadManifestTitleAndVersion(ZipArchive archive)
    {
        var manifestEntry = archive.GetEntry("META-INF/MANIFEST.MF");
        if (manifestEntry is null || manifestEntry.Length > MaximumManifestBytes)
        {
            return (null, null);
        }

        string? title = null;
        string? version = null;
        using var reader = new StreamReader(ArchiveMetadataReader.Read(manifestEntry, MaximumManifestBytes));
        while (reader.ReadLine() is { } line)
        {
            if (version is null && line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["Implementation-Version:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    version = value;
                }
            }
            else if (title is null && line.StartsWith("Implementation-Title:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["Implementation-Title:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    title = value;
                }
            }
        }

        return (title, version);
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string NormalizeFileName(string fileName) => TryNormalizeFileName(fileName, out var normalizedName)
        ? normalizedName
        : throw new InvalidDataException("The mod filename is invalid. Select a .jar file in the instance's mods folder.");

    private static bool TryNormalizeFileName(string? fileName, out string normalizedName)
    {
        normalizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName is "." or ".." ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
            fileName.Any(char.IsControl) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        normalizedName = fileName;
        return true;
    }
}

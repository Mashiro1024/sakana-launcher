using System.IO.Compression;
using Sakana.Domain;

namespace Sakana.Application;

public sealed partial class LauncherService
{
    public Task<LocalArchiveFormat> DetectLocalArchiveFormatAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
            var fullPath = Path.GetFullPath(archivePath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("找不到所选的整合包或备份压缩包。", fullPath);
            }

            ZipArchive archive;
            try
            {
                archive = ZipFile.OpenRead(fullPath);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException("所选文件不是有效的 ZIP 压缩包或文件已损坏。", exception);
            }

            using (archive)
            {
                if (archive.Entries.Count > MaxInstanceArchiveEntries)
                {
                    throw new InvalidDataException("压缩包包含的条目数量超过安全上限。");
                }

                var hasSakanaBackup = false;
                var hasModrinthIndex = false;
                ZipArchiveEntry? rootManifest = null;
                var hasPrismMetadata = false;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var normalized = entry.FullName.Replace('\\', '/');
                    if (ExternalArchiveAnalyzer.IsArchiveMetadataClutter(normalized)) continue;
                    LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);

                    var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length == 1)
                    {
                        var fileName = segments[0];
                        if (fileName.Equals("sakana-instance.json", StringComparison.OrdinalIgnoreCase)) hasSakanaBackup = true;
                        else if (fileName.Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase)) hasModrinthIndex = true;
                        else if (fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) && rootManifest is null) rootManifest = entry;
                        else if (fileName.Equals("mmc-pack.json", StringComparison.OrdinalIgnoreCase) || fileName.Equals("instance.cfg", StringComparison.OrdinalIgnoreCase)) hasPrismMetadata = true;
                    }
                    else if (segments.Length == 2 &&
                             (segments[1].Equals("mmc-pack.json", StringComparison.OrdinalIgnoreCase) ||
                              segments[1].Equals("instance.cfg", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasPrismMetadata = true;
                    }
                }

                if (hasSakanaBackup) return LocalArchiveFormat.SakanaBackup;
                if (hasModrinthIndex) return LocalArchiveFormat.ModrinthMrpack;
                if (rootManifest is not null && ExternalArchiveAnalyzer.IsCurseForgeManifestEntry(rootManifest)) return LocalArchiveFormat.CurseForgeZip;
                if (hasPrismMetadata) return LocalArchiveFormat.PrismMultiMcZip;

                var genericLayout = ExternalArchiveAnalyzer.TryAnalyzeGenericModpackLayout(archive, fullPath, inspectModJars: false, cancellationToken);
                return genericLayout is not null ? LocalArchiveFormat.GenericModpackZip : LocalArchiveFormat.Unknown;
            }
        }, cancellationToken);

    public Task<GenericModpackArchiveDescription> InspectGenericModpackArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
            var fullPath = Path.GetFullPath(archivePath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("找不到所选的整合包压缩包。", fullPath);
            }

            using var archive = ZipFile.OpenRead(fullPath);
            var layout = ExternalArchiveAnalyzer.TryAnalyzeGenericModpackLayout(archive, fullPath, inspectModJars: true, cancellationToken)
                ?? throw new InvalidDataException("未在该 ZIP 中检测到常见的 Minecraft 整合包目录结构（如 mods、config、resourcepacks、shaderpacks 或 saves）。");
            return layout.Description;
        }, cancellationToken);

    public async Task<InstanceProfile> ImportGenericModpackArchiveAsync(
        string archivePath,
        string instanceName,
        string minecraftVersion,
        MinecraftLoaderType loaderType,
        string? loaderVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftVersion);

        var fullArchivePath = Path.GetFullPath(archivePath.Trim());
        if (!File.Exists(fullArchivePath))
        {
            throw new FileNotFoundException("找不到所选的整合包压缩包。", fullArchivePath);
        }

        var normalizedName = InstanceDirectoryName.ValidateNewName(InstanceLaunchSettingsValidator.NormalizeRequired(instanceName, "实例名称", 64));
        var normalizedVersion = InstanceLaunchSettingsValidator.NormalizeRequired(minecraftVersion, "Minecraft 版本", 80);
        using var storageScope = ReserveStorageActivityScope();
        await EnsureUniqueProfileNameAsync(normalizedName, exceptProfileId: null, cancellationToken: cancellationToken);
        EnsureInstanceDirectoryAvailable(normalizedName);

        var resolvedLoaderVersion = string.IsNullOrWhiteSpace(loaderVersion) ? null : loaderVersion.Trim();
        if (loaderType == MinecraftLoaderType.Vanilla)
        {
            resolvedLoaderVersion = null;
        }
        else if (resolvedLoaderVersion is null)
        {
            var available = loaderType switch
            {
                MinecraftLoaderType.Fabric => await fabricLoaderCatalog.GetVersionsAsync(normalizedVersion, cancellationToken),
                MinecraftLoaderType.Quilt => await quiltLoaderCatalog.GetVersionsAsync(normalizedVersion, cancellationToken),
                _ => await forgeNeoForgeLoaderCatalog.GetVersionsAsync(loaderType, normalizedVersion, cancellationToken)
            };
            resolvedLoaderVersion = available.FirstOrDefault(v => v.IsStable)?.Version
                ?? available.FirstOrDefault()?.Version
                ?? throw new ArgumentException($"无法自动匹配 Minecraft {normalizedVersion} 的 {loaderType} 加载器版本，请先选择一个加载器版本。", nameof(loaderVersion));
        }

        ExternalArchiveAnalyzer.GenericModpackArchiveLayout layout;
        using (var archive = ZipFile.OpenRead(fullArchivePath))
        {
            layout = ExternalArchiveAnalyzer.TryAnalyzeGenericModpackLayout(archive, fullArchivePath, inspectModJars: false, cancellationToken)
                ?? throw new InvalidDataException("未在该 ZIP 中检测到有效的 Minecraft 整合包目录结构。");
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
            var gameDestDir = Path.Combine(stagingDir, "game");
            Directory.CreateDirectory(gameDestDir);

            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(fullArchivePath);
                long extractedBytes = 0;
                int extractedCount = 0;
                var copyBuffer = new byte[64 * 1024];
                var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fullGamePrefix = gameDestDir.EndsWith(Path.DirectorySeparatorChar)
                    ? gameDestDir
                    : gameDestDir + Path.DirectorySeparatorChar;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var normalized = entry.FullName.Replace('\\', '/');
                    if (ExternalArchiveAnalyzer.IsArchiveMetadataClutter(normalized)) continue;
                    LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);

                    ExternalArchiveAnalyzer.RejectArchiveLink(entry);

                    if (!ExternalArchiveAnalyzer.TryMapGenericGameRelativePath(normalized, layout.GameRootPrefix, out var relFromGame)) continue;
                    if (ExternalArchiveAnalyzer.ShouldExcludeGenericGameFile(relFromGame)) continue;

                    extractedCount++;
                    if (extractedCount > MaxInstanceArchiveEntries)
                    {
                        throw new InvalidDataException("整合包压缩包文件数量超过安全上限。");
                    }

                    var targetPath = Path.GetFullPath(Path.Combine(gameDestDir, relFromGame.Replace('/', Path.DirectorySeparatorChar)));
                    if (!targetPath.StartsWith(fullGamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("整合包压缩包包含越界文件路径。");
                    }

                    var parentDir = Path.GetDirectoryName(targetPath)!;
                    if (createdDirs.Add(parentDir)) Directory.CreateDirectory(parentDir);

                    using var sourceStream = entry.Open();
                    using var destStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                    int bytesRead;
                    while ((bytesRead = sourceStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        extractedBytes += bytesRead;
                        if (extractedBytes > MaxInstanceArchiveUncompressedBytes)
                        {
                            throw new InvalidDataException("整合包压缩包实际解压体积超过安全上限。");
                        }

                        destStream.Write(copyBuffer, 0, bytesRead);
                    }
                }
            }, cancellationToken);

            var profile = await CreateProfileRecordAsync(
                normalizedName, normalizedVersion, loaderType, resolvedLoaderVersion,
                modrinthPackPath: null, modrinthSelectedOptionalFilesJson: "[]",
                cancellationToken, validateLoaderAvailability: false);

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

    public Task<PrismArchiveDescription> InspectPrismArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
            var fullPath = Path.GetFullPath(archivePath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("找不到所选的 Prism / MultiMC 压缩包。", fullPath);
            }

            using var archive = ZipFile.OpenRead(fullPath);
            var layout = ExternalArchiveAnalyzer.AnalyzePrismArchive(archive, fullPath, cancellationToken);
            return layout.Description;
        }, cancellationToken);

    public async Task<InstanceProfile> ImportPrismArchiveAsync(
        string archivePath,
        string instanceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        var fullArchivePath = Path.GetFullPath(archivePath.Trim());
        var normalizedName = InstanceDirectoryName.ValidateNewName(InstanceLaunchSettingsValidator.NormalizeRequired(instanceName, "实例名称", 64));
        using var storageScope = ReserveStorageActivityScope();
        await EnsureUniqueProfileNameAsync(normalizedName, exceptProfileId: null, cancellationToken: cancellationToken);
        EnsureInstanceDirectoryAvailable(normalizedName);

        ExternalArchiveAnalyzer.PrismArchiveLayout layout;
        using (var archive = ZipFile.OpenRead(fullArchivePath))
        {
            layout = ExternalArchiveAnalyzer.AnalyzePrismArchive(archive, fullArchivePath, cancellationToken);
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
            var gameDestDir = Path.Combine(stagingDir, "game");
            Directory.CreateDirectory(gameDestDir);

            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(fullArchivePath);
                long extractedBytes = 0;
                int extractedCount = 0;
                var copyBuffer = new byte[64 * 1024];
                var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fullGamePrefix = gameDestDir.EndsWith(Path.DirectorySeparatorChar)
                    ? gameDestDir
                    : gameDestDir + Path.DirectorySeparatorChar;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var normalized = entry.FullName.Replace('\\', '/');
                    LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);

                    ExternalArchiveAnalyzer.RejectArchiveLink(entry);
                    if (!ExternalArchiveAnalyzer.TryMapPrismGameRelativePath(normalized, layout.RootPrefix, out var relFromGame)) continue;
                    if (ExternalArchiveAnalyzer.ShouldExcludeGenericGameFile(relFromGame)) continue;

                    extractedCount++;
                    if (extractedCount > MaxInstanceArchiveEntries)
                    {
                        throw new InvalidDataException("Prism / MultiMC 压缩包文件数量超过安全上限。");
                    }

                    var targetPath = Path.GetFullPath(Path.Combine(gameDestDir, relFromGame.Replace('/', Path.DirectorySeparatorChar)));
                    if (!targetPath.StartsWith(fullGamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("Prism / MultiMC 压缩包包含越界文件路径。");
                    }

                    var parentDir = Path.GetDirectoryName(targetPath)!;
                    if (createdDirs.Add(parentDir)) Directory.CreateDirectory(parentDir);

                    using var sourceStream = entry.Open();
                    using var destStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                    int bytesRead;
                    while ((bytesRead = sourceStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        extractedBytes += bytesRead;
                        if (extractedBytes > MaxInstanceArchiveUncompressedBytes)
                        {
                            throw new InvalidDataException("Prism / MultiMC 压缩包实际解压体积超过安全上限。");
                        }

                        destStream.Write(copyBuffer, 0, bytesRead);
                    }
                }
            }, cancellationToken);

            var desc = layout.Description;
            var hasCustomLaunch = desc.MinMemoryMb.HasValue || desc.MaxMemoryMb.HasValue;
            var minMem = desc.MinMemoryMb.HasValue ? Math.Clamp(desc.MinMemoryMb.Value, MinimumMemoryLimitMb, MaximumMemoryLimitMb) : 512;
            var maxMem = desc.MaxMemoryMb.HasValue ? Math.Clamp(desc.MaxMemoryMb.Value, Math.Max(minMem, MinimumMemoryLimitMb), MaximumMemoryLimitMb) : Math.Max(minMem, 4096);

            var profile = (await CreateProfileRecordAsync(
                normalizedName, desc.MinecraftVersion, desc.LoaderType, desc.LoaderVersion,
                modrinthPackPath: null, modrinthSelectedOptionalFilesJson: "[]",
                cancellationToken, validateLoaderAvailability: false)) with
            {
                UseAutomaticMemory = !desc.MaxMemoryMb.HasValue,
                MinMemoryMb = minMem,
                MaxMemoryMb = maxMem,
                CustomJavaArguments = string.Empty,
                UseGlobalLaunchSettings = !hasCustomLaunch
            };

            if (!string.IsNullOrWhiteSpace(desc.Notes))
            {
                try { await File.WriteAllTextAsync(Path.Combine(stagingDir, "notes.txt"), desc.Notes, cancellationToken); } catch { }
            }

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

    public Task<IReadOnlyList<ExternalMinecraftVersionCandidate>> ScanExternalMinecraftDirectoryAsync(
        string minecraftRootDirectory,
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ExternalMinecraftVersionCandidate>>(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(minecraftRootDirectory);
            var root = Path.GetFullPath(minecraftRootDirectory.Trim());
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException($"找不到目录：{root}");
            }

            string versionsDir;
            string effectiveRoot;
            if (Directory.Exists(Path.Combine(root, ".minecraft", "versions")))
            {
                effectiveRoot = Path.Combine(root, ".minecraft");
                versionsDir = Path.Combine(effectiveRoot, "versions");
            }
            else if (Directory.Exists(Path.Combine(root, "versions")))
            {
                effectiveRoot = root;
                versionsDir = Path.Combine(effectiveRoot, "versions");
            }
            else if (string.Equals(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "versions", StringComparison.OrdinalIgnoreCase))
            {
                versionsDir = root;
                effectiveRoot = Directory.GetParent(root)?.FullName ?? root;
            }
            else
            {
                return [];
            }

            var candidates = new List<ExternalMinecraftVersionCandidate>();
            foreach (var verDir in Directory.EnumerateDirectories(versionsDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(verDir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (IOException) { continue; }

                var verName = Path.GetFileName(verDir);
                var jsonPath = Path.Combine(verDir, $"{verName}.json");
                if (!File.Exists(jsonPath)) continue;

                var (mcVersion, loaderType, loaderVersion) = ExternalArchiveAnalyzer.ParseExternalVersionJson(jsonPath, verName);
                if (string.IsNullOrWhiteSpace(mcVersion)) continue;

                var isIsolated = Directory.Exists(Path.Combine(verDir, "saves")) ||
                                 Directory.Exists(Path.Combine(verDir, "mods")) ||
                                 Directory.Exists(Path.Combine(verDir, "config")) ||
                                 File.Exists(Path.Combine(verDir, "options.txt"));
                var gameDir = isIsolated ? verDir : effectiveRoot;

                candidates.Add(new ExternalMinecraftVersionCandidate(
                    verName, verDir, gameDir, mcVersion, loaderType, loaderVersion, isIsolated,
                    ExternalArchiveAnalyzer.CountValidWorlds(Path.Combine(gameDir, "saves")),
                    ExternalArchiveAnalyzer.CountModJars(Path.Combine(gameDir, "mods")),
                    ExternalArchiveAnalyzer.HasAnyFiles(Path.Combine(gameDir, "resourcepacks")),
                    ExternalArchiveAnalyzer.HasAnyFiles(Path.Combine(gameDir, "shaderpacks"))));
            }

            return candidates
                .OrderByDescending(c => c.IsVersionIsolated)
                .ThenBy(c => c.VersionName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);

    public async Task<InstanceProfile> ImportExternalMinecraftVersionAsync(
        ExternalMinecraftVersionCandidate candidate,
        string instanceName,
        bool copyWorlds = true,
        bool copyMods = true,
        bool copyConfigAndPacks = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);

        var normalizedName = InstanceDirectoryName.ValidateNewName(InstanceLaunchSettingsValidator.NormalizeRequired(instanceName, "实例名称", 64));
        using var storageScope = ReserveStorageActivityScope();
        await EnsureUniqueProfileNameAsync(normalizedName, exceptProfileId: null, cancellationToken: cancellationToken);
        EnsureInstanceDirectoryAvailable(normalizedName);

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
            var gameDestDir = Path.Combine(stagingDir, "game");
            Directory.CreateDirectory(gameDestDir);

            await Task.Run(() =>
            {
                var sourceGameDir = Path.GetFullPath(candidate.GameDirectory);
                if (!Directory.Exists(sourceGameDir)) return;

                if (copyWorlds) ExternalArchiveAnalyzer.CopySafeSubDirectory(Path.Combine(sourceGameDir, "saves"), Path.Combine(gameDestDir, "saves"), cancellationToken);
                if (copyMods) ExternalArchiveAnalyzer.CopySafeSubDirectory(Path.Combine(sourceGameDir, "mods"), Path.Combine(gameDestDir, "mods"), cancellationToken);

                if (copyConfigAndPacks)
                {
                    foreach (var sub in new[] { "config", "resourcepacks", "shaderpacks", "screenshots" })
                    {
                        ExternalArchiveAnalyzer.CopySafeSubDirectory(Path.Combine(sourceGameDir, sub), Path.Combine(gameDestDir, sub), cancellationToken);
                    }

                    foreach (var file in new[] { "options.txt", "optionsof.txt", "servers.dat" })
                    {
                        var srcFile = Path.Combine(sourceGameDir, file);
                        if (File.Exists(srcFile) && (File.GetAttributes(srcFile) & FileAttributes.ReparsePoint) == 0)
                        {
                            File.Copy(srcFile, Path.Combine(gameDestDir, file), overwrite: true);
                        }
                    }
                }
            }, cancellationToken);

            var profile = await CreateProfileRecordAsync(
                normalizedName, candidate.MinecraftVersion, candidate.LoaderType, candidate.LoaderVersion,
                modrinthPackPath: null, modrinthSelectedOptionalFilesJson: "[]",
                cancellationToken, validateLoaderAvailability: false);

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
}

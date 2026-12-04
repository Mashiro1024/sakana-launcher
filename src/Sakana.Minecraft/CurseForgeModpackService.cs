using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

/// <summary>
/// CurseForge modpack manifest parser and override installer.
/// Inspects manifest.json locally, extracts overrides safely,
/// and reports files that need to be downloaded manually.
/// </summary>
public sealed partial class CurseForgeModpackService : ICurseForgeModpackService
{
    private const int MaximumArchiveEntries = 30000;
    private const long MaximumArchiveBytes = 4L * 1024 * 1024 * 1024;
    private const long MaximumManifestBytes = 8L * 1024 * 1024;
    private const long MaximumSingleOverrideBytes = 1024L * 1024 * 1024;
    private const long MaximumOverridesBytes = 4L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<CurseForgeModpackDescription> InspectAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        var manifest = await ReadManifestAsync(archivePath, cancellationToken);
        return Describe(manifest, GetOverrideEntries(archivePath, manifest.NormalizedOverridesPrefix).Count);
    }

    public async Task<IReadOnlyList<CurseForgeManualDownload>> InstallAsync(
        InstanceProfile profile,
        string dataDirectory,
        IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var plan = await PlanInstallAsync(profile, dataDirectory, cancellationToken);
        return plan is null ? [] : await InstallAsync(profile, plan, progress, cancellationToken);
    }

    internal sealed record InstallationPlan(string DataRoot, string ArchivePath, string OverridesPrefix, CurseForgeManualDownload[] RequestedDownloads);

    internal static async Task<InstallationPlan?> PlanInstallAsync(InstanceProfile profile, string dataDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.CurseForgePackPath)) return null;

        var dataRoot = Path.GetFullPath(dataDirectory);
        var archivePath = ResolveDataPath(dataRoot, profile.CurseForgePackPath);
        EnsureNoReparsePoints(dataRoot, archivePath);
        var manifest = await ReadManifestAsync(archivePath, cancellationToken);
        var selectedOptionalIds = DeserializeSelectedOptionalFiles(profile.ModrinthSelectedOptionalFilesJson)
            .ToHashSet(StringComparer.Ordinal);
        var selectedFiles = manifest.Files
            .Where(file => file.Required || selectedOptionalIds.Contains(GetFileKey(file)))
            .ToArray();

        var requestedDownloads = selectedFiles
            .Select(file => new CurseForgeManualDownload(file.ProjectId, file.FileId))
            .Distinct()
            .ToArray();

        return new InstallationPlan(dataRoot, archivePath, manifest.NormalizedOverridesPrefix, requestedDownloads);
    }

    internal static string TrackFile(CurseForgeManualDownload file) => $"curseforge:{file.ProjectId}:{file.FileId}";

    internal async Task<IReadOnlyList<CurseForgeManualDownload>> InstallAsync(
        InstanceProfile profile, InstallationPlan plan, IProgress<InstallationProgress>? progress, CancellationToken cancellationToken)
    {
        var (dataRoot, archivePath, overridesPrefix, requestedDownloads) = plan;
        var overrideEntries = GetOverrideEntries(archivePath, overridesPrefix);
        var downloadsRoot = Path.Combine(dataRoot, "downloads");
        EnsureDirectoryNotReparsePoint(dataRoot, downloadsRoot);
        Directory.CreateDirectory(downloadsRoot);
        var stagingRoot = Path.Combine(downloadsRoot, $"curseforge-stage-{profile.Id:N}-{Guid.NewGuid():N}");
        var instanceDirectory = Path.Combine(dataRoot, "instances", InstanceDirectoryName.ForProfile(profile));
        var gameDirectory = Path.Combine(instanceDirectory, "game");

        try
        {
            Directory.CreateDirectory(stagingRoot);
            EnsureDirectoryNotReparsePoint(downloadsRoot, stagingRoot);

            await ExtractOverridesAsync(archivePath, overridesPrefix, stagingRoot, overrideEntries, cancellationToken, progress, profile.Id);
            EnsureDirectoryNotReparsePoint(dataRoot, instanceDirectory);
            EnsureDirectoryNotReparsePoint(dataRoot, gameDirectory);
            Directory.CreateDirectory(gameDirectory);
            EnsureDirectoryNotReparsePoint(dataRoot, gameDirectory);
            await CopyStagedFilesAsync(stagingRoot, gameDirectory, cancellationToken);
            return await DownloadAllowedModsAsync(requestedDownloads, profile.Id, gameDirectory, stagingRoot, progress, cancellationToken);
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
            {
                await Task.Run(() => DeleteDirectoryTreeWithoutFollowingLinks(stagingRoot), CancellationToken.None);
            }
        }
    }

    private static async Task<PackManifest> ReadManifestAsync(string archivePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        var fullPath = Path.GetFullPath(archivePath);
        if (!File.Exists(fullPath) || !string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("选择 CurseForge 格式的整合包 ZIP 文件。");
        }

        if (new FileInfo(fullPath).Length > MaximumArchiveBytes)
        {
            throw new InvalidDataException("CurseForge 整合包 ZIP 超过 4 GB 导入上限。");
        }

        await using var archiveFile = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > MaximumArchiveEntries)
        {
            throw new InvalidDataException($"整合包包含的条目过多（上限 {MaximumArchiveEntries}）。");
        }

        var manifests = archive.Entries.Where(entry => string.Equals(entry.FullName, "manifest.json", StringComparison.Ordinal)).ToArray();
        if (manifests.Length != 1 || manifests[0].Length > MaximumManifestBytes)
        {
            throw new InvalidDataException("这不是有效的 CurseForge 整合包：ZIP 根目录必须有一个不超过 8 MB 的 manifest.json。");
        }

        var manifestBytes = await ReadEntryBoundedAsync(manifests[0], MaximumManifestBytes, cancellationToken);
        var jsonSpan = manifestBytes.AsSpan();
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan[3..];
        }

        var manifest = JsonSerializer.Deserialize<PackManifest>(jsonSpan, JsonOptions)
            ?? throw new InvalidDataException("CurseForge manifest.json 为空或格式无效。");
        ValidateManifest(manifest);
        _ = GetOverrideEntries(archive, manifest.NormalizedOverridesPrefix);
        return manifest;
    }

    private static void ValidateManifest(PackManifest manifest)
    {
        if (!string.Equals(manifest.ManifestType, "minecraftModpack", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("ZIP manifest.json 不是 CurseForge Minecraft Java 整合包格式。");
        }

        manifest.Name = CleanDisplayValue(manifest.Name, 100, "整合包名称");
        manifest.Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0" : CleanDisplayValue(manifest.Version, 100, "整合包版本");
        manifest.Author = string.IsNullOrWhiteSpace(manifest.Author) ? "未知作者" : CleanDisplayValue(manifest.Author, 100, "整合包作者");
        manifest.NormalizedOverridesPrefix = NormalizeOverridesPrefix(manifest.Overrides);

        if (manifest.Minecraft is null)
        {
            throw new InvalidDataException("CurseForge manifest.json 缺少 Minecraft 版本信息。");
        }

        if (manifest.Files is null || manifest.Minecraft.ModLoaders is null)
        {
            throw new InvalidDataException("CurseForge manifest.json 中的 files 或 modLoaders 字段无效。");
        }

        manifest.Minecraft.Version = CleanMinecraftVersion(manifest.Minecraft.Version);
        if (manifest.Files.Count > 20000)
        {
            throw new InvalidDataException("CurseForge 整合包声明了过多文件。");
        }

        var fileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file.ProjectId <= 0 || file.FileId <= 0)
            {
                throw new InvalidDataException("CurseForge manifest.json 包含无效的项目或文件 ID。");
            }

            if (!fileIds.Add(GetFileKey(file)))
            {
                throw new InvalidDataException($"CurseForge manifest.json 重复引用文件 {GetFileKey(file)}。");
            }
        }

        var loader = manifest.Minecraft.ModLoaders.FirstOrDefault(item => item.Primary) ?? manifest.Minecraft.ModLoaders.FirstOrDefault();
        if (loader is not null)
        {
            (manifest.SelectedLoaderType, manifest.SelectedLoaderVersion) = ParseLoader(loader.Id);
        }
        else
        {
            manifest.SelectedLoaderType = MinecraftLoaderType.Vanilla;
            manifest.SelectedLoaderVersion = null;
        }
    }

    private static string NormalizeOverridesPrefix(string? rawOverrides)
    {
        if (string.IsNullOrWhiteSpace(rawOverrides))
        {
            return "overrides/";
        }

        var cleaned = rawOverrides.Replace('\\', '/').Trim().Trim('/');
        if (cleaned.Length == 0)
        {
            return "overrides/";
        }

        var validated = ValidateRelativePath(cleaned).Replace('\\', '/');
        return validated + "/";
    }

    private static CurseForgeModpackDescription Describe(PackManifest manifest, int overrideFileCount) => new(
        manifest.Name,
        manifest.Version,
        manifest.Author,
        manifest.Minecraft!.Version,
        manifest.SelectedLoaderType,
        manifest.SelectedLoaderVersion,
        manifest.Files.Select(file => new CurseForgeModpackFile(file.ProjectId, file.FileId, file.Required)).ToArray(),
        overrideFileCount);

    private static IReadOnlyList<OverrideEntry> GetOverrideEntries(string archivePath, string overridesPrefix)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return GetOverrideEntries(archive, overridesPrefix);
    }

    private static IReadOnlyList<OverrideEntry> GetOverrideEntries(ZipArchive archive, string overridesPrefix)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var zipEntries = archive.Entries
            .Where(entry => entry.FullName.Replace('\\', '/').StartsWith(overridesPrefix, StringComparison.Ordinal) &&
                            !entry.FullName.EndsWith("/", StringComparison.Ordinal) &&
                            !entry.FullName.EndsWith("\\", StringComparison.Ordinal))
            .ToArray();
        long totalBytes = 0;
        var entries = new List<OverrideEntry>(zipEntries.Length);
        foreach (var entry in zipEntries)
        {
            var normalizedFullName = entry.FullName.Replace('\\', '/');
            var relative = ValidateRelativePath(normalizedFullName[overridesPrefix.Length..]);
            if (IsSymbolicLink(entry))
            {
                throw new InvalidDataException($"CurseForge overrides 包含不允许的链接：{relative}");
            }

            if (!paths.Add(relative))
            {
                throw new InvalidDataException($"CurseForge overrides 包含重复路径：{relative}");
            }

            if (entry.Length > MaximumSingleOverrideBytes || (totalBytes = checked(totalBytes + entry.Length)) > MaximumOverridesBytes)
            {
                throw new InvalidDataException($"CurseForge overrides 超过 Sakana 的文件解包上限：{relative}");
            }

            entries.Add(new OverrideEntry(relative.Replace('\\', '/'), entry.Length));
        }

        return entries;
    }

    private static Task ExtractOverridesAsync(
        string archivePath,
        string overridesPrefix,
        string destinationRoot,
        IReadOnlyList<OverrideEntry> validatedEntries,
        CancellationToken cancellationToken,
        IProgress<InstallationProgress>? progress,
        Guid profileId)
    {
        if (validatedEntries.Count == 0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read, leaveOpen: false);
            var entries = archive.Entries
                .Where(entry => entry.FullName.Replace('\\', '/').StartsWith(overridesPrefix, StringComparison.Ordinal) &&
                                !entry.FullName.EndsWith("/", StringComparison.Ordinal) &&
                                !entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                .ToArray();
            if (entries.Length != validatedEntries.Count)
            {
                throw new InvalidDataException("CurseForge ZIP 在校验后发生变化，请重新选择整合包。");
            }

            long completedBytes = 0;
            var completedFiles = 0;
            var totalDeclaredOverrideBytes = Math.Max(1L, entries.Sum(e => Math.Max(0L, e.Length)));
            var expectedEntries = validatedEntries.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
            var verifiedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[64 * 1024];
            var lastProgressTicks = 0L;

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normalizedFullName = entry.FullName.Replace('\\', '/');
                var relativePath = ValidateRelativePath(normalizedFullName[overridesPrefix.Length..]);
                var normalizedRelativePath = relativePath.Replace('\\', '/');
                if (!expectedEntries.TryGetValue(normalizedRelativePath, out var expected) || expected.Length != entry.Length)
                {
                    throw new InvalidDataException("CurseForge ZIP 在校验后发生变化，请重新选择整合包。");
                }

                if (entry.Length > MaximumSingleOverrideBytes)
                {
                    throw new InvalidDataException($"CurseForge override 文件超过解包上限：{relativePath}");
                }

                var destination = ResolveUnderRoot(destinationRoot, relativePath);
                var parent = Path.GetDirectoryName(destination)!;
                if (verifiedDirectories.Add(parent))
                {
                    EnsureDirectoryNotReparsePoint(destinationRoot, parent);
                    Directory.CreateDirectory(parent);
                }

                // destinationRoot is an isolated staging folder committed atomically afterward,
                // so writing directly avoids double NTFS journal commits and double Defender scans per file.
                long copied = 0;
                using (var source = entry.Open())
                using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        var read = source.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        copied += read;
                        if (copied > entry.Length || copied > MaximumSingleOverrideBytes || completedBytes + copied > MaximumOverridesBytes)
                        {
                            throw new InvalidDataException($"CurseForge override 解压后大小超出声明：{relativePath}");
                        }

                        output.Write(buffer, 0, read);
                    }

                    if (copied != entry.Length)
                    {
                        throw new InvalidDataException($"CurseForge override 文件长度与 ZIP 声明不一致：{relativePath}");
                    }
                }

                completedBytes += copied;
                completedFiles++;
                var nowTicks = Environment.TickCount64;
                if (progress is not null && (completedFiles == 1 || completedFiles == entries.Length || nowTicks - lastProgressTicks >= 100))
                {
                    lastProgressTicks = nowTicks;
                    progress.Report(new InstallationProgress(profileId, InstallationStage.Extracting, completedBytes, totalDeclaredOverrideBytes, completedFiles, entries.Length, normalizedRelativePath));
                }
            }
        }, cancellationToken);
    }

    private static Task CopyStagedFilesAsync(string stagingRoot, string gameDirectory, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var verifiedTargetDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(string Source, string Relative)>();
            stack.Push((stagingRoot, string.Empty));
            while (stack.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var directory in Directory.EnumerateDirectories(current.Source))
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException("CurseForge staging unexpectedly contains a redirected folder.");
                    }

                    var relative = string.IsNullOrEmpty(current.Relative)
                        ? Path.GetFileName(directory)
                        : Path.Combine(current.Relative, Path.GetFileName(directory));
                    var targetDirectory = ResolveUnderRoot(gameDirectory, relative);
                    if (verifiedTargetDirs.Add(targetDirectory))
                    {
                        EnsureDirectoryNotReparsePoint(gameDirectory, targetDirectory);
                        Directory.CreateDirectory(targetDirectory);
                    }
                    stack.Push((directory, relative));
                }

                foreach (var file in Directory.EnumerateFiles(current.Source))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException("CurseForge staging unexpectedly contains a redirected file.");
                    }

                    var relative = string.IsNullOrEmpty(current.Relative)
                        ? Path.GetFileName(file)
                        : Path.Combine(current.Relative, Path.GetFileName(file));
                    var destination = ResolveUnderRoot(gameDirectory, relative);
                    if (File.Exists(destination)) continue;
                    var destParent = Path.GetDirectoryName(destination)!;
                    if (verifiedTargetDirs.Add(destParent))
                    {
                        EnsureDirectoryNotReparsePoint(gameDirectory, destParent);
                        Directory.CreateDirectory(destParent);
                    }

                    // Both paths are under Sakana's data root, so this normally renames the staged file.
                    try
                    {
                        File.Move(file, destination, overwrite: false);
                    }
                    catch (IOException) when (!File.Exists(destination))
                    {
                        var temporaryPath = Path.Combine(destParent, $".sakana-override-{Guid.NewGuid():N}.part");
                        try
                        {
                            File.Copy(file, temporaryPath, overwrite: false);
                            File.Move(temporaryPath, destination, overwrite: false);
                        }
                        finally
                        {
                            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                        }
                    }
                }
            }
        }, cancellationToken);
    }

    private static string ResolveDataPath(string dataDirectory, string relativePath)
    {
        var root = Path.GetFullPath(dataDirectory);
        return ResolveUnderRoot(root, relativePath);
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root);
        var target = Path.GetFullPath(relativePath, fullRoot);
        if (!target.StartsWith(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("CurseForge archive attempted to access a path outside its destination.");
        }

        return target;
    }

    private static void EnsureNoReparsePoints(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        var current = fullRoot;
        EnsureNotReparsePoint(current);
        if (relative == ".") return;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            EnsureNotReparsePoint(current);
        }
    }

    private static void EnsureDirectoryNotReparsePoint(string root, string directory)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(directory);
        if (!string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Sakana refused a CurseForge path outside its data folder.");
        }

        var relative = Path.GetRelativePath(fullRoot, fullPath);
        var current = fullRoot;
        EnsureNotReparsePoint(current);
        if (relative == ".") return;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            EnsureNotReparsePoint(current);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Sakana refused to traverse a redirected CurseForge directory.");
        }

        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Sakana refused to open a redirected CurseForge file.");
        }
    }

    private static void DeleteDirectoryTreeWithoutFollowingLinks(string path)
    {
        if (!Directory.Exists(path)) return;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path);
            return;
        }

        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            var childAttributes = File.GetAttributes(child);
            if ((childAttributes & FileAttributes.Directory) != 0)
            {
                DeleteDirectoryTreeWithoutFollowingLinks(child);
            }
            else
            {
                File.Delete(child);
            }
        }

        Directory.Delete(path);
    }

    private static async Task<byte[]> ReadEntryBoundedAsync(ZipArchiveEntry entry, long maxBytes, CancellationToken cancellationToken)
    {
        if (entry.Length > maxBytes) throw new InvalidDataException("CurseForge archive manifest exceeds the size limit.");
        await using var input = entry.Open();
        using var output = new MemoryStream((int)Math.Min(entry.Length, maxBytes));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > maxBytes) throw new InvalidDataException("CurseForge archive manifest expanded beyond the size limit.");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static string ValidateRelativePath(string rawPath)
    {
        var path = rawPath.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Length > 1000 ||
            Path.IsPathRooted(path) || path.Any(char.IsControl) || path.Contains(':'))
        {
            throw new InvalidDataException("CurseForge overrides contains an invalid path.");
        }

        var segments = path.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')))
        {
            throw new InvalidDataException("CurseForge overrides contains a path traversal entry.");
        }

        if (segments.Any(IsWindowsDeviceName))
        {
            throw new InvalidDataException("CurseForge overrides contains a reserved Windows device path.");
        }

        return Path.Combine(segments);
    }

    private static bool IsWindowsDeviceName(string segment)
    {
        var stem = segment.Split('.', 2)[0].TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9';
    }

    private static (MinecraftLoaderType Loader, string Version) ParseLoader(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) throw new InvalidDataException("CurseForge manifest.json includes a mod loader without a version.");
        var separator = rawId.IndexOf('-');
        if (separator <= 0 || separator == rawId.Length - 1) throw new InvalidDataException($"CurseForge mod loader ID is invalid: {rawId}");
        var kind = rawId[..separator].ToLowerInvariant();
        var version = rawId[(separator + 1)..];
        if (version.Length > 80 || version.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '+' and not '_'))
        {
            throw new InvalidDataException($"CurseForge mod loader version is invalid: {rawId}");
        }

        var loader = kind switch
        {
            "fabric" => MinecraftLoaderType.Fabric,
            "quilt" => MinecraftLoaderType.Quilt,
            "forge" => MinecraftLoaderType.Forge,
            "neoforge" => MinecraftLoaderType.NeoForge,
            _ => throw new NotSupportedException($"CurseForge package uses unsupported loader {kind}.")
        };
        return (loader, version);
    }

    private static string CleanMinecraftVersion(string? value)
    {
        var version = CleanDisplayValue(value, 32, "Minecraft 版本");
        if (version.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            throw new InvalidDataException("CurseForge manifest.json contains an invalid Minecraft version.");
        }

        return version;
    }

    private static string CleanDisplayValue(string? value, int maximumLength, string description)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > maximumLength || normalized.Any(char.IsControl))
        {
            throw new InvalidDataException($"CurseForge manifest.json contains an invalid {description}.");
        }

        return normalized;
    }

    private static bool IsSymbolicLink(ZipArchiveEntry entry) =>
        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    private static string GetFileKey(ManifestFile file) => $"{file.ProjectId}:{file.FileId}";

    private static string[] DeserializeSelectedOptionalFiles(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class PackManifest
    {
        [JsonPropertyName("manifestType")]
        public string ManifestType { get; set; } = string.Empty;
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;
        [JsonPropertyName("author")]
        public string Author { get; set; } = string.Empty;
        [JsonPropertyName("overrides")]
        public string? Overrides { get; set; }
        [JsonPropertyName("minecraft")]
        public MinecraftManifest? Minecraft { get; set; }
        [JsonPropertyName("files")]
        public List<ManifestFile> Files { get; set; } = [];
        [JsonIgnore]
        public MinecraftLoaderType SelectedLoaderType { get; set; }
        [JsonIgnore]
        public string? SelectedLoaderVersion { get; set; }
        [JsonIgnore]
        public string NormalizedOverridesPrefix { get; set; } = "overrides/";
    }

    private sealed class MinecraftManifest
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;
        [JsonPropertyName("modLoaders")]
        public List<ModLoader> ModLoaders { get; set; } = [];
    }

    private sealed class ModLoader
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;
        [JsonPropertyName("primary")]
        public bool Primary { get; set; }
    }

    private sealed class ManifestFile
    {
        [JsonPropertyName("projectID")]
        public long ProjectId { get; set; }
        [JsonPropertyName("fileID")]
        public long FileId { get; set; }
        [JsonPropertyName("required")]
        public bool Required { get; set; } = true;
    }

    private sealed record OverrideEntry(string Path, long Length);
}

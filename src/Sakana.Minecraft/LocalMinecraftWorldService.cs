using System.IO.Compression;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

/// <summary>Manages Minecraft worlds, metadata inspection, portable ZIP backups, and safe managed snapshots.</summary>
public sealed class LocalMinecraftWorldService(string dataDirectory) : ILocalMinecraftWorldService
{
    private const int MaximumArchiveEntries = 100_000;
    private const long MaximumArchiveBytes = 32L * 1024 * 1024 * 1024;
    private const long MaximumExpandedBytes = 100L * 1024 * 1024 * 1024;

    public async Task<IReadOnlyList<MinecraftWorldSummary>> ListWorldDetailsAsync(
        string instanceDirectoryName,
        CancellationToken cancellationToken = default)
    {
        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        if (!Directory.Exists(savesDirectory))
        {
            return [];
        }

        EnsureNotReparsePoint(savesDirectory);
        return await Task.Run(() =>
        {
            var worlds = new List<MinecraftWorldSummary>();
            foreach (var directory in Directory.EnumerateDirectories(savesDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folderName = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(folderName) || !TryNormalizeWorldName(folderName, out _))
                {
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var levelDatPath = Path.Combine(directory, "level.dat");
                    if (!File.Exists(levelDatPath))
                    {
                        continue;
                    }

                    var info = MinecraftNbtReader.TryReadLevelDat(levelDatPath);
                    var iconCandidate = Path.Combine(directory, "icon.png");
                    string? iconPath = null;
                    if (File.Exists(iconCandidate) && (File.GetAttributes(iconCandidate) & FileAttributes.ReparsePoint) == 0)
                    {
                        iconPath = iconCandidate;
                    }

                    var sizeBytes = CalculateDirectorySize(directory, cancellationToken);
                    var lastPlayed = info?.LastPlayedUtc ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(directory), TimeSpan.Zero);
                    var displayName = string.IsNullOrWhiteSpace(info?.DisplayName) ? folderName : info.DisplayName.Trim();

                    worlds.Add(new MinecraftWorldSummary(
                        FolderName: folderName,
                        DisplayName: displayName,
                        IconPath: iconPath,
                        GameModeLabel: info?.GameModeLabel ?? "未知模式",
                        DifficultyLabel: info?.DifficultyLabel ?? "普通",
                        IsHardcore: info?.IsHardcore ?? false,
                        CommandsAllowed: info?.CommandsAllowed ?? false,
                        MinecraftVersion: info?.MinecraftVersion,
                        LastPlayedUtc: lastPlayed,
                        SizeBytes: sizeBytes,
                        Seed: info?.Seed));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip inaccessible world directories rather than blocking the rest of the list.
                }
            }

            return worlds
                .OrderByDescending(world => world.LastPlayedUtc ?? DateTimeOffset.MinValue)
                .ThenBy(world => world.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);
    }

    public Task<string> RenameWorldAsync(
        string instanceDirectoryName,
        string currentWorldName,
        string newWorldName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceDirectory = GetWorldDirectory(instanceDirectoryName, currentWorldName);
        var normalizedNewName = NormalizeWorldName(newWorldName);
        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        var destinationDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedNewName));
        if (!IsWithin(savesDirectory, destinationDirectory))
        {
            throw new InvalidDataException("目标世界名称超出了实例存档目录范围。");
        }

        if (string.Equals(sourceDirectory, destinationDirectory, StringComparison.Ordinal))
        {
            return Task.FromResult(normalizedNewName);
        }

        var isCaseOnlyRename = string.Equals(sourceDirectory, destinationDirectory, StringComparison.OrdinalIgnoreCase);
        if (!isCaseOnlyRename && (Directory.Exists(destinationDirectory) || File.Exists(destinationDirectory)))
        {
            throw new IOException($"已存在名为“{normalizedNewName}”的世界存档，请使用其他名称。");
        }

        if (isCaseOnlyRename)
        {
            var gameDirectory = Path.GetDirectoryName(savesDirectory)
                ?? throw new InvalidOperationException("无法解析实例游戏目录。");
            var tempDirectory = Path.Combine(gameDirectory, $".sakana-rename-{Guid.NewGuid():N}");
            Directory.Move(sourceDirectory, tempDirectory);
            try
            {
                Directory.Move(tempDirectory, destinationDirectory);
            }
            catch
            {
                if (Directory.Exists(tempDirectory) && !Directory.Exists(sourceDirectory))
                {
                    Directory.Move(tempDirectory, sourceDirectory);
                }

                throw;
            }
        }
        else
        {
            Directory.Move(sourceDirectory, destinationDirectory);
        }

        return Task.FromResult(normalizedNewName);
    }

    public async Task<string> DuplicateWorldAsync(
        string instanceDirectoryName,
        string sourceWorldName,
        string targetWorldName,
        CancellationToken cancellationToken = default)
    {
        var sourceDirectory = GetWorldDirectory(instanceDirectoryName, sourceWorldName);
        var normalizedTarget = NormalizeWorldName(targetWorldName);
        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        var destinationDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedTarget));
        if (!IsWithin(savesDirectory, destinationDirectory))
        {
            throw new InvalidDataException("目标世界名称超出了实例存档目录范围。");
        }

        if (Directory.Exists(destinationDirectory) || File.Exists(destinationDirectory))
        {
            throw new IOException($"已存在名为“{normalizedTarget}”的世界存档，请使用其他名称。");
        }

        var gameDirectory = Path.GetDirectoryName(savesDirectory)
            ?? throw new InvalidOperationException("无法解析实例游戏目录。");
        EnsureNotReparsePoint(gameDirectory);
        var stagingDirectory = Path.Combine(gameDirectory, $".sakana-world-copy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            await CopyWorldDirectoryAsync(sourceDirectory, stagingDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stagingDirectory, destinationDirectory);
            return normalizedTarget;
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
    }

    public Task DeleteWorldAsync(
        string instanceDirectoryName,
        string worldName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var worldDirectory = GetWorldDirectory(instanceDirectoryName, worldName);
        Directory.Delete(worldDirectory, recursive: true);
        return Task.CompletedTask;
    }

    public async Task ExportBackupAsync(
        string instanceDirectoryName,
        string worldName,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        var sourceDirectory = GetWorldDirectory(instanceDirectoryName, worldName);
        var destination = ValidateZipPath(destinationPath);
        if (IsWithin(sourceDirectory, destination))
        {
            throw new InvalidOperationException("World backups must be saved outside the world folder.");
        }

        if (File.Exists(destination))
        {
            throw new IOException("A file already exists at the selected backup path. Choose another name to preserve it.");
        }

        var parentDirectory = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("The backup path has no parent directory.");
        Directory.CreateDirectory(parentDirectory);
        var temporaryPath = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                var pendingDirectories = new Stack<string>();
                pendingDirectories.Push(sourceDirectory);
                while (pendingDirectories.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentDirectory = pendingDirectories.Pop();
                    foreach (var entryPath in Directory.EnumerateFileSystemEntries(currentDirectory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var attributes = File.GetAttributes(entryPath);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            throw new InvalidDataException($"A world backup cannot include a symbolic link or reparse point: {Path.GetFileName(entryPath)}");
                        }

                        var relativePath = Path.GetRelativePath(sourceDirectory, entryPath).Replace('\\', '/');
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            pendingDirectories.Push(entryPath);
                            var directoryEntry = archive.CreateEntry(relativePath.TrimEnd('/') + "/", CompressionLevel.Fastest);
                            directoryEntry.LastWriteTime = ToZipTimestamp(Directory.GetLastWriteTimeUtc(entryPath));
                            continue;
                        }

                        var info = new FileInfo(entryPath);
                        var archiveEntry = archive.CreateEntry(relativePath, CompressionLevel.Fastest);
                        archiveEntry.LastWriteTime = ToZipTimestamp(info.LastWriteTimeUtc);
                        await using var input = new FileStream(
                            entryPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite,
                            bufferSize: 128 * 1024,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var entryStream = archiveEntry.Open();
                        await input.CopyToAsync(entryStream, 128 * 1024, cancellationToken);
                    }
                }

                await output.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, destination, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public async Task<string> ImportBackupAsync(
        string instanceDirectoryName,
        string archivePath,
        string worldName,
        CancellationToken cancellationToken = default)
    {
        var normalizedWorldName = NormalizeWorldName(worldName);
        var sourceArchive = ValidateSourceArchive(archivePath);

        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        Directory.CreateDirectory(savesDirectory);
        EnsureNotReparsePoint(savesDirectory);
        var gameDirectory = Path.GetDirectoryName(savesDirectory)
            ?? throw new InvalidOperationException("The instance game directory could not be resolved.");
        EnsureNotReparsePoint(gameDirectory);
        var destinationDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedWorldName));
        if (!IsWithin(savesDirectory, destinationDirectory))
        {
            throw new InvalidDataException("The requested world name resolves outside this instance's saves directory.");
        }

        if (Directory.Exists(destinationDirectory) || File.Exists(destinationDirectory))
        {
            throw new IOException($"A save named “{normalizedWorldName}” already exists. Choose another world name; existing saves are never overwritten.");
        }

        var stagingDirectory = Path.Combine(gameDirectory, $".sakana-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            await ExtractArchiveToStagingAsync(sourceArchive, stagingDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stagingDirectory, destinationDirectory);
            return normalizedWorldName;
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
    }

    public async Task<MinecraftWorldBackupInfo> CreateManagedBackupAsync(
        string instanceDirectoryName,
        string worldName,
        CancellationToken cancellationToken = default)
    {
        var normalizedWorldName = NormalizeWorldName(worldName);
        var backupsRoot = GetManagedBackupsDirectory(instanceDirectoryName);
        var worldBackupsFolder = Path.Combine(backupsRoot, normalizedWorldName);
        Directory.CreateDirectory(worldBackupsFolder);
        EnsureNotReparsePoint(backupsRoot);
        EnsureNotReparsePoint(worldBackupsFolder);

        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(worldBackupsFolder, $"{stamp}.zip");
        var counter = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(worldBackupsFolder, $"{stamp}-{counter++}.zip");
        }

        await ExportBackupAsync(instanceDirectoryName, normalizedWorldName, candidate, cancellationToken);
        var info = new FileInfo(candidate);
        var relativeKey = $"{normalizedWorldName}/{info.Name}";
        return new MinecraftWorldBackupInfo(
            FileName: relativeKey,
            WorldFolderName: normalizedWorldName,
            ArchivePath: info.FullName,
            CreatedAtUtc: new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
            SizeBytes: info.Length);
    }

    public Task<IReadOnlyList<MinecraftWorldBackupInfo>> ListManagedBackupsAsync(
        string instanceDirectoryName,
        string? worldName = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backupsRoot = GetManagedBackupsDirectory(instanceDirectoryName);
        if (!Directory.Exists(backupsRoot))
        {
            return Task.FromResult<IReadOnlyList<MinecraftWorldBackupInfo>>([]);
        }

        EnsureNotReparsePoint(backupsRoot);
        var results = new List<MinecraftWorldBackupInfo>();
        IEnumerable<string> worldFolders;
        if (!string.IsNullOrWhiteSpace(worldName))
        {
            var normalizedWorld = NormalizeWorldName(worldName);
            var folder = Path.Combine(backupsRoot, normalizedWorld);
            worldFolders = Directory.Exists(folder) ? [folder] : [];
        }
        else
        {
            worldFolders = Directory.EnumerateDirectories(backupsRoot, "*", SearchOption.TopDirectoryOnly);
        }

        foreach (var folder in worldFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var worldFolderName = Path.GetFileName(folder);
            if (string.IsNullOrWhiteSpace(worldFolderName))
            {
                continue;
            }

            foreach (var archive in Directory.EnumerateFiles(folder, "*.zip", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((File.GetAttributes(archive) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var info = new FileInfo(archive);
                results.Add(new MinecraftWorldBackupInfo(
                    FileName: $"{worldFolderName}/{info.Name}",
                    WorldFolderName: worldFolderName,
                    ArchivePath: info.FullName,
                    CreatedAtUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    SizeBytes: info.Length));
            }
        }

        IReadOnlyList<MinecraftWorldBackupInfo> ordered = results
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenBy(item => item.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return Task.FromResult(ordered);
    }

    public async Task<string> RestoreManagedBackupAsync(
        string instanceDirectoryName,
        string backupFileName,
        string targetWorldName,
        bool backupCurrentFirst,
        CancellationToken cancellationToken = default)
    {
        var backupPath = ResolveManagedBackupPath(instanceDirectoryName, backupFileName);
        var sourceArchive = ValidateSourceArchive(backupPath);
        var normalizedTarget = NormalizeWorldName(targetWorldName);

        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        Directory.CreateDirectory(savesDirectory);
        EnsureNotReparsePoint(savesDirectory);
        var gameDirectory = Path.GetDirectoryName(savesDirectory)
            ?? throw new InvalidOperationException("The instance game directory could not be resolved.");
        EnsureNotReparsePoint(gameDirectory);
        var destinationDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedTarget));
        if (!IsWithin(savesDirectory, destinationDirectory))
        {
            throw new InvalidDataException("目标世界名称超出了实例存档目录范围。");
        }

        if (!Directory.Exists(destinationDirectory) && !File.Exists(destinationDirectory))
        {
            return await ImportBackupAsync(instanceDirectoryName, sourceArchive, normalizedTarget, cancellationToken);
        }

        EnsureNotReparsePoint(destinationDirectory);
        var stagingDirectory = Path.Combine(gameDirectory, $".sakana-restore-{Guid.NewGuid():N}");
        var rollbackDirectory = Path.Combine(gameDirectory, $".sakana-rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            // Validate and unpack the backup first before touching the existing save.
            await ExtractArchiveToStagingAsync(sourceArchive, stagingDirectory, cancellationToken);

            if (backupCurrentFirst)
            {
                await CreateManagedBackupAsync(instanceDirectoryName, normalizedTarget, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(destinationDirectory, rollbackDirectory);
            try
            {
                Directory.Move(stagingDirectory, destinationDirectory);
            }
            catch
            {
                if (Directory.Exists(rollbackDirectory) && !Directory.Exists(destinationDirectory))
                {
                    Directory.Move(rollbackDirectory, destinationDirectory);
                }

                throw;
            }

            if (Directory.Exists(rollbackDirectory))
            {
                ClearReadOnlyWorldFiles(rollbackDirectory);
                Directory.Delete(rollbackDirectory, recursive: true);
            }

            return normalizedTarget;
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
    }

    public Task DeleteManagedBackupAsync(
        string instanceDirectoryName,
        string backupFileName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backupPath = ResolveManagedBackupPath(instanceDirectoryName, backupFileName);
        if (File.Exists(backupPath))
        {
            File.Delete(backupPath);
        }

        return Task.CompletedTask;
    }

    private static string ValidateSourceArchive(string archivePath)
    {
        var sourceArchive = Path.GetFullPath(archivePath);
        if (!File.Exists(sourceArchive))
        {
            throw new FileNotFoundException("The selected world backup could not be found.", sourceArchive);
        }

        var archiveInfo = new FileInfo(sourceArchive);
        if (archiveInfo.Length <= 0 || archiveInfo.Length > MaximumArchiveBytes)
        {
            throw new InvalidDataException("World backup archives must be larger than 0 bytes and no larger than 32 GB.");
        }

        return sourceArchive;
    }

    private static async Task ExtractArchiveToStagingAsync(
        string sourceArchive,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        var stagingPrefix = Path.GetFullPath(stagingDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(sourceArchive);
        if (archive.Entries.Count is 0 or > MaximumArchiveEntries)
        {
            throw new InvalidDataException($"The world backup must contain between 1 and {MaximumArchiveEntries} entries.");
        }

        var normalizedEntries = new List<NormalizedEntry>(archive.Entries.Count);
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var relativePath = NormalizeArchivePath(entry.FullName, allowEmpty: isDirectory);
            if (relativePath.Length == 0)
            {
                continue;
            }

            var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixFileType == 0xA000)
            {
                throw new InvalidDataException("World backup archives cannot contain symbolic links.");
            }

            if (!isDirectory)
            {
                if (entry.Length > MaximumExpandedBytes - expandedBytes)
                {
                    throw new InvalidDataException("The expanded world backup is larger than the 100 GB safety limit.");
                }

                expandedBytes += entry.Length;
            }

            normalizedEntries.Add(new NormalizedEntry(entry, relativePath, isDirectory));
        }

        var prefix = GetWorldArchivePrefix(normalizedEntries);
        var hasLevelData = false;
        long actualExpandedBytes = 0;
        var copyBuffer = new byte[128 * 1024];
        foreach (var item in normalizedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = StripPrefix(item.RelativePath, prefix);
            if (relativePath is null || relativePath.Length == 0)
            {
                continue;
            }

            if (string.Equals(relativePath, "level.dat", StringComparison.OrdinalIgnoreCase) && !item.IsDirectory)
            {
                hasLevelData = true;
            }

            var targetPath = Path.GetFullPath(Path.Combine(stagingDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A world backup entry resolves outside the temporary import folder.");
            }

            if (item.IsDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDirectory = Path.GetDirectoryName(targetPath)
                ?? throw new InvalidDataException("A world backup file has an invalid path.");
            Directory.CreateDirectory(parentDirectory);
            await using var input = item.Entry.Open();
            await using var output = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await input.ReadAsync(copyBuffer, cancellationToken)) > 0)
            {
                actualExpandedBytes += read;
                if (actualExpandedBytes > MaximumExpandedBytes)
                {
                    throw new InvalidDataException("The expanded world backup exceeded the 100 GB safety limit.");
                }

                await output.WriteAsync(copyBuffer.AsMemory(0, read), cancellationToken);
            }
        }

        if (!hasLevelData || !File.Exists(Path.Combine(stagingDirectory, "level.dat")))
        {
            throw new InvalidDataException("This ZIP does not contain a Minecraft world with level.dat at its root.");
        }
    }

    private static void ClearReadOnlyWorldFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     AttributesToSkip = FileAttributes.ReparsePoint
                 }))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    private static async Task CopyWorldDirectoryAsync(string sourceDirectory, string destinationDirectory, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Source, string Dest)>();
        pending.Push((sourceDirectory, destinationDirectory));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (src, dst) = pending.Pop();
            Directory.CreateDirectory(dst);
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(src))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entryPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException($"无法复制包含符号链接的文件：{Path.GetFileName(entryPath)}");
                }

                var name = Path.GetFileName(entryPath);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push((entryPath, Path.Combine(dst, name)));
                    continue;
                }

                if (string.Equals(name, "session.lock", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await using var input = new FileStream(entryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, true);
                await using var output = new FileStream(Path.Combine(dst, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
                await input.CopyToAsync(output, 128 * 1024, cancellationToken);
            }
        }
    }

    private static long CalculateDirectorySize(string directory, CancellationToken cancellationToken)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                }
                else
                {
                    total += new FileInfo(entry).Length;
                }
            }
        }

        return total;
    }

    private string ResolveManagedBackupPath(string instanceDirectoryName, string backupFileName)
    {
        if (string.IsNullOrWhiteSpace(backupFileName))
        {
            throw new ArgumentException("请选择有效的世界备份。", nameof(backupFileName));
        }

        var segments = backupFileName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
        {
            throw new InvalidDataException("世界备份路径格式无效。");
        }

        var worldFolder = NormalizeWorldName(segments[0]);
        var fileName = NormalizeWorldName(segments[1]);
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("世界备份必须是 .zip 文件。");
        }

        var backupsRoot = GetManagedBackupsDirectory(instanceDirectoryName);
        var fullPath = Path.GetFullPath(Path.Combine(backupsRoot, worldFolder, fileName));
        if (!IsWithin(backupsRoot, fullPath))
        {
            throw new InvalidDataException("世界备份路径超出了托管备份目录范围。");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("找不到指定的世界备份快照。", fullPath);
        }

        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("Sakana 拒绝读取符号链接备份文件。");
        }

        return fullPath;
    }

    private string GetManagedBackupsDirectory(string instanceDirectoryName)
    {
        var validatedName = InstanceDirectoryName.Validate(instanceDirectoryName);
        return Path.GetFullPath(Path.Combine(dataDirectory, "backups", "worlds", validatedName));
    }

    private string GetWorldDirectory(string instanceDirectoryName, string worldName)
    {
        var normalizedName = NormalizeWorldName(worldName);
        var savesDirectory = GetSavesDirectory(instanceDirectoryName);
        var worldDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedName));
        if (!IsWithin(savesDirectory, worldDirectory) || !Directory.Exists(worldDirectory))
        {
            throw new DirectoryNotFoundException("The selected world could not be found in this instance.");
        }

        EnsureNotReparsePoint(savesDirectory);
        EnsureNotReparsePoint(worldDirectory);
        if (!File.Exists(Path.Combine(worldDirectory, "level.dat")))
        {
            throw new InvalidDataException("The selected folder is not a Minecraft world because it has no level.dat file.");
        }

        return worldDirectory;
    }

    private string GetSavesDirectory(string instanceDirectoryName)
    {
        var validatedName = InstanceDirectoryName.Validate(instanceDirectoryName);
        var gameDirectory = Path.Combine(dataDirectory, "instances", validatedName, "game");
        return Path.GetFullPath(Path.Combine(gameDirectory, "saves"));
    }

    private static string ValidateZipPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Choose a destination with the .zip extension.");
        }

        return fullPath;
    }

    private static bool TryNormalizeWorldName(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return false;
        var candidate = name.Trim();
        if (candidate is "." or ".." ||
            !string.Equals(Path.GetFileName(candidate), candidate, StringComparison.Ordinal) ||
            candidate.EndsWith(' ') || candidate.EndsWith('.') ||
            candidate.Any(char.IsControl) || Path.GetInvalidFileNameChars().Any(candidate.Contains) ||
            IsReservedWindowsDeviceName(candidate))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static string NormalizeWorldName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A world name is required.", nameof(name));
        }

        var normalized = name.Trim();
        if (normalized is "." or ".." ||
            !string.Equals(Path.GetFileName(normalized), normalized, StringComparison.Ordinal) ||
            normalized.EndsWith(' ') || normalized.EndsWith('.') ||
            normalized.Any(char.IsControl) || Path.GetInvalidFileNameChars().Any(normalized.Contains))
        {
            throw new ArgumentException("The world name contains characters that cannot be used for a folder name.", nameof(name));
        }

        if (IsReservedWindowsDeviceName(normalized))
        {
            throw new ArgumentException("This name is reserved by Windows. Choose another world name.", nameof(name));
        }

        return normalized;
    }

    private static string NormalizeArchivePath(string path, bool allowEmpty)
    {
        if (string.IsNullOrEmpty(path))
        {
            return allowEmpty ? string.Empty : throw new InvalidDataException("A world backup contains an empty path.");
        }

        var normalized = path.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            return allowEmpty ? string.Empty : throw new InvalidDataException("A world backup contains an empty path.");
        }

        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) || normalized.Contains(':'))
        {
            throw new InvalidDataException("A world backup contains a rooted or drive-qualified path.");
        }

        var segments = normalized.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
                IsReservedWindowsDeviceName(segment) ||
                segment.Any(char.IsControl) || Path.GetInvalidFileNameChars().Any(segment.Contains))
            {
                throw new InvalidDataException("A world backup contains an unsafe path segment.");
            }
        }

        return string.Join('/', segments);
    }

    private static bool IsReservedWindowsDeviceName(string name)
    {
        var deviceName = name.Split('.', 2)[0].TrimEnd(' ');
        return deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
               IsNumberedDeviceName(deviceName, "COM") ||
               IsNumberedDeviceName(deviceName, "LPT");
    }

    private static bool IsNumberedDeviceName(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        value.Length == prefix.Length + 1 &&
        value[^1] is >= '1' and <= '9';

    private static string GetWorldArchivePrefix(IReadOnlyList<NormalizedEntry> entries)
    {
        var levelDataPaths = entries
            .Where(item => !item.IsDirectory && item.RelativePath.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.RelativePath[..^"level.dat".Length])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (entries.Any(item => !item.IsDirectory && string.Equals(item.RelativePath, "level.dat", StringComparison.OrdinalIgnoreCase)))
        {
            return string.Empty;
        }

        if (levelDataPaths.Length != 1)
        {
            throw new InvalidDataException("This ZIP must contain one Minecraft world folder with a level.dat file.");
        }

        return levelDataPaths[0];
    }

    private static string? StripPrefix(string relativePath, string prefix)
    {
        if (prefix.Length == 0)
        {
            return relativePath;
        }

        if (string.Equals(relativePath.TrimEnd('/'), prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? relativePath[prefix.Length..]
            : null;
    }

    private static bool IsWithin(string parent, string child)
    {
        var prefix = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullChild = Path.GetFullPath(child);
        return fullChild.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("World archives cannot read or write through symbolic links or reparse points.");
        }
    }

    private static DateTimeOffset ToZipTimestamp(DateTime utcTime)
    {
        var timestamp = new DateTimeOffset(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc));
        if (timestamp.Year < 1980) return new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        if (timestamp.Year > 2107) return new DateTimeOffset(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);
        return timestamp;
    }

    private sealed record NormalizedEntry(ZipArchiveEntry Entry, string RelativePath, bool IsDirectory);
}

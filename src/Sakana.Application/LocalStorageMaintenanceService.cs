using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Reparse-point-safe local storage disk usage reporting and cleanup operations.
/// </summary>
internal static class LocalStorageMaintenanceService
{
    public static Task<LocalStorageSummary> GetSummaryAsync(string dataDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var definitions = new (string Key, string Name, string RelPath)[]
            {
                ("instances", "游戏实例与存档", "instances"),
                ("shared", "共享资源与库缓存", "shared"),
                ("runtimes", "Java 运行时", "runtimes"),
                ("backups", "世界托管备份", "backups"),
                ("downloads", "临时下载与缓存", "downloads"),
                ("cache", "版本元数据缓存", "cache"),
                ("logs", "启动器日志", "logs")
            };

            var categories = new List<LocalStorageCategory>(definitions.Length);
            long totalBytes = 0;
            int orphanPartCount = 0;
            long orphanPartBytes = 0;
            int oldLogCount = 0;
            long oldLogBytes = 0;
            int downloadCacheCount = 0;
            long downloadCacheBytes = 0;
            var oldLogCutoffUtc = DateTime.UtcNow.AddDays(-7);

            foreach (var (key, displayName, relativePath) in definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullDir = Path.Combine(dataDirectory, relativePath);
                var (bytes, count) = MeasureDirectory(
                    fullDir,
                    fileInfo =>
                    {
                        if (fileInfo.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                            fileInfo.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        {
                            orphanPartCount++;
                            orphanPartBytes += fileInfo.Length;
                        }

                        if (key == "logs" && fileInfo.LastWriteTimeUtc < oldLogCutoffUtc)
                        {
                            oldLogCount++;
                            oldLogBytes += fileInfo.Length;
                        }

                        if (key == "downloads")
                        {
                            downloadCacheCount++;
                            downloadCacheBytes += fileInfo.Length;
                        }
                    },
                    cancellationToken);

                totalBytes += bytes;
                categories.Add(new LocalStorageCategory(key, displayName, relativePath, bytes, count));
            }

            return new LocalStorageSummary(
                dataDirectory,
                totalBytes,
                categories,
                orphanPartCount,
                orphanPartBytes,
                oldLogCount,
                oldLogBytes,
                downloadCacheCount,
                downloadCacheBytes);
        }, cancellationToken);

    public static Task<LocalDataCleanupResult> CleanupAsync(
        string dataDirectory,
        bool clearDownloadCache,
        bool clearOrphanPartFiles,
        bool clearOldLogs,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var deletedFiles = 0;
            long reclaimedBytes = 0;
            var oldLogCutoffUtc = DateTime.UtcNow.AddDays(-7);

            void TryDeleteFile(string filePath)
            {
                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return;
                    }

                    var length = info.Length;
                    if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                    {
                        info.Attributes &= ~FileAttributes.ReadOnly;
                    }

                    info.Delete();
                    deletedFiles++;
                    reclaimedBytes += length;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (clearDownloadCache)
            {
                var downloadsDir = Path.Combine(dataDirectory, "downloads");
                if (Directory.Exists(downloadsDir))
                {
                    foreach (var file in EnumerateSafeFiles(downloadsDir, cancellationToken))
                    {
                        TryDeleteFile(file);
                    }
                }
            }

            if (clearOrphanPartFiles)
            {
                foreach (var sub in new[] { "instances", "shared", "runtimes", "cache", "downloads" })
                {
                    var dir = Path.Combine(dataDirectory, sub);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in EnumerateSafeFiles(dir, cancellationToken))
                    {
                        if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                            file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteFile(file);
                        }
                    }
                }
            }

            if (clearOldLogs)
            {
                var logsDir = Path.Combine(dataDirectory, "logs");
                if (Directory.Exists(logsDir))
                {
                    foreach (var file in EnumerateSafeFiles(logsDir, cancellationToken))
                    {
                        try
                        {
                            if (File.GetLastWriteTimeUtc(file) < oldLogCutoffUtc)
                            {
                                TryDeleteFile(file);
                            }
                        }
                        catch (IOException)
                        {
                        }
                    }
                }
            }

            return new LocalDataCleanupResult(deletedFiles, reclaimedBytes);
        }, cancellationToken);

    public static void ValidateSafeArchiveEntryPath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) ||
            normalizedPath.StartsWith('/') ||
            normalizedPath.Contains(':') ||
            normalizedPath.TrimEnd('/').Split('/').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')))
        {
            throw new InvalidDataException($"实例备份包含不安全的路径：{normalizedPath}");
        }
    }

    public static (long Bytes, int FileCount) MeasureDirectory(
        string rootDir,
        Action<FileInfo> inspectFile,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootDir))
        {
            return (0, 0);
        }

        long bytes = 0;
        int count = 0;
        foreach (var filePath in EnumerateSafeFiles(rootDir, cancellationToken))
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                bytes += info.Length;
                count++;
                inspectFile(info);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return (bytes, count);
    }

    public static IEnumerable<string> EnumerateSafeFiles(string rootDir, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(rootDir);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            FileAttributes dirAttributes;
            try
            {
                dirAttributes = File.GetAttributes(current);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if ((dirAttributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attr;
                try
                {
                    attr = File.GetAttributes(entry);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attr & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attr & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }
}

namespace Sakana.Domain;

public sealed record LocalStorageCategory(
    string Key,
    string DisplayName,
    string RelativePath,
    long Bytes,
    int FileCount);

public sealed record LocalStorageSummary(
    string DataDirectory,
    long TotalBytes,
    IReadOnlyList<LocalStorageCategory> Categories,
    int OrphanPartFileCount,
    long OrphanPartBytes,
    int OldLogFileCount,
    long OldLogBytes,
    int DownloadCacheFileCount,
    long DownloadCacheBytes);

public sealed record LocalDataCleanupResult(
    int DeletedFiles,
    long ReclaimedBytes);

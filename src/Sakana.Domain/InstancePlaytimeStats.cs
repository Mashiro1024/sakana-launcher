namespace Sakana.Domain;

public sealed record InstancePlaytimeStats(
    Guid InstanceId,
    TimeSpan TotalPlaytime,
    int LaunchCount,
    DateTimeOffset? LastPlayedAtUtc);

public sealed record CrashReportSummary(
    string FileName,
    string FullPath,
    DateTimeOffset CreatedAtUtc,
    long SizeBytes);

public sealed record LocalSkinEntry(
    string Name,
    string FilePath,
    bool IsSlim,
    DateTimeOffset UpdatedAtUtc);

public sealed record FetchedSkinTexture(
    byte[] PngBytes,
    bool IsSlim,
    string SuggestedName);

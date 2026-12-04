namespace Sakana.Domain;

public enum ModrinthContentKind
{
    ResourcePack,
    ShaderPack,
    DataPack
}

public sealed record ModrinthModProject(
    string ProjectId,
    string Slug,
    string Title,
    string Description,
    string Author,
    long Downloads,
    string? IconUrl,
    IReadOnlyList<string> Categories);

public sealed record ModrinthProjectSearchPage(
    IReadOnlyList<ModrinthModProject> Projects,
    int Offset,
    int Limit,
    int TotalHits)
{
    public const int MaximumOffset = 10_000;

    public int PageNumber => Limit > 0 ? Offset / Limit + 1 : 1;
    public int PageCount => Limit > 0 && TotalHits > 0
        ? Math.Min((TotalHits - 1) / Limit, MaximumOffset / Limit) + 1
        : 1;
    public int? PreviousOffset => Limit > 0 && Offset >= Limit ? Offset - Limit : null;
    public int? NextOffset => PageNumber < PageCount ? Offset + Limit : null;
}

public sealed record ModrinthModRelease(
    string VersionId,
    string VersionNumber,
    string Name,
    string VersionType,
    DateTimeOffset PublishedAt,
    long Downloads,
    string FileName,
    long SizeBytes,
    IReadOnlyList<string> Loaders,
    IReadOnlyList<string> GameVersions);

public sealed record ModrinthContentInstallResult(
    int InstalledCount,
    int SkippedDuplicateCount,
    string FileName);

public sealed record ModrinthModInstallResult(
    int InstalledCount,
    int SkippedDuplicateCount,
    IReadOnlyList<string> InstalledFileNames);

public sealed record ModrinthModUpdate(
    string FileName,
    string CurrentVersionNumber,
    ModrinthModRelease AvailableRelease);

public sealed record ModrinthProjectGalleryImage(
    string Url,
    string? Title,
    string? Description,
    bool Featured);

public sealed record ModrinthProjectDetails(
    string ProjectId,
    string Slug,
    string Title,
    string Description,
    string Body,
    string ProjectType,
    long Downloads,
    long Followers,
    string? IconUrl,
    string? LicenseId,
    string? SourceUrl,
    string? IssuesUrl,
    string? WikiUrl,
    string? ClientSide,
    string? ServerSide,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> GameVersions,
    IReadOnlyList<string> Loaders,
    IReadOnlyList<ModrinthProjectGalleryImage> Gallery);

public sealed record ModrinthTrackedModInfo(
    string FileName,
    string ProjectId,
    string VersionId,
    string VersionNumber);

public sealed record ModrinthModIdentificationResult(
    int ScannedCount,
    int AlreadyTrackedCount,
    int NewlyIdentifiedCount,
    int UnmatchedCount,
    IReadOnlyList<string> IdentifiedFileNames);

public sealed record ModDependencyUnresolvedItem(
    string ModId,
    string Reason);

public sealed record ModDependencyInstallResult(
    IReadOnlyList<string> InstalledModIds,
    IReadOnlyList<string> InstalledFileNames,
    IReadOnlyList<string> EnabledFileNames,
    IReadOnlyList<ModDependencyUnresolvedItem> Unresolved);

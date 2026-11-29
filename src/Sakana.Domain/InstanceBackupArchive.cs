namespace Sakana.Domain;

public sealed record InstanceBackupExportResult(
    string ArchivePath,
    int FilesIncluded,
    long ArchiveSizeBytes);

public sealed record InstanceBackupDescription(
    string Name,
    string MinecraftVersion,
    MinecraftLoaderType LoaderType,
    string? LoaderVersion,
    int FileCount,
    long UncompressedBytes,
    bool IncludesWorlds,
    bool IncludesMods,
    bool IncludesResourcePacks,
    bool IncludesShaderPacks);

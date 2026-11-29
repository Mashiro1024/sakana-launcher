namespace Sakana.Domain;

public enum LocalArchiveFormat
{
    Unknown = 0,
    SakanaBackup,
    ModrinthMrpack,
    CurseForgeZip,
    PrismMultiMcZip,
    GenericModpackZip
}

public sealed record GenericModpackArchiveDescription(
    string SuggestedName,
    string? DetectedMinecraftVersion,
    MinecraftLoaderType DetectedLoaderType,
    string? DetectedLoaderVersion,
    string DetectionSummary,
    int FileCount,
    long UncompressedBytes,
    int ModJarCount,
    bool HasMods,
    bool HasConfig,
    bool HasWorlds,
    bool HasResourcePacks,
    bool HasShaderPacks);

public sealed record PrismArchiveDescription(
    string Name,
    string MinecraftVersion,
    MinecraftLoaderType LoaderType,
    string? LoaderVersion,
    string? Notes,
    int? MinMemoryMb,
    int? MaxMemoryMb,
    string? CustomJavaArguments,
    int FileCount,
    long UncompressedBytes,
    bool HasWorlds,
    bool HasMods,
    bool HasResourcePacks,
    bool HasShaderPacks);

public sealed record ExternalMinecraftVersionCandidate(
    string VersionName,
    string VersionDirectory,
    string GameDirectory,
    string MinecraftVersion,
    MinecraftLoaderType LoaderType,
    string? LoaderVersion,
    bool IsVersionIsolated,
    int WorldCount,
    int ModCount,
    bool HasResourcePacks,
    bool HasShaderPacks);

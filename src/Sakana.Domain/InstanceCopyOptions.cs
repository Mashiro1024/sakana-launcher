namespace Sakana.Domain;

public sealed record InstanceCopyOptions(
    bool IncludeModsAndConfigs = true,
    bool IncludeResourceAndShaderPacks = true,
    bool IncludeWorlds = true,
    bool IncludeScreenshots = true,
    bool IncludeServerBookmarks = true)
{
    public static InstanceCopyOptions All { get; } = new();
}

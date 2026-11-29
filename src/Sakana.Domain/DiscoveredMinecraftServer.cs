namespace Sakana.Domain;

/// <summary>A server entry discovered from Minecraft's own servers.dat inside an instance.</summary>
public sealed record DiscoveredMinecraftServer(
    string Name,
    string Address,
    string? IconBase64,
    bool AlreadyBookmarked);

namespace Sakana.Domain;

public sealed record MinecraftCapeInfo(
    string Id,
    string Alias,
    string? TextureUrl,
    bool IsActive);

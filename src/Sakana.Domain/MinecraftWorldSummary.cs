namespace Sakana.Domain;

/// <summary>Metadata summary for a local Minecraft singleplayer world save.</summary>
public sealed record MinecraftWorldSummary(
    string FolderName,
    string DisplayName,
    string? IconPath,
    string GameModeLabel,
    string DifficultyLabel,
    bool IsHardcore,
    bool CommandsAllowed,
    string? MinecraftVersion,
    DateTimeOffset? LastPlayedUtc,
    long SizeBytes,
    long? Seed);

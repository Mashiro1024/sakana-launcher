namespace Sakana.Domain;

/// <summary>A named combination of locally available resource and shader packs.</summary>
public sealed record InstanceAppearancePreset(
    string Name,
    DateTimeOffset SavedAtUtc,
    IReadOnlyList<string> EnabledResourcePacks,
    IReadOnlyList<string> EnabledShaderPacks)
{
    public const int MaximumCount = 50;
    public const int MaximumNameLength = 64;
}

public sealed record InstanceAppearancePresetCatalog(IReadOnlyList<InstanceAppearancePreset> Presets, bool HasRestorePoint);

public sealed class AppearancePreviewChangedException() : InvalidOperationException("Pack states changed. Preview the preset again.");

/// <summary>The local pack changes an appearance preset would make, without changing any files.</summary>
public sealed record InstanceAppearancePresetPreview(
    string Name,
    IReadOnlyList<string> EnableResourcePacks,
    IReadOnlyList<string> DisableResourcePacks,
    IReadOnlyList<string> MissingResourcePacks,
    IReadOnlyList<string> EnableShaderPacks,
    IReadOnlyList<string> DisableShaderPacks,
    IReadOnlyList<string> MissingShaderPacks)
{
    public bool HasChanges => EnableResourcePacks.Count + DisableResourcePacks.Count + EnableShaderPacks.Count + DisableShaderPacks.Count > 0;
}

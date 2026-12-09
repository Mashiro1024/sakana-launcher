using Sakana.Domain;

namespace Sakana.App.Services;

/// <summary>
/// Pure presentation and sorting helpers for the Home page (unit-testable without WinUI).
/// </summary>
public static class HomePresentationHelper
{
    public const int MaxHomeFeaturedInstances = 5;

    public static string FormatGreeting(
        string? playerName,
        int localHour,
        string languageId = AppLocalizationCatalog.SimplifiedChineseId)
    {
        var trimmed = playerName?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return AppLocalizationCatalog.Translate("欢迎回来", languageId);
        }

        var template = localHour switch
        {
            >= 5 and < 12 => "早上好，{0}",
            >= 12 and < 18 => "下午好，{0}",
            _ => "晚上好，{0}"
        };
        return AppLocalizationCatalog.Format(template, languageId, trimmed);
    }

    /// <summary>
    /// Formats the download source using the exact three option labels shown in Settings > Network &amp; Downloads.
    /// </summary>
    public static string FormatDownloadSourceOption(
        DownloadSourcePreference source,
        string languageId = AppLocalizationCatalog.SimplifiedChineseId) =>
        AppLocalizationCatalog.Translate(source switch
        {
            DownloadSourcePreference.Official => "仅使用官方源",
            DownloadSourcePreference.BmclApi => "使用镜像源",
            _ => "官方优先，镜像备用"
        }, languageId);

    public static string FormatLoaderLabel(
        MinecraftLoaderType loaderType,
        string languageId = AppLocalizationCatalog.SimplifiedChineseId) =>
        loaderType switch
        {
            MinecraftLoaderType.Fabric => "Fabric",
            MinecraftLoaderType.Quilt => "Quilt",
            MinecraftLoaderType.Forge => "Forge",
            MinecraftLoaderType.NeoForge => "NeoForge",
            _ => AppLocalizationCatalog.Translate("原版", languageId)
        };

    public static IReadOnlyList<InstanceProfile> OrderForHome(
        IEnumerable<InstanceProfile> profiles,
        IReadOnlySet<Guid> runningIds,
        IReadOnlyDictionary<Guid, DateTimeOffset> lastLaunchByInstance,
        int maxCount = MaxHomeFeaturedInstances)
    {
        return profiles
            .OrderByDescending(p => runningIds.Contains(p.Id))
            .ThenByDescending(p => lastLaunchByInstance.TryGetValue(p.Id, out var playedAt) ? playedAt : DateTimeOffset.MinValue)
            .ThenByDescending(p => p.State == InstanceProfileState.Installed)
            .ThenByDescending(p => p.CreatedAtUtc)
            .Take(maxCount)
            .ToArray();
    }

    /// <summary>
    /// Strategy 6A: when more than one instance exists and a Focus Card instance is displayed,
    /// omit the Focus Card instance from the left list to avoid showing the same instance twice.
    /// When only one instance exists overall, keep it visible so the left list is never empty.
    /// </summary>
    public static IReadOnlyList<InstanceProfile> SelectFeaturedForHome(
        IReadOnlyList<InstanceProfile> orderedProfiles,
        Guid? quickPlayInstanceId,
        int totalProfileCount,
        int maxCount = MaxHomeFeaturedInstances)
    {
        if (totalProfileCount > 1 && quickPlayInstanceId is { } focusId)
        {
            return orderedProfiles
                .Where(p => p.Id != focusId)
                .Take(maxCount)
                .ToArray();
        }

        return orderedProfiles.Take(maxCount).ToArray();
    }
}

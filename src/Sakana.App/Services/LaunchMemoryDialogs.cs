using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sakana.Domain;

namespace Sakana.App.Services;

internal static class LaunchMemoryDialogs
{
    public static LaunchMemoryConfirmation CreateConfirmation(Func<XamlRoot?> getRoot) =>
        (advice, cancellationToken) => ConfirmAsync(advice, getRoot, cancellationToken);

    public static string FormatEstimate(LaunchMemoryAdvice advice, bool vanillaExample)
    {
        if (advice.SystemMemory.AvailableMb is not long available)
        {
            return AppLanguageService.T("暂时无法读取可用内存；启动时会重新检测。");
        }

        if (advice.IsLowOnMemory)
        {
            return AppLanguageService.Format("当前可用：{0}。内存偏低，建议先关闭其他程序。", FormatMemory(available));
        }

        return AppLanguageService.Format(vanillaExample
                ? "当前可用：{0}。以原版为例，建议最大 Java 堆：{1}。启动时会重新估算。"
                : "当前可用：{0}。此实例建议最大 Java 堆：{1}。启动时会重新估算。",
            FormatMemory(available), FormatMemory(advice.RecommendedMaxMemoryMb));
    }

    public static string FormatMemory(long megabytes) =>
        megabytes >= 1024 ? $"{megabytes / 1024d:0.##} GB" : $"{megabytes:N0} MB";

    private static async Task<LaunchMemoryDecision> ConfirmAsync(
        LaunchMemoryAdvice advice, Func<XamlRoot?> getRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = getRoot();
        if (root is null) return LaunchMemoryDecision.Cancel;

        var available = FormatMemory(advice.SystemMemory.AvailableMb.GetValueOrDefault());
        var planned = FormatMemory(advice.PlannedMaxMemoryMb);
        var canRecommend = advice.CanUseRecommendation;
        var message = canRecommend
            ? AppLanguageService.Format("当前可用：{0}，已设置的最大 Java 堆：{1}。建议仅本次用 {2} 启动，为 Windows 和 Java 堆外内存留出空间。不会修改已保存的设置。",
                available, planned, FormatMemory(advice.RecommendedMaxMemoryMb))
            : AppLanguageService.Format("当前可用：{0}，本次计划的最大 Java 堆：{1}。可用内存偏低，建议先关闭其他程序再重试。继续启动可能卡顿或失败。",
                available, planned);

        var dialog = new ContentDialog
        {
            Title = canRecommend ? "此实例的内存上限偏高" : "当前可用内存偏低",
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = canRecommend ? "仅本次按建议启动" : "仍然启动",
            SecondaryButtonText = canRecommend ? "按原设置启动" : string.Empty,
            CloseButtonText = "取消启动",
            DefaultButton = ContentDialogButton.Close
        };
        var result = await DialogHelper.ShowSafeAsync(dialog, root);
        return result switch
        {
            ContentDialogResult.Primary when canRecommend => LaunchMemoryDecision.UseRecommendation,
            ContentDialogResult.Primary or ContentDialogResult.Secondary => LaunchMemoryDecision.UseConfigured,
            _ => LaunchMemoryDecision.Cancel
        };
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sakana.App.Services;

public sealed record AppFontOption(
    string Id,
    string DisplayName,
    string Description,
    string LicenseSummary,
    string? FontFamilySource);

/// <summary>
/// Manages Sakana's bundled open-source (SIL OFL 1.1) multi-language UI fonts
/// with Google Noto CJK for all Chinese and East Asian scripts.
/// </summary>
public static class AppFontService
{
    public const string SystemFontId = "system";
    public const string NotoSansCjkId = "noto-sans-cjk";
    public const string NotoSerifCjkId = "noto-serif-cjk";
    public const string InterNotoId = "inter-noto";
    public const string IbmPlexNotoId = "ibm-plex-noto";

    private const string NotoSansCjkEntry = "ms-appx:///Assets/Fonts/NotoSansCJKsc-Regular.otf#Noto Sans CJK SC";
    private const string NotoSerifCjkEntry = "ms-appx:///Assets/Fonts/NotoSerifCJKsc-Regular.otf#Noto Serif CJK SC";
    private const string NotoSansLatinEntry = "ms-appx:///Assets/Fonts/NotoSans-VF.ttf#Noto Sans";
    private const string NotoSerifLatinEntry = "ms-appx:///Assets/Fonts/NotoSerif-VF.ttf#Noto Serif";
    private const string InterEntry = "ms-appx:///Assets/Fonts/Inter-VF.ttf#Inter";
    private const string IbmPlexSansEntry = "ms-appx:///Assets/Fonts/IBMPlexSans-VF.ttf#IBM Plex Sans";

    public static IReadOnlyList<AppFontOption> Options { get; } =
    [
        new(
            SystemFontId,
            "跟随系统默认",
            "Windows 11 默认系统界面字体（Segoe UI Variable / 微软雅黑）。",
            "Windows 系统内置字体",
            FontFamilySource: null),
        new(
            NotoSansCjkId,
            "Noto Sans CJK（思源黑体）",
            "Google & Adobe 联合出品的全语言无衬线可变字体，覆盖拉丁、西里尔、希腊及简繁中日韩文字。",
            "SIL Open Font License 1.1（开源可商用）",
            $"{NotoSansLatinEntry}, {NotoSansCjkEntry}, Segoe UI Variable"),
        new(
            NotoSerifCjkId,
            "Noto Serif CJK（思源宋体）",
            "Google & Adobe 联合出品的全语言衬线可变字体，优雅耐读，东亚文字采用 Noto Serif CJK。",
            "SIL Open Font License 1.1（开源可商用）",
            $"{NotoSerifLatinEntry}, {NotoSerifCjkEntry}, Segoe UI Variable"),
        new(
            InterNotoId,
            "Inter + Noto Sans CJK",
            "现代高清晰度西文界面字体 Inter 搭配 Google Noto Sans CJK，数字与中英混排观感均衡。",
            "SIL Open Font License 1.1（开源可商用）",
            $"{InterEntry}, {NotoSansCjkEntry}, Segoe UI Variable"),
        new(
            IbmPlexNotoId,
            "IBM Plex Sans + Noto Sans CJK",
            "IBM 开源科技工程风多语言无衬线字体搭配 Google Noto Sans CJK，清爽利落。",
            "SIL Open Font License 1.1（开源可商用）",
            $"{IbmPlexSansEntry}, {NotoSansCjkEntry}, Segoe UI Variable")
    ];

    public static string CurrentFontId { get; private set; } = SystemFontId;

    public static AppFontOption GetOption(string? fontId)
    {
        if (string.IsNullOrWhiteSpace(fontId))
        {
            return Options[0];
        }

        return Options.FirstOrDefault(o => string.Equals(o.Id, fontId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? Options[0];
    }

    public static FontFamily ResolveFontFamily(string? fontId)
    {
        var option = GetOption(fontId);
        return string.IsNullOrWhiteSpace(option.FontFamilySource)
            ? FontFamily.XamlAutoFontFamily
            : new FontFamily(option.FontFamilySource);
    }

    public static FontFamily CurrentFontFamily => ResolveFontFamily(CurrentFontId);

    public static void ApplyToApplicationResources(string? fontId)
    {
        var option = GetOption(fontId);
        CurrentFontId = option.Id;

        var app = Microsoft.UI.Xaml.Application.Current;
        if (app is null)
        {
            return;
        }

        var family = ResolveFontFamily(option.Id);
        app.Resources["ContentControlThemeFontFamily"] = family;
    }

    public static void ApplyToElementTree(DependencyObject? root, string? fontId = null)
    {
        if (root is null)
        {
            return;
        }

        var option = GetOption(fontId ?? CurrentFontId);
        var isSystem = option.FontFamilySource is null;
        var family = isSystem ? FontFamily.XamlAutoFontFamily : new FontFamily(option.FontFamilySource!);

        ApplyToElementTreeCore(root, family, isSystem);
    }

    public static void ApplyToDialog(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var option = GetOption(CurrentFontId);
        if (option.FontFamilySource is null)
        {
            dialog.ClearValue(Control.FontFamilyProperty);
        }
        else
        {
            dialog.FontFamily = new FontFamily(option.FontFamilySource);
            Windows.Foundation.TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs>? onOpened = null;
            onOpened = (sender, _) =>
            {
                sender.Opened -= onOpened;
                ApplyToElementTree(sender, CurrentFontId);
            };
            dialog.Opened += onOpened;
        }
    }

    private static void ApplyToElementTreeCore(DependencyObject root, FontFamily family, bool isSystem)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is IconElement)
            {
                // Never override glyph fonts inside SymbolIcon / FontIcon / PathIcon / AnimatedIcon.
                continue;
            }

            if (current is FrameworkElement fe && ShouldPreserveOwnFont(fe))
            {
                // Preserve dedicated font preview containers (marked with Tag="FontPreviewPreserve").
                continue;
            }

            if (current is Control control)
            {
                if (!IsProtectedFontFamily(control.FontFamily))
                {
                    if (isSystem)
                    {
                        control.ClearValue(Control.FontFamilyProperty);
                    }
                    else
                    {
                        control.FontFamily = family;
                    }
                }
            }
            else if (current is TextBlock textBlock)
            {
                if (!IsProtectedFontFamily(textBlock.FontFamily))
                {
                    if (isSystem)
                    {
                        textBlock.ClearValue(TextBlock.FontFamilyProperty);
                    }
                    else
                    {
                        textBlock.FontFamily = family;
                    }
                }
            }
            else if (current is RichTextBlock richTextBlock)
            {
                if (!IsProtectedFontFamily(richTextBlock.FontFamily))
                {
                    if (isSystem)
                    {
                        richTextBlock.ClearValue(RichTextBlock.FontFamilyProperty);
                    }
                    else
                    {
                        richTextBlock.FontFamily = family;
                    }
                }
            }

            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                stack.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    private static bool ShouldPreserveOwnFont(FrameworkElement fe) =>
        fe.Tag is string tag && string.Equals(tag, "FontPreviewPreserve", StringComparison.Ordinal);

    private static bool IsProtectedFontFamily(FontFamily? family)
    {
        var src = family?.Source;
        if (string.IsNullOrWhiteSpace(src))
        {
            return false;
        }

        return src.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("Cascadia", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("Courier", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("Mono", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("Icon", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("MDL2", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("Symbol", StringComparison.OrdinalIgnoreCase);
    }
}

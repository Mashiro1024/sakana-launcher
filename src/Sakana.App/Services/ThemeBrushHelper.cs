using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Sakana.App.Services;

public static class ThemeBrushHelper
{
    private static readonly Windows.UI.ViewManagement.AccessibilitySettings Accessibility = new();

    public static Brush GetBrush(FrameworkElement? context, string key)
    {
        if (context is not null)
        {
            var themeKey = Accessibility.HighContrast ? "HighContrast" : context.ActualTheme switch
            {
                ElementTheme.Light => "Light",
                ElementTheme.Dark => "Dark",
                _ => Microsoft.UI.Xaml.Application.Current.RequestedTheme == ApplicationTheme.Light ? "Light" : "Dark"
            };

            if (TryGetFromMergedDictionaries(Microsoft.UI.Xaml.Application.Current.Resources, themeKey, key, out var themedBrush))
            {
                return themedBrush;
            }
        }

        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out var fallback) && fallback is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private static bool TryGetFromMergedDictionaries(
        ResourceDictionary dictionary,
        string themeKey,
        string resourceKey,
        out Brush brush)
    {
        var candidate = TryGetThemeBrush(dictionary, themeKey, resourceKey) ??
            TryGetThemeBrush(dictionary, "Default", resourceKey);
        if (candidate is not null)
        {
            brush = candidate;
            return true;
        }

        for (var i = dictionary.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (TryGetFromMergedDictionaries(dictionary.MergedDictionaries[i], themeKey, resourceKey, out brush))
            {
                return true;
            }
        }

        brush = null!;
        return false;
    }

    private static Brush? TryGetThemeBrush(ResourceDictionary dictionary, string theme, string key) =>
        dictionary.ThemeDictionaries.TryGetValue(theme, out var entry) && entry is ResourceDictionary resources &&
        resources.TryGetValue(key, out var value) ? value as Brush : null;
}

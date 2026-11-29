using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Sakana.App.Services;

public static class ThemeBrushHelper
{
    public static Brush GetBrush(FrameworkElement? context, string key)
    {
        if (context is not null)
        {
            var themeKey = context.ActualTheme switch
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
        if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themeDictObj) &&
            themeDictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(resourceKey, out var found) &&
            found is Brush foundBrush)
        {
            brush = foundBrush;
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
}

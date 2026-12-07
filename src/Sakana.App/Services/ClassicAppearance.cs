using Microsoft.UI.Xaml;

namespace Sakana.App.Services;

internal static class ClassicAppearance
{
    internal static CornerRadius CornerRadius(double modernRadius) => new(App.CurrentApp.IsClassicLayout ? 0 : modernRadius);
}

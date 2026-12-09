using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sakana.Domain;

namespace Sakana.App.Controls;

/// <summary>
/// Unified Sakana Fluent 2 instance icon tile: renders user's manual custom icon if set,
/// otherwise renders one of 5 100% original Sakana Fluent vector icons matching the loader or Vanilla.
/// Tile backgrounds use pure XAML ThemeDictionaries so Light, Dark, and runtime High Contrast adapt natively
/// without subscribing to WinRT AccessibilitySettings events (which throw COMException in unpackaged WinUI 3 apps).
/// </summary>
public sealed partial class InstanceIconView : UserControl
{
    public static readonly DependencyProperty LoaderTypeProperty = DependencyProperty.Register(
        nameof(LoaderType),
        typeof(MinecraftLoaderType),
        typeof(InstanceIconView),
        new PropertyMetadata(MinecraftLoaderType.Vanilla, OnVisualPropertyChanged));

    public static readonly DependencyProperty IconImageProperty = DependencyProperty.Register(
        nameof(IconImage),
        typeof(ImageSource),
        typeof(InstanceIconView),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty TileCornerRadiusProperty = DependencyProperty.Register(
        nameof(TileCornerRadius),
        typeof(CornerRadius),
        typeof(InstanceIconView),
        new PropertyMetadata(new CornerRadius(12)));

    public static readonly DependencyProperty GlyphMarginProperty = DependencyProperty.Register(
        nameof(GlyphMargin),
        typeof(Thickness),
        typeof(InstanceIconView),
        new PropertyMetadata(new Thickness(5)));

    private bool _customImageFailed;

    public InstanceIconView()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public MinecraftLoaderType LoaderType
    {
        get => (MinecraftLoaderType)GetValue(LoaderTypeProperty);
        set => SetValue(LoaderTypeProperty, value);
    }

    public ImageSource? IconImage
    {
        get => (ImageSource?)GetValue(IconImageProperty);
        set => SetValue(IconImageProperty, value);
    }

    public CornerRadius TileCornerRadius
    {
        get => (CornerRadius)GetValue(TileCornerRadiusProperty);
        set => SetValue(TileCornerRadiusProperty, value);
    }

    public Thickness GlyphMargin
    {
        get => (Thickness)GetValue(GlyphMarginProperty);
        set => SetValue(GlyphMarginProperty, value);
    }

    private void CustomIconImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _customImageFailed = true;
        UpdateVisuals();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InstanceIconView view)
        {
            if (e.Property == IconImageProperty)
            {
                view._customImageFailed = false;
            }

            view.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        var hasCustom = IconImage is not null && !_customImageFailed;
        CustomIconImage.Source = hasCustom ? IconImage : null;
        CustomIconImage.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
        DefaultIconHost.Visibility = hasCustom ? Visibility.Collapsed : Visibility.Visible;

        var loader = LoaderType;
        var showVanilla = !hasCustom && loader == MinecraftLoaderType.Vanilla;
        var showFabric = !hasCustom && loader == MinecraftLoaderType.Fabric;
        var showQuilt = !hasCustom && loader == MinecraftLoaderType.Quilt;
        var showForge = !hasCustom && loader == MinecraftLoaderType.Forge;
        var showNeoForge = !hasCustom && loader == MinecraftLoaderType.NeoForge;

        VanillaBg.Visibility = VanillaCanvas.Visibility = showVanilla ? Visibility.Visible : Visibility.Collapsed;
        FabricBg.Visibility = FabricCanvas.Visibility = showFabric ? Visibility.Visible : Visibility.Collapsed;
        QuiltBg.Visibility = QuiltCanvas.Visibility = showQuilt ? Visibility.Visible : Visibility.Collapsed;
        ForgeBg.Visibility = ForgeCanvas.Visibility = showForge ? Visibility.Visible : Visibility.Collapsed;
        NeoForgeBg.Visibility = NeoForgeCanvas.Visibility = showNeoForge ? Visibility.Visible : Visibility.Collapsed;
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.Domain;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Sakana.App.Pages;

public sealed partial class SkinsPage : Page
{
    // Limit software rasterization cost on screens scaled above 200%.
    private const double MaxPreviewRasterizationScale = 2;

    private readonly IMinecraftAccountService _accountService;
    private readonly LocalSkinWardrobeService _wardrobeService;

    private MinecraftAccountSession? _activeSession;
    private MinecraftSkin3DRenderer.TextureBuffer? _onlineSkinTexture;
    private byte[]? _onlineSkinPngBytes;
    private bool _onlineSkinIsSlim;

    private MinecraftSkin3DRenderer.TextureBuffer? _activeSkinTexture;
    private byte[]? _activeSkinPngBytes;
    private string? _selectedWardrobeFilePath;
    private string _activeSkinLabel = "默认皮肤";
    private bool _isSlim;

    private readonly Dictionary<string, MinecraftSkin3DRenderer.TextureBuffer> _capeTextureCache = new(StringComparer.Ordinal);
    private MinecraftSkin3DRenderer.TextureBuffer? _activeCapeTexture;
    private IReadOnlyList<LocalSkinEntry> _wardrobeEntries = [];
    private readonly Dictionary<string, WriteableBitmap> _thumbnailCache = new(StringComparer.OrdinalIgnoreCase);

    private WriteableBitmap? _viewportBitmap;
    private byte[] _viewportPixels = [];
    private float[] _viewportDepth = [];
    private XamlRoot? _viewportXamlRoot;
    private double _lastPreviewScale;
    private bool _viewportRenderQueued;
    private float _yawDegrees = 22f;
    private float _pitchDegrees = 8f;
    private float _zoom = 1.0f;
    private bool _isDragging;
    private uint? _dragPointerId;
    private Windows.Foundation.Point _lastDragPoint;
    private bool _suppressControlEvents;
    private int _loadGeneration;

    public SkinsPage()
        : this(App.CurrentApp.MinecraftAccountService, App.CurrentApp.SkinWardrobeService)
    {
    }

    public SkinsPage(IMinecraftAccountService accountService, LocalSkinWardrobeService wardrobeService)
    {
        _accountService = accountService;
        _wardrobeService = wardrobeService;
        InitializeComponent();
        if (App.CurrentApp.IsClassicLayout)
        {
            ViewportHost.Height = 252;
        }
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        ActualThemeChanged += Page_ActualThemeChanged;
        _viewportXamlRoot = XamlRoot;
        if (_viewportXamlRoot is not null)
        {
            _viewportXamlRoot.Changed += ViewportXamlRoot_Changed;
        }

        QueueViewportRender();
        await ReloadAllAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _loadGeneration);
        ActualThemeChanged -= Page_ActualThemeChanged;
        if (_viewportXamlRoot is not null)
        {
            _viewportXamlRoot.Changed -= ViewportXamlRoot_Changed;
            _viewportXamlRoot = null;
        }

        CancelQueuedViewportRender();
    }

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateAccountHeader(_activeSession);
        Render3DViewport();
        RebuildWardrobeGrid();
    }

    private async Task ReloadAllAsync()
    {
        var generation = ++_loadGeneration;
        ShowViewportLoading(true, AppLanguageService.T("正在加载皮肤与衣柜…"));
        try
        {
            await LoadWardrobeAsync();
            if (generation != _loadGeneration) return;

            var session = await _accountService.GetCurrentSessionAsync(LauncherSettings.MicrosoftOAuthClientId);
            if (generation != _loadGeneration) return;

            _activeSession = session;
            UpdateAccountHeader(session);
            await PopulateCapesAsync(session, generation);
            if (generation != _loadGeneration) return;

            if (session is not null && !string.IsNullOrWhiteSpace(session.SkinTextureUrl))
            {
                var bytes = await _accountService.DownloadSkinTextureAsync(session.SkinTextureUrl);
                if (generation != _loadGeneration) return;

                if (bytes is not null && bytes.Length > 0)
                {
                    var decoded = await DecodeBgraPixelsAsync(bytes);
                    if (generation != _loadGeneration) return;

                    _onlineSkinPngBytes = bytes;
                    _onlineSkinTexture = decoded;
                    _onlineSkinIsSlim = string.Equals(session.SkinVariant, "SLIM", StringComparison.OrdinalIgnoreCase);
                    SaveOnlineSkinButton.Visibility = Visibility.Visible;

                    // If user hasn't picked a wardrobe skin yet, preview the account's live skin
                    if (string.IsNullOrWhiteSpace(_selectedWardrobeFilePath))
                    {
                        SetActivePreview(decoded, bytes, _onlineSkinIsSlim, $"{session.PlayerName}（当前账号在线皮肤）", wardrobePath: null);
                    }
                }
            }
            else
            {
                _onlineSkinTexture = null;
                _onlineSkinPngBytes = null;
                SaveOnlineSkinButton.Visibility = Visibility.Collapsed;
            }

            // Fallback: if still nothing previewed and wardrobe has items, preview the first wardrobe skin
            if (_activeSkinTexture is null && _wardrobeEntries.Count > 0)
            {
                await SelectWardrobeEntryAsync(_wardrobeEntries[0]);
            }
            else if (_activeSkinTexture is null)
            {
                SetActivePreview(CreateSyntheticDefaultSkinTexture(), null, false, "Steve 默认示意皮肤", wardrobePath: null);
            }
            else
            {
                Render3DViewport();
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("skins.load_failed", "Could not initialize SkinsPage.", exception);
            ShowInfoBar(InfoBarSeverity.Warning, "加载在线皮肤信息失败", AppLanguageService.Format("{0}（仍可离线浏览本地皮肤衣柜）", exception.Message));
            if (_activeSkinTexture is null)
            {
                SetActivePreview(CreateSyntheticDefaultSkinTexture(), null, false, "默认示意皮肤", wardrobePath: null);
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                ShowViewportLoading(false, string.Empty);
            }
        }
    }

    private void UpdateAccountHeader(MinecraftAccountSession? session)
    {
        if (session is null)
        {
            AccountDot.Fill = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush");
            AccountBadgeText.Text = AppLanguageService.T("未登录 · 本地衣柜模式");
            GoToAccountsButton.Visibility = Visibility.Visible;
            UploadActiveSkinButton.IsEnabled = false;
            ResetSkinButton.IsEnabled = false;
        }
        else
        {
            AccountDot.Fill = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush");
            AccountBadgeText.Text = AppLanguageService.T($"{session.PlayerName} · Microsoft 已就绪");
            GoToAccountsButton.Visibility = Visibility.Collapsed;
            UploadActiveSkinButton.IsEnabled = true;
            ResetSkinButton.IsEnabled = true;
        }
    }

    private async Task PopulateCapesAsync(MinecraftAccountSession? session, int generation)
    {
        _suppressControlEvents = true;
        try
        {
            CapeComboBox.Items.Clear();
            if (session is null || session.Capes.Count == 0)
            {
                CapeControlsPanel.Visibility = Visibility.Collapsed;
                CapeEmptyText.Visibility = Visibility.Visible;
                CapeEmptyText.Text = AppLanguageService.T(session is null
                    ? "登录拥有官方披风的 Microsoft 账户后，可在此预览并切换披风。"
                    : "当前 Minecraft 账户暂未拥有可切换的官方披风（仍可勾选「预览鞘翅」预览基础鞘翅）。");
                _activeCapeTexture = null;
                return;
            }

            CapeEmptyText.Visibility = Visibility.Collapsed;
            CapeControlsPanel.Visibility = Visibility.Visible;
            var hideItem = new ComboBoxItem { Content = AppLanguageService.T("不显示披风"), Tag = null };
            CapeComboBox.Items.Add(hideItem);
            ComboBoxItem selectedItem = hideItem;

            foreach (var cape in session.Capes)
            {
                var item = new ComboBoxItem { Content = cape.Alias, Tag = cape };
                CapeComboBox.Items.Add(item);
                if (cape.IsActive)
                {
                    selectedItem = item;
                }
            }

            CapeComboBox.SelectedItem = selectedItem;
        }
        finally
        {
            _suppressControlEvents = false;
        }

        await LoadSelectedCapeTextureAsync(generation);
    }

    private async Task LoadSelectedCapeTextureAsync(int? expectedGeneration = null)
    {
        if (CapeComboBox.SelectedItem is not ComboBoxItem { Tag: MinecraftCapeInfo cape } ||
            string.IsNullOrWhiteSpace(cape.TextureUrl))
        {
            _activeCapeTexture = null;
            CapePreviewFrame.Visibility = Visibility.Collapsed;
            CapeFlatPreviewImage.Source = null;
            Render3DViewport();
            return;
        }

        if (_capeTextureCache.TryGetValue(cape.TextureUrl, out var cached))
        {
            ApplyCapeTexture(cached);
            return;
        }

        var bytes = await _accountService.DownloadSkinTextureAsync(cape.TextureUrl);
        if (expectedGeneration is int gen && gen != _loadGeneration) return;
        if (bytes is null || bytes.Length == 0)
        {
            _activeCapeTexture = null;
            CapePreviewFrame.Visibility = Visibility.Collapsed;
            Render3DViewport();
            return;
        }

        var decoded = await DecodeBgraPixelsAsync(bytes);
        if (expectedGeneration is int gen2 && gen2 != _loadGeneration) return;
        if (decoded is null)
        {
            _activeCapeTexture = null;
            CapePreviewFrame.Visibility = Visibility.Collapsed;
            Render3DViewport();
            return;
        }

        _capeTextureCache[cape.TextureUrl] = decoded.Value;
        ApplyCapeTexture(decoded.Value);
    }

    private void ApplyCapeTexture(MinecraftSkin3DRenderer.TextureBuffer capeTexture)
    {
        _activeCapeTexture = capeTexture;
        var flatBytes = MinecraftSkin3DRenderer.RenderCapeFlatPreview(capeTexture, scale: 12);
        CapeFlatPreviewImage.Source = CreateWriteableBitmap(flatBytes, 120, 192);
        CapePreviewFrame.Visibility = Visibility.Visible;
        Render3DViewport();
    }

    private async Task LoadWardrobeAsync()
    {
        _wardrobeEntries = await _wardrobeService.ListSkinsAsync();
        _thumbnailCache.Clear();

        foreach (var entry in _wardrobeEntries)
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(entry.FilePath);
                var decoded = await DecodeBgraPixelsAsync(bytes);
                if (decoded is not null)
                {
                    var thumbBytes = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(decoded.Value, entry.IsSlim, showOuterLayer: true, scale: 3);
                    _thumbnailCache[entry.FilePath] = CreateWriteableBitmap(thumbBytes, 36 * 3, 32 * 3);
                }
            }
            catch
            {
                // Skip corrupt PNGs gracefully
            }
        }

        RebuildWardrobeGrid();
    }

    private void RebuildWardrobeGrid()
    {
        var query = WardrobeSearchBox.Text?.Trim() ?? string.Empty;
        var filtered = string.IsNullOrWhiteSpace(query)
            ? _wardrobeEntries
            : _wardrobeEntries.Where(entry => entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        WardrobeCountText.Text = AppLanguageService.T($"共 {_wardrobeEntries.Count} 套皮肤");
        WardrobeEmptyState.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var cards = new List<UIElement>(filtered.Count);
        foreach (var entry in filtered)
        {
            cards.Add(BuildWardrobeCard(entry));
        }

        WardrobeRepeater.ItemsSource = cards;
    }

    private Border BuildWardrobeCard(LocalSkinEntry entry)
    {
        var isSelected = string.Equals(_selectedWardrobeFilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase);

        var thumbImage = new Image
        {
            Width = 108,
            Height = 96,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        if (_thumbnailCache.TryGetValue(entry.FilePath, out var thumb))
        {
            thumbImage.Source = thumb;
        }

        var nameText = new TextBlock
        {
            Text = entry.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 128
        };

        var modelText = new TextBlock
        {
            Text = AppLanguageService.T(entry.IsSlim ? "苗条 · Alex" : "经典 · Classic"),
            FontSize = 11,
            Foreground = ThemeBrushHelper.GetBrush(this, isSelected ? "SakanaAccentBrush" : "SakanaMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(thumbImage);
        stack.Children.Add(nameText);
        stack.Children.Add(modelText);

        var card = new Border
        {
            Width = 148,
            Height = 158,
            Padding = new Thickness(10, 10, 10, 8),
            CornerRadius = ClassicAppearance.CornerRadius(12),
            Background = ThemeBrushHelper.GetBrush(this, isSelected ? "SakanaAccentSoftBrush" : "SakanaSurfaceRaisedBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, isSelected ? "SakanaAccentBrush" : "SakanaStrokeBrush"),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Child = stack
        };

        card.PointerPressed += async (_, args) =>
        {
            if (args.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
            {
                await SelectWardrobeEntryAsync(entry);
            }
        };

        // Right-click ContextFlyout (WinUI 3 standard)
        var flyout = new MenuFlyout();
        var previewItem = new MenuFlyoutItem { Text = AppLanguageService.T("在 3D 预览中查看"), Icon = new SymbolIcon(Symbol.View) };
        previewItem.Click += async (_, _) => await SelectWardrobeEntryAsync(entry);
        flyout.Items.Add(previewItem);

        var uploadItem = new MenuFlyoutItem { Text = AppLanguageService.T("上传并设为当前皮肤"), Icon = new SymbolIcon(Symbol.Upload), IsEnabled = _activeSession is not null };
        uploadItem.Click += async (_, _) =>
        {
            await SelectWardrobeEntryAsync(entry);
            await UploadCurrentPreviewSkinAsync();
        };
        flyout.Items.Add(uploadItem);

        var toggleModelItem = new MenuFlyoutItem { Text = AppLanguageService.T(entry.IsSlim ? "切换为经典模型（宽臂）" : "切换为苗条模型（窄臂）"), Icon = new SymbolIcon(Symbol.Switch) };
        toggleModelItem.Click += async (_, _) =>
        {
            try
            {
                await _wardrobeService.UpdateSkinModelAsync(entry.FilePath, !entry.IsSlim);
                await LoadWardrobeAsync();
                if (string.Equals(_selectedWardrobeFilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    var refreshed = _wardrobeEntries.FirstOrDefault(item => string.Equals(item.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
                    if (refreshed is not null) await SelectWardrobeEntryAsync(refreshed);
                }
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "切换手臂模型失败", ex.Message);
            }
        };
        flyout.Items.Add(toggleModelItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem { Text = AppLanguageService.T("从本地衣柜删除"), Icon = new SymbolIcon(Symbol.Delete) };
        deleteItem.Click += async (_, _) => await DeleteWardrobeEntryAsync(entry);
        flyout.Items.Add(deleteItem);

        card.ContextFlyout = flyout;
        return card;
    }

    private async Task SelectWardrobeEntryAsync(LocalSkinEntry entry)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(entry.FilePath);
            var decoded = await DecodeBgraPixelsAsync(bytes);
            if (decoded is null)
            {
                ShowInfoBar(InfoBarSeverity.Error, "皮肤图片无法解码", AppLanguageService.Format("文件“{0}.png”不是有效的 PNG 纹理。", entry.Name));
                return;
            }

            SetActivePreview(decoded, bytes, entry.IsSlim, entry.Name, entry.FilePath);
            RebuildWardrobeGrid();
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "无法读取本地皮肤", exception.Message);
        }
    }

    private void SetActivePreview(
        MinecraftSkin3DRenderer.TextureBuffer? texture,
        byte[]? pngBytes,
        bool isSlim,
        string label,
        string? wardrobePath)
    {
        _activeSkinTexture = texture;
        _activeSkinPngBytes = pngBytes;
        _selectedWardrobeFilePath = wardrobePath;
        _activeSkinLabel = label;
        _isSlim = isSlim;

        _suppressControlEvents = true;
        try
        {
            ClassicModelRadio.IsChecked = !isSlim;
            SlimModelRadio.IsChecked = isSlim;
        }
        finally
        {
            _suppressControlEvents = false;
        }

        var localizedLabel = AppLanguageService.T(label);
        PreviewSourceText.Text = localizedLabel;
        SelectedSkinTitleText.Text = localizedLabel;
        SelectedSkinSubtitleText.Text = AppLanguageService.T(wardrobePath is null
            ? "当前预览的是账户在线皮肤或默认模型。可调整经典/苗条模型、拖动查看 360° 细节，或从下方本地衣柜挑选皮肤。"
            : $"本地衣柜皮肤（{(isSlim ? "苗条 · Alex" : "经典 · Classic")}）。点击右侧按钮即可上传并应用到当前 Minecraft 账户。");

        UploadActiveSkinButton.IsEnabled = _activeSession is not null && pngBytes is not null;
        Render3DViewport();
    }

    private double PreviewRasterizationScale => Math.Clamp(_viewportXamlRoot?.RasterizationScale ?? 1, 1, MaxPreviewRasterizationScale);

    private void ViewportContent_SizeChanged(object sender, SizeChangedEventArgs e) => QueueViewportRender();

    private void ViewportXamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (PreviewRasterizationScale != _lastPreviewScale)
        {
            QueueViewportRender();
        }
    }

    private void QueueViewportRender()
    {
        if (_viewportRenderQueued || _viewportXamlRoot is null || _activeSkinTexture is not { IsValid: true })
        {
            return;
        }

        _viewportRenderQueued = true;
        CompositionTarget.Rendering += ViewportRendering;
    }

    private void CancelQueuedViewportRender()
    {
        if (_viewportRenderQueued)
        {
            _viewportRenderQueued = false;
            CompositionTarget.Rendering -= ViewportRendering;
        }
    }

    private void ViewportRendering(object? sender, object e) => Render3DViewport();

    private void Render3DViewport()
    {
        CancelQueuedViewportRender();
        if (_activeSkinTexture is not { IsValid: true } skin ||
            ViewportContent.ActualWidth < 1 || ViewportContent.ActualHeight < 1)
        {
            return;
        }

        var scale = PreviewRasterizationScale;
        var width = (int)Math.Round(ViewportContent.ActualWidth * scale);
        var height = (int)Math.Round(ViewportContent.ActualHeight * scale);
        var options = new MinecraftSkin3DRenderer.RenderOptions(
            YawDegrees: _yawDegrees,
            PitchDegrees: _pitchDegrees,
            Zoom: _zoom,
            IsSlim: _isSlim,
            ShowOuterLayer: OuterLayerCheckBox.IsChecked == true,
            WalkingPose: WalkingPoseCheckBox.IsChecked == true,
            PreviewElytra: ElytraCheckBox.IsChecked == true,
            DarkCheckerboard: ActualTheme == ElementTheme.Dark,
            CheckerboardCellSize: (int)Math.Round(12 * scale));

        if (_viewportBitmap is null || _viewportBitmap.PixelWidth != width || _viewportBitmap.PixelHeight != height)
        {
            _viewportBitmap = new WriteableBitmap(width, height);
            _viewportPixels = new byte[width * height * 4];
            _viewportDepth = new float[width * height];
            Skin3DImage.Source = _viewportBitmap;
        }

        MinecraftSkin3DRenderer.Render3D(skin, _activeCapeTexture, width, height, options, _viewportPixels, _viewportDepth);
        using var stream = _viewportBitmap.PixelBuffer.AsStream();
        stream.Position = 0;
        stream.Write(_viewportPixels, 0, _viewportPixels.Length);
        _viewportBitmap.Invalidate();
        _lastPreviewScale = scale;
    }

    private void Viewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ViewportHost);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isDragging = true;
        _dragPointerId = e.Pointer.PointerId;
        _lastDragPoint = point.Position;
        ViewportHost.CapturePointer(e.Pointer);
    }

    private void Viewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || _dragPointerId != e.Pointer.PointerId)
        {
            return;
        }

        var current = e.GetCurrentPoint(ViewportHost).Position;
        var dx = (float)(current.X - _lastDragPoint.X);
        var dy = (float)(current.Y - _lastDragPoint.Y);
        _lastDragPoint = current;

        _yawDegrees = (_yawDegrees + dx * 0.85f) % 360f;
        _pitchDegrees = Math.Clamp(_pitchDegrees + dy * 0.65f, -75f, 75f);
        QueueViewportRender();
    }

    private void Viewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointerId == e.Pointer.PointerId)
        {
            _isDragging = false;
            _dragPointerId = null;
            ViewportHost.ReleasePointerCapture(e.Pointer);
        }
    }

    private void Viewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDragging = false;
        _dragPointerId = null;
    }

    private void Viewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(ViewportHost).Properties.MouseWheelDelta;
        _zoom = Math.Clamp(_zoom + (delta > 0 ? 0.1f : -0.1f), 0.65f, 1.85f);
        e.Handled = true;
        QueueViewportRender();
    }

    private void CameraFront_Click(object sender, RoutedEventArgs e)
    {
        _yawDegrees = 0f;
        _pitchDegrees = 4f;
        Render3DViewport();
    }

    private void CameraBack_Click(object sender, RoutedEventArgs e)
    {
        _yawDegrees = 180f;
        _pitchDegrees = 4f;
        Render3DViewport();
    }

    private void CameraReset_Click(object sender, RoutedEventArgs e)
    {
        _yawDegrees = 22f;
        _pitchDegrees = 8f;
        _zoom = 1.0f;
        Render3DViewport();
    }

    private void RenderOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressControlEvents)
        {
            Render3DViewport();
        }
    }

    private async void ModelRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents)
        {
            return;
        }

        _isSlim = SlimModelRadio.IsChecked == true;
        Render3DViewport();

        if (!string.IsNullOrWhiteSpace(_selectedWardrobeFilePath))
        {
            try
            {
                await _wardrobeService.UpdateSkinModelAsync(_selectedWardrobeFilePath, _isSlim);
                if (_activeSkinTexture is { IsValid: true } tex)
                {
                    var thumb = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(tex, _isSlim, showOuterLayer: true, scale: 3);
                    _thumbnailCache[_selectedWardrobeFilePath] = CreateWriteableBitmap(thumb, 36 * 3, 32 * 3);
                }

                _wardrobeEntries = await _wardrobeService.ListSkinsAsync();
                RebuildWardrobeGrid();
            }
            catch
            {
                // Ignore transient metadata write failure
            }
        }
    }

    private async void CapeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressControlEvents)
        {
            return;
        }

        await LoadSelectedCapeTextureAsync();
    }

    private async void ApplyCape_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession is null)
        {
            return;
        }

        var selectedCape = (CapeComboBox.SelectedItem as ComboBoxItem)?.Tag as MinecraftCapeInfo;
        try
        {
            ApplyCapeButton.IsEnabled = false;
            var updated = await _accountService.SetActiveCapeAsync(
                LauncherSettings.MicrosoftOAuthClientId,
                _activeSession.PlayerUuid,
                selectedCape?.Id);
            _activeSession = updated;
            ShowInfoBar(
                InfoBarSeverity.Success,
                "披风设置已更新",
                selectedCape is null ? "已隐藏当前披风。" : AppLanguageService.Format("已启用披风：{0}。", selectedCape.Alias));
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("skins.cape_update_failed", "Could not update Minecraft cape.", exception);
            ShowInfoBar(InfoBarSeverity.Error, "披风切换失败", exception.Message);
        }
        finally
        {
            ApplyCapeButton.IsEnabled = true;
        }
    }

    private async void UploadActiveSkin_Click(object sender, RoutedEventArgs e)
    {
        await UploadCurrentPreviewSkinAsync();
    }

    private async Task UploadCurrentPreviewSkinAsync()
    {
        if (_activeSession is null)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "请先登录账户", "上传皮肤需要已验证的 Microsoft Minecraft Java 账户。");
            return;
        }

        if (_activeSkinPngBytes is null)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "没有可上传的皮肤", "请先从本地衣柜选择或导入一套皮肤 PNG。");
            return;
        }

        string? tempPath = null;
        try
        {
            UploadActiveSkinButton.IsEnabled = false;
            var uploadPath = _selectedWardrobeFilePath;
            if (string.IsNullOrWhiteSpace(uploadPath) || !File.Exists(uploadPath))
            {
                tempPath = Path.Combine(Path.GetTempPath(), $"sakana-skin-{Guid.NewGuid():N}.png");
                await File.WriteAllBytesAsync(tempPath, _activeSkinPngBytes);
                uploadPath = tempPath;
            }

            var updated = await _accountService.UploadSkinAsync(
                LauncherSettings.MicrosoftOAuthClientId,
                _activeSession.PlayerUuid,
                uploadPath,
                _isSlim);
            _activeSession = updated;
            App.CurrentApp.PlayerAvatarService.Invalidate(_activeSession.PlayerUuid);
            _onlineSkinPngBytes = _activeSkinPngBytes;
            _onlineSkinTexture = _activeSkinTexture;
            _onlineSkinIsSlim = _isSlim;
            SaveOnlineSkinButton.Visibility = Visibility.Visible;

            ShowInfoBar(
                InfoBarSeverity.Success,
                "皮肤上传成功",
                AppLanguageService.Format("已将「{0}」（{1}）设为 {2} 的当前皮肤。", _activeSkinLabel, AppLanguageService.T(_isSlim ? "苗条 · Alex" : "经典 · Classic"), _activeSession.PlayerName));
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("skins.upload_failed", "Could not upload skin to Mojang.", exception);
            ShowInfoBar(InfoBarSeverity.Error, "皮肤上传失败", exception.Message);
        }
        finally
        {
            UploadActiveSkinButton.IsEnabled = _activeSession is not null;
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private async void ImportFromFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".png");
            picker.CommitButtonText = "导入皮肤";
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var entry = await _wardrobeService.ImportSkinFileAsync(file.Path, _isSlim);
            await LoadWardrobeAsync();
            await SelectWardrobeEntryAsync(entry);
            ShowInfoBar(InfoBarSeverity.Success, "皮肤已导入衣柜", AppLanguageService.Format("已添加「{0}」，点击右上角按钮即可上传到官方账户。", entry.Name));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导入皮肤失败", exception.Message);
        }
    }

    private async void ImportFromUrl_Click(object sender, RoutedEventArgs e)
    {
        var urlBox = new TextBox { PlaceholderText = "https://example.com/skin.png", Header = "皮肤 PNG 图片链接" };
        var nameBox = new TextBox { PlaceholderText = "留空则自动命名", Header = "保存到衣柜的名称（可选）" };
        var slimCheck = new CheckBox { Content = "使用苗条模型（Alex 窄臂）", IsChecked = _isSlim };

        var panel = new StackPanel { Spacing = 12, Width = 420 };
        panel.Children.Add(urlBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(slimCheck);

        var dialog = new ContentDialog
        {
            Title = "从 URL 导入皮肤",
            Content = panel,
            PrimaryButtonText = "下载并导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            ShowViewportLoading(true, "正在下载皮肤图片…");
            var bytes = await _accountService.DownloadExternalSkinPngAsync(urlBox.Text);
            var name = string.IsNullOrWhiteSpace(nameBox.Text)
                ? Path.GetFileNameWithoutExtension(new Uri(urlBox.Text.Trim()).AbsolutePath)
                : nameBox.Text.Trim();
            var entry = await _wardrobeService.SaveSkinAsync(name, bytes, slimCheck.IsChecked == true);
            await LoadWardrobeAsync();
            await SelectWardrobeEntryAsync(entry);
            ShowInfoBar(InfoBarSeverity.Success, "已从 URL 导入皮肤", AppLanguageService.Format("已保存「{0}」到本地衣柜。", entry.Name));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "URL 导入失败", exception.Message);
        }
        finally
        {
            ShowViewportLoading(false, string.Empty);
        }
    }

    private async void ImportFromUsername_Click(object sender, RoutedEventArgs e)
    {
        var userBox = new TextBox { PlaceholderText = "输入 Minecraft 正版玩家名，如 Notch", Header = "正版玩家名称" };
        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(userBox);
        panel.Children.Add(new TextBlock
        {
            Text = "将直接从 Mojang 官方服务器获取该玩家当前公开皮肤及其手臂模型（Classic/Slim）。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        });

        var dialog = new ContentDialog
        {
            Title = "从正版用户名导入皮肤",
            Content = panel,
            PrimaryButtonText = "获取并导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            ShowViewportLoading(true, "正在向 Mojang 查询玩家皮肤…");
            var fetched = await _accountService.FetchSkinFromUsernameAsync(userBox.Text);
            var entry = await _wardrobeService.SaveSkinAsync(fetched.SuggestedName, fetched.PngBytes, fetched.IsSlim);
            await LoadWardrobeAsync();
            await SelectWardrobeEntryAsync(entry);
            ShowInfoBar(InfoBarSeverity.Success, "玩家皮肤已导入", AppLanguageService.Format("已获取玩家「{0}」的皮肤（{1}模型）。", fetched.SuggestedName, AppLanguageService.T(fetched.IsSlim ? "苗条" : "经典")));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "获取玩家皮肤失败", exception.Message);
        }
        finally
        {
            ShowViewportLoading(false, string.Empty);
        }
    }

    private async void SaveOnlineSkin_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession is null || _onlineSkinPngBytes is null)
        {
            return;
        }

        try
        {
            var entry = await _wardrobeService.SaveSkinAsync(_activeSession.PlayerName, _onlineSkinPngBytes, _onlineSkinIsSlim);
            await LoadWardrobeAsync();
            await SelectWardrobeEntryAsync(entry);
            ShowInfoBar(InfoBarSeverity.Success, "已收藏到本地衣柜", AppLanguageService.Format("已将 {0} 当前在线皮肤保存为「{1}」。", _activeSession.PlayerName, entry.Name));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "收藏失败", exception.Message);
        }
    }

    private async void ResetSkin_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSession is null)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            Title = "重设为官方默认皮肤？",
            Content = $"将会清除 {_activeSession.PlayerName} 当前上传的自定义皮肤并恢复为 Minecraft 默认皮肤，本地衣柜中的文件不会被删除。",
            PrimaryButtonText = "重设默认皮肤",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowSafeAsync(confirm, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            ResetSkinButton.IsEnabled = false;
            var updated = await _accountService.ResetSkinAsync(LauncherSettings.MicrosoftOAuthClientId, _activeSession.PlayerUuid);
            _activeSession = updated;
            App.CurrentApp.PlayerAvatarService.Invalidate(_activeSession.PlayerUuid);
            _selectedWardrobeFilePath = null;
            await ReloadAllAsync();
            ShowInfoBar(InfoBarSeverity.Success, "已重设默认皮肤", "官方账户皮肤已恢复为默认状态。");
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "重设皮肤失败", exception.Message);
        }
        finally
        {
            ResetSkinButton.IsEnabled = _activeSession is not null;
        }
    }

    private async Task DeleteWardrobeEntryAsync(LocalSkinEntry entry)
    {
        var confirm = new ContentDialog
        {
            Title = "删除本地皮肤？",
            Content = $"将从本地皮肤衣柜移除「{entry.Name}.png」（不会影响已上传到 Minecraft 账户的在线皮肤）。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowSafeAsync(confirm, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await _wardrobeService.DeleteSkinAsync(entry.FilePath);
            if (string.Equals(_selectedWardrobeFilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedWardrobeFilePath = null;
            }

            await LoadWardrobeAsync();
            ShowInfoBar(InfoBarSeverity.Success, "已删除本地皮肤", AppLanguageService.Format("已移除「{0}」。", entry.Name));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "删除失败", exception.Message);
        }
    }

    private void Wardrobe_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "拖放 PNG 添加到本地皮肤衣柜";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void Wardrobe_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            LocalSkinEntry? lastImported = null;
            var importedCount = 0;
            var errors = new List<string>();
            foreach (var item in items.OfType<StorageFile>())
            {
                if (!item.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    lastImported = await _wardrobeService.ImportSkinFileAsync(item.Path, _isSlim);
                    importedCount++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{item.Name}: {ex.Message}");
                }
            }

            if (importedCount > 0)
            {
                await LoadWardrobeAsync();
                if (lastImported is not null)
                {
                    await SelectWardrobeEntryAsync(lastImported);
                }

                ShowInfoBar(
                    errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                    AppLanguageService.Format("已导入 {0} 套皮肤", importedCount),
                    errors.Count == 0 ? "所有拖放的皮肤已加入本地衣柜。" : AppLanguageService.Format("部分文件跳过：{0}", string.Join("; ", errors.Take(2))));
            }
            else if (errors.Count > 0)
            {
                ShowInfoBar(InfoBarSeverity.Error, "拖放导入失败", string.Join("；", errors.Take(2)));
            }
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "拖放导入失败", exception.Message);
        }
    }

    private void OpenSkinsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_wardrobeService.SkinsDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = _wardrobeService.SkinsDirectory,
            UseShellExecute = true
        });
        InteractionSounds.PlayFolder();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await ReloadAllAsync();
    }

    private void WardrobeSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RebuildWardrobeGrid();
    }

    private void GoToAccounts_Click(object sender, RoutedEventArgs e)
    {
        App.CurrentApp.RequestNavigation("accounts");
    }

    private async void OpenMinecraftNet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.minecraft.net/en-us/msaprofile/mygames/editskin"));
        }
        catch
        {
        }
    }

    private void ShowViewportLoading(bool loading, string text)
    {
        PreviewLoadingPanel.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PreviewLoadingRing.IsActive = loading;
        PreviewLoadingText.Text = text;
    }

    private void ShowInfoBar(InfoBarSeverity severity, string title, string message)
    {
        SkinsInfoBar.Severity = severity;
        AppLanguageService.SetInfoBarText(SkinsInfoBar, title, message);
        SkinsInfoBar.IsOpen = true;
    }

    private static async Task<MinecraftSkin3DRenderer.TextureBuffer?> DecodeBgraPixelsAsync(byte[] pngBytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(pngBytes.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var bytes = pixelData.DetachPixelData();
        return new MinecraftSkin3DRenderer.TextureBuffer(bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
    }

    private static WriteableBitmap CreateWriteableBitmap(byte[] bgraPixels, int width, int height)
    {
        var bitmap = new WriteableBitmap(width, height);
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(bgraPixels, 0, bgraPixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    private static MinecraftSkin3DRenderer.TextureBuffer CreateSyntheticDefaultSkinTexture()
    {
        const int w = 64;
        const int h = 64;
        var pixels = new byte[w * h * 4];

        void FillRect(int x0, int y0, int rw, int rh, byte r, byte g, byte b)
        {
            for (var y = y0; y < y0 + rh && y < h; y++)
            {
                for (var x = x0; x < x0 + rw && x < w; x++)
                {
                    var idx = (y * w + x) * 4;
                    pixels[idx] = b;
                    pixels[idx + 1] = g;
                    pixels[idx + 2] = r;
                    pixels[idx + 3] = 255;
                }
            }
        }

        // Steve base texture blocks for offline empty-wardrobe fallback
        FillRect(0, 0, 32, 16, 198, 139, 92); // Head skin
        FillRect(8, 0, 8, 8, 76, 53, 39); // Hair top
        FillRect(24, 8, 8, 8, 76, 53, 39); // Hair back
        FillRect(8, 8, 8, 2, 76, 53, 39); // Hair bangs
        FillRect(10, 12, 1, 1, 240, 240, 232); // Eye L white
        FillRect(11, 12, 1, 1, 66, 98, 168); // Eye L iris
        FillRect(13, 12, 1, 1, 66, 98, 168); // Eye R iris
        FillRect(14, 12, 1, 1, 240, 240, 232); // Eye R white
        FillRect(11, 14, 2, 1, 122, 66, 54); // Mouth

        FillRect(16, 16, 24, 16, 55, 135, 166); // Shirt
        FillRect(40, 16, 16, 16, 198, 139, 92); // R Arm skin
        FillRect(40, 16, 16, 8, 55, 135, 166); // R Arm sleeve
        FillRect(32, 48, 16, 16, 198, 139, 92); // L Arm skin
        FillRect(32, 48, 16, 8, 55, 135, 166); // L Arm sleeve
        FillRect(0, 16, 16, 16, 62, 74, 132); // R Leg pants
        FillRect(0, 30, 16, 2, 68, 64, 62); // R Boot
        FillRect(16, 48, 16, 16, 62, 74, 132); // L Leg pants
        FillRect(16, 62, 16, 2, 68, 64, 62); // L Boot

        return new MinecraftSkin3DRenderer.TextureBuffer(pixels, w, h);
    }
}

using System.Diagnostics;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace Sakana.App.Pages;

public sealed partial class SettingsPage : Page
{
    private static readonly JavaRuntimeChoice[] JavaRuntimeChoices =
    [
        new(8, "适用于 Minecraft 1.16.5 及更早版本"),
        new(16, "适用于 Minecraft 1.17"),
        new(17, "适用于 Minecraft 1.18–1.20.4"),
        new(21, "适用于 Minecraft 1.20.5–1.21.x"),
        new(25, "适用于 Minecraft 26.1 及之后版本")
    ];

    private bool _isLoading;
    private bool _isUnloaded;
    private string? _initialSection;
    private string _activeSection = "home";
    private readonly Stack<string> _sectionHistory = new();
    internal ClassicSettingsHistory? ClassicHistory { get; private set; }
    internal event Action<SettingsPage, bool>? ClassicSectionChanged;
    private CancellationTokenSource? _javaDownloadCancellation;
    private readonly List<Button> _javaDownloadButtons = [];
    private LocalStorageSummary? _lastStorageSummary;
    private IReadOnlyList<JavaInstallation> _lastDetectedJava = [];

    public SettingsPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public SettingsPage(ILauncherService launcherService)
    {
        ViewModel = new SettingsViewModel(launcherService);
        InitializeComponent();
        if (App.CurrentApp.IsClassicLayout)
        {
            ModernSettingsHome.Visibility = Visibility.Collapsed;
            ClassicSettingsHome.Visibility = Visibility.Visible;
            AppearanceBreadcrumb.Visibility = Visibility.Collapsed;
            JavaMemoryBreadcrumb.Visibility = Visibility.Collapsed;
            JavaRuntimesBreadcrumb.Visibility = Visibility.Collapsed;
            DownloadsBreadcrumb.Visibility = Visibility.Collapsed;
            ProxyBreadcrumb.Visibility = Visibility.Collapsed;
            DataBreadcrumb.Visibility = Visibility.Collapsed;
            AboutBreadcrumb.Visibility = Visibility.Collapsed;
            AboutLinksGrid.Width = double.NaN;
            AboutLinksGrid.MaxWidth = 480;
            AboutLinksGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
            AboutLinksGrid.ColumnSpacing = 8;
            AboutLinksGrid.RowSpacing = 8;
            foreach (var child in AboutLinksGrid.Children)
            {
                if (child is Button linkButton)
                {
                    linkButton.Padding = new Thickness(10, 6, 10, 6);
                }
            }
        }
        InteractionSoundsToggle.IsOn = InteractionSounds.IsEnabled;
        InteractionSoundsToggle.Toggled += InteractionSoundsToggle_Toggled;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
        App.CurrentApp.LanguageChanged += OnAppLanguageChanged;
    }

    public SettingsViewModel ViewModel { get; }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        ActualThemeChanged -= Page_ActualThemeChanged;
        App.CurrentApp.LanguageChanged -= OnAppLanguageChanged;
        try { _javaDownloadCancellation?.Cancel(); } catch { }
    }

    private void OnAppLanguageChanged(string _)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            RefreshBreadcrumbsForCurrentLanguage();
            RefreshLanguageComboSystemLabel();
            UpdateFontPreview(AppFontService.CurrentFontId);
            ApplyProxyUiState();
            UpdateSystemMemoryBadge();
            UpdateClassicLayoutCredit();
            RenderJavaCoverageSummary();
            BuildJavaDownloadOptions();
            if (_lastDetectedJava.Count > 0)
            {
                InstalledJavaListPanel.Children.Clear();
                foreach (var java in _lastDetectedJava)
                {
                    AddInstalledJavaCard(java);
                }

                JavaDetectionStatusText.Text = AppLanguageService.T($"共找到 {_lastDetectedJava.Count} 个 Java 安装；支持设为全局默认、打开目录或卸载 Sakana 托管运行时。");
            }

            if (_lastStorageSummary is not null)
            {
                RenderStorageSummary(_lastStorageSummary);
            }

            AppLanguageService.ApplyToElementTree(this);
            UpdateDownloadConnectionLabels();
        });
    }

    private void RefreshLanguageComboSystemLabel()
    {
        if (AppLanguageCombo.Items.Count == 0) return;
        var prevLoading = _isLoading;
        _isLoading = true;
        try
        {
            if (AppLanguageCombo.Items[0] is ComboBoxItem sysItem &&
                string.Equals(sysItem.Tag?.ToString(), AppLocalizationCatalog.SystemLanguageId, StringComparison.Ordinal))
            {
                sysItem.Content = AppLanguageService.GetDisplayLabel(AppLanguageService.Options[0]);
                if (AppLanguageCombo.SelectedIndex == 0)
                {
                    AppLanguageCombo.SelectedIndex = -1;
                    AppLanguageCombo.SelectedIndex = 0;
                }
            }
        }
        finally
        {
            _isLoading = prevLoading;
        }
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ClassicHistory = e.Parameter as ClassicSettingsHistory;
        if (e.Parameter is string section && !string.IsNullOrWhiteSpace(section))
        {
            _initialSection = section;
        }
    }

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isUnloaded) return;
        BuildJavaDownloadOptions();
        RenderJavaCoverageSummary();
        if (_lastDetectedJava.Count > 0)
        {
            InstalledJavaListPanel.Children.Clear();
            foreach (var java in _lastDetectedJava)
            {
                AddInstalledJavaCard(java);
            }
        }

        if (_lastStorageSummary is not null)
        {
            RenderStorageSummary(_lastStorageSummary);
        }
    }

    private async void OpenSettingsSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string destination })
        {
            return;
        }

        if (ClassicHistory is not null)
        {
            OpenClassicSection(destination);
            return;
        }

        if (!string.Equals(_activeSection, destination, StringComparison.Ordinal))
        {
            _sectionHistory.Push(_activeSection);
            InteractionSounds.PlayNavigation(backward: false);
        }
        ShowSettingsSection(destination);
        await LoadSectionDataAsync(destination);
    }

    private async Task LoadSectionDataAsync(string destination)
    {
        if (destination == "java-runtimes")
        {
            if (DetectJavaButton.IsEnabled) await DetectInstalledJavaAsync();
        }
        else if (destination == "java-memory")
        {
            UpdateSystemMemoryBadge();
            if (_lastDetectedJava.Count == 0)
            {
                _ = RefreshJavaCoverageSummaryInBackgroundAsync();
            }
            else
            {
                RenderJavaCoverageSummary();
            }
        }
        else if (destination == "data")
        {
            if (RefreshStorageButton.IsEnabled) await RefreshLocalStorageSummaryAsync();
        }
    }

    internal void OpenClassicSection(string? destination)
    {
        if (ClassicHistory?.Open(destination) == true)
            ApplyClassicSection(newEntry: true, backward: false);
    }

    internal bool TryMoveClassicSection(bool backward)
    {
        if (ClassicHistory is not { } history || !(backward ? history.GoBack() : history.GoForward())) return false;
        ApplyClassicSection(newEntry: false, backward);
        return true;
    }

    private void ApplyClassicSection(bool newEntry, bool backward)
    {
        var destination = ClassicHistory!.Section;
        ShowSettingsSection(destination);
        InteractionSounds.PlayNavigation(backward);
        ClassicSectionChanged?.Invoke(this, newEntry);
        if (!_isLoading) _ = LoadSectionDataAsync(destination);
    }

    internal bool TryGoBackWithinPage()
    {
        if (!_sectionHistory.TryPop(out var destination)) return false;
        ShowSettingsSection(destination);
        InteractionSounds.PlayNavigation(backward: true);
        return true;
    }

    private static string NormalizeSection(string? destination) => destination switch
    {
        "appearance" => "appearance",
        "java-memory" or "game-window" => "java-memory",
        "java-runtimes" => "java-runtimes",
        "downloads" => "downloads",
        "proxy" => "proxy",
        "data" => "data",
        "about" => "about",
        _ => "home"
    };

    internal void ReturnToHome() => ReturnToSection("home");

    internal void NavigateToSection(string destination)
    {
        _initialSection = null;
        var normalized = NormalizeSection(destination);
        if (ClassicHistory is not null)
        {
            OpenClassicSection(normalized);
            return;
        }

        if (string.Equals(_activeSection, normalized, StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(normalized, "home", StringComparison.Ordinal))
        {
            ReturnToSection("home");
            return;
        }

        _sectionHistory.Push(_activeSection);
        ShowSettingsSection(normalized);
        InteractionSounds.PlayNavigation(backward: false);
        _ = LoadSectionDataAsync(normalized);
    }

    private void BackToSettings_Click(object sender, RoutedEventArgs e) => ReturnToSection("home");

    private void ReturnToSection(string destination)
    {
        _initialSection = null;
        var normalized = NormalizeSection(destination);
        if (ClassicHistory is not null)
        {
            OpenClassicSection(normalized);
            return;
        }

        if (string.Equals(_activeSection, normalized, StringComparison.Ordinal))
        {
            return;
        }

        while (_sectionHistory.TryPop(out var previous) && previous != normalized)
        {
        }
        ShowSettingsSection(normalized);
        InteractionSounds.PlayNavigation(backward: true);
    }

    private void SettingsBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0)
        {
            ReturnToSection("home");
        }
        else if (ReferenceEquals(sender, JavaRuntimesBreadcrumb) && args.Index == 1)
        {
            ReturnToSection("java-memory");
        }
    }

    private void ShowSettingsSection(string destination)
    {
        destination = NormalizeSection(destination);

        _activeSection = destination;
        SettingsHomePanel.Visibility = destination == "home" ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = destination == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        JavaMemoryPanel.Visibility = destination == "java-memory" ? Visibility.Visible : Visibility.Collapsed;
        JavaRuntimesPanel.Visibility = destination == "java-runtimes" ? Visibility.Visible : Visibility.Collapsed;
        DownloadSettingsPanel.Visibility = destination == "downloads" ? Visibility.Visible : Visibility.Collapsed;
        ProxySettingsPanel.Visibility = destination == "proxy" ? Visibility.Visible : Visibility.Collapsed;
        DataPanel.Visibility = destination == "data" ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = destination == "about" ? Visibility.Visible : Visibility.Collapsed;

        var selectedPanel = destination switch
        {
            "appearance" => AppearancePanel,
            "java-memory" => JavaMemoryPanel,
            "java-runtimes" => JavaRuntimesPanel,
            "downloads" => DownloadSettingsPanel,
            "proxy" => ProxySettingsPanel,
            "data" => DataPanel,
            "about" => AboutPanel,
            _ => SettingsHomePanel
        };

        var visual = ElementCompositionPreview.GetElementVisual(selectedPanel);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
        if (ClassicHistory is null && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            var fadeIn = visual.Compositor.CreateScalarKeyFrameAnimation();
            fadeIn.InsertKeyFrame(0f, 0.45f);
            fadeIn.InsertKeyFrame(1f, 1f);
            fadeIn.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Opacity", fadeIn);
        }

        AppLanguageService.ApplyToElementTree(selectedPanel);
        if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
        {
            AppFontService.ApplyToElementTree(selectedPanel);
        }
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoading = true;
        try
        {
            RefreshBreadcrumbsForCurrentLanguage();
            if (ClassicHistory is { } history) ShowSettingsSection(history.Section);

            BuildJavaDownloadOptions();
            DataDirectoryText.Text = ViewModel.DataDirectory;
            await ViewModel.LoadAsync();
            ApplyGlobalLaunchSettings(ViewModel.GlobalLaunchSettings);
            DownloadConcurrencySlider.Value = ViewModel.MaxConcurrentDownloads;
            MaxConnectionsPerFileSlider.Value = ViewModel.MaxConnectionsPerFile;
            UpdateDownloadConnectionLabels();
            DownloadSourceCombo.SelectedItem = DownloadSourceCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), ViewModel.DownloadSource.ToString(), StringComparison.OrdinalIgnoreCase))
                ?? DownloadSourceCombo.Items[0];
            ApplyProxyUiState();
            AppVersionText.Text = $"Sakana {typeof(App).Assembly.GetName().Version?.ToString(3) ?? SakanaNetworkHandler.UserAgentVersion}";
            ThemeCombo.SelectedItem = ThemeCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), ViewModel.Theme.ToString(), StringComparison.Ordinal));
            var uiPrefs = UiPreferencesStore.Load(ViewModel.DataDirectory);
            LayoutCombo.SelectedIndex = App.CurrentApp.IsClassicLayout ? 1 : 0;
            UpdateClassicLayoutCredit();
            if (AppLanguageCombo.Items.Count == 0)
            {
                foreach (var langOption in AppLanguageService.Options)
                {
                    AppLanguageCombo.Items.Add(new ComboBoxItem
                    {
                        Content = AppLanguageService.GetDisplayLabel(langOption),
                        Tag = langOption.Id
                    });
                }
            }
            else
            {
                RefreshLanguageComboSystemLabel();
            }

            var savedLangId = AppLanguageService.GetOption(uiPrefs.AppLanguageId).Id;
            AppLanguageCombo.SelectedItem = AppLanguageCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), savedLangId, StringComparison.OrdinalIgnoreCase))
                ?? AppLanguageCombo.Items[0];

            if (AppFontCombo.Items.Count == 0)
            {
                foreach (var fontOption in AppFontService.Options)
                {
                    AppFontCombo.Items.Add(new ComboBoxItem
                    {
                        Content = fontOption.DisplayName,
                        Tag = fontOption.Id
                    });
                }
            }

            var savedFontId = AppFontService.GetOption(uiPrefs.AppFontId).Id;
            AppFontCombo.SelectedItem = AppFontCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), savedFontId, StringComparison.OrdinalIgnoreCase))
                ?? AppFontCombo.Items[0];
            UpdateFontPreview(savedFontId);
            AfterLaunchBehaviorCombo.SelectedItem = AfterLaunchBehaviorCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), ViewModel.AfterLaunchBehavior.ToString(), StringComparison.Ordinal))
                ?? AfterLaunchBehaviorCombo.Items[0];
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.load_failed", "Could not load launcher settings.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = "无法读取设置。请查看 Sakana 日志。";
            SavedInfoBar.IsOpen = true;
        }
        finally
        {
            _isLoading = false;
        }

        if (_isUnloaded) return;
        AppLanguageService.ApplyToElementTree(this);

        if (ClassicHistory is { } classicHistory)
        {
            await LoadSectionDataAsync(classicHistory.Section);
        }
        else if (!string.IsNullOrWhiteSpace(_initialSection))
        {
            var dest = _initialSection;
            _initialSection = null;
            ShowSettingsSection(dest);
            await LoadSectionDataAsync(dest);
        }
    }

    private async void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || AppLanguageService.IsApplyingLanguage || ThemeCombo.SelectedItem is not ComboBoxItem item ||
            !Enum.TryParse<ThemePreference>(item.Tag?.ToString(), out var theme))
        {
            return;
        }

        try
        {
            await ViewModel.SaveThemeAsync(theme);
            await App.CurrentApp.Logger.InformationAsync("settings.theme_changed", $"Theme changed to {theme}.");
            App.CurrentApp.NotifyThemeChanged(theme);
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = "主题设置已保存。";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.save_failed", "Could not save launcher settings.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = "无法保存设置。请查看 Sakana 日志。";
            SavedInfoBar.IsOpen = true;
        }
    }

    private void RefreshBreadcrumbsForCurrentLanguage()
    {
        AppearanceBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("外观与行为") };
        JavaMemoryBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("启动、Java 与窗口") };
        JavaRuntimesBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("启动、Java 与窗口"), AppLanguageService.T("Java 运行时") };
        DownloadsBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("网络与下载") };
        ProxyBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("代理服务器") };
        DataBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("本地数据") };
        AboutBreadcrumb.ItemsSource = new[] { AppLanguageService.T("设置"), AppLanguageService.T("关于") };
    }

    private async void AppLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || AppLanguageService.IsApplyingLanguage || AppLanguageCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string languageId)
        {
            return;
        }

        try
        {
            var option = AppLanguageService.GetOption(languageId);
            var currentPrefs = UiPreferencesStore.Load(ViewModel.DataDirectory);
            UiPreferencesStore.Save(ViewModel.DataDirectory, currentPrefs with { AppLanguageId = option.Id });
            App.CurrentApp.NotifyLanguageChanged(option.Id);
            RefreshBreadcrumbsForCurrentLanguage();
            RefreshLanguageComboSystemLabel();
            UpdateFontPreview(AppFontService.CurrentFontId);
            ApplyProxyUiState();
            AppLanguageService.ApplyToElementTree(this);
            var displayLabel = AppLanguageService.GetDisplayLabel(option);
            await App.CurrentApp.Logger.InformationAsync("settings.language_changed", $"UI language changed to {option.Id} (effective: {AppLanguageService.CurrentLanguageId}).");
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = $"{AppLanguageService.T("界面语言")} · {displayLabel}";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.language_save_failed", "Could not save UI language preference.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = $"{AppLanguageService.T("操作失败")}: {exception.Message}";
            SavedInfoBar.IsOpen = true;
        }
    }

    private async void AppFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || AppLanguageService.IsApplyingLanguage || AppFontCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string fontId)
        {
            return;
        }

        try
        {
            var option = AppFontService.GetOption(fontId);
            var currentPrefs = UiPreferencesStore.Load(ViewModel.DataDirectory);
            UiPreferencesStore.Save(ViewModel.DataDirectory, currentPrefs with { AppFontId = option.Id });
            UpdateFontPreview(option.Id);
            App.CurrentApp.NotifyFontChanged(option.Id);
            await App.CurrentApp.Logger.InformationAsync("settings.font_changed", $"UI font changed to {option.Id} ({option.DisplayName}).");
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = AppLanguageService.Format("已切换界面字体为「{0}」。", option.DisplayName);
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.font_save_failed", "Could not save UI font preference.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("字体切换失败：{0}", exception.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private void UpdateFontPreview(string fontId)
    {
        var option = AppFontService.GetOption(fontId);
        var family = AppFontService.ResolveFontFamily(option.Id);
        FontPreviewHeadline.FontFamily = family;
        FontPreviewSample.FontFamily = family;
        FontPreviewDescription.Text = AppLanguageService.T(option.Description);
        FontPreviewLicenseText.Text = AppLanguageService.T(option.LicenseSummary);
    }

    private void InteractionSoundsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var isEnabled = InteractionSoundsToggle.IsOn;
        if (InteractionSounds.IsEnabled == isEnabled) return;

        InteractionSounds.IsEnabled = isEnabled;
        var currentPrefs = UiPreferencesStore.Load(ViewModel.DataDirectory);
        UiPreferencesStore.Save(ViewModel.DataDirectory, currentPrefs with { InteractionSoundsEnabled = isEnabled });
    }

    private async void AfterLaunchBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || AppLanguageService.IsApplyingLanguage || AfterLaunchBehaviorCombo.SelectedItem is not ComboBoxItem item ||
            !Enum.TryParse<AfterLaunchBehavior>(item.Tag?.ToString(), out var behavior))
        {
            return;
        }

        try
        {
            await ViewModel.SaveAfterLaunchBehaviorAsync(behavior);
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = behavior switch
            {
                AfterLaunchBehavior.MinimizeToTaskbar => "已设置：启动 Minecraft 后自动最小化到任务栏。",
                AfterLaunchBehavior.MinimizeToTray => "已设置：启动 Minecraft 后自动收起到系统托盘；右键托盘图标可随时还原或启动。",
                _ => "已设置：启动 Minecraft 后保持启动器窗口打开。"
            };
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("保存失败：{0}", exception.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private void LayoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || AppLanguageService.IsApplyingLanguage) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ApplySelectedLayout);
    }

    private void LayoutCombo_DropDownClosed(object sender, object e) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ApplySelectedLayout);

    private void ApplySelectedLayout()
    {
        if (_isUnloaded || _isLoading || LayoutCombo.SelectedIndex is < 0 or > 1) return;
        var useClassic = LayoutCombo.SelectedIndex == 1;
        if (App.CurrentApp.IsClassicLayout == useClassic) return;

        // Switching layouts removes this page and its native popup from the visual tree.
        if (LayoutCombo.IsDropDownOpen)
        {
            LayoutCombo.IsDropDownOpen = false;
            return;
        }

        App.CurrentApp.SetClassicLayout(useClassic);
    }

    private void UpdateClassicLayoutCredit()
    {
        const string contributor = "2QingShui";
        var credit = AppLanguageService.Format("感谢 {0} 提出 Windows 95 风格的布局建议。", contributor);
        var nameAt = credit.IndexOf(contributor, StringComparison.Ordinal);
        if (nameAt < 0) return;
        ClassicCreditPrefix.Text = credit[..nameAt];
        ClassicCreditSuffix.Text = credit[(nameAt + contributor.Length)..];
    }

    private void UpdateSystemMemoryBadge()
    {
        var memory = LaunchMemoryAdvisor.ReadSystemMemory();
        var totalMb = memory.TotalMb ?? JavaRuntimeInspector.GetTotalPhysicalMemoryMb();
        SystemMemoryBadgeText.Text = AppLanguageService.Format("本机物理内存：{0}", LaunchMemoryDialogs.FormatMemory(totalMb));
        var example = LaunchMemoryAdvisor.Estimate(memory, MinecraftLoaderType.Vanilla);
        SystemMemoryAdviceText.Text = LaunchMemoryDialogs.FormatEstimate(example, vanillaExample: true);

        const string contributor = "Entelechia2048";
        var credit = AppLanguageService.Format("感谢 {0} 提出内存优化建议。", contributor);
        var nameAt = credit.IndexOf(contributor, StringComparison.Ordinal);
        if (nameAt >= 0)
        {
            MemoryCreditPrefix.Text = credit[..nameAt];
            MemoryCreditSuffix.Text = credit[(nameAt + contributor.Length)..];
        }

        var maxRecommended = totalMb * 3 / 4;
        foreach (var btn in MemoryPresetsRow.Children.OfType<Button>())
        {
            if (btn.Tag is string tag && int.TryParse(tag, out var mb))
            {
                btn.IsEnabled = mb <= maxRecommended;
            }
        }
    }

    private async Task RefreshJavaCoverageSummaryInBackgroundAsync()
    {
        try
        {
            _lastDetectedJava = await ViewModel.DetectJavaInstallationsAsync();
            RenderJavaCoverageSummary();
        }
        catch
        {
        }
    }

    private void RenderJavaCoverageSummary()
    {
        JavaCoverageSummaryPanel.Children.Clear();
        JavaCoverageSummaryPanel.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T("本机环境覆盖："),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        });

        var detectedMajors = _lastDetectedJava.Select(j => j.MajorVersion).ToHashSet();
        foreach (var choice in JavaRuntimeChoices)
        {
            var present = detectedMajors.Contains(choice.MajorVersion);
            JavaCoverageSummaryPanel.Children.Add(new Border
            {
                Padding = new Thickness(9, 3, 9, 3),
                CornerRadius = ClassicAppearance.CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, present ? "SakanaSuccessSoftBrush" : "SakanaSurfaceRaisedBrush"),
                Child = new TextBlock
                {
                    Text = present ? $"Java {choice.MajorVersion} ✓" : AppLanguageService.T($"Java {choice.MajorVersion} 未装"),
                    FontSize = 11,
                    FontWeight = present ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = ThemeBrushHelper.GetBrush(this, present ? "SakanaSuccessBrush" : "SakanaMutedBrush")
                }
            });
        }
    }

    private void ApplyGlobalMemoryPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var maxMb)) return;
        GlobalAutomaticMemoryToggle.IsOn = false;
        GlobalMinMemoryInput.Value = Math.Min(1024, maxMb);
        GlobalMaxMemoryInput.Value = maxMb;
    }

    private void ApplyGlobalWindowPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var parts = tag.Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
        {
            GlobalFullscreenToggle.IsOn = false;
            GlobalWindowWidthInput.Value = w;
            GlobalWindowHeightInput.Value = h;
        }
    }

    private void ApplyGlobalJvmPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string presetId }) return;
        var preset = JvmPresetCatalog.FindById(presetId);
        if (preset is null) return;
        GlobalJavaArgumentsInput.Text = preset.Arguments;
        GlobalJvmPresetHintText.Text = $"已套用「{preset.Name}」：{preset.Description}";
        GlobalJvmPresetHintText.Visibility = Visibility.Visible;
    }

    private void ApplyGlobalLaunchSettings(GlobalLaunchSettings settings)
    {
        UpdateSystemMemoryBadge();
        GlobalAutomaticMemoryToggle.IsOn = settings.UseAutomaticMemory;
        GlobalMinMemoryInput.Value = settings.MinMemoryMb;
        GlobalMaxMemoryInput.Value = settings.MaxMemoryMb;
        GlobalMinMemoryInput.IsEnabled = !settings.UseAutomaticMemory;
        GlobalMaxMemoryInput.IsEnabled = !settings.UseAutomaticMemory;
        GlobalAutoJavaToggle.IsOn = string.IsNullOrWhiteSpace(settings.JavaExecutablePath);
        GlobalJavaPathInput.Text = settings.JavaExecutablePath ?? string.Empty;
        GlobalJavaArgumentsInput.Text = settings.CustomJavaArguments;
        GlobalEnvironmentVariablesInput.Text = FormatEnvironmentVariables(settings.CustomEnvironmentVariablesJson);
        GlobalPreLaunchCommandInput.Text = settings.PreLaunchCommand ?? string.Empty;
        GlobalPostExitCommandInput.Text = settings.PostExitCommand ?? string.Empty;
        GlobalFullscreenToggle.IsOn = settings.Fullscreen;
        GlobalWindowWidthInput.Value = settings.WindowWidth;
        GlobalWindowHeightInput.Value = settings.WindowHeight;
        GlobalWindowWidthInput.IsEnabled = !settings.Fullscreen;
        GlobalWindowHeightInput.IsEnabled = !settings.Fullscreen;
        SetCustomJavaFieldsEnabled(!GlobalAutoJavaToggle.IsOn);
    }

    private void GlobalAutomaticMemoryToggle_Toggled(object sender, RoutedEventArgs e)
    {
        GlobalMinMemoryInput.IsEnabled = !GlobalAutomaticMemoryToggle.IsOn;
        GlobalMaxMemoryInput.IsEnabled = !GlobalAutomaticMemoryToggle.IsOn;
    }

    private void GlobalAutoJavaToggle_Toggled(object sender, RoutedEventArgs e) =>
        SetCustomJavaFieldsEnabled(!GlobalAutoJavaToggle.IsOn);

    private void SetCustomJavaFieldsEnabled(bool manualEnabled)
    {
        GlobalJavaPathInput.IsEnabled = manualEnabled;
        BrowseGlobalJavaButton.IsEnabled = manualEnabled;
        UseAutomaticJavaButton.IsEnabled = manualEnabled;
        CustomGlobalJavaRow.Opacity = manualEnabled ? 1.0 : 0.6;
    }

    private void GlobalFullscreenToggle_Toggled(object sender, RoutedEventArgs e)
    {
        GlobalWindowWidthInput.IsEnabled = !GlobalFullscreenToggle.IsOn;
        GlobalWindowHeightInput.IsEnabled = !GlobalFullscreenToggle.IsOn;
    }

    private async void DetectJava_Click(object sender, RoutedEventArgs e) => await DetectInstalledJavaAsync();

    private async Task DetectInstalledJavaAsync()
    {
        try
        {
            DetectJavaButton.IsEnabled = false;
            JavaDetectionProgressRing.Visibility = Visibility.Visible;
            JavaDetectionProgressRing.IsActive = true;
            JavaDetectionStatusText.Text = AppLanguageService.T("正在检查 PATH、注册表、常见安装目录和 Sakana 运行时…");
            InstalledJavaListPanel.Children.Clear();
            var installations = await ViewModel.DetectJavaInstallationsAsync();
            _lastDetectedJava = installations;
            foreach (var installation in installations)
            {
                AddInstalledJavaCard(installation);
            }

            BuildJavaDownloadOptions();
            RenderJavaCoverageSummary();

            JavaDetectionStatusText.Text = AppLanguageService.T(installations.Count == 0
                ? "没有检测到已安装的 Java。可在下方一键下载 Mojang 官方运行时，或保持自动匹配。"
                : $"共找到 {installations.Count} 个 Java 安装；支持设为全局默认、打开目录或卸载 Sakana 托管运行时。");
            AppLanguageService.ApplyToElementTree(InstalledJavaListPanel);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.java_detection_failed", "Could not detect local Java installations.", exception);
            JavaDetectionStatusText.Text = $"Java 检测失败：{exception.Message}";
        }
        finally
        {
            JavaDetectionProgressRing.IsActive = false;
            JavaDetectionProgressRing.Visibility = Visibility.Collapsed;
            DetectJavaButton.IsEnabled = true;
        }
    }

    private void AddInstalledJavaCard(JavaInstallation installation)
    {
        if (InstalledJavaListPanel.Children.OfType<Border>()
            .Any(item => string.Equals(item.Tag as string, installation.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var source = JavaRuntimeInspector.ClassifySource(installation.ExecutablePath, ViewModel.DataDirectory);
        var normalizedGlobalJava = TryNormalizePath(GlobalJavaPathInput.Text);
        var isCurrentlySelected = !GlobalAutoJavaToggle.IsOn &&
                                  normalizedGlobalJava is not null &&
                                  string.Equals(normalizedGlobalJava, Path.GetFullPath(installation.ExecutablePath), StringComparison.OrdinalIgnoreCase);

        var border = new Border
        {
            Tag = installation.ExecutablePath,
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush")
        };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var versionBadge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = ClassicAppearance.CornerRadius(9),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = installation.MajorVersion.ToString(),
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush")
            }
        };
        row.Children.Add(versionBadge);

        var details = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock
        {
            Text = $"Java {installation.MajorVersion} · {installation.Version}",
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
        });
        titleRow.Children.Add(new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = ClassicAppearance.CornerRadius(8),
            Background = ThemeBrushHelper.GetBrush(this, source.IsManagedBySakana ? "SakanaAccentSoftBrush" : "SakanaSurfaceBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = source.Label,
                FontSize = 11,
                FontWeight = source.IsManagedBySakana ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = ThemeBrushHelper.GetBrush(this, source.IsManagedBySakana ? "SakanaAccentBrush" : "SakanaMutedBrush")
            }
        });
        if (isCurrentlySelected)
        {
            titleRow.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = ClassicAppearance.CornerRadius(8),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSuccessSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "当前全局使用",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush")
                }
            });
        }

        details.Children.Add(titleRow);
        details.Children.Add(new TextBlock
        {
            Text = installation.ExecutablePath,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        });
        ToolTipService.SetToolTip(details, installation.ExecutablePath);
        Grid.SetColumn(details, 1);
        row.Children.Add(details);

        var actions = new Grid
        {
            ColumnSpacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

        var selectButton = new Button
        {
            Content = isCurrentlySelected ? "已选中" : "设为全局",
            Tag = installation,
            IsEnabled = !isCurrentlySelected,
            Width = 86,
            Height = 32,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        selectButton.Click += SelectGlobalJava_Click;
        Grid.SetColumn(selectButton, 0);
        actions.Children.Add(selectButton);

        var openFolderBtn = new Button
        {
            Width = 34,
            Height = 32,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(openFolderBtn, "在资源管理器中打开所在目录");
        openFolderBtn.Content = new FontIcon { Glyph = "\uE838", FontSize = 13 };
        openFolderBtn.Click += (_, _) =>
        {
            var dir = Path.GetDirectoryName(installation.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                InteractionSounds.PlayFolder();
            }
        };
        Grid.SetColumn(openFolderBtn, 1);
        actions.Children.Add(openFolderBtn);

        var copyBtn = new Button
        {
            Width = 34,
            Height = 32,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(copyBtn, "复制 java.exe 完整路径");
        copyBtn.Content = new FontIcon { Glyph = "\uE8C8", FontSize = 13 };
        copyBtn.Click += (_, _) =>
        {
            var pkg = new DataPackage();
            pkg.SetText(installation.ExecutablePath);
            Clipboard.SetContent(pkg);
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = AppLanguageService.Format("已复制 Java {0} 路径到剪贴板。", installation.MajorVersion);
            SavedInfoBar.IsOpen = true;
        };
        Grid.SetColumn(copyBtn, 2);
        actions.Children.Add(copyBtn);

        if (source.IsManagedBySakana)
        {
            var uninstallBtn = new Button
            {
                Width = 34,
                Height = 32,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(uninstallBtn, "卸载此 Sakana 托管 Java 运行时释放空间");
            uninstallBtn.Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 };
            uninstallBtn.Click += async (_, _) => await ConfirmUninstallManagedJavaAsync(installation);
            Grid.SetColumn(uninstallBtn, 3);
            actions.Children.Add(uninstallBtn);
        }

        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);

        border.Child = row;
        InstalledJavaListPanel.Children.Add(border);
    }

    private static string? TryNormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        try
        {
            return Path.GetFullPath(rawPath.Trim());
        }
        catch
        {
            return null;
        }
    }

    private async Task ConfirmUninstallManagedJavaAsync(JavaInstallation installation)
    {
        var dialog = new ContentDialog
        {
            Title = $"卸载托管 Java {installation.MajorVersion}？",
            Content = $"将删除 Sakana 数据目录中的托管运行时（{installation.Version}），不会影响系统或其他程序安装的 JDK。需要时可随时重新下载。",
            PrimaryButtonText = "确认卸载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        try
        {
            await ViewModel.UninstallManagedJavaRuntimeAsync(installation.ExecutablePath);
            if (!GlobalAutoJavaToggle.IsOn &&
                string.Equals(GlobalJavaPathInput.Text.Trim(), installation.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                GlobalJavaPathInput.Text = string.Empty;
                GlobalAutoJavaToggle.IsOn = true;
            }

            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = AppLanguageService.Format("已卸载 Sakana 托管的 Java {0}。", installation.MajorVersion);
            SavedInfoBar.IsOpen = true;
            await DetectInstalledJavaAsync();
        }
        catch (Exception ex)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("卸载 Java 失败：{0}", ex.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private void SelectGlobalJava_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: JavaInstallation installation }) return;
        GlobalJavaPathInput.Text = installation.ExecutablePath;
        GlobalAutoJavaToggle.IsOn = false;
        ReturnToSection("java-memory");
        SavedInfoBar.Severity = InfoBarSeverity.Informational;
        SavedInfoBar.Message = AppLanguageService.Format("已选择 Java {0}（手动指定）。点击右上角「保存全局设置」立即生效。", installation.MajorVersion);
        SavedInfoBar.IsOpen = true;
    }

    private void BuildJavaDownloadOptions()
    {
        JavaDownloadOptionsPanel.Children.Clear();
        _javaDownloadButtons.Clear();
        var classic = App.CurrentApp.IsClassicLayout;
        JavaDownloadOptionsPanel.Spacing = classic ? 0 : 8;
        if (classic)
        {
            JavaDownloadOptionsPanel.Children.Add(CreateClassicJavaTableRow("Java", "适用的 Minecraft 版本", "状态", action: null));
        }

        var detectedByMajor = _lastDetectedJava
            .GroupBy(j => j.MajorVersion)
            .ToDictionary(g => g.Key, g => g.ToArray());

        foreach (var choice in JavaRuntimeChoices)
        {
            var hasAny = detectedByMajor.TryGetValue(choice.MajorVersion, out var matches) && matches.Length > 0;
            var hasManaged = hasAny && matches!.Any(m => JavaRuntimeInspector.ClassifySource(m.ExecutablePath, ViewModel.DataDirectory).IsManagedBySakana);
            var status = hasManaged ? "Sakana 已托管" : hasAny ? "本机已就绪" : "未安装";
            var downloadButton = CreateJavaDownloadButton(choice.MajorVersion, hasAny, hasManaged);
            if (classic)
            {
                JavaDownloadOptionsPanel.Children.Add(CreateClassicJavaTableRow(
                    $"Java {choice.MajorVersion}", choice.Compatibility, status, downloadButton, highlightStatus: !hasAny));
                continue;
            }

            var border = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = ClassicAppearance.CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush")
            };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = ClassicAppearance.CornerRadius(9),
                Background = ThemeBrushHelper.GetBrush(this, hasAny ? "SakanaSuccessSoftBrush" : "SakanaAccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = choice.MajorVersion.ToString(),
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeBrushHelper.GetBrush(this, hasAny ? "SakanaSuccessBrush" : "SakanaAccentBrush")
                }
            };
            row.Children.Add(badge);

            var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new TextBlock
            {
                Text = $"Java {choice.MajorVersion}",
                MinWidth = 56,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
            });
            head.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = ClassicAppearance.CornerRadius(8),
                Background = ThemeBrushHelper.GetBrush(this, hasAny ? "SakanaSuccessSoftBrush" : "SakanaSurfaceBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = status,
                    FontSize = 11,
                    FontWeight = hasAny ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = ThemeBrushHelper.GetBrush(this, hasAny ? "SakanaSuccessBrush" : "SakanaMutedBrush")
                }
            });
            details.Children.Add(head);
            details.Children.Add(new TextBlock
            {
                Text = choice.Compatibility,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
            });
            Grid.SetColumn(details, 1);
            row.Children.Add(details);

            Grid.SetColumn(downloadButton, 2);
            row.Children.Add(downloadButton);
            border.Child = row;
            JavaDownloadOptionsPanel.Children.Add(border);
        }

        AppLanguageService.ApplyToElementTree(JavaDownloadOptionsPanel);
    }

    private Button CreateJavaDownloadButton(int majorVersion, bool hasAny, bool hasManaged)
    {
        var classic = App.CurrentApp.IsClassicLayout;
        var button = new Button
        {
            Content = hasManaged ? "重新校验" : hasAny ? "下载托管版" : "下载",
            Tag = majorVersion,
            IsEnabled = _javaDownloadCancellation is null,
            MinWidth = 104,
            MinHeight = classic ? 26 : 32,
            Padding = classic ? new Thickness(6, 2, 6, 2) : new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!classic)
        {
            button.Width = 104;
            button.Height = 32;
        }
        if (!hasAny)
        {
            button.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SakanaPrimaryButtonStyle"];
            button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }

        button.Click += DownloadJavaRuntime_Click;
        _javaDownloadButtons.Add(button);
        return button;
    }

    private Border CreateClassicJavaTableRow(string version, string compatibility, string status, Button? action, bool highlightStatus = false)
    {
        var heading = action is null;
        var edge = ThemeBrushHelper.GetBrush(this, "SakanaStrokeBrush");
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 3, 8, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });

        string[] cells = [version, compatibility, status, heading ? "操作" : string.Empty];
        for (var column = 0; column < cells.Length; column++)
        {
            if (column == 3 && !heading) break;
            var highlight = column == 2 && highlightStatus;
            var cell = new TextBlock
            {
                Text = cells[column],
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = heading || highlight ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
            };
            if (highlight) cell.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush");
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }

        if (action is not null)
        {
            Grid.SetColumn(action, 3);
            row.Children.Add(action);
        }

        return new Border
        {
            Background = ThemeBrushHelper.GetBrush(this, heading ? "ClassicFaceBrush" : "ClassicFieldBrush"),
            BorderBrush = edge,
            BorderThickness = new Thickness(1, heading ? 1 : 0, 1, 1),
            Child = row
        };
    }

    private async void DownloadJavaRuntime_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int majorVersion } || _javaDownloadCancellation is not null) return;

        var cancellation = new CancellationTokenSource();
        _javaDownloadCancellation = cancellation;
        foreach (var button in _javaDownloadButtons) button.IsEnabled = false;
        JavaDownloadProgressBar.Visibility = Visibility.Visible;
        JavaDownloadProgressBar.IsIndeterminate = true;
        JavaDownloadProgressBar.Value = 0;
        CancelJavaRuntimeDownloadButton.Visibility = Visibility.Visible;
        JavaDownloadStatusText.Text = $"正在准备 Java {majorVersion} 官方运行时…";

        var progress = new Progress<InstallationProgress>(update =>
        {
            JavaDownloadProgressBar.IsIndeterminate = update.TotalBytes <= 0;
            JavaDownloadProgressBar.Value = update.PercentComplete;
            var phase = update.Stage == InstallationStage.Verifying ? "校验" : "下载";
            JavaDownloadStatusText.Text = $"Java {majorVersion}：{phase} {update.FilesCompleted}/{update.FilesTotal} 个文件（{update.PercentComplete:F0}%）";
        });

        try
        {
            var installation = await ViewModel.InstallJavaRuntimeAsync(majorVersion, progress, cancellation.Token);
            await DetectInstalledJavaAsync();
            JavaDownloadStatusText.Text = $"Java {majorVersion} 已安装：{installation.ExecutablePath}";
            JavaDownloadProgressBar.IsIndeterminate = false;
            JavaDownloadProgressBar.Value = 100;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            JavaDownloadStatusText.Text = $"Java {majorVersion} 下载已取消。";
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.java_runtime_download_failed", $"Could not install managed Java {majorVersion}.", exception);
            JavaDownloadStatusText.Text = $"Java {majorVersion} 下载失败：{exception.Message}";
        }
        finally
        {
            _javaDownloadCancellation = null;
            cancellation.Dispose();
            foreach (var button in _javaDownloadButtons) button.IsEnabled = true;
            CancelJavaRuntimeDownloadButton.Visibility = Visibility.Collapsed;
            JavaDownloadProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelJavaRuntimeDownload_Click(object sender, RoutedEventArgs e) => _javaDownloadCancellation?.Cancel();

    private void OpenDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ViewModel.DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ViewModel.DataDirectory}\"") { UseShellExecute = true });
            InteractionSounds.PlayFolder();
        }
        catch (Exception exception)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("无法打开数据目录：{0}", exception.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private void CopyDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(ViewModel.DataDirectory);
        Clipboard.SetContent(package);
        SavedInfoBar.Severity = InfoBarSeverity.Success;
        SavedInfoBar.Message = "已复制数据目录路径到剪贴板。";
        SavedInfoBar.IsOpen = true;
    }

    private async void RefreshStorage_Click(object sender, RoutedEventArgs e) => await RefreshLocalStorageSummaryAsync();

    private async Task RefreshLocalStorageSummaryAsync()
    {
        try
        {
            RefreshStorageButton.IsEnabled = false;
            StorageScanProgress.IsActive = true;
            StorageScanProgress.Visibility = Visibility.Visible;
            StorageTotalText.Text = "正在扫描本地目录占用…";

            var summary = await ViewModel.GetLocalStorageSummaryAsync();
            _lastStorageSummary = summary;
            RenderStorageSummary(summary);
        }
        catch (Exception exception)
        {
            StorageTotalText.Text = $"统计失败：{exception.Message}";
        }
        finally
        {
            StorageScanProgress.IsActive = false;
            StorageScanProgress.Visibility = Visibility.Collapsed;
            RefreshStorageButton.IsEnabled = true;
        }
    }

    private void RenderStorageSummary(LocalStorageSummary summary)
    {
        StorageTotalText.Text = AppLanguageService.T($"总计占用 {FormatSize(summary.TotalBytes)} · 残留临时文件 {summary.OrphanPartFileCount} 个（{FormatSize(summary.OrphanPartBytes)}） · 可清理旧日志 {summary.OldLogFileCount} 个（{FormatSize(summary.OldLogBytes)}）");
        StorageBreakdownPanel.Children.Clear();
        foreach (var category in summary.Categories)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock
            {
                Text = AppLanguageService.T(category.DisplayName),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
            });
            left.Children.Add(new TextBlock
            {
                Text = AppLanguageService.T($"{category.RelativePath} · {category.FileCount:N0} 个文件"),
                FontSize = 11,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
            });

            var right = new TextBlock
            {
                Text = FormatSize(category.Bytes),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
            };
            Grid.SetColumn(right, 1);
            row.Children.Add(left);
            row.Children.Add(right);

            StorageBreakdownPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = ClassicAppearance.CornerRadius(8),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                Child = row
            });
        }

        CleanDownloadCacheCheckBox.Content = AppLanguageService.T($"清理临时下载缓存（{summary.DownloadCacheFileCount:N0} 个文件，{FormatSize(summary.DownloadCacheBytes)}）");
        CleanOrphanPartCheckBox.Content = AppLanguageService.T($"清理中断下载残留的 .part / .tmp 文件（{summary.OrphanPartFileCount:N0} 个文件，{FormatSize(summary.OrphanPartBytes)}）");
        CleanOldLogsCheckBox.Content = AppLanguageService.T($"清理 7 天前的历史启动器日志（{summary.OldLogFileCount:N0} 个文件，{FormatSize(summary.OldLogBytes)}）");
    }

    private async void ChangeDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FolderPicker(windowId);
            InteractionSounds.PlayFolder();
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            var storageConfig = App.CurrentApp.StorageConfig;
            var targetDir = storageConfig.ValidateCustomDataDirectory(folder.Path);
            var currentDir = Path.GetFullPath(ViewModel.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(targetDir, currentDir, StringComparison.OrdinalIgnoreCase))
            {
                SavedInfoBar.Severity = InfoBarSeverity.Informational;
                SavedInfoBar.Message = "所选目录与当前数据目录相同。";
                SavedInfoBar.IsOpen = true;
                return;
            }

            if (targetDir.StartsWith(currentDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                currentDir.StartsWith(targetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                SavedInfoBar.Severity = InfoBarSeverity.Error;
                SavedInfoBar.Message = "新存储目录不能与当前数据目录存在父子包含关系，请选择独立的文件夹。";
                SavedInfoBar.IsOpen = true;
                return;
            }

            var copyCheck = new CheckBox
            {
                Content = "同时将当前实例、皮肤、备份和数据库复制到新目录（推荐）",
                IsChecked = true
            };
            var content = new StackPanel { Spacing = 10, Width = 440 };
            content.Children.Add(new TextBlock
            {
                Text = $"将把 Sakana 数据目录切换为：\n{targetDir}",
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(copyCheck);

            var dialog = new ContentDialog
            {
                Title = "更改数据与实例存储位置",
                Content = content,
                PrimaryButtonText = "确定切换",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            ChangeDataDirectoryButton.IsEnabled = false;
            var launcher = App.CurrentApp.LauncherService;
            var copyCurrentData = copyCheck.IsChecked == true;
            await launcher.RunDataDirectoryChangeAsync(() =>
            {
                if (copyCurrentData)
                {
                    return CopyCoreDataToNewRootAsync(launcher, storageConfig, currentDir, targetDir);
                }

                storageConfig.SetCustomDataDirectory(targetDir);
                return Task.CompletedTask;
            });
            DataDirectoryText.Text = targetDir;
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = "新存储目录已配置完成，请重启 Sakana Launcher 以生效。";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("更改存储目录失败：{0}", AppLanguageService.T(ex.Message));
            SavedInfoBar.IsOpen = true;
        }
        finally
        {
            ChangeDataDirectoryButton.IsEnabled = true;
        }
    }

    private async void ResetDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var storageConfig = App.CurrentApp.StorageConfig;
            var dialog = new ContentDialog
            {
                Title = "恢复默认数据目录？",
                Content = AppLanguageService.Format("重启后使用默认路径，原自定义目录中的文件会保留。\n{0}", storageConfig.DefaultDataDirectory),
                PrimaryButtonText = "恢复默认",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            await App.CurrentApp.LauncherService.RunDataDirectoryChangeAsync(() =>
            {
                storageConfig.SetCustomDataDirectory(null);
                return Task.CompletedTask;
            });
            DataDirectoryText.Text = storageConfig.DefaultDataDirectory;
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = "已恢复默认数据目录，请重启 Sakana Launcher 以生效。";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("恢复默认目录失败：{0}", AppLanguageService.T(ex.Message));
            SavedInfoBar.IsOpen = true;
        }
    }

    private static Task CopyCoreDataToNewRootAsync(
        ILauncherService launcher, StorageRootConfig storageConfig, string sourceRoot, string targetRoot) =>
        Task.Run(async () =>
        {
            string[] folders = ["instances", "runtimes", "skins", "backups", "credentials", "imports", "logs"];
            string[] files = ["ui-preferences.json", "Sakana.db", "Sakana.db-wal", "Sakana.db-shm"];
            if (folders.Concat(files).Any(item => Path.Exists(Path.Combine(targetRoot, item))))
            {
                throw new IOException("目标目录已含 Sakana 数据。请使用独立目录，或取消勾选复制以使用已有数据。");
            }

            Directory.CreateDirectory(targetRoot);
            var stagingPath = Path.Combine(targetRoot, $".sakana-migration-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingPath);
            try
            {
                var preferences = Path.Combine(sourceRoot, "ui-preferences.json");
                if (File.Exists(preferences) && (File.GetAttributes(preferences) & FileAttributes.ReparsePoint) == 0)
                {
                    CopyRegularFileWithoutAttributes(preferences, Path.Combine(stagingPath, "ui-preferences.json"));
                }

                foreach (var name in folders)
                {
                    var source = Path.Combine(sourceRoot, name);
                    if (!Directory.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) continue;

                    var destination = Path.Combine(stagingPath, name);
                    if (name is "credentials" or "logs")
                    {
                        Directory.CreateDirectory(destination);
                        WindowsSecureVault.TryRestrictPathToCurrentUser(destination);
                    }

                    CopyDirectoryRecursive(source, destination);
                }

                var stagedDb = Path.Combine(stagingPath, "Sakana.db");
                await launcher.BackupDatabaseToAsync(stagedDb);
                SqliteLauncherStore.RelocateMigratedPaths(stagedDb, sourceRoot, stagingPath, targetRoot);

                var movedItems = new List<(string Staged, string Target, bool Directory)>();
                try
                {
                    foreach (var item in Directory.EnumerateFileSystemEntries(stagingPath).ToArray())
                    {
                        var destination = Path.Combine(targetRoot, Path.GetFileName(item));
                        var isDirectory = Directory.Exists(item);
                        if (isDirectory) Directory.Move(item, destination);
                        else File.Move(item, destination);
                        movedItems.Add((item, destination, isDirectory));
                    }

                    storageConfig.SetCustomDataDirectory(targetRoot);
                }
                catch
                {
                    foreach (var item in movedItems.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (item.Directory) Directory.Move(item.Target, item.Staged);
                            else File.Move(item.Target, item.Staged);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }

                    throw;
                }
            }
            finally
            {
                DeleteDirectoryClearingReadOnly(stagingPath);
            }
        });

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
            CopyRegularFileWithoutAttributes(file, Path.Combine(destDir, fileName));
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectoryRecursive(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }
    }

    private static void CopyRegularFileWithoutAttributes(string sourcePath, string destinationPath)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
        source.CopyTo(destination);
    }

    private static void DeleteDirectoryClearingReadOnly(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async void CleanupLocalData_Click(object sender, RoutedEventArgs e)
    {
        var clearDownloads = CleanDownloadCacheCheckBox.IsChecked == true;
        var clearParts = CleanOrphanPartCheckBox.IsChecked == true;
        var clearLogs = CleanOldLogsCheckBox.IsChecked == true;
        if (!clearDownloads && !clearParts && !clearLogs)
        {
            CleanupSummaryText.Text = AppLanguageService.T("请至少勾选一项清理内容。");
            return;
        }

        try
        {
            CleanupLocalDataButton.IsEnabled = false;
            CleanupSummaryText.Text = AppLanguageService.T("正在清理…");
            var result = await ViewModel.CleanupLocalDataAsync(clearDownloads, clearParts, clearLogs);
            CleanupSummaryText.Text = result.DeletedFiles == 0
                ? AppLanguageService.T("没有发现需要清理的文件。")
                : AppLanguageService.Format("已清理 {0:N0} 个文件，释放 {1}。", result.DeletedFiles, FormatSize(result.ReclaimedBytes));
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = CleanupSummaryText.Text;
            SavedInfoBar.IsOpen = true;
            await RefreshLocalStorageSummaryAsync();
        }
        catch (Exception exception)
        {
            CleanupSummaryText.Text = $"清理失败：{exception.Message}";
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
        }
        finally
        {
            CleanupLocalDataButton.IsEnabled = true;
        }
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CheckForUpdatesButton.IsEnabled = false;
            CheckForUpdatesButton.Content = AppLanguageService.T("正在检查更新…");
            UpdateCheckInfoBar.ActionButton = null;
            UpdateCheckInfoBar.IsOpen = false;

            var currentVersion = typeof(App).Assembly.GetName().Version ?? Version.Parse(SakanaNetworkHandler.UserAgentVersion);

            // Prefer Velopack delta/in-place updates when installed via Velopack Setup.exe or Portable bundle.
            var velopackCheck = await Services.AppUpdateService.TryCheckForUpdatesAsync();
            if (_isUnloaded) return;
            if (velopackCheck is { Update: { } pendingUpdate } velo)
            {
                var targetVer = pendingUpdate.TargetFullRelease.Version.ToString();
                UpdateCheckInfoBar.Severity = InfoBarSeverity.Success;
                UpdateCheckInfoBar.Title = AppLanguageService.T($"发现新版本 {targetVer}");
                UpdateCheckInfoBar.Message = AppLanguageService.Format("当前版本 {0}，最新正式版 {1} 已就绪，可一键下载并自动重启更新。", currentVersion.ToString(3), targetVer);

                var applyBtn = new Button { Content = AppLanguageService.T("立即下载并更新") };
                applyBtn.Click += async (_, _) =>
                {
                    if (_isUnloaded) return;
                    try
                    {
                        applyBtn.IsEnabled = false;
                        CheckForUpdatesButton.IsEnabled = false;
                        applyBtn.Content = AppLanguageService.T("正在下载更新…");
                        await Services.AppUpdateService.DownloadAndRestartAsync(
                            velo.Manager,
                            pendingUpdate,
                            pct => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (_isUnloaded) return;
                                applyBtn.Content = $"{AppLanguageService.T("正在下载更新…")} {pct}%";
                            }));
                    }
                    catch (Exception downloadEx)
                    {
                        if (_isUnloaded) return;
                        applyBtn.IsEnabled = true;
                        CheckForUpdatesButton.IsEnabled = true;
                        applyBtn.Content = AppLanguageService.T("立即下载并更新");
                        UpdateCheckInfoBar.Severity = InfoBarSeverity.Warning;
                        UpdateCheckInfoBar.Title = AppLanguageService.T("更新失败");
                        UpdateCheckInfoBar.Message = AppLanguageService.T(downloadEx.Message);
                    }
                };
                UpdateCheckInfoBar.ActionButton = applyBtn;
                UpdateCheckInfoBar.IsOpen = true;
                return;
            }

            using var httpClient = Sakana.Minecraft.SakanaNetworkHandler.CreateHttpClient(App.CurrentApp.NetworkRuntimeOptions);
            httpClient.Timeout = TimeSpan.FromSeconds(15);
            var result = await GitHubReleaseUpdateChecker.CheckLatestReleaseAsync(
                httpClient,
                "Mashiro1024",
                "sakana-launcher",
                currentVersion);
            if (_isUnloaded) return;

            if (!result.HasRelease)
            {
                UpdateCheckInfoBar.Severity = InfoBarSeverity.Informational;
                UpdateCheckInfoBar.Title = AppLanguageService.T("当前已是最新开发构建");
                UpdateCheckInfoBar.Message = AppLanguageService.Format("当前版本 Sakana {0}；GitHub 仓库暂未发布正式 Release。", result.CurrentVersion);
                UpdateCheckInfoBar.IsOpen = true;
            }
            else if (result.IsUpdateAvailable)
            {
                UpdateCheckInfoBar.Severity = InfoBarSeverity.Success;
                UpdateCheckInfoBar.Title = AppLanguageService.T($"发现新版本 {result.LatestVersion}");
                UpdateCheckInfoBar.Message = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                    ? AppLanguageService.Format("当前版本 {0}，最新正式版 {1} 已发布。", result.CurrentVersion, result.LatestVersion)
                    : result.ReleaseNotes;
                if (!string.IsNullOrWhiteSpace(result.HtmlUrl) && Uri.TryCreate(result.HtmlUrl, UriKind.Absolute, out var releaseUri))
                {
                    var openBtn = new Button { Content = AppLanguageService.T("前往下载页面") };
                    openBtn.Click += async (_, _) => { try { await Windows.System.Launcher.LaunchUriAsync(releaseUri); } catch { } };
                    UpdateCheckInfoBar.ActionButton = openBtn;
                }

                UpdateCheckInfoBar.IsOpen = true;
            }
            else
            {
                UpdateCheckInfoBar.Severity = InfoBarSeverity.Success;
                UpdateCheckInfoBar.Title = AppLanguageService.T("已是最新版本");
                UpdateCheckInfoBar.Message = AppLanguageService.Format("当前运行 Sakana {0}（最新 Release：{1}）。", result.CurrentVersion, result.LatestVersion);
                UpdateCheckInfoBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            UpdateCheckInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateCheckInfoBar.Title = AppLanguageService.T("检查更新失败");
            UpdateCheckInfoBar.Message = AppLanguageService.Format("无法连接 GitHub Releases API：{0}", ex.Message);
            UpdateCheckInfoBar.IsOpen = true;
        }
        finally
        {
            CheckForUpdatesButton.IsEnabled = true;
            CheckForUpdatesButton.Content = AppLanguageService.T("检查更新");
        }
    }

    private async void OpenGitHubLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string destination }) return;
        var url = destination switch
        {
            "repository" => "https://github.com/Mashiro1024/sakana-launcher",
            "license" => "https://github.com/Mashiro1024/sakana-launcher/blob/main/LICENSE",
            "releases" => "https://github.com/Mashiro1024/sakana-launcher/releases",
            "issues" => "https://github.com/Mashiro1024/sakana-launcher/issues",
            _ => null
        };
        if (url is null) return;

        try
        {
            var launched = await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            if (!launched)
            {
                SavedInfoBar.Severity = InfoBarSeverity.Warning;
                SavedInfoBar.Message = "无法打开链接。请检查 Windows 的默认浏览器设置。";
                SavedInfoBar.IsOpen = true;
            }
        }
        catch (Exception exception)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("无法打开链接：{0}", exception.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private sealed record JavaRuntimeChoice(int MajorVersion, string Compatibility);

    private async void BrowseGlobalJava_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".exe");
            picker.CommitButtonText = "选择 Java";
            var selectedFile = await picker.PickSingleFileAsync();
            if (selectedFile is not null)
            {
                GlobalJavaPathInput.Text = selectedFile.Path;
                GlobalAutoJavaToggle.IsOn = false;
            }
        }
        catch (Exception ex)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.Format("选择 Java 文件失败：{0}", ex.Message);
            SavedInfoBar.IsOpen = true;
        }
    }

    private void UseAutomaticJava_Click(object sender, RoutedEventArgs e)
    {
        GlobalJavaPathInput.Text = string.Empty;
        GlobalAutoJavaToggle.IsOn = true;
    }

    private async void SaveGlobalLaunchSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!IsWholeNumber(GlobalMinMemoryInput.Value) || !IsWholeNumber(GlobalMaxMemoryInput.Value) ||
            !IsWholeNumber(GlobalWindowWidthInput.Value) || !IsWholeNumber(GlobalWindowHeightInput.Value))
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = "内存和窗口尺寸都必须是整数。";
            SavedInfoBar.IsOpen = true;
            return;
        }

        if (!GlobalAutoJavaToggle.IsOn && string.IsNullOrWhiteSpace(GlobalJavaPathInput.Text))
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = "请选择一个 Java 运行时，或切换回自动匹配。";
            SavedInfoBar.IsOpen = true;
            return;
        }

        try
        {
            var settings = new GlobalLaunchSettings(
                GlobalAutomaticMemoryToggle.IsOn,
                (int)GlobalMinMemoryInput.Value,
                (int)GlobalMaxMemoryInput.Value,
                GlobalAutoJavaToggle.IsOn ? null : GlobalJavaPathInput.Text.Trim(),
                GlobalJavaArgumentsInput.Text,
                ToEnvironmentVariablesJson(GlobalEnvironmentVariablesInput.Text),
                GlobalFullscreenToggle.IsOn,
                (int)GlobalWindowWidthInput.Value,
                (int)GlobalWindowHeightInput.Value,
                GlobalPreLaunchCommandInput.Text.Trim(),
                GlobalPostExitCommandInput.Text.Trim());
            await ViewModel.SaveGlobalLaunchSettingsAsync(settings);
            await App.CurrentApp.Logger.InformationAsync("settings.global_launch_saved", "Global launch settings were updated.");
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = "全局启动设置已保存；跟随全局设置的实例会使用新配置。";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.global_launch_save_failed", "Could not save global launch settings.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
        }
    }

    private void DownloadConcurrencySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e) =>
        UpdateDownloadConnectionLabels();

    private void UpdateDownloadConnectionLabels()
    {
        if (DownloadConcurrencySlider is { } totalSlider && DownloadConcurrencyValueText is { } totalBadge)
        {
            totalBadge.Text = AppLanguageService.Format("{0} 个连接", (int)Math.Round(totalSlider.Value));
        }

        if (MaxConnectionsPerFileSlider is { } perFileSlider && MaxConnectionsPerFileValueText is { } perFileBadge)
        {
            perFileBadge.Text = AppLanguageService.Format("{0} 个连接", (int)Math.Round(perFileSlider.Value));
        }
    }

    private async void SaveDownloadConcurrency_Click(object sender, RoutedEventArgs e)
    {
        var totalConnections = DownloadConcurrencySlider.Value;
        var perFileConnections = MaxConnectionsPerFileSlider.Value;
        if (!IsWholeNumber(totalConnections) || totalConnections is < 1 or > 256)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.T("最大并发连接数必须是 1 到 256 之间的整数。");
            SavedInfoBar.IsOpen = true;
            return;
        }

        if (!IsWholeNumber(perFileConnections) || perFileConnections is < 1 or > 8)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = AppLanguageService.T("单文件最大连接数必须是 1 到 8 之间的整数。");
            SavedInfoBar.IsOpen = true;
            return;
        }

        var sourceTag = (DownloadSourceCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var source = Enum.TryParse<DownloadSourcePreference>(sourceTag, ignoreCase: true, out var parsedSource)
            ? parsedSource
            : DownloadSourcePreference.Official;

        try
        {
            await ViewModel.SaveNetworkSettingsAsync(source, ViewModel.ProxyAddress);
            await ViewModel.SaveDownloadConcurrencyAsync((int)totalConnections, (int)perFileConnections);
            await App.CurrentApp.Logger.InformationAsync(
                "settings.download_concurrency_saved",
                $"Network settings saved: Source={source}, MaxConnections={ViewModel.MaxConcurrentDownloads}, MaxConnectionsPerFile={ViewModel.MaxConnectionsPerFile}.");
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            var sourceName = source switch
            {
                DownloadSourcePreference.Official => "仅使用官方源",
                DownloadSourcePreference.BmclApi => "使用镜像源",
                _ => "官方优先，镜像备用"
            };
            SavedInfoBar.Message = AppLanguageService.Format(
                "已保存 {0}。最多同时使用 {1} 个连接，单文件最多 {2} 个。",
                AppLanguageService.T(sourceName), ViewModel.MaxConcurrentDownloads, ViewModel.MaxConnectionsPerFile);
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.download_concurrency_save_failed", "Could not save download or network settings.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
        }
    }

    private ProxyMode GetSelectedProxyMode()
    {
        if (ProxyTypeNoneRadio.IsChecked == true) return ProxyMode.None;
        if (ProxyTypeSocks5Radio.IsChecked == true) return ProxyMode.Socks5;
        if (ProxyTypeHttpRadio.IsChecked == true) return ProxyMode.Http;
        return ProxyMode.System;
    }

    private void ApplyProxyUiState()
    {
        var state = ProxyAddressHelper.ParseUiState(ViewModel.ProxyAddress);
        ProxyTypeSystemRadio.IsChecked = state.Mode == ProxyMode.System;
        ProxyTypeNoneRadio.IsChecked = state.Mode == ProxyMode.None;
        ProxyTypeSocks5Radio.IsChecked = state.Mode == ProxyMode.Socks5;
        ProxyTypeHttpRadio.IsChecked = state.Mode == ProxyMode.Http;

        ProxyHostInput.Text = state.Host;
        ProxyPortInput.Value = state.Port;
        ProxyUsernameInput.Text = ViewModel.ProxyUsername;
        ProxyPasswordInput.Password = string.Empty;
        UpdateProxyControlsEnabledState();
        UpdateProxySummaryTexts(state);
    }

    private void ProxyTypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ProxyHostInput is null || ProxyPortInput is null || ProxyUsernameInput is null) return;
        if (string.IsNullOrWhiteSpace(ProxyHostInput.Text))
        {
            if (ProxyTypeSocks5Radio.IsChecked == true && ProxyPortInput.Value is 7890)
            {
                ProxyPortInput.Value = 1080;
            }
            else if (ProxyTypeHttpRadio.IsChecked == true && ProxyPortInput.Value is 1080)
            {
                ProxyPortInput.Value = 7890;
            }
        }

        UpdateProxyControlsEnabledState();
    }

    private void ProxyHostInput_LostFocus(object sender, RoutedEventArgs e)
    {
        TryParsePastedProxyUrl();
    }

    private bool TryParsePastedProxyUrl()
    {
        var raw = ProxyHostInput.Text?.Trim() ?? string.Empty;
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var (sanitized, embedded) = ProxyAddressHelper.SplitAndSanitize(raw);
            var parsed = ProxyAddressHelper.ParseUiState(sanitized);
            if (parsed.Mode is ProxyMode.Socks5 or ProxyMode.Http)
            {
                ProxyTypeSocks5Radio.IsChecked = parsed.Mode == ProxyMode.Socks5;
                ProxyTypeHttpRadio.IsChecked = parsed.Mode == ProxyMode.Http;
                ProxyHostInput.Text = parsed.Host;
                ProxyPortInput.Value = parsed.Port;
                if (embedded is not null)
                {
                    ProxyUsernameInput.Text = embedded.Username;
                    ProxyPasswordInput.Password = embedded.Password;
                }

                UpdateProxyControlsEnabledState();
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private void UpdateProxyControlsEnabledState()
    {
        var customProxy = ProxyTypeSocks5Radio.IsChecked == true || ProxyTypeHttpRadio.IsChecked == true;
        ProxyHostInput.IsEnabled = customProxy;
        ProxyPortInput.IsEnabled = customProxy;
        ProxyUsernameInput.IsEnabled = customProxy;
        ProxyPasswordInput.IsEnabled = customProxy;
        ClearProxyAuthButton.Visibility = ViewModel.HasProxyCredentials ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProxySummaryTexts(ProxyUiState state)
    {
        var authSuffix = ViewModel.HasProxyCredentials ? "（已加密认证）" : string.Empty;
        var summary = state.Mode switch
        {
            ProxyMode.None => "无（直连，忽略系统代理）",
            ProxyMode.Socks5 => $"SOCKS5 · {state.Host}:{state.Port}{authSuffix}",
            ProxyMode.Http => $"HTTP · {state.Host}:{state.Port}{authSuffix}",
            _ => "使用系统设置"
        };
        DownloadsProxySummaryText.Text = AppLanguageService.T($"当前代理：{summary}");
        var homeProxySummary = AppLanguageService.T($"当前：{summary} · 支持系统设置 / 无 / SOCKS5 / HTTP 与加密认证");
        SettingsHomeProxySubtitle.Text = homeProxySummary;
        ClassicSettingsHomeProxySubtitle.Text = homeProxySummary;

        ProxyAuthStatusText.Text = AppLanguageService.T(ViewModel.HasProxyCredentials
            ? $"已加密保存代理认证凭据（用户：{ViewModel.ProxyUsername}）。密码留空将保留现有密钥，修改后立即经 Windows 凭据管理器 + DPAPI 加密更新。"
            : "安全保护：代理用户名与密码经 Windows 凭据管理器 + DPAPI 双层加密保存，绝不以明文写入配置文件或数据库。");
    }

    private async void TestProxyConnection_Click(object sender, RoutedEventArgs e)
    {
        TryParsePastedProxyUrl();
        var mode = GetSelectedProxyMode();
        var port = double.IsNaN(ProxyPortInput.Value) ? 0 : (int)Math.Round(ProxyPortInput.Value);
        string builtAddress;
        try
        {
            builtAddress = ProxyAddressHelper.BuildAddress(mode, ProxyHostInput.Text, port);
        }
        catch (Exception exception)
        {
            ProxyTestStatusText.Text = exception.Message;
            return;
        }

        TestProxyConnectionButton.IsEnabled = false;
        ProxyTestStatusText.Text = AppLanguageService.T("正在检查代理连接…");
        try
        {
            var isCustom = mode is ProxyMode.Socks5 or ProxyMode.Http;
            var testUser = isCustom ? (ProxyUsernameInput.Text?.Trim() ?? string.Empty) : string.Empty;
            var typedPass = isCustom ? (ProxyPasswordInput.Password ?? string.Empty) : string.Empty;
            var effectivePass = typedPass.Length > 0
                ? typedPass
                : (isCustom && string.Equals(testUser, ViewModel.ProxyUsername, StringComparison.Ordinal)
                    ? App.CurrentApp.NetworkRuntimeOptions.ProxyPassword
                    : string.Empty);

            var probeOptions = new NetworkRuntimeOptions
            {
                DownloadSource = DownloadSourcePreference.Auto,
                ProxyAddress = builtAddress,
                ProxyUsername = testUser,
                ProxyPassword = effectivePass
            };
            var reachable = await Sakana.Minecraft.SakanaNetworkHandler.CheckProxyConnectivityAsync(probeOptions);
            ProxyTestStatusText.Text = AppLanguageService.T(reachable
                ? "代理连接正常。"
                : "连接超时或代理拒绝访问，请检查地址、端口和认证信息。");
        }
        catch (Exception exception)
        {
            ProxyTestStatusText.Text = AppLanguageService.Format("代理连接测试失败。{0}", SensitiveDataRedactor.Redact(exception.Message));
        }
        finally
        {
            TestProxyConnectionButton.IsEnabled = true;
        }
    }

    private async void SaveProxySettings_Click(object sender, RoutedEventArgs e)
    {
        TryParsePastedProxyUrl();
        var mode = GetSelectedProxyMode();
        var port = double.IsNaN(ProxyPortInput.Value) ? 0 : (int)Math.Round(ProxyPortInput.Value);
        string builtAddress;
        try
        {
            builtAddress = ProxyAddressHelper.BuildAddress(mode, ProxyHostInput.Text, port);
        }
        catch (Exception exception)
        {
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
            return;
        }

        try
        {
            var isCustom = mode is ProxyMode.Socks5 or ProxyMode.Http;
            string? username = null;
            string? password = null;
            if (isCustom)
            {
                var inputUser = ProxyUsernameInput.Text?.Trim() ?? string.Empty;
                var inputPass = ProxyPasswordInput.Password ?? string.Empty;
                if (inputUser.Length > 0 || inputPass.Length > 0)
                {
                    username = inputUser;
                    password = inputPass;
                }
                else if (ViewModel.HasProxyCredentials)
                {
                    // User cleared username box with empty password -> clear saved credentials explicitly.
                    username = string.Empty;
                    password = string.Empty;
                }
            }

            await ViewModel.SaveNetworkSettingsAsync(
                ViewModel.DownloadSource,
                builtAddress,
                proxyUsername: username,
                proxyPassword: password,
                clearProxyCredentials: false);
            ProxyPasswordInput.Password = string.Empty;
            ApplyProxyUiState();
            await App.CurrentApp.Logger.InformationAsync(
                "settings.proxy_saved",
                $"Proxy settings saved: Mode={mode}, HasAuth={ViewModel.HasProxyCredentials}.");
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = mode switch
            {
                ProxyMode.None => "代理设置已保存：已禁用代理（直连模式）。",
                ProxyMode.Socks5 or ProxyMode.Http => ViewModel.HasProxyCredentials
                    ? "代理服务器与加密认证凭据已保存。"
                    : "代理服务器设置已保存。",
                _ => "代理设置已保存：跟随 Windows 系统代理。"
            };
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.proxy_save_failed", "Could not save proxy settings.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
        }
    }

    private async void ClearProxyAuth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.SaveNetworkSettingsAsync(
                ViewModel.DownloadSource,
                ViewModel.ProxyAddress,
                proxyUsername: null,
                proxyPassword: null,
                clearProxyCredentials: true);
            ProxyUsernameInput.Text = string.Empty;
            ProxyPasswordInput.Password = string.Empty;
            ApplyProxyUiState();
            SavedInfoBar.Severity = InfoBarSeverity.Success;
            SavedInfoBar.Message = "已清除加密保存的代理认证凭据。";
            SavedInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("settings.proxy_auth_clear_failed", "Could not clear proxy credentials.", exception);
            SavedInfoBar.Severity = InfoBarSeverity.Error;
            SavedInfoBar.Message = exception.Message;
            SavedInfoBar.IsOpen = true;
        }
    }

    private static bool IsWholeNumber(double value) => double.IsFinite(value) && value == Math.Truncate(value);

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024d):F1} MB";
        return $"{bytes / (1024d * 1024d * 1024d):F2} GB";
    }

    private static string FormatEnvironmentVariables(string json)
    {
        try
        {
            var variables = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                ?? new Dictionary<string, string>();
            return string.Join(Environment.NewLine, variables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}"));
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    private static string ToEnvironmentVariablesJson(string text)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var separator = line.IndexOf('=');
            if (separator <= 0) throw new FormatException($"环境变量格式无效：{line}。请按 KEY=VALUE 每行填写一项。");
            var name = line[..separator].Trim();
            if (!variables.TryAdd(name, line[(separator + 1)..])) throw new FormatException($"环境变量名称重复：{name}。");
        }

        return System.Text.Json.JsonSerializer.Serialize(variables);
    }
}

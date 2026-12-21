using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using Sakana.Minecraft;
using Windows.ApplicationModel.DataTransfer;

namespace Sakana.App.Pages;

public sealed partial class InstanceDetailPage : Page
{
    private const int MaxEmbeddedLogLines = 3000;
    private const double WideLayoutWidth = 720; // Effective width of the detail cards, excluding the page insets.
    private readonly ILauncherService _launcherService;
    private readonly IMinecraftAccountService _accountService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _logFlushTimer;
    private readonly DispatcherQueueTimer _runningElapsedTimer;
    private readonly DispatcherQueueTimer _modsSearchDebounceTimer;
    private readonly List<MinecraftGameProcessOutput> _pendingLogOutputs = [];
    private readonly List<MinecraftGameProcessOutput> _instanceRawLogs = [];
    private IReadOnlyList<FormattedLogLine> _instanceFormattedLogs = [];

    private Guid _profileId;
    private string _initialTab = "overview";
    private ClassicLibraryNavArgs? _classicParent;
    private InstanceProfile? _profile;
    private bool _lastClassicCanLaunch;
    private bool _isPrimaryActionBusy;
    private string? _loadedIconCacheKey;
    internal string? ClassicInstanceName => _profile?.Name;
    internal bool CanClassicLaunch =>
        _profile is { State: InstanceProfileState.Installed } &&
        !_isPrimaryActionBusy &&
        !IsProfileRunning();
    internal event Action<InstanceDetailPage>? ClassicInstanceNameChanged;

    internal void RunClassicLaunch()
    {
        if (CanClassicLaunch)
        {
            _ = LaunchWithQuickPlayAsync(null);
        }
    }

    private bool IsProfileRunning() =>
        _profile is not null &&
        _launcherService.GetActiveGameProcesses().Any(p => p.InstanceId == _profile.Id);

    private void NotifyClassicStateChanged(bool force = false)
    {
        var canLaunch = CanClassicLaunch;
        var launchStateChanged = _lastClassicCanLaunch != canLaunch;
        _lastClassicCanLaunch = canLaunch;
        if (force || launchStateChanged)
        {
            ClassicInstanceNameChanged?.Invoke(this);
        }
    }
    private InstancePlaytimeStats? _playtime;
    private bool _supportsQuickPlay;
    private bool _suppressVersionEvents;
    private bool _suppressTabEvents;
    private bool? _isCompactLayout;

    private List<MinecraftModFile> _installedMods = [];
    private Dictionary<string, ModrinthTrackedModInfo> _trackedModsByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModrinthModUpdate> _availableModUpdates = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _currentUnmetDependencyIds = [];
    private int _modsLoadGeneration;
    private int _packsLoadGeneration;
    private bool _suppressPackWorldSelection;
    private int? _lastGameExitCode;
    private bool _lastGameLaunchFailed;
    private IReadOnlyList<CrashReportSummary> _crashReports = [];

    public ObservableCollection<GameOutputLineViewModel> InstanceLogLines { get; } = [];
    public ObservableCollection<ModListItemViewModel> FilteredMods { get; } = [];

    public InstanceDetailPage()
        : this(App.CurrentApp.LauncherService, App.CurrentApp.MinecraftAccountService)
    {
    }

    public InstanceDetailPage(ILauncherService launcherService, IMinecraftAccountService accountService)
    {
        _launcherService = launcherService;
        _accountService = accountService;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _logFlushTimer = _dispatcherQueue.CreateTimer();
        _logFlushTimer.Interval = TimeSpan.FromMilliseconds(120);
        _logFlushTimer.IsRepeating = false;
        _logFlushTimer.Tick += (_, _) => FlushPendingInstanceLogs();
        _runningElapsedTimer = _dispatcherQueue.CreateTimer();
        _runningElapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _runningElapsedTimer.IsRepeating = true;
        _runningElapsedTimer.Tick += (_, _) => UpdateRunningElapsedBadge();
        _modsSearchDebounceTimer = _dispatcherQueue.CreateTimer();
        _modsSearchDebounceTimer.Interval = TimeSpan.FromMilliseconds(150);
        _modsSearchDebounceTimer.IsRepeating = false;
        _modsSearchDebounceTimer.Tick += (_, _) => RenderModsList();

        InitializeComponent();
        if (App.CurrentApp.IsClassicLayout)
        {
            DetailBreadcrumb.Visibility = Visibility.Collapsed;
        }
        AppLanguageService.AttachDynamicContainer(ModsListView);
        _launcherService.InstallationProgressChanged += OnInstallationProgressChanged;
        _launcherService.GameProcessStatusChanged += OnGameProcessStatusChanged;
        _launcherService.GameOutputReceived += OnInstanceGameOutputReceived;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private bool _isUnloaded;

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isUnloaded || _profile is null) return;
        UpdateHeaderUi();
        if (LogsTabPanel.Visibility == Visibility.Visible)
        {
            RenderEmbeddedLogs();
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is InstanceDetailNavArgs navArgs)
        {
            _profileId = navArgs.ProfileId;
            _initialTab = navArgs.InitialTab;
            _classicParent = navArgs.ClassicParent;
        }
        else if (e.Parameter is Guid id)
        {
            _profileId = id;
            _initialTab = "overview";
        }
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        UpdateDetailLayout(DetailLayout.ActualWidth);
        await ReloadProfileAsync();
        if (_isUnloaded) return;
        SelectInitialTab(_initialTab);
    }

    private void DetailLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width)
        {
            UpdateDetailLayout(e.NewSize.Width);
        }
    }

    private void UpdateDetailLayout(double width)
    {
        if (width <= 0) return;
        var padding = DetailLayout.Padding;
        var compact = width - padding.Left - padding.Right < WideLayoutWidth;
        if (_isCompactLayout != compact && VisualStateManager.GoToState(this, compact ? "CompactState" : "WideState", false))
        {
            _isCompactLayout = compact;
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _logFlushTimer.Stop();
        _runningElapsedTimer.Stop();
        _modsSearchDebounceTimer.Stop();
        ActualThemeChanged -= Page_ActualThemeChanged;
        _launcherService.InstallationProgressChanged -= OnInstallationProgressChanged;
        _launcherService.GameProcessStatusChanged -= OnGameProcessStatusChanged;
        _launcherService.GameOutputReceived -= OnInstanceGameOutputReceived;
    }

    private void UpdateRunningElapsedBadge()
    {
        if (_profile is null) return;
        var active = _launcherService.GetActiveGameProcesses().FirstOrDefault(p => p.InstanceId == _profile.Id);
        if (active is not null)
        {
            StateBadgeText.Text = $"{AppLanguageService.T("运行中")} · {ActiveGameProcessViewModel.FormatElapsed(DateTimeOffset.UtcNow - active.StartedAtUtc)}";
        }
        else if (_runningElapsedTimer.IsRunning)
        {
            _runningElapsedTimer.Stop();
        }
    }

    private void SelectInitialTab(string tab)
    {
        var target = tab switch
        {
            "mods" => TabMods,
            "packs" => TabPacks,
            "worlds" => TabWorlds,
            "logs" => TabLogs,
            "settings" => TabSettings,
            _ => TabOverview
        };

        SelectDetailTab(target);
    }

    private void DetailBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0)
        {
            if (App.CurrentApp.IsClassicLayout)
            {
                App.CurrentApp.RequestNavigation("library", _classicParent);
            }
            else if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
            else
            {
                App.CurrentApp.RequestNavigation("library");
            }
        }
    }

    private async Task ReloadProfileAsync()
    {
        try
        {
            var profiles = await _launcherService.ListProfilesAsync();
            if (_isUnloaded) return;
            _profile = profiles.FirstOrDefault(p => p.Id == _profileId);
            if (_profile is null)
            {
                ShowInfoBar(InfoBarSeverity.Error, "找不到此实例", "该实例可能已被删除。");
                return;
            }

            var playtimeMap = await _launcherService.GetInstancePlaytimeStatsAsync();
            if (_isUnloaded) return;
            playtimeMap.TryGetValue(_profile.Id, out _playtime);
            _supportsQuickPlay = await _launcherService.SupportsQuickPlayAsync(_profile.VersionId);
            if (_isUnloaded) return;

            UpdateHeaderUi();
            await LoadOverviewTabAsync();
        }
        catch (Exception exception)
        {
            if (!_isUnloaded)
            {
                ShowInfoBar(InfoBarSeverity.Error, "加载实例详情失败", exception.Message);
            }
        }
    }

    private void UpdateHeaderUi()
    {
        if (_isUnloaded || _profile is null) return;

        DetailBreadcrumb.ItemsSource = new[] { AppLanguageService.T("实例库"), _profile.Name };
        var nameChanged = InstanceTitleText.Text != _profile.Name;
        InstanceTitleText.Text = _profile.Name;

        var loaderText = _profile.LoaderType == MinecraftLoaderType.Vanilla
            ? AppLanguageService.T("原版（Vanilla）")
            : $"{_profile.LoaderType} {_profile.LoaderVersion}";
        VersionSummaryText.Text = $"Minecraft {_profile.VersionId} · {loaderText}";

        var playtimeText = _playtime is { LaunchCount: > 0 }
            ? AppLanguageService.Format("累计游玩：{0} · 启动 {1} 次 · 上次游玩：{2}",
                PlaytimeFormatter.FormatDuration(_playtime.TotalPlaytime), _playtime.LaunchCount, PlaytimeFormatter.FormatLastPlayed(_playtime.LastPlayedAtUtc))
            : AppLanguageService.Format("创建于 {0} · 尚未启动过", _profile.CreatedAtUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm"));
        PlaytimeSummaryText.Text = playtimeText;

        var activeProcess = _launcherService.GetActiveGameProcesses().FirstOrDefault(p => p.InstanceId == _profile.Id);
        if (activeProcess is not null)
        {
            StateBadgeText.Text = $"{AppLanguageService.T("运行中")} · {ActiveGameProcessViewModel.FormatElapsed(DateTimeOffset.UtcNow - activeProcess.StartedAtUtc)}";
            StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaAccentSoftBrush");
            StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush");
            PrimaryActionButton.Content = AppLanguageService.T("停止游戏");
            PrimaryActionButton.IsEnabled = !_isPrimaryActionBusy;
            if (!_runningElapsedTimer.IsRunning) _runningElapsedTimer.Start();
        }
        else if (_profile.State == InstanceProfileState.Installing)
        {
            _runningElapsedTimer.Stop();
            StateBadgeText.Text = AppLanguageService.T("正在安装");
            StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaAccentSoftBrush");
            StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush");
            PrimaryActionButton.Content = AppLanguageService.T("安装中…");
            PrimaryActionButton.IsEnabled = false;
            InstallProgressCard.Visibility = Visibility.Visible;
        }
        else if (_profile.State == InstanceProfileState.Installed)
        {
            _runningElapsedTimer.Stop();
            if (_lastGameLaunchFailed)
            {
                StateBadgeText.Text = AppLanguageService.T(_lastGameExitCode is int exitCode ? $"游戏退出代码 {exitCode}" : "游戏异常退出");
                StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaErrorSoftBrush");
                StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaErrorBrush");
            }
            else
            {
                StateBadgeText.Text = AppLanguageService.T("环境已就绪");
                StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaSuccessSoftBrush");
                StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush");
            }

            PrimaryActionButton.Content = AppLanguageService.T("启动游戏");
            PrimaryActionButton.IsEnabled = !_isPrimaryActionBusy;
            InstallProgressCard.Visibility = Visibility.Collapsed;
        }
        else if (_profile.State == InstanceProfileState.Failed)
        {
            StateBadgeText.Text = AppLanguageService.T("安装失败");
            StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaErrorSoftBrush");
            StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaErrorBrush");
            PrimaryActionButton.Content = AppLanguageService.T("重新安装");
            PrimaryActionButton.IsEnabled = !_isPrimaryActionBusy;
            InstallProgressCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            StateBadgeText.Text = AppLanguageService.T("待安装游戏文件");
            StateBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush");
            StateBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush");
            PrimaryActionButton.Content = AppLanguageService.T("安装游戏");
            PrimaryActionButton.IsEnabled = !_isPrimaryActionBusy;
            InstallProgressCard.Visibility = Visibility.Collapsed;
        }

        NotifyClassicStateChanged(force: nameChanged);

        // Load custom icon if present; otherwise display unified Fluent loader/Vanilla vector icon
        HeaderIconView.LoaderType = _profile.LoaderType;
        var directoryName = InstanceDirectoryName.ForProfile(_profile);
        if (InstanceIconPathHelper.TryResolveSafeIconPath(_launcherService.DataDirectory, directoryName, _profile.IconFileName, out var iconPath))
        {
            try
            {
                var cacheKey = $"{iconPath}|{File.GetLastWriteTimeUtc(iconPath).Ticks}";
                if (!string.Equals(_loadedIconCacheKey, cacheKey, StringComparison.Ordinal))
                {
                    var headerBitmap = new BitmapImage
                    {
                        DecodePixelWidth = 144,
                        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                        UriSource = new Uri(iconPath, UriKind.Absolute)
                    };
                    _loadedIconCacheKey = cacheKey;
                    HeaderIconView.IconImage = headerBitmap;
                }
            }
            catch
            {
                _loadedIconCacheKey = null;
                HeaderIconView.IconImage = null;
            }
        }
        else
        {
            _loadedIconCacheKey = null;
            HeaderIconView.IconImage = null;
        }
    }

    private void DetailTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (CanHandleTabSelection() && sender.SelectedItem is { } item)
        {
            SelectDetailTab(item);
        }
    }

    private void DetailTabPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!CanHandleTabSelection() || sender is not ComboBox picker) return;
        var index = picker.SelectedIndex;
        if (index >= 0 && index < DetailTabBar.Items.Count)
        {
            SelectDetailTab(DetailTabBar.Items[index]);
        }
    }

    private bool CanHandleTabSelection() => IsLoaded && !_suppressTabEvents && !AppLanguageService.IsApplyingLanguage;

    private void SelectDetailTab(SelectorBarItem item)
    {
        _suppressTabEvents = true;
        try
        {
            DetailTabBar.SelectedItem = item;
            DetailTabPicker.SelectedIndex = DetailTabBar.Items.IndexOf(item);
        }
        finally
        {
            _suppressTabEvents = false;
        }

        SwitchToTab(item.Tag?.ToString() ?? "overview");
    }

    private void SwitchToTab(string tabKey)
    {
        DetailInfoBar.IsOpen = false;
        OverviewPanel.Visibility = tabKey == "overview" ? Visibility.Visible : Visibility.Collapsed;
        ModsPanel.Visibility = tabKey == "mods" ? Visibility.Visible : Visibility.Collapsed;
        PacksPanel.Visibility = tabKey == "packs" ? Visibility.Visible : Visibility.Collapsed;
        WorldsPanel.Visibility = tabKey == "worlds" ? Visibility.Visible : Visibility.Collapsed;
        LogsTabPanel.Visibility = tabKey == "logs" ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabPanel.Visibility = tabKey == "settings" ? Visibility.Visible : Visibility.Collapsed;

        switch (tabKey)
        {
            case "mods":
                _ = LoadModsTabAsync();
                break;
            case "packs":
                _ = LoadPacksTabAsync();
                break;
            case "worlds":
                _ = LoadWorldsAndServersTabAsync();
                break;
            case "logs":
                _ = LoadInstanceLogTabAsync();
                _ = LoadCrashReportsTabAsync();
                break;
            case "settings":
                _ = LoadSettingsTabAsync();
                break;
        }
    }

    private async Task LoadOverviewTabAsync()
    {
        if (_profile is null) return;

        GroupNameBox.Text = _profile.GroupName ?? string.Empty;
        try
        {
            var tags = JsonSerializer.Deserialize<string[]>(_profile.TagsJson) ?? [];
            TagsBox.Text = string.Join(", ", tags);
        }
        catch
        {
            TagsBox.Text = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(_profile.ModrinthProjectId))
        {
            ModrinthPackCard.Visibility = Visibility.Visible;
            ModrinthPackVersionText.Text = string.IsNullOrWhiteSpace(_profile.ModrinthPackVersionNumber)
                ? $"项目 ID：{_profile.ModrinthProjectId} · 支持在线检查更新与文件变更预览"
                : $"当前整合包版本：{_profile.ModrinthPackVersionNumber} · 支持就地更新或创建更新副本";
        }
        else
        {
            ModrinthPackCard.Visibility = Visibility.Collapsed;
        }

        try
        {
            InstanceNotesBox.Text = await _launcherService.ReadInstanceNotesAsync(_profile.Id);
        }
        catch
        {
            InstanceNotesBox.Text = string.Empty;
        }

        await PopulateVersionSelectorsAsync();
        await PopulateQuickPlayAsync();
    }

    private async void SaveInstanceNotes_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            await _launcherService.SaveInstanceNotesAsync(_profile.Id, InstanceNotesBox.Text ?? string.Empty);
            ShowInfoBar(InfoBarSeverity.Success, "实例备注已保存", "备注已写入该实例目录的 notes.txt。");
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "保存备注失败", ex.Message);
        }
    }

    private async void OpenModrinthPackPage_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || string.IsNullOrWhiteSpace(_profile.ModrinthProjectId)) return;
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri($"https://modrinth.com/modpack/{Uri.EscapeDataString(_profile.ModrinthProjectId)}"));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "无法打开 Modrinth 页面", ex.Message);
        }
    }

    private async void CheckModrinthPackUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || string.IsNullOrWhiteSpace(_profile.ModrinthProjectId)) return;
        try
        {
            CheckModrinthPackUpdateButton.IsEnabled = false;
            CheckModrinthPackUpdateButton.Content = "正在检查…";
            var versions = await _launcherService.GetSupportedModrinthModpackVersionsAsync(_profile.ModrinthProjectId);
            var candidates = versions
                .Where(v => !string.Equals(v.VersionId, _profile.ModrinthPackVersionId, StringComparison.Ordinal))
                .ToArray();
            if (candidates.Length == 0)
            {
                ShowInfoBar(InfoBarSeverity.Success, "已是最新整合包版本", "Modrinth 暂未发布该整合包的其他版本。");
                return;
            }

            var picker = new ComboBox { Header = "选择目标整合包版本", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var v in candidates.Take(30))
            {
                var games = string.Join("/", v.GameVersions.Take(2));
                var loaders = string.Join("/", v.Loaders.Take(2));
                picker.Items.Add(new ComboBoxItem
                {
                    Content = $"{v.VersionNumber} · MC {games} · {loaders} · {PlaytimeFormatter.FormatFileSize(v.SizeBytes)}",
                    Tag = v
                });
            }
            picker.SelectedIndex = 0;

            var pickDialog = new ContentDialog
            {
                Title = $"更新整合包 · {_profile.Name}",
                Content = new StackPanel
                {
                    Spacing = 10,
                    Width = 460,
                    Children =
                    {
                        new TextBlock { Text = $"当前版本：{_profile.ModrinthPackVersionNumber ?? "未知"}。选择目标版本后将下载清单并生成完整文件变更预览。", TextWrapping = TextWrapping.Wrap },
                        picker
                    }
                },
                PrimaryButtonText = "下载并预览变更",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await DialogHelper.ShowSafeAsync(pickDialog, XamlRoot) != ContentDialogResult.Primary ||
                picker.SelectedItem is not ComboBoxItem { Tag: ModrinthModRelease chosen })
            {
                return;
            }

            ShowInfoBar(InfoBarSeverity.Informational, "正在分析整合包变更", AppLanguageService.Format("正在下载 {0} 并比对本地文件…", chosen.VersionNumber));
            var archivePath = await _launcherService.DownloadModrinthModpackVersionAsync(chosen.VersionId);
            var stagingDir = Path.GetDirectoryName(archivePath);
            try
            {
                var preview = await _launcherService.PreviewModrinthPackUpdateAsync(_profile.Id, archivePath, chosen.VersionNumber);
                var conflictBoxes = new List<CheckBox>();
                var panel = new StackPanel { Spacing = 10, Width = 480 };
                panel.Children.Add(new TextBlock
                {
                    Text = $"{preview.CurrentVersion} → {preview.NewVersion}\nMinecraft {preview.CurrentMinecraftVersion} → {preview.NewMinecraftVersion} · {preview.CurrentLoader} → {preview.NewLoader}",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = $"文件变更：新增 {preview.AddedCount} · 更新 {preview.UpdatedCount} · 移除 {preview.RemovedCount} · 本地已修改 {preview.LocallyChangedCount}",
                    FontSize = 13,
                    Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
                });

                var conflictChanges = preview.Changes.Where(c => c.RequiresConflictChoice).Take(12).ToArray();
                if (preview.SupportsInPlaceUpdate && conflictChanges.Length > 0)
                {
                    panel.Children.Add(new TextBlock { Text = "勾选希望被新版本覆盖的本地修改文件（未勾选则保留你的修改）：", FontSize = 12, TextWrapping = TextWrapping.Wrap });
                    var scrollPanel = new StackPanel { Spacing = 4 };
                    foreach (var c in conflictChanges)
                    {
                        var cb = new CheckBox { Content = c.Path, Tag = c.Path, IsChecked = false };
                        conflictBoxes.Add(cb);
                        scrollPanel.Children.Add(cb);
                    }
                    panel.Children.Add(new ScrollViewer { Content = scrollPanel, MaxHeight = 160 });
                }

                var copyNameBox = new TextBox
                {
                    Header = "或创建更新副本名称",
                    Text = $"{_profile.Name} ({chosen.VersionNumber})",
                    MaxLength = 50
                };
                panel.Children.Add(copyNameBox);

                var confirmDialog = new ContentDialog
                {
                    Title = "整合包变更预览",
                    Content = panel,
                    PrimaryButtonText = preview.SupportsInPlaceUpdate ? "就地更新" : "创建更新副本",
                    SecondaryButtonText = preview.SupportsInPlaceUpdate ? "创建更新副本" : null,
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot
                };
                var res = await DialogHelper.ShowSafeAsync(confirmDialog, XamlRoot);
                if (res is null or ContentDialogResult.None) return;

                if (preview.SupportsInPlaceUpdate && res == ContentDialogResult.Primary)
                {
                    var replacePaths = conflictBoxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToArray();
                    var applied = await _launcherService.ApplyModrinthPackUpdateAsync(_profile.Id, archivePath, chosen.VersionId, chosen.VersionNumber, replacePaths);
                    await ReloadProfileAsync();
                    ShowInfoBar(InfoBarSeverity.Success, "整合包已就地更新", AppLanguageService.Format("已更新至 {0}：新增 {1}、更新 {2}、保留本地修改 {3}。", chosen.VersionNumber, applied.InstalledFiles, applied.UpdatedFiles, applied.PreservedLocalFiles));
                }
                else
                {
                    var newName = string.IsNullOrWhiteSpace(copyNameBox.Text) ? $"{_profile.Name} ({chosen.VersionNumber})" : copyNameBox.Text.Trim();
                    var created = await _launcherService.ImportModrinthPackAsync(
                        archivePath,
                        newName,
                        Array.Empty<string>(),
                        modrinthProjectId: _profile.ModrinthProjectId,
                        modrinthVersionId: chosen.VersionId,
                        modrinthVersionNumber: chosen.VersionNumber);
                    _ = _launcherService.InstallProfileAsync(created.Id);
                    ShowInfoBar(InfoBarSeverity.Success, "已创建更新副本", AppLanguageService.Format("新实例「{0}」已创建并在后台安装。", created.Name));
                }
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(stagingDir) && Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "整合包更新检查失败", ex.Message);
        }
        finally
        {
            CheckModrinthPackUpdateButton.IsEnabled = true;
            CheckModrinthPackUpdateButton.Content = "检查更新与变更预览…";
        }
    }

    private async Task PopulateVersionSelectorsAsync()
    {
        if (_profile is null) return;

        _suppressVersionEvents = true;
        try
        {
            var includeSnapshots = ShowSnapshotsCheckBox.IsChecked == true;
            var includeHistorical = ShowHistoricalCheckBox.IsChecked == true;
            var versions = await _launcherService.GetGameVersionsAsync(includeSnapshots, includeHistorical);

            VersionComboBox.Items.Clear();
            ComboBoxItem? matched = null;
            foreach (var v in versions)
            {
                var label = v.Type switch
                {
                    "snapshot" => $"{v.Id}（快照）",
                    "old_beta" => $"{v.Id}（Beta）",
                    "old_alpha" => $"{v.Id}（Alpha）",
                    _ => v.IsLatestRelease ? $"{v.Id}（最新正式版）" : v.Id
                };
                var item = new ComboBoxItem { Content = label, Tag = v.Id };
                VersionComboBox.Items.Add(item);
                if (string.Equals(v.Id, _profile.VersionId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = item;
                }
            }

            if (matched is null)
            {
                matched = new ComboBoxItem { Content = $"{_profile.VersionId}（当前）", Tag = _profile.VersionId };
                VersionComboBox.Items.Insert(0, matched);
            }

            VersionComboBox.SelectedItem = matched;

            foreach (var item in LoaderTypeComboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, _profile.LoaderType.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    LoaderTypeComboBox.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            _suppressVersionEvents = false;
        }

        await RefreshLoaderVersionsAsync(_profile.LoaderVersion);
    }

    private async void VersionFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressVersionEvents)
        {
            await PopulateVersionSelectorsAsync();
        }
    }

    private async void VersionOrLoader_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressVersionEvents)
        {
            await RefreshLoaderVersionsAsync(preferredLoaderVersion: null);
        }
    }

    private async Task RefreshLoaderVersionsAsync(string? preferredLoaderVersion)
    {
        var versionId = (VersionComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var loaderTag = (LoaderTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Vanilla";
        if (!Enum.TryParse<MinecraftLoaderType>(loaderTag, out var loaderType) ||
            loaderType == MinecraftLoaderType.Vanilla ||
            string.IsNullOrWhiteSpace(versionId))
        {
            LoaderVersionComboBox.Items.Clear();
            LoaderVersionComboBox.IsEnabled = false;
            LoaderVersionComboBox.PlaceholderText = "原版无需加载器版本";
            return;
        }

        LoaderVersionComboBox.IsEnabled = false;
        LoaderVersionComboBox.PlaceholderText = $"正在查询 {loaderType} 版本…";
        try
        {
            var versions = loaderType switch
            {
                MinecraftLoaderType.Fabric => await _launcherService.GetFabricLoaderVersionsAsync(versionId),
                MinecraftLoaderType.Quilt => await _launcherService.GetQuiltLoaderVersionsAsync(versionId),
                _ => await _launcherService.GetForgeNeoForgeLoaderVersionsAsync(loaderType, versionId)
            };

            LoaderVersionComboBox.Items.Clear();
            ComboBoxItem? selected = null;
            foreach (var lv in versions.Take(60))
            {
                var label = lv.IsStable ? $"{lv.Version}（稳定）" : lv.Version;
                var item = new ComboBoxItem { Content = label, Tag = lv.Version };
                LoaderVersionComboBox.Items.Add(item);
                if (selected is null &&
                    !string.IsNullOrWhiteSpace(preferredLoaderVersion) &&
                    string.Equals(lv.Version, preferredLoaderVersion, StringComparison.OrdinalIgnoreCase))
                {
                    selected = item;
                }
            }

            if (LoaderVersionComboBox.Items.Count > 0)
            {
                LoaderVersionComboBox.SelectedItem = selected ?? LoaderVersionComboBox.Items[0];
                LoaderVersionComboBox.IsEnabled = true;
            }
            else
            {
                LoaderVersionComboBox.PlaceholderText = $"Minecraft {versionId} 暂无可用的 {loaderType} 版本";
            }
        }
        catch (Exception exception)
        {
            LoaderVersionComboBox.PlaceholderText = $"查询失败：{exception.Message}";
        }
    }

    private async void ApplyVersionOnly_Click(object sender, RoutedEventArgs e) => await ApplyVersionChangeAsync(installImmediately: false);

    private async void ApplyVersionAndInstall_Click(object sender, RoutedEventArgs e) => await ApplyVersionChangeAsync(installImmediately: true);

    private async Task ApplyVersionChangeAsync(bool installImmediately)
    {
        if (_profile is null) return;
        var versionId = (VersionComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var loaderTag = (LoaderTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Vanilla";
        if (string.IsNullOrWhiteSpace(versionId) || !Enum.TryParse<MinecraftLoaderType>(loaderTag, out var loaderType))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "请选择有效的 Minecraft 版本", "请从下拉列表选择版本与加载器。");
            return;
        }

        var loaderVersion = loaderType == MinecraftLoaderType.Vanilla
            ? null
            : (LoaderVersionComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (loaderType != MinecraftLoaderType.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "请选择加载器版本", AppLanguageService.Format("Minecraft {0} 需要先选定一个可用的 {1} 版本。", versionId, loaderType));
            return;
        }

        try
        {
            ApplyVersionOnlyButton.IsEnabled = false;
            ApplyVersionAndInstallButton.IsEnabled = false;
            _profile = await _launcherService.UpdateProfileVersionAndLoaderAsync(_profile.Id, versionId, loaderType, loaderVersion);
            _supportsQuickPlay = await _launcherService.SupportsQuickPlayAsync(_profile.VersionId);
            UpdateHeaderUi();

            if (installImmediately)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "版本已更新，开始安装游戏文件", AppLanguageService.Format("正在为 {0} 安装 Minecraft {1}…", _profile.Name, _profile.VersionId));
                await InstallCurrentProfileAsync();
            }
            else
            {
                ShowInfoBar(InfoBarSeverity.Success, "版本变更已保存", "请点击右上角「安装游戏」以下载新版本对应的游戏核心与 Java 运行时。");
            }
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "更改版本失败", exception.Message);
        }
        finally
        {
            ApplyVersionOnlyButton.IsEnabled = true;
            ApplyVersionAndInstallButton.IsEnabled = true;
        }
    }

    private async Task PopulateQuickPlayAsync()
    {
        QuickPlayListPanel.Children.Clear();
        if (_profile is null || !_supportsQuickPlay || _profile.State != InstanceProfileState.Installed)
        {
            QuickPlayCard.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var servers = (await _launcherService.ListServerBookmarksAsync(_profile.Id)).Where(s => s.IsPinned).Take(3).ToArray();
            var worlds = (await _launcherService.ListMinecraftWorldDetailsAsync(_profile.Id)).Take(3).ToArray();
            if (servers.Length == 0 && worlds.Length == 0)
            {
                QuickPlayCard.Visibility = Visibility.Collapsed;
                return;
            }

            QuickPlayCard.Visibility = Visibility.Visible;
            foreach (var srv in servers)
            {
                QuickPlayListPanel.Children.Add(BuildQuickPlayRow(
                    $"服务器：{srv.Name}",
                    srv.Address,
                    () => LaunchWithQuickPlayAsync(new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.MultiplayerServer, srv.Address), srv.Name)));
            }

            foreach (var world in worlds)
            {
                QuickPlayListPanel.Children.Add(BuildQuickPlayRow(
                    $"世界：{world.DisplayName}",
                    $"{world.GameModeLabel} · {PlaytimeFormatter.FormatFileSize(world.SizeBytes)}",
                    () => LaunchWithQuickPlayAsync(new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.SingleplayerWorld, world.FolderName), world.DisplayName)));
            }
        }
        catch
        {
            QuickPlayCard.Visibility = Visibility.Collapsed;
        }
    }

    private Border BuildQuickPlayRow(string title, string subtitle, Func<Task> onLaunch)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush") });
        info.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") });
        grid.Children.Add(info);

        var btn = new Button { Content = "直连启动", VerticalAlignment = VerticalAlignment.Center };
        btn.Click += async (_, _) => await onLaunch();
        Grid.SetColumn(btn, 1);
        grid.Children.Add(btn);

        return new Border
        {
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            Child = grid
        };
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _isPrimaryActionBusy) return;
        if (IsProfileRunning())
        {
            _isPrimaryActionBusy = true;
            PrimaryActionButton.IsEnabled = false;
            NotifyClassicStateChanged();
            try
            {
                await _launcherService.StopGameAsync(_profile.Id);
                if (!_isUnloaded)
                {
                    ShowInfoBar(InfoBarSeverity.Informational, "正在停止游戏", AppLanguageService.Format("已向「{0}」发送停止信号。", _profile.Name));
                }
            }
            catch (Exception ex)
            {
                if (!_isUnloaded)
                {
                    ShowInfoBar(InfoBarSeverity.Error, "无法停止游戏", ex.Message);
                }
            }
            finally
            {
                _isPrimaryActionBusy = false;
                if (!_isUnloaded) UpdateHeaderUi();
            }

            return;
        }

        if (_profile.State == InstanceProfileState.Installed)
        {
            await LaunchWithQuickPlayAsync(null);
        }
        else
        {
            await InstallCurrentProfileAsync();
        }
    }

    private async Task LaunchWithQuickPlayAsync(MinecraftQuickPlayTarget? target, string? targetDisplayName = null)
    {
        if (_profile is not { } profile || _isPrimaryActionBusy) return;
        _isPrimaryActionBusy = true;
        PrimaryActionButton.IsEnabled = false;
        NotifyClassicStateChanged();
        try
        {
            while (!_isUnloaded)
            {
                try
                {
                    var session = await _accountService.GetSessionForAccountAsync(
                        LauncherSettings.MicrosoftOAuthClientId, profile.MinecraftAccountUuid)
                        ?? throw new MinecraftAccountRequiredException("A Minecraft account is required.", profile.MinecraftAccountUuid);
                    await _launcherService.LaunchGameAsync(profile.Id, session, quickPlayTarget: target,
                        confirmMemory: LaunchMemoryDialogs.CreateConfirmation(() => XamlRoot));
                    if (!_isUnloaded)
                    {
                        ShowInfoBar(
                            InfoBarSeverity.Success,
                            "Minecraft 已启动",
                            target is null ? AppLanguageService.Format("正在启动「{0}」…", profile.Name) : AppLanguageService.Format("正在直连进入「{0}」…", targetDisplayName ?? target.Value));
                    }
                    return;
                }
                catch (LaunchMemoryDeclinedException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    await App.CurrentApp.Logger.ErrorAsync("profile.launch_failed", "Minecraft could not be started.", exception);
                    var retry = await LaunchRecoveryDialog.TryRecoverAsync(this, profile.Id, profile.Name, exception);
                    if (retry == true) continue;
                    if (retry is null && !_isUnloaded)
                        ShowInfoBar(InfoBarSeverity.Error, "启动失败", SensitiveDataRedactor.Redact(exception.Message));
                }
                return;
            }
        }
        finally
        {
            _isPrimaryActionBusy = false;
            if (!_isUnloaded) UpdateHeaderUi();
        }
    }

    private async Task InstallCurrentProfileAsync()
    {
        if (_profile is null || _isPrimaryActionBusy) return;
        _isPrimaryActionBusy = true;
        PrimaryActionButton.IsEnabled = false;
        NotifyClassicStateChanged();
        try
        {
            InstallProgressCard.Visibility = Visibility.Visible;
            InstallStageText.Text = "正在准备安装任务…";
            InstallProgressBar.Value = 0;
            InstallProgressBar.IsIndeterminate = true;
            InstallFilesText.Text = string.Empty;
            InstallCurrentFileText.Text = string.Empty;
            await _launcherService.InstallProfileAsync(_profile.Id);
            await ReloadProfileAsync();
            if (!_isUnloaded && _profile is not null)
            {
                ShowInfoBar(InfoBarSeverity.Success, "安装完成", AppLanguageService.Format("「{0}」已就绪，现在可以直接启动游戏。", _profile.Name));
            }
        }
        catch (OperationCanceledException)
        {
            await ReloadProfileAsync();
            if (!_isUnloaded)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "安装已取消", "你可以随时重新点击安装。");
            }
        }
        catch (Exception exception)
        {
            await ReloadProfileAsync();
            if (!_isUnloaded)
            {
                ShowInfoBar(InfoBarSeverity.Error, "安装失败", exception.Message);
            }
        }
        finally
        {
            _isPrimaryActionBusy = false;
            if (!_isUnloaded) UpdateHeaderUi();
        }
    }

    private void CancelInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is not null)
        {
            _launcherService.CancelInstall(_profile.Id);
        }
    }

    private void OnInstallationProgressChanged(InstallationProgress progress)
    {
        if (progress.InstanceId != _profileId) return;
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            InstallProgressCard.Visibility = Visibility.Visible;
            InstallProgressBar.Value = progress.OverallPercentComplete;
            InstallProgressBar.IsIndeterminate = progress.Stage != InstallationStage.Completed &&
                (progress.InstallFileTotalPending || progress.InstallFilesTotal <= 0);
            InstallStageText.Text = AppLanguageService.T(progress.StageLabel);
            InstallCurrentFileText.Text = progress.CurrentFile ?? string.Empty;
            InstallFilesText.Text = progress.InstallFileTotalPending
                ? AppLanguageService.Format("已完成 {0:N0} 个文件 · 正在统计总数", progress.InstallFilesCompleted)
                : progress.InstallFilesTotal > 0
                    ? AppLanguageService.Format("总文件数 {0:N0}/{1:N0}", progress.InstallFilesCompleted, progress.InstallFilesTotal)
                    : string.Empty;
        });
    }

    private void OnGameProcessStatusChanged(MinecraftGameProcessStatus status)
    {
        if (_isUnloaded || status.InstanceId != _profileId) return;
        _dispatcherQueue.TryEnqueue(async () =>
        {
            if (_isUnloaded) return;
            try
            {
                if (status.State == MinecraftGameProcessState.Running)
                {
                    _lastGameExitCode = null;
                    _lastGameLaunchFailed = false;
                }
                else
                {
                    _lastGameExitCode = status.ExitCode;
                    _lastGameLaunchFailed = status.State == MinecraftGameProcessState.MonitoringFailed ||
                                            (status.ExitCode is int code && code != 0);
                }

                var map = await _launcherService.GetInstancePlaytimeStatsAsync();
                if (_isUnloaded) return;
                map.TryGetValue(_profileId, out _playtime);
                UpdateHeaderUi();
            }
            catch
            {
                // Guard async void UI dispatcher callback.
            }
        });
    }

    private async void SaveOrganization_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var group = string.IsNullOrWhiteSpace(GroupNameBox.Text) ? null : GroupNameBox.Text.Trim();
            var tags = (TagsBox.Text ?? string.Empty)
                .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _profile = await _launcherService.SetInstanceOrganizationAsync(_profile.Id, group, tags);
            ShowInfoBar(InfoBarSeverity.Success, "分类与标签已保存", "已在实例库同步更新分组与标签。");
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "保存失败", exception.Message);
        }
    }

    private async void ChangeIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".ico");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            _profile = await _launcherService.SetProfileIconAsync(_profile.Id, file.Path);
            UpdateHeaderUi();
            ShowInfoBar(InfoBarSeverity.Success, "实例图标已更新", "新图标已保存。");
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "更换图标失败", exception.Message);
        }
    }

    private void OpenFolderSplit_Click(SplitButton sender, SplitButtonClickEventArgs args) => OpenInstanceSubFolder("game");

    private void OpenSubFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            OpenInstanceSubFolder(tag);
        }
    }

    private void OpenInstanceSubFolder(string subKey)
    {
        if (_profile is null) return;
        var root = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile));
        var target = subKey switch
        {
            "root" => root,
            "game" => Path.Combine(root, "game"),
            _ => Path.Combine(root, "game", subKey)
        };
        Directory.CreateDirectory(target);
        Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }

    private void CreateShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var path = DesktopShortcutService.CreateInstanceShortcut(_profile.Id, _profile.Name);
            ShowInfoBar(InfoBarSeverity.Success, "桌面快捷方式已创建", AppLanguageService.Format("已生成：{0}", Path.GetFileName(path)));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "创建快捷方式失败", exception.Message);
        }
    }

    private async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileSavePicker(windowId);
            picker.FileTypeChoices.Add("Sakana 实例完整备份", [".sakanapack"]);
            picker.SuggestedFileName = $"{_profile.Name}-backup";
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var result = await _launcherService.ExportInstanceArchiveAsync(_profile.Id, file.Path);
            ShowInfoBar(InfoBarSeverity.Success, "完整实例备份已导出", AppLanguageService.Format("已打包 {0} 个文件（{1}）。", result.FilesIncluded, PlaytimeFormatter.FormatFileSize(result.ArchiveSizeBytes)));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导出备份失败", exception.Message);
        }
    }

    private async void ExportMrpack_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileSavePicker(windowId);
            picker.FileTypeChoices.Add("Modrinth 整合包", [".mrpack"]);
            picker.SuggestedFileName = _profile.Name;
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var newlyIdentified = 0;
            if (_profile.LoaderType != MinecraftLoaderType.Vanilla && _profile.State == InstanceProfileState.Installed)
            {
                try
                {
                    var idRes = await _launcherService.IdentifyLocalModsOnModrinthAsync(_profile.Id);
                    newlyIdentified = idRes.NewlyIdentifiedCount;
                }
                catch
                {
                    // Offline or transient Modrinth API error: proceed exporting already-tracked files & overrides.
                }
            }

            var result = await _launcherService.ExportModrinthPackAsync(_profile.Id, file.Path);
            var idHint = newlyIdentified > 0 ? AppLanguageService.Format("（导出前自动识别新增 {0} 个 Modrinth 模组）", newlyIdentified) : string.Empty;
            var omitHint = result.LocalModFilesOmitted > 0 ? AppLanguageService.Format("，另有 {0} 个非 Modrinth 本地模组未包含在在线索引中", result.LocalModFilesOmitted) : string.Empty;
            ShowInfoBar(
                InfoBarSeverity.Success,
                "整合包导出成功",
                AppLanguageService.Format("包含 {0} 个 Modrinth 索引文件与 {1} 个覆写文件{2}{3}，已导出至 {4}。", result.ModrinthFilesIncluded, result.OverrideFilesIncluded, omitHint, idHint, Path.GetFileName(file.Path)));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导出 .mrpack 失败", exception.Message);
        }
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            InstallProgressCard.Visibility = Visibility.Visible;
            InstallStageText.Text = "正在校验并修复游戏文件…";
            await _launcherService.RepairProfileAsync(_profile.Id);
            await ReloadProfileAsync();
            ShowInfoBar(InfoBarSeverity.Success, "修复完成", "游戏核心文件与运行时均已校验修复。");
        }
        catch (Exception exception)
        {
            await ReloadProfileAsync();
            ShowInfoBar(InfoBarSeverity.Error, "修复失败", exception.Message);
        }
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var box = new TextBox { Text = _profile.Name, Header = "新实例名称" };
            var dialog = new ContentDialog
            {
                Title = "重命名实例",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            _profile = await _launcherService.RenameProfileAsync(_profile.Id, box.Text);
            UpdateHeaderUi();
            ShowInfoBar(InfoBarSeverity.Success, "实例已重命名", AppLanguageService.Format("新名称：{0}", _profile.Name));
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "重命名失败", exception.Message);
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "永久删除此实例？",
                Content = $"将永久删除实例「{_profile.Name}」及其存档、模组与配置文件。此操作无法撤销。",
                PrimaryButtonText = "永久删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            await _launcherService.DeleteProfileAsync(_profile.Id);
            App.CurrentApp.RequestNavigation("library");
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "删除失败", exception.Message);
        }
    }

    // ---- Embedded Virtualized Logs + Crash Reports Tab ----
    private async Task LoadInstanceLogTabAsync()
    {
        if (_profile is null || _isUnloaded) return;
        try
        {
            lock (_pendingLogOutputs)
            {
                _pendingLogOutputs.Clear();
            }

            var entries = await _launcherService.ReadInstanceGameOutputLogAsync(_profile.Id, MaxEmbeddedLogLines);
            if (_isUnloaded) return;
            _instanceRawLogs.Clear();
            _instanceRawLogs.AddRange(entries.TakeLast(MaxEmbeddedLogLines));
            _instanceFormattedLogs = MinecraftLogFormatter.FormatEntries(_instanceRawLogs, _profile.Name, rawMode: false);
            RenderEmbeddedLogs();
        }
        catch (Exception ex)
        {
            InstanceLogTitleText.Text = $"读取日志失败：{ex.Message}";
        }
    }

    private void OnInstanceGameOutputReceived(MinecraftGameProcessOutput entry)
    {
        if (_isUnloaded || entry.InstanceId != _profileId) return;
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded || LogsTabPanel.Visibility != Visibility.Visible) return;
            lock (_pendingLogOutputs)
            {
                _pendingLogOutputs.Add(entry);
                if (_pendingLogOutputs.Count > MaxEmbeddedLogLines)
                {
                    _pendingLogOutputs.RemoveRange(0, _pendingLogOutputs.Count - MaxEmbeddedLogLines);
                }
            }

            if (!_logFlushTimer.IsRunning)
            {
                _logFlushTimer.Start();
            }
        });
    }

    private void FlushPendingInstanceLogs()
    {
        if (_profile is null || LogsTabPanel.Visibility != Visibility.Visible) return;
        List<MinecraftGameProcessOutput> batch;
        lock (_pendingLogOutputs)
        {
            if (_pendingLogOutputs.Count == 0) return;
            batch = [.. _pendingLogOutputs];
            _pendingLogOutputs.Clear();
        }

        _instanceRawLogs.AddRange(batch);
        if (_instanceRawLogs.Count > MaxEmbeddedLogLines)
        {
            _instanceRawLogs.RemoveRange(0, _instanceRawLogs.Count - MaxEmbeddedLogLines);
        }

        var newlyFormatted = MinecraftLogFormatter.FormatEntries(batch, _profile.Name, rawMode: false);
        var updatedList = _instanceFormattedLogs.Concat(newlyFormatted).ToList();
        if (updatedList.Count > MaxEmbeddedLogLines)
        {
            updatedList.RemoveRange(0, updatedList.Count - MaxEmbeddedLogLines);
        }

        _instanceFormattedLogs = updatedList;

        var query = InstanceLogSearchBox.Text?.Trim() ?? string.Empty;
        var levelTag = (InstanceLogLevelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        foreach (var line in newlyFormatted)
        {
            if (MatchesLogFilter(line, query, levelTag))
            {
                InstanceLogLines.Add(new GameOutputLineViewModel(line, this));
            }
        }

        while (InstanceLogLines.Count > MaxEmbeddedLogLines)
        {
            InstanceLogLines.RemoveAt(0);
        }

        UpdateEmbeddedLogSummary();
        if (InstanceLogAutoScrollCheck.IsChecked == true && InstanceLogLines.Count > 0)
        {
            InstanceLogListView.ScrollIntoView(InstanceLogLines[^1]);
        }
    }

    private void RenderEmbeddedLogs()
    {
        var query = InstanceLogSearchBox.Text?.Trim() ?? string.Empty;
        var levelTag = (InstanceLogLevelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        InstanceLogLines.Clear();
        foreach (var line in _instanceFormattedLogs)
        {
            if (MatchesLogFilter(line, query, levelTag))
            {
                InstanceLogLines.Add(new GameOutputLineViewModel(line, this));
            }
        }

        UpdateEmbeddedLogSummary();
        if (InstanceLogAutoScrollCheck.IsChecked == true && InstanceLogLines.Count > 0)
        {
            InstanceLogListView.ScrollIntoView(InstanceLogLines[^1]);
        }
    }

    private void UpdateEmbeddedLogSummary()
    {
        InstanceLogEmptyText.Visibility = InstanceLogLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var warns = _instanceFormattedLogs.Count(l => l.Level == MinecraftLogLevel.Warn);
        var errs = _instanceFormattedLogs.Count(l => l.Level == MinecraftLogLevel.Error);
        InstanceLogTitleText.Text = $"实时与最近日志（{_instanceFormattedLogs.Count} 条" +
            (warns > 0 ? $" · {warns} 警告" : string.Empty) +
            (errs > 0 ? $" · {errs} 错误" : string.Empty) + "）";

        var diag = MinecraftLogFormatter.Diagnose(_instanceFormattedLogs, languageId: AppLanguageService.CurrentLanguageId);
        if (diag is not null)
        {
            InstanceCrashDiagBar.Title = diag.Title;
            InstanceCrashDiagBar.Message = diag.Summary + " " + AppLanguageService.Format("排查建议：{0}", diag.SuggestedAction);
            InstanceCrashDiagBar.IsOpen = true;
        }
        else
        {
            InstanceCrashDiagBar.IsOpen = false;
        }
    }

    private static bool MatchesLogFilter(FormattedLogLine line, string query, string levelTag)
    {
        if (levelTag == "warn" && line.Level is not (MinecraftLogLevel.Warn or MinecraftLogLevel.Error)) return false;
        if (levelTag == "error" && line.Level != MinecraftLogLevel.Error) return false;
        if (query.Length > 0 &&
            !line.FormattedText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !line.RawText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void InstanceLogFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RenderEmbeddedLogs();
    }

    private void InstanceLogLevel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RenderEmbeddedLogs();
    }

    private void CopyInstanceLog_Click(object sender, RoutedEventArgs e)
    {
        if (InstanceLogLines.Count == 0) return;
        var pkg = new DataPackage();
        pkg.SetText(SensitiveDataRedactor.Redact(string.Join(Environment.NewLine, InstanceLogLines.Select(l => l.Text))));
        Clipboard.SetContent(pkg);
        ShowInfoBar(InfoBarSeverity.Success, "已复制日志", AppLanguageService.Format("共复制 {0} 行。", InstanceLogLines.Count));
    }

    private async void ClearInstanceLog_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            await _launcherService.ClearInstanceGameOutputLogAsync(_profile.Id);
            _instanceRawLogs.Clear();
            _instanceFormattedLogs = [];
            InstanceLogLines.Clear();
            UpdateEmbeddedLogSummary();
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "清空日志失败", ex.Message);
        }
    }

    private async void RefreshInstanceLog_Click(object sender, RoutedEventArgs e) => await LoadInstanceLogTabAsync();

    // ---- Crash Reports ----
    private async Task LoadCrashReportsTabAsync()
    {
        if (_profile is null) return;
        try
        {
            _crashReports = await _launcherService.ListInstanceCrashReportsAsync(_profile.Id);
            CrashReportComboBox.Items.Clear();
            foreach (var report in _crashReports)
            {
                CrashReportComboBox.Items.Add(new ComboBoxItem
                {
                    Content = $"{report.FileName}（{report.CreatedAtUtc.ToLocalTime():yyyy/MM/dd HH:mm} · {PlaytimeFormatter.FormatFileSize(report.SizeBytes)}）",
                    Tag = report
                });
            }

            CrashReportsEmptyText.Visibility = _crashReports.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CrashReportViewerBox.Visibility = _crashReports.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CopyCrashReportButton.IsEnabled = _crashReports.Count > 0;
            if (CrashReportComboBox.Items.Count > 0)
            {
                CrashReportComboBox.SelectedIndex = 0;
            }
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "读取崩溃报告列表失败", exception.Message);
        }
    }

    private async void CrashReportComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_profile is null || CrashReportComboBox.SelectedItem is not ComboBoxItem { Tag: CrashReportSummary summary })
        {
            return;
        }

        try
        {
            CrashReportViewerBox.Text = await _launcherService.ReadInstanceCrashReportAsync(_profile.Id, summary.FileName);
            CrashReportViewerBox.Visibility = Visibility.Visible;
            CopyCrashReportButton.IsEnabled = true;
        }
        catch (Exception exception)
        {
            CrashReportViewerBox.Text = $"无法读取崩溃报告：{exception.Message}";
        }
    }

    private void CopyCrashReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CrashReportViewerBox.Text)) return;
        var pkg = new DataPackage();
        pkg.SetText(CrashReportViewerBox.Text);
        Clipboard.SetContent(pkg);
        ShowInfoBar(InfoBarSeverity.Success, "已复制崩溃报告", "崩溃报告内容已复制到剪贴板。");
    }

    private void OpenInLogsPage_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is not null)
        {
            App.CurrentApp.RequestNavigation("logs", _profile.Id);
        }
    }

    private void OpenCrashReportsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var dir = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile), "game", "crash-reports");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }

    private async void RefreshCrashReports_Click(object sender, RoutedEventArgs e) => await LoadCrashReportsTabAsync();

    // ---- Settings Tab ----
    private async Task LoadSettingsTabAsync()
    {
        if (_profile is null) return;
        UseGlobalSettingsToggle.IsOn = _profile.UseGlobalLaunchSettings;
        AutoMemoryToggle.IsOn = _profile.UseAutomaticMemory;
        MinMemoryBox.Value = _profile.MinMemoryMb;
        MaxMemoryBox.Value = _profile.MaxMemoryMb;
        JavaPathBox.Text = _profile.JavaExecutablePath ?? string.Empty;
        FullscreenToggle.IsOn = _profile.Fullscreen;
        WindowWidthBox.Value = _profile.WindowWidth;
        WindowHeightBox.Value = _profile.WindowHeight;
        CustomJvmArgsBox.Text = _profile.CustomJavaArguments ?? string.Empty;
        CustomEnvVarsBox.Text = FormatEnvironmentVariables(_profile.CustomEnvironmentVariablesJson);
        PreLaunchCommandBox.Text = _profile.PreLaunchCommand ?? string.Empty;
        PostExitCommandBox.Text = _profile.PostExitCommand ?? string.Empty;

        UpdateSettingsFieldState();
        var gameDirectory = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile), "game");
        var memoryAdvice = LaunchMemoryAdvisor.Estimate(LaunchMemoryAdvisor.ReadSystemMemory(), _profile.LoaderType, gameDirectory);
        InstanceMemoryAdviceText.Text = LaunchMemoryDialogs.FormatEstimate(memoryAdvice, vanillaExample: false);

        InstanceAccountComboBox.Items.Clear();
        var defaultItem = new ComboBoxItem { Content = "跟随当前活动账户", Tag = string.Empty };
        InstanceAccountComboBox.Items.Add(defaultItem);
        ComboBoxItem selected = defaultItem;
        try
        {
            var accounts = await _accountService.GetAccountsAsync(LauncherSettings.MicrosoftOAuthClientId);
            foreach (var acc in accounts.Where(a => !a.NeedsVerification))
            {
                var item = new ComboBoxItem { Content = acc.PlayerName, Tag = acc.PlayerUuid };
                InstanceAccountComboBox.Items.Add(item);
                if (!string.IsNullOrWhiteSpace(_profile.MinecraftAccountUuid) &&
                    string.Equals(acc.PlayerUuid, _profile.MinecraftAccountUuid, StringComparison.OrdinalIgnoreCase))
                {
                    selected = item;
                }
            }
        }
        catch
        {
        }

        InstanceAccountComboBox.SelectedItem = selected;
    }

    private void UseGlobalSettingsToggle_Toggled(object sender, RoutedEventArgs e) => UpdateSettingsFieldState();

    private void AutoMemoryToggle_Toggled(object sender, RoutedEventArgs e) => UpdateSettingsFieldState();

    private void FullscreenToggle_Toggled(object sender, RoutedEventArgs e) => UpdateSettingsFieldState();

    private void UpdateSettingsFieldState()
    {
        var customEnabled = !UseGlobalSettingsToggle.IsOn;
        CustomLaunchFieldsPanel.Opacity = customEnabled ? 1.0 : 0.45;
        CustomLaunchFieldsPanel.IsHitTestVisible = customEnabled;
        SetControlsEnabledRecursive(CustomLaunchFieldsPanel, customEnabled);
        MinMemoryBox.IsEnabled = customEnabled && !AutoMemoryToggle.IsOn;
        MaxMemoryBox.IsEnabled = customEnabled && !AutoMemoryToggle.IsOn;
        WindowWidthBox.IsEnabled = customEnabled && !FullscreenToggle.IsOn;
        WindowHeightBox.IsEnabled = customEnabled && !FullscreenToggle.IsOn;
    }

    private static void SetControlsEnabledRecursive(DependencyObject root, bool isEnabled)
    {
        if (root is Control control)
        {
            control.IsEnabled = isEnabled;
            return;
        }

        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                SetControlsEnabledRecursive(child, isEnabled);
            }
        }
    }

    private async void BrowseInstanceJava_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                JavaPathBox.Text = file.Path;
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "选择 Java 失败", ex.Message);
        }
    }

    private void ClearInstanceJava_Click(object sender, RoutedEventArgs e) => JavaPathBox.Text = string.Empty;

    private void ApplyInstanceJvmPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string presetId }) return;
        var preset = JvmPresetCatalog.FindById(presetId);
        if (preset is null) return;
        CustomJvmArgsBox.Text = preset.Arguments;
        InstanceJvmPresetHintText.Text = $"已套用「{preset.Name}」：{preset.Description}";
        InstanceJvmPresetHintText.Visibility = Visibility.Visible;
    }

    private async void SaveInstanceSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var envVars = ParseEnvironmentVariables(CustomEnvVarsBox.Text);
            var accountUuid = (InstanceAccountComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var settings = new InstanceLaunchSettings(
                UseAutomaticMemory: AutoMemoryToggle.IsOn,
                MinMemoryMb: (int)Math.Round(double.IsNaN(MinMemoryBox.Value) ? 512 : MinMemoryBox.Value),
                MaxMemoryMb: (int)Math.Round(double.IsNaN(MaxMemoryBox.Value) ? 4096 : MaxMemoryBox.Value),
                JavaExecutablePath: string.IsNullOrWhiteSpace(JavaPathBox.Text) ? null : JavaPathBox.Text.Trim(),
                CustomJavaArguments: CustomJvmArgsBox.Text?.Trim() ?? string.Empty,
                CustomEnvironmentVariables: envVars,
                Fullscreen: FullscreenToggle.IsOn,
                WindowWidth: (int)Math.Round(double.IsNaN(WindowWidthBox.Value) ? 854 : WindowWidthBox.Value),
                WindowHeight: (int)Math.Round(double.IsNaN(WindowHeightBox.Value) ? 480 : WindowHeightBox.Value),
                UseGlobalSettings: UseGlobalSettingsToggle.IsOn,
                MinecraftAccountUuid: string.IsNullOrWhiteSpace(accountUuid) ? null : accountUuid,
                PreLaunchCommand: PreLaunchCommandBox.Text?.Trim() ?? string.Empty,
                PostExitCommand: PostExitCommandBox.Text?.Trim() ?? string.Empty);

            _profile = await _launcherService.SaveInstanceLaunchSettingsAsync(_profile.Id, settings);
            ShowInfoBar(InfoBarSeverity.Success, "实例启动设置已保存", "下次启动时立即生效。");
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, "保存设置失败", exception.Message);
        }
    }

    private async void ExportLaunchTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileSavePicker(windowId);
            picker.FileTypeChoices.Add("Sakana 启动设置模板", [".sakanlaunch"]);
            picker.SuggestedFileName = $"{_profile.Name}-launch";
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var preset = new InstanceLaunchSettingsPreset(
                SchemaVersion: InstanceLaunchSettingsPreset.CurrentSchemaVersion,
                UseAutomaticMemory: AutoMemoryToggle.IsOn,
                MinMemoryMb: (int)Math.Round(double.IsNaN(MinMemoryBox.Value) ? 512 : MinMemoryBox.Value),
                MaxMemoryMb: (int)Math.Round(double.IsNaN(MaxMemoryBox.Value) ? 4096 : MaxMemoryBox.Value),
                CustomJavaArguments: CustomJvmArgsBox.Text?.Trim() ?? string.Empty,
                Fullscreen: FullscreenToggle.IsOn,
                WindowWidth: (int)Math.Round(double.IsNaN(WindowWidthBox.Value) ? 854 : WindowWidthBox.Value),
                WindowHeight: (int)Math.Round(double.IsNaN(WindowHeightBox.Value) ? 480 : WindowHeightBox.Value));
            await File.WriteAllTextAsync(file.Path, JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true }));
            ShowInfoBar(InfoBarSeverity.Success, "启动模板已导出", Path.GetFileName(file.Path));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导出模板失败", ex.Message);
        }
    }

    private async void ImportLaunchTemplate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".sakanlaunch");
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var json = await File.ReadAllTextAsync(file.Path);
            var preset = JsonSerializer.Deserialize<InstanceLaunchSettingsPreset>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("模板文件无效。");

            UseGlobalSettingsToggle.IsOn = false;
            AutoMemoryToggle.IsOn = preset.UseAutomaticMemory;
            MinMemoryBox.Value = preset.MinMemoryMb;
            MaxMemoryBox.Value = preset.MaxMemoryMb;
            CustomJvmArgsBox.Text = preset.CustomJavaArguments ?? string.Empty;
            FullscreenToggle.IsOn = preset.Fullscreen;
            WindowWidthBox.Value = preset.WindowWidth;
            WindowHeightBox.Value = preset.WindowHeight;
            UpdateSettingsFieldState();
            ShowInfoBar(InfoBarSeverity.Informational, "已载入模板", "请检查参数后点击「保存设置」生效。");
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导入模板失败", ex.Message);
        }
    }

    private static string FormatEnvironmentVariables(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return string.Empty;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return dict is null ? string.Empty : string.Join(Environment.NewLine, dict.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static Dictionary<string, string> ParseEnvironmentVariables(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return result;
        foreach (var line in raw.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Length > 0) result[key] = value;
        }

        return result;
    }

    private void ShowInfoBar(InfoBarSeverity severity, string title, string message)
    {
        DetailInfoBar.Severity = severity;
        AppLanguageService.SetInfoBarText(DetailInfoBar, title, message);
        DetailInfoBar.IsOpen = true;
    }
}

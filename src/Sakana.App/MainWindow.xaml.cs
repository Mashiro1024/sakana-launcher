using Sakana.Application;
using Sakana.App.Pages;
using Sakana.App.Services;
using Sakana.Domain;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace Sakana.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _downloadsPreviewHoverTimer;
    private readonly WindowsTrayIconService _trayIconService;
    private object? _currentNavigationParameter;
    private bool _suppressNavSelection;
    private bool _hasNavigated;
    private bool _allowCloseImmediately;
    private bool _confirmingExit;
    private bool _showingCrashDialog;
    private bool _isHiddenInTray;
    private Func<string>? _trayTooltip;
    private string? _lastLoadedAvatarUuid;
    private int _accountFooterGeneration;
    private Guid? _trayQuickLaunchProfileId;
    private LibraryPage? _classicObservedLibrary;
    private SettingsPage? _classicObservedSettings;
    private InstanceDetailPage? _classicObservedDetail;

    public MainWindow(ThemePreference theme)
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _downloadsPreviewHoverTimer = _dispatcherQueue.CreateTimer();
        _downloadsPreviewHoverTimer.IsRepeating = false;
        _downloadsPreviewHoverTimer.Tick += DownloadsPreviewHoverTimer_Tick;
        InitializeComponent();
        DownloadsPreviewFlyout.OverlayInputPassThroughElement = RootGrid;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _trayIconService = new WindowsTrayIconService(hwnd, iconPath)
        {
            IsWindowHiddenInTray = () => _isHiddenInTray
        };
        _trayIconService.RestoreRequested += () => _dispatcherQueue.TryEnqueue(RestoreFromTray);
        _trayIconService.HideToTrayRequested += () => _dispatcherQueue.TryEnqueue(() => MinimizeToTray());
        _trayIconService.QuickLaunchRequested += () => _dispatcherQueue.TryEnqueue(() => _ = QuickLaunchFromTrayAsync());
        _trayIconService.ExitRequested += () => _dispatcherQueue.TryEnqueue(() => _ = RequestGracefulExitAsync());
        _trayIconService.Show("Sakana Launcher");
        _ = RefreshTrayQuickLaunchTargetAsync();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.PreferredMinimumWidth = 900;
            overlapped.PreferredMinimumHeight = 620;
        }

        RestoreWindowBounds();
        AppWindow.Closing += AppWindow_Closing;

        RootGrid.RequestedTheme = ToElementTheme(theme);
        ApplyCaptionButtonColors(classic: false);
        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        App.CurrentApp.NavigationRequested += OnNavigationRequested;
        App.CurrentApp.ThemeChanged += OnThemeChanged;
        App.CurrentApp.FontChanged += OnFontChanged;
        App.CurrentApp.LanguageChanged += OnLanguageChanged;
        App.CurrentApp.LayoutChanged += OnLayoutChanged;
        App.CurrentApp.AccountStateChanged += OnAccountStateChanged;
        App.CurrentApp.LauncherService.DownloadTaskChanged += OnDownloadTaskChanged;
        App.CurrentApp.LauncherService.GameProcessStatusChanged += OnGameProcessStatusChanged;
        App.CurrentApp.PlayerAvatarService.AvatarUpdated += OnAvatarUpdated;
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;

        UpdateDownloadsBadge();
        ClassicShell.DestinationRequested += ShowPage;
        ClassicShell.CommandRequested += OnClassicCommand;
        if (App.CurrentApp.IsClassicLayout)
        {
            // Collapse Modern shell before its first layout pass so Classic resources never stick to NavView.
            NavView.Visibility = AppTitleBar.Visibility = Visibility.Collapsed;
            RootGrid.Loaded += LoadInitialClassicLayout;
        }
        else
        {
            ShowPage("home", parameter: null);
        }
        _ = RefreshAccountFooterAsync();
    }

    private void LoadInitialClassicLayout(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= LoadInitialClassicLayout;
        // Change the custom title bar and move the frame after the window has a XamlRoot.
        OnLayoutChanged(true);
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) CloseDownloadsPreview();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        CloseDownloadsPreview();
        _downloadsPreviewHoverTimer.Tick -= DownloadsPreviewHoverTimer_Tick;
        Activated -= MainWindow_Activated;
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
        App.CurrentApp.NavigationRequested -= OnNavigationRequested;
        App.CurrentApp.ThemeChanged -= OnThemeChanged;
        App.CurrentApp.FontChanged -= OnFontChanged;
        App.CurrentApp.LanguageChanged -= OnLanguageChanged;
        App.CurrentApp.LayoutChanged -= OnLayoutChanged;
        App.CurrentApp.AccountStateChanged -= OnAccountStateChanged;
        App.CurrentApp.LauncherService.DownloadTaskChanged -= OnDownloadTaskChanged;
        App.CurrentApp.LauncherService.GameProcessStatusChanged -= OnGameProcessStatusChanged;
        App.CurrentApp.PlayerAvatarService.AvatarUpdated -= OnAvatarUpdated;
        TrackClassicLibrary(null);
        TrackClassicLocation(null, null);
        _trayIconService.Dispose();
        SaveWindowBounds();
    }

    private void OnAccountStateChanged(IReadOnlyList<MinecraftAccountInfo> accounts)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            _lastLoadedAvatarUuid = null;
            _ = RefreshAccountFooterAsync(accounts);
        });
    }

    private void OnAvatarUpdated(string playerUuid)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            _lastLoadedAvatarUuid = null;
            _ = RefreshAccountFooterAsync();
        });
    }

    private void MinimizeToTray(string? gameVersion = null)
    {
        CloseDownloadsPreview();
        _isHiddenInTray = true;
        _trayTooltip = gameVersion is null
            ? () => AppLanguageService.T("Sakana Launcher · 已在后台运行")
            : () => AppLanguageService.Format("Sakana Launcher · Minecraft {0} 运行中", gameVersion);
        _trayIconService.Show(_trayTooltip());
        AppWindow.Hide();
    }

    private void RestoreFromTray()
    {
        _isHiddenInTray = false;
        _trayTooltip = null;
        _trayIconService.Show("Sakana Launcher");
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter overlapped &&
            overlapped.State == OverlappedPresenterState.Minimized)
        {
            overlapped.Restore();
        }

        _trayIconService.BringWindowToForeground();
    }

    private async Task RefreshTrayQuickLaunchTargetAsync()
    {
        try
        {
            var profiles = await App.CurrentApp.LauncherService.ListProfilesAsync();
            var history = await App.CurrentApp.LauncherService.GetLaunchHistoryAsync(5);
            InstanceProfile? target = null;
            foreach (var h in history)
            {
                target = profiles.FirstOrDefault(p => p.Id == h.InstanceId && p.State == InstanceProfileState.Installed);
                if (target is not null) break;
            }

            target ??= profiles.FirstOrDefault(p => p.State == InstanceProfileState.Installed);
            _trayQuickLaunchProfileId = target?.Id;
            _trayIconService.QuickLaunchLabel = target?.Name;
        }
        catch
        {
        }
    }

    private async Task QuickLaunchFromTrayAsync()
    {
        if (_trayQuickLaunchProfileId is not Guid profileId)
        {
            RestoreFromTray();
            return;
        }

        try
        {
            var profiles = await App.CurrentApp.LauncherService.ListProfilesAsync();
            var profile = profiles.FirstOrDefault(p => p.Id == profileId && p.State == InstanceProfileState.Installed);
            if (profile is null)
            {
                RestoreFromTray();
                return;
            }

            var session = await App.CurrentApp.MinecraftAccountService.GetSessionForAccountAsync(
                LauncherSettings.MicrosoftOAuthClientId,
                profile.MinecraftAccountUuid);
            if (session is null)
            {
                RestoreFromTray();
                OnNavigationRequested("accounts", null);
                return;
            }

            await App.CurrentApp.LauncherService.LaunchGameAsync(profile.Id, session,
                confirmMemory: LaunchMemoryDialogs.CreateConfirmation(() =>
                {
                    RestoreFromTray();
                    return RootGrid.XamlRoot;
                }));
        }
        catch (LaunchMemoryDeclinedException)
        {
        }
        catch
        {
            RestoreFromTray();
        }
    }

    private void RestoreWindowBounds()
    {
        var prefs = UiPreferencesStore.Load(App.CurrentApp.LauncherService.DataDirectory);
        var width = prefs.WindowWidth is >= 900 and <= 3840 ? prefs.WindowWidth.Value : 1360;
        var height = prefs.WindowHeight is >= 620 and <= 2160 ? prefs.WindowHeight.Value : 860;
        AppWindow.Resize(new SizeInt32(width, height));

        if (prefs.WindowX is int x and >= -10000 and <= 16000 &&
            prefs.WindowY is int y and >= -6000 and <= 10000)
        {
            var area = DisplayArea.GetFromPoint(new PointInt32(x + 80, y + 80), DisplayAreaFallback.Primary);
            if (area is not null)
            {
                var clampedX = Math.Clamp(x, area.WorkArea.X, Math.Max(area.WorkArea.X, area.WorkArea.X + area.WorkArea.Width - 200));
                var clampedY = Math.Clamp(y, area.WorkArea.Y, Math.Max(area.WorkArea.Y, area.WorkArea.Y + area.WorkArea.Height - 120));
                AppWindow.Move(new PointInt32(clampedX, clampedY));
            }
        }
    }

    private void SaveWindowBounds()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter overlapped &&
                overlapped.State != OverlappedPresenterState.Restored)
            {
                return;
            }

            var size = AppWindow.Size;
            var pos = AppWindow.Position;
            if (size.Width < 900 || size.Height < 620)
            {
                return;
            }

            var dataDir = App.CurrentApp.LauncherService.DataDirectory;
            var current = UiPreferencesStore.Load(dataDir);
            UiPreferencesStore.Save(dataDir, current with
            {
                WindowWidth = size.Width,
                WindowHeight = size.Height,
                WindowX = pos.X,
                WindowY = pos.Y
            });
        }
        catch
        {
            // Ignore transient window metric errors during exit.
        }
    }

    internal void CloseForUpdate()
    {
        _allowCloseImmediately = true;
        SaveWindowBounds();
        Close();
    }

    private async Task RequestGracefulExitAsync()
    {
        if (_allowCloseImmediately)
        {
            SaveWindowBounds();
            Close();
            return;
        }

        var runningDownloads = App.CurrentApp.LauncherService
            .GetDownloadTasks()
            .Count(task => task.State == LauncherDownloadTaskState.Running);
        if (runningDownloads == 0)
        {
            _allowCloseImmediately = true;
            SaveWindowBounds();
            Close();
            return;
        }

        await ConfirmAndCloseIfDownloadingAsync(runningDownloads);
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowCloseImmediately)
        {
            SaveWindowBounds();
            return;
        }

        var runningDownloads = App.CurrentApp.LauncherService
            .GetDownloadTasks()
            .Count(task => task.State == LauncherDownloadTaskState.Running);
        if (runningDownloads == 0)
        {
            SaveWindowBounds();
            return;
        }

        args.Cancel = true;
        await ConfirmAndCloseIfDownloadingAsync(runningDownloads);
    }

    private async Task ConfirmAndCloseIfDownloadingAsync(int runningDownloads)
    {
        if (_confirmingExit)
        {
            return;
        }

        _confirmingExit = true;
        try
        {
            if (_isHiddenInTray)
            {
                RestoreFromTray();
            }

            if (RootGrid.XamlRoot is null)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "仍有下载任务正在进行",
                Content = AppLanguageService.Format("当前有 {0} 个下载或安装任务正在运行。现在退出 Sakana Launcher 将中断这些任务，确定要退出吗？", runningDownloads),
                PrimaryButtonText = "中断并退出",
                CloseButtonText = "继续下载",
                DefaultButton = ContentDialogButton.Close
            };

            if (await DialogHelper.ShowSafeAsync(dialog, RootGrid.XamlRoot, waitIfBusy: true) == ContentDialogResult.Primary)
            {
                _allowCloseImmediately = true;
                SaveWindowBounds();
                Close();
            }
        }
        catch
        {
        }
        finally
        {
            _confirmingExit = false;
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private void TitleBar_BackRequested(TitleBar sender, object args) => TryNavigateBack();

    private bool TryNavigateBack()
    {
        var classic = App.CurrentApp.IsClassicLayout;
        if ((!classic && !NavFrame.CanGoBack) || !CanNavigateWindow()) return false;
        if (NavFrame.Content is SettingsPage settings &&
            (classic ? settings.TryMoveClassicSection(backward: true) : settings.TryGoBackWithinPage()))
        {
            return true;
        }
        if (!NavFrame.CanGoBack) return false;

        NavigationTransitionInfo transition = !classic && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled
            ? new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromLeft }
            : new SuppressNavigationTransitionInfo();
        NavFrame.GoBack(transition);
        return true;
    }

    private bool CanNavigateWindow() => RootGrid.XamlRoot is { } root &&
        !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog);

    private void NavFrame_Navigated(object sender, NavigationEventArgs e)
    {
        CloseDownloadsPreview();
        TrackClassicLibrary(null);
        TrackClassicLocation(null, null);
        if (_hasNavigated && (e.NavigationMode is NavigationMode.New or NavigationMode.Back or NavigationMode.Forward))
        {
            InteractionSounds.PlayNavigation(backward: e.NavigationMode == NavigationMode.Back);
        }
        _hasNavigated = true;

        _currentNavigationParameter = e.Parameter switch
        {
            DiscoverPage.HistoryEntry entry => entry.Args,
            LibraryPage.HistoryEntry => null,
            _ => e.Parameter
        };
        SyncNavigationSelectionForPageType(e.SourcePageType);
        if (e.SourcePageType == typeof(LogsPage))
        {
            LogsCrashBadge.Visibility = Visibility.Collapsed;
        }

        if (NavFrame.Content is DependencyObject page)
        {
            var customFont = !string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal);
            var customLang = !string.Equals(AppLanguageService.CurrentLanguageId, AppLocalizationCatalog.SimplifiedChineseId, StringComparison.Ordinal);
            if (customFont) AppFontService.ApplyToElementTree(page);
            if (customLang) AppLanguageService.ApplyToElementTree(page);

            if ((customFont || customLang) && page is FrameworkElement fe)
            {
                RoutedEventHandler? onLoaded = null;
                onLoaded = (_, _) =>
                {
                    fe.Loaded -= onLoaded;
                    if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
                    {
                        AppFontService.ApplyToElementTree(fe);
                    }

                    if (!string.Equals(AppLanguageService.CurrentLanguageId, AppLocalizationCatalog.SimplifiedChineseId, StringComparison.Ordinal))
                    {
                        AppLanguageService.ApplyToElementTree(fe);
                    }
                };
                fe.Loaded += onLoaded;
            }
        }
    }

    private void SyncNavigationSelectionForPageType(Type pageType)
    {
        var destination = pageType switch
        {
            var t when t == typeof(HomePage) => "home",
            var t when t == typeof(LibraryPage) => "library",
            var t when t == typeof(InstanceDetailPage) => "library",
            var t when t == typeof(DiscoverPage) => "discover",
            var t when t == typeof(SkinsPage) => "skins",
            var t when t == typeof(DownloadsPage) => "downloads",
            var t when t == typeof(LogsPage) => "logs",
            var t when t == typeof(ScreenshotsPage) => "screenshots",
            var t when t == typeof(AccountsPage) => "accounts",
            var t when t == typeof(SettingsPage) => "settings",
            _ => null
        };

        if (destination is null)
        {
            return;
        }

        if (App.CurrentApp.IsClassicLayout)
        {
            var detail = NavFrame.Content as InstanceDetailPage;
            var settings = NavFrame.Content as SettingsPage;
            TrackClassicLocation(settings, detail);
            var history = _currentNavigationParameter as ClassicSettingsHistory;
            var group = _currentNavigationParameter as ClassicLibraryNavArgs ??
                (_currentNavigationParameter as InstanceDetailNavArgs)?.ClassicParent;
            ClassicShell.UpdateNavigation(detail is null ? destination : "instance-detail", group?.GroupName, history,
                detail?.ClassicInstanceName, NavFrame.CanGoBack || history?.CanGoBack == true,
                NavFrame.CanGoForward || history?.CanGoForward == true);
            if (NavFrame.Content is LibraryPage library)
            {
                TrackClassicLibrary(library);
                UpdateClassicLibrary(library, refreshGroups: false);
            }
            else if (detail is not null)
            {
                ClassicShell.SetDetailLaunchState(detail.CanClassicLaunch);
            }
            return;
        }

        _suppressNavSelection = true;
        try
        {
            if (destination == "settings")
            {
                NavView.SelectedItem = NavView.SettingsItem;
            }
            else
            {
                var item = NavView.MenuItems
                    .OfType<NavigationViewItem>()
                    .FirstOrDefault(menuItem => string.Equals(menuItem.Tag?.ToString(), destination, StringComparison.Ordinal));
                if (item is not null && !ReferenceEquals(NavView.SelectedItem, item))
                {
                    NavView.SelectedItem = item;
                }
            }
        }
        finally
        {
            _suppressNavSelection = false;
        }
    }

    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        UpdatePaneFooterLayout(NavView.IsPaneOpen);
        UpdateAccountFooterAutomationName();
        if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
        {
            AppFontService.ApplyToElementTree(RootGrid);
        }

        if (!string.Equals(AppLanguageService.CurrentLanguageId, AppLocalizationCatalog.SimplifiedChineseId, StringComparison.Ordinal))
        {
            AppLanguageService.ApplyToElementTree(RootGrid);
        }
    }

    private void NavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        CloseDownloadsPreview();
        UpdatePaneFooterLayout(sender.IsPaneOpen);
    }

    private void NavView_PaneOpening(NavigationView sender, object args)
    {
        CloseDownloadsPreview();
        UpdatePaneFooterLayout(isPaneOpen: true);
    }

    private void NavView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        CloseDownloadsPreview();
        UpdatePaneFooterLayout(isPaneOpen: false);
    }

    private void UpdatePaneFooterLayout(bool isPaneOpen)
    {
        // WinUI left-aligns the footer presenter in compact mode, so give it the full rail width.
        // The avatar keeps the same position while the pane reveals or clips the account details.
        AccountFooterHost.Width = isPaneOpen ? double.NaN : NavView.CompactPaneLength;
        AccountFooterMeta.Opacity = isPaneOpen ? 1 : 0;
    }

    private void UpdateAccountFooterAutomationName() =>
        AutomationProperties.SetName(AccountFooterButton, AppLanguageService.T("查看或切换 Minecraft 账户"));

    private void AccountFooter_Click(object sender, RoutedEventArgs e)
    {
        OnNavigationRequested("accounts", null);
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            if (NavFrame.Content is SettingsPage settingsPage)
            {
                settingsPage.ReturnToHome();
            }
            return;
        }

        if (args.InvokedItemContainer is NavigationViewItem { Tag: "library" } &&
            NavFrame.CurrentSourcePageType == typeof(InstanceDetailPage))
        {
            ShowPage("library", parameter: null);
        }
    }

    private void DownloadsNavigationItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        _downloadsPreviewHoverTimer.Stop();
        if (e.GetCurrentPoint(DownloadsNavigationItem).Properties.IsLeftButtonPressed ||
            DownloadsPreviewFlyout.IsOpen || NavFrame.CurrentSourcePageType == typeof(DownloadsPage)) return;

        _downloadsPreviewHoverTimer.Interval = TimeSpan.FromMilliseconds(350);
        _downloadsPreviewHoverTimer.Start();
    }

    private void DownloadsPreview_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) _downloadsPreviewHoverTimer.Stop();
    }

    private void DownloadsPreviewArea_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        _downloadsPreviewHoverTimer.Stop();
        if (!DownloadsPreviewFlyout.IsOpen) return;

        // Give the pointer time to cross the gap between the sidebar and the preview.
        _downloadsPreviewHoverTimer.Interval = TimeSpan.FromMilliseconds(240);
        _downloadsPreviewHoverTimer.Start();
    }

    private void DownloadsPreviewFlyout_Closed(object sender, object e) => _downloadsPreviewHoverTimer.Stop();

    private void DownloadsNavigationItem_Unloaded(object sender, RoutedEventArgs e) => CloseDownloadsPreview();

    private void DownloadsPreviewHoverTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (DownloadsPreviewFlyout.IsOpen)
        {
            DownloadsPreviewFlyout.Hide();
            return;
        }

        if (App.CurrentApp.IsClassicLayout || !DownloadsNavigationItem.IsLoaded ||
            NavFrame.CurrentSourcePageType == typeof(DownloadsPage) || !CanNavigateWindow()) return;

        DownloadsPreviewFlyout.ShowAt(DownloadsNavigationItem);
    }

    private void CloseDownloadsPreview()
    {
        _downloadsPreviewHoverTimer.Stop();
        if (DownloadsPreviewFlyout?.IsOpen == true) DownloadsPreviewFlyout.Hide();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavSelection || App.CurrentApp.IsClassicLayout)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            ShowPage("settings", parameter: null);
        }
        else if (args.SelectedItem is NavigationViewItem item)
        {
            ShowPage(item.Tag?.ToString() ?? "home", parameter: null);
        }
    }

    private void OnNavigationRequested(string destination, object? parameter)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (App.CurrentApp.IsClassicLayout)
            {
                ShowPage(destination, parameter);
                return;
            }

            if (string.Equals(destination, "instance-detail", StringComparison.Ordinal))
            {
                ShowPage(destination, parameter);
                return;
            }

            if (string.Equals(destination, "settings", StringComparison.Ordinal))
            {
                _suppressNavSelection = true;
                NavView.SelectedItem = NavView.SettingsItem;
                _suppressNavSelection = false;
                ShowPage("settings", parameter);
                return;
            }

            var item = NavView.MenuItems
                .OfType<NavigationViewItem>()
                .FirstOrDefault(menuItem => string.Equals(menuItem.Tag?.ToString(), destination, StringComparison.Ordinal));

            if (item is not null)
            {
                _suppressNavSelection = true;
                NavView.SelectedItem = item;
                _suppressNavSelection = false;
                ShowPage(destination, parameter);
            }
        });
    }

    private void OnThemeChanged(ThemePreference theme) => RootGrid.RequestedTheme = ToElementTheme(theme);

    private void OnFontChanged(string fontId)
    {
        _dispatcherQueue.TryEnqueue(() => AppFontService.ApplyToElementTree(RootGrid, fontId));
    }

    private void OnLanguageChanged(string languageId)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            AppLanguageService.ApplyToElementTree(RootGrid, languageId);
            if (App.CurrentApp.IsClassicLayout)
            {
                ClassicShell.RefreshLanguage();
                if (NavFrame.CurrentSourcePageType is { } pageType)
                    SyncNavigationSelectionForPageType(pageType);
            }
            if (NavFrame.Content is LibraryPage library) library.RefreshModernLibraryLanguage();
            UpdateAccountFooterAutomationName();
            if (_trayTooltip is not null)
            {
                _trayIconService.UpdateTooltip(_trayTooltip());
            }
            if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
            {
                AppFontService.ApplyToElementTree(RootGrid);
            }

            _ = RefreshAccountFooterAsync();
        });
    }

    private void ShowPage(string destination, object? parameter)
    {
        var classic = App.CurrentApp.IsClassicLayout;
        if (classic && destination == "home") destination = "library";
        if (classic && destination == "settings" && NavFrame.Content is SettingsPage settings && settings.ClassicHistory is not null)
        {
            settings.OpenClassicSection(parameter as string);
            return;
        }
        if (!classic && destination == "settings" && NavFrame.Content is SettingsPage modernSettings && modernSettings.ClassicHistory is null)
        {
            if (parameter is string targetSection && !string.IsNullOrWhiteSpace(targetSection))
            {
                modernSettings.NavigateToSection(targetSection);
            }
            else
            {
                modernSettings.ReturnToHome();
            }
            return;
        }
        if (classic && destination == "instance-detail" && parameter is InstanceDetailNavArgs detail && NavFrame.Content is LibraryPage)
            parameter = detail with { ClassicParent = _currentNavigationParameter as ClassicLibraryNavArgs };
        var pageType = destination switch
        {
            "home" => typeof(HomePage),
            "library" => typeof(LibraryPage),
            "instance-detail" => typeof(InstanceDetailPage),
            "discover" => typeof(DiscoverPage),
            "skins" => typeof(SkinsPage),
            "downloads" => typeof(DownloadsPage),
            "logs" => typeof(LogsPage),
            "screenshots" => typeof(ScreenshotsPage),
            "accounts" => typeof(AccountsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(HomePage)
        };

        var classicLocation = classic && destination == "library"
            ? parameter as ClassicLibraryNavArgs ?? new ClassicLibraryNavArgs(null) { PendingAction = parameter as string }
            : null;
        if (NavFrame.CurrentSourcePageType == pageType &&
            (classicLocation is null
                ? Equals(_currentNavigationParameter, parameter)
                : classicLocation.PendingAction is null &&
                  (_currentNavigationParameter as ClassicLibraryNavArgs)?.GroupName == classicLocation.GroupName))
        {
            return;
        }

        NavigationTransitionInfo transition = classic
            ? new SuppressNavigationTransitionInfo()
            : pageType == typeof(InstanceDetailPage)
            ? new DrillInNavigationTransitionInfo()
            : new EntranceNavigationTransitionInfo();
        var frameParameter = destination switch
        {
            "discover" => new DiscoverPage.HistoryEntry(parameter as DiscoverNavArgs),
            "settings" when classic => new ClassicSettingsHistory(parameter as string),
            "library" when classicLocation is not null => classicLocation with { },
            "library" => new LibraryPage.HistoryEntry(parameter as string),
            _ => parameter
        };
        var previousSettings = _currentNavigationParameter as ClassicSettingsHistory;
        if (NavFrame.Navigate(pageType, frameParameter, transition)) previousSettings?.ClearForward();
    }

    private void OnLayoutChanged(bool classic) => _dispatcherQueue.TryEnqueue(() =>
    {
        if (App.CurrentApp.IsClassicLayout != classic) return;
        ApplyLayout(classic);
        ShowPage(classic ? "library" : "settings", classic ? null : "appearance");
    });

    private void ApplyLayout(bool classic)
    {
        TrackClassicLibrary(null);
        TrackClassicLocation(null, null);
        CloseDownloadsPreview();
        NavFrame.Content = null;
        NavFrame.BackStack.Clear();
        NavFrame.ForwardStack.Clear();
        _currentNavigationParameter = null;
        _hasNavigated = false;
        NavView.Visibility = AppTitleBar.Visibility = classic ? Visibility.Collapsed : Visibility.Visible;
        ClassicShell.Visibility = classic ? Visibility.Visible : Visibility.Collapsed;
        var target = classic ? ClassicShell.ContentHost : ModernFrameHost;
        if (!target.Children.Contains(NavFrame))
        {
            // A collapsed shell can still own the frame even when its visual parent is unavailable.
            var previousHost = classic ? ModernFrameHost : ClassicShell.ContentHost;
            previousHost.Children.Remove(NavFrame);
            target.Children.Add(NavFrame);
        }
        SetTitleBar(classic ? ClassicShell.DragRegion : AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = classic ? TitleBarHeightOption.Standard : TitleBarHeightOption.Tall;
        ApplyCaptionButtonColors(classic);
        if (classic)
        {
            ClassicShell.RefreshLanguage();
        }
        else
        {
            // Refresh the modern resources, then let the shell inherit future theme changes from RootGrid.
            var flipTheme = RootGrid.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            NavView.RequestedTheme = flipTheme;
            NavView.ClearValue(FrameworkElement.RequestedThemeProperty);
            AppTitleBar.RequestedTheme = flipTheme;
            AppTitleBar.ClearValue(FrameworkElement.RequestedThemeProperty);
        }
    }

    private void ApplyCaptionButtonColors(bool classic)
    {
        var titleBar = AppWindow.TitleBar;
        var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var useClassicColors = classic && !highContrast;
        var useModernColors = !classic && !highContrast;
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;

        // A null background can restore the system's opaque fill after switching layouts.
        Windows.UI.Color? modernBackground = useModernColors ? Microsoft.UI.Colors.Transparent : null;
        titleBar.ButtonBackgroundColor = useClassicColors ? Windows.UI.Color.FromArgb(255, 0, 0, 128) : modernBackground;
        titleBar.ButtonInactiveBackgroundColor = modernBackground;
        titleBar.ButtonForegroundColor = useClassicColors || (useModernColors && dark) ? Microsoft.UI.Colors.White
            : useModernColors ? Microsoft.UI.Colors.Black : null;
        var inactiveGray = dark ? (byte)166 : (byte)95;
        titleBar.ButtonInactiveForegroundColor = useModernColors
            ? Windows.UI.Color.FromArgb(255, inactiveGray, inactiveGray, inactiveGray) : null;
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args) => _dispatcherQueue.TryEnqueue(() =>
    {
        if (RootGrid.IsLoaded) ApplyCaptionButtonColors(ClassicShell.Visibility == Visibility.Visible);
    });

    private void UpdateClassicLibrary(LibraryPage library, bool refreshGroups)
    {
        if (!App.CurrentApp.IsClassicLayout || !ReferenceEquals(NavFrame.Content, library)) return;
        if (refreshGroups) ClassicShell.SetGroups(library.ViewModel.GetGroupNames());
        ClassicShell.SetInstanceState(library.ClassicVisibleCount, library.ClassicSelectedProfile is { IsTransientImport: false },
            library.ClassicStatus, library.ClassicIcons);
    }

    private void TrackClassicLibrary(LibraryPage? library)
    {
        if (_classicObservedLibrary is not null)
            _classicObservedLibrary.ClassicLibraryChanged -= UpdateClassicLibrary;
        _classicObservedLibrary = library;
        if (library is not null)
            library.ClassicLibraryChanged += UpdateClassicLibrary;
    }

    private void TrackClassicLocation(SettingsPage? settings, InstanceDetailPage? detail)
    {
        if (!ReferenceEquals(_classicObservedSettings, settings))
        {
            if (_classicObservedSettings is not null) _classicObservedSettings.ClassicSectionChanged -= OnClassicSectionChanged;
            _classicObservedSettings = settings;
            if (settings is not null) settings.ClassicSectionChanged += OnClassicSectionChanged;
        }
        if (!ReferenceEquals(_classicObservedDetail, detail))
        {
            if (_classicObservedDetail is not null) _classicObservedDetail.ClassicInstanceNameChanged -= OnClassicInstanceNameChanged;
            _classicObservedDetail = detail;
            if (detail is not null) detail.ClassicInstanceNameChanged += OnClassicInstanceNameChanged;
        }
    }

    private void OnClassicSectionChanged(SettingsPage page, bool newEntry)
    {
        if (!App.CurrentApp.IsClassicLayout || !ReferenceEquals(NavFrame.Content, page)) return;
        if (newEntry) NavFrame.ForwardStack.Clear();
        SyncNavigationSelectionForPageType(typeof(SettingsPage));
    }

    private void OnClassicInstanceNameChanged(InstanceDetailPage page)
    {
        if (App.CurrentApp.IsClassicLayout && ReferenceEquals(NavFrame.Content, page))
            SyncNavigationSelectionForPageType(typeof(InstanceDetailPage));
    }

    private void NavigateClassicUp()
    {
        if (!CanNavigateWindow()) return;
        switch (NavFrame.Content)
        {
            case SettingsPage settings when settings.ClassicHistory?.ParentSection is { } parent:
                settings.OpenClassicSection(parent);
                break;
            case InstanceDetailPage:
                ShowPage("library", (_currentNavigationParameter as InstanceDetailNavArgs)?.ClassicParent);
                break;
            case LibraryPage when _currentNavigationParameter is ClassicLibraryNavArgs { GroupName: not null }:
                ShowPage("library", null);
                break;
        }
    }

    private void OnClassicCommand(string command)
    {
        var library = NavFrame.Content as LibraryPage;
        switch (command)
        {
            case "back": TryNavigateBack(); break;
            case "forward" when CanNavigateWindow():
                if (NavFrame.Content is SettingsPage settings && settings.TryMoveClassicSection(backward: false)) break;
                if (NavFrame.CanGoForward) NavFrame.GoForward();
                break;
            case "up": NavigateClassicUp(); break;
            case "modern": App.CurrentApp.SetClassicLayout(false); break;
            case "about": ShowPage("settings", "about"); break;
            case "settings": ShowPage("settings", null); break;
            case "downloads": ShowPage("downloads", null); break;
            case "new":
            case "import":
                if (library is not null) library.RunClassicCommand(command);
                else ShowPage("library", command);
                break;
            case "launch" when NavFrame.Content is InstanceDetailPage detail:
                detail.RunClassicLaunch();
                break;
            default: library?.RunClassicCommand(command); break;
        }
    }

    private void OnDownloadTaskChanged(LauncherDownloadTask task)
    {
        _dispatcherQueue.TryEnqueue(UpdateDownloadsBadge);
    }

    private void UpdateDownloadsBadge()
    {
        var runningCount = App.CurrentApp.LauncherService
            .GetDownloadTasks()
            .Count(t => t.State == LauncherDownloadTaskState.Running);
        DownloadsBadge.Value = runningCount;
        DownloadsBadge.Visibility = runningCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGameProcessStatusChanged(MinecraftGameProcessStatus status)
    {
        _dispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (status.State == MinecraftGameProcessState.Running)
                {
                    await RefreshTrayQuickLaunchTargetAsync();
                    var settings = await App.CurrentApp.LauncherService.GetSettingsAsync();
                    if (settings.AfterLaunchBehavior == AfterLaunchBehavior.MinimizeToTray)
                    {
                        MinimizeToTray(status.VersionId);
                    }
                    else if (settings.AfterLaunchBehavior == AfterLaunchBehavior.MinimizeToTaskbar &&
                             AppWindow.Presenter is OverlappedPresenter overlapped)
                    {
                        overlapped.Minimize();
                    }
                }
                else if (status.State == MinecraftGameProcessState.Exited && status.ExitCode is int exitCode && exitCode != 0)
                {
                    if (NavFrame.CurrentSourcePageType != typeof(LogsPage))
                    {
                        LogsCrashBadge.Visibility = Visibility.Visible;
                    }

                    if (_isHiddenInTray)
                    {
                        RestoreFromTray();
                    }
                    else if (AppWindow.Presenter is OverlappedPresenter overlapped &&
                             overlapped.State == OverlappedPresenterState.Minimized)
                    {
                        overlapped.Restore();
                    }

                    await ShowCrashDiagnosisDialogAsync(status.InstanceId, exitCode);
                }
                else if (status.State == MinecraftGameProcessState.Exited && _isHiddenInTray)
                {
                    var remaining = App.CurrentApp.LauncherService.GetActiveGameProcesses().Count;
                    _trayTooltip = remaining > 0
                        ? () => AppLanguageService.Format("Sakana Launcher · {0} 个 Minecraft 运行中", remaining)
                        : () => AppLanguageService.T("Sakana Launcher · 双击打开主窗口");
                    _trayIconService.UpdateTooltip(_trayTooltip());
                }
            }
            catch
            {
                // Guard async void UI dispatcher callback from bringing down the app.
            }
        });
    }

    private async Task ShowCrashDiagnosisDialogAsync(Guid instanceId, int exitCode)
    {
        if (_showingCrashDialog || RootGrid.XamlRoot is null)
        {
            return;
        }

        _showingCrashDialog = true;
        try
        {
            var profiles = await App.CurrentApp.LauncherService.ListProfilesAsync();
            var profile = profiles.FirstOrDefault(p => p.Id == instanceId);
            var instanceName = profile?.Name ?? AppLanguageService.T("Minecraft 实例");

            var rawLogs = await App.CurrentApp.LauncherService.ReadInstanceGameOutputLogAsync(instanceId, 400);
            var formatted = MinecraftLogFormatter.FormatEntries(rawLogs, instanceName, rawMode: false);
            var diagnosis = MinecraftLogFormatter.Diagnose(formatted, exitCode, AppLanguageService.CurrentLanguageId);

            string? crashReportFileName = null;
            try
            {
                var reports = await App.CurrentApp.LauncherService.ListInstanceCrashReportsAsync(instanceId);
                var recentReport = reports.FirstOrDefault(r => (DateTimeOffset.UtcNow - r.CreatedAtUtc) <= TimeSpan.FromMinutes(3));
                crashReportFileName = recentReport?.FileName;
            }
            catch
            {
            }

            var summaryTitle = diagnosis?.Title ?? AppLanguageService.Format("游戏异常退出（退出代码 {0}）", exitCode);
            var summaryBody = diagnosis?.Summary ?? AppLanguageService.T("Minecraft 进程非正常终止。");
            var suggestion = diagnosis?.SuggestedAction ?? AppLanguageService.T("建议打开完整日志或实例崩溃报告目录查看详细异常堆栈。");
            var evidence = diagnosis?.EvidenceLine;

            var instanceDetail = $"Minecraft {profile?.VersionId ?? AppLanguageService.T("未知")}";
            if (profile is not null)
            {
                instanceDetail += $" / {profile.LoaderType}";
            }

            var summaryLines = new List<string>
            {
                AppLanguageService.Format("实例：{0}（{1}）", instanceName, instanceDetail),
                AppLanguageService.Format("退出代码：{0}", exitCode),
                AppLanguageService.Format("诊断结果：{0}", summaryTitle),
                AppLanguageService.Format("原因分析：{0}", summaryBody),
                AppLanguageService.Format("排查建议：{0}", suggestion)
            };
            if (!string.IsNullOrWhiteSpace(evidence)) summaryLines.Add(AppLanguageService.Format("关键报错：{0}", evidence));
            if (!string.IsNullOrWhiteSpace(crashReportFileName)) summaryLines.Add(AppLanguageService.Format("崩溃报告：{0}", crashReportFileName));
            var summaryClipboardText = string.Join(Environment.NewLine, summaryLines);

            var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
            content.Children.Add(new TextBlock
            {
                Text = AppLanguageService.Format("实例「{0}」异常退出（退出代码 {1}）", instanceName, exitCode),
                FontSize = 13,
                Foreground = ThemeBrushHelper.GetBrush(RootGrid, "SakanaMutedBrush")
            });
            content.Children.Add(new TextBlock
            {
                Text = summaryBody,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14
            });

            var adviceCard = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(RootGrid, "SakanaSurfaceRaisedBrush"),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "排查建议", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        new TextBlock { Text = suggestion, FontSize = 13, TextWrapping = TextWrapping.Wrap }
                    }
                }
            };
            content.Children.Add(adviceCard);

            if (!string.IsNullOrWhiteSpace(evidence))
            {
                content.Children.Add(new TextBox
                {
                    Header = "关键报错摘录",
                    Text = evidence,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 110,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas, Courier New"),
                    FontSize = 12
                });
            }

            if (!string.IsNullOrWhiteSpace(crashReportFileName))
            {
                content.Children.Add(new TextBlock
                {
                    Text = AppLanguageService.Format("已检测到最新崩溃报告：{0}", crashReportFileName),
                    FontSize = 12,
                    Foreground = ThemeBrushHelper.GetBrush(RootGrid, "SakanaMutedBrush")
                });
            }

            var copyButton = new Button { Content = "复制诊断摘要", HorizontalAlignment = HorizontalAlignment.Left };
            copyButton.Click += (_, _) =>
            {
                var pkg = new DataPackage();
                pkg.SetText(SensitiveDataRedactor.Redact(summaryClipboardText));
                Clipboard.SetContent(pkg);
                copyButton.Content = AppLanguageService.T("已复制摘要");
            };
            content.Children.Add(copyButton);

            var dialog = new ContentDialog
            {
                Title = summaryTitle,
                Content = content,
                PrimaryButtonText = "查看完整日志",
                SecondaryButtonText = "实例设置",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };

            var result = await DialogHelper.ShowSafeAsync(dialog, RootGrid.XamlRoot, waitIfBusy: true);
            if (result == ContentDialogResult.Primary)
            {
                OnNavigationRequested("logs", instanceId);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                OnNavigationRequested("instance-detail", new InstanceDetailNavArgs(instanceId, "settings"));
            }
        }
        catch
        {
            // Never crash the shell when showing a diagnostic popup.
        }
        finally
        {
            _showingCrashDialog = false;
        }
    }

    private async Task RefreshAccountFooterAsync(IReadOnlyList<MinecraftAccountInfo>? accounts = null)
    {
        var generation = ++_accountFooterGeneration;
        try
        {
            accounts ??= await App.CurrentApp.MinecraftAccountService.GetAccountsAsync(LauncherSettings.MicrosoftOAuthClientId);
            if (generation != _accountFooterGeneration)
            {
                return;
            }

            var active = accounts.FirstOrDefault(account => account.IsActive) ?? accounts.FirstOrDefault();
            if (active is null)
            {
                _lastLoadedAvatarUuid = null;
                AccountFooterAvatarImage.Source = null;
                AccountFooterAvatarImage.Visibility = Visibility.Collapsed;
                AccountFooterInitial.Visibility = Visibility.Visible;
                AccountFooterInitial.Text = "?";
                AccountFooterName.Text = AppLanguageService.T("未登录账户");
                AppLanguageService.SetText(AccountFooterStatus, "点击连接 Microsoft");
                AccountDotMuted.Visibility = Visibility.Visible;
                AccountDotReady.Visibility = Visibility.Collapsed;
                AccountDotWarning.Visibility = Visibility.Collapsed;
                return;
            }

            AccountFooterInitial.Text = string.IsNullOrWhiteSpace(active.PlayerName)
                ? "M"
                : active.PlayerName[..1].ToUpperInvariant();
            AccountFooterName.Text = active.PlayerName;
            if (active.NeedsVerification)
            {
                AppLanguageService.SetText(AccountFooterStatus, "需要重新验证");
                AccountDotMuted.Visibility = Visibility.Collapsed;
                AccountDotReady.Visibility = Visibility.Collapsed;
                AccountDotWarning.Visibility = Visibility.Visible;
            }
            else
            {
                AppLanguageService.SetText(AccountFooterStatus, "Microsoft 已就绪");
                AccountDotMuted.Visibility = Visibility.Collapsed;
                AccountDotReady.Visibility = Visibility.Visible;
                AccountDotWarning.Visibility = Visibility.Collapsed;
            }

            if (!string.Equals(_lastLoadedAvatarUuid, active.PlayerUuid, StringComparison.OrdinalIgnoreCase))
            {
                var targetUuid = active.PlayerUuid;
                var img = await App.CurrentApp.PlayerAvatarService.GetAvatarImageAsync(targetUuid, active.PlayerName);
                if (generation != _accountFooterGeneration)
                {
                    return;
                }

                if (img is not null)
                {
                    _lastLoadedAvatarUuid = targetUuid;
                    AccountFooterAvatarImage.Source = img;
                    AccountFooterAvatarImage.Visibility = Visibility.Visible;
                    AccountFooterInitial.Visibility = Visibility.Collapsed;
                }
                else
                {
                    AccountFooterAvatarImage.Source = null;
                    AccountFooterAvatarImage.Visibility = Visibility.Collapsed;
                    AccountFooterInitial.Visibility = Visibility.Visible;
                }
            }
        }
        catch
        {
            // Keep shell navigation resilient if credential store is temporarily unavailable.
        }
    }

    private static ElementTheme ToElementTheme(ThemePreference theme) => theme switch
    {
        ThemePreference.Light => ElementTheme.Light,
        ThemePreference.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };
}

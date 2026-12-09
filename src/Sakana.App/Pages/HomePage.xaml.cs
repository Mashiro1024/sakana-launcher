using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.App.Pages;

public sealed partial class HomePage : Page
{
    private readonly DispatcherQueue _dispatcherQueue;
    private bool _isUnloaded;

    public HomePage() : this(App.CurrentApp.LauncherService, App.CurrentApp.MinecraftAccountService)
    {
    }

    public HomePage(ILauncherService launcherService, IMinecraftAccountService accountService)
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        ViewModel = new HomeViewModel(launcherService, accountService, _dispatcherQueue);
        InitializeComponent();
        AppLanguageService.AttachDynamicContainer(FeaturedInstanceItems);
        AppLanguageService.AttachDynamicContainer(HistoryItems);
        AppLanguageService.AttachDynamicContainer(ActiveProcessItems);
        ViewModel.FeaturedInstances.CollectionChanged += OnFeaturedInstancesChanged;
        ViewModel.RecentLaunches.CollectionChanged += OnRecentLaunchesChanged;
        ViewModel.ActiveProcesses.CollectionChanged += OnActiveProcessesChanged;
        App.CurrentApp.LanguageChanged += OnLanguageChanged;
        App.CurrentApp.AccountStateChanged += OnAccountStateChanged;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    public HomeViewModel ViewModel { get; }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isUnloaded) return;
        await RefreshPageDataAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        ViewModel.FeaturedInstances.CollectionChanged -= OnFeaturedInstancesChanged;
        ViewModel.RecentLaunches.CollectionChanged -= OnRecentLaunchesChanged;
        ViewModel.ActiveProcesses.CollectionChanged -= OnActiveProcessesChanged;
        App.CurrentApp.LanguageChanged -= OnLanguageChanged;
        App.CurrentApp.AccountStateChanged -= OnAccountStateChanged;
        ViewModel.Dispose();
    }

    private async Task RefreshPageDataAsync()
    {
        try
        {
            await ViewModel.RefreshAsync();
            if (_isUnloaded) return;

            UpdateFeaturedVisibility();
            UpdateHistoryVisibility();
            UpdateActiveProcessVisibility();
            AutomationProperties.SetName(QuickContinueOpenFolderButton, AppLanguageService.T("打开游戏目录"));
            AppLanguageService.ApplyToElementTree(this);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh or page unload.
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("home.load_failed", "Could not load home page data.", exception);
            if (_isUnloaded) return;
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            AppLanguageService.SetInfoBarText(
                LoadErrorInfoBar,
                "首页数据加载失败",
                "无法读取实例配置或启动记录。请检查本地数据目录，并查看 Sakana 日志。");
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void OnLanguageChanged(string languageId)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isUnloaded)
            {
                _ = RefreshPageDataAsync();
            }
        });
    }

    private void OnAccountStateChanged(IReadOnlyList<MinecraftAccountInfo> accounts)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isUnloaded)
            {
                ViewModel.UpdateGreetingFromAccounts(accounts);
            }
        });
    }

    private void OnFeaturedInstancesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateFeaturedVisibility();

    private void OnRecentLaunchesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateHistoryVisibility();

    private void OnActiveProcessesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateActiveProcessVisibility();

    private void UpdateFeaturedVisibility()
    {
        var hasProfiles = ViewModel.FeaturedInstances.Count > 0;
        EmptyProfilesState.Visibility = hasProfiles ? Visibility.Collapsed : Visibility.Visible;
        FeaturedInstanceItems.Visibility = hasProfiles ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHistoryVisibility()
    {
        var hasHistory = ViewModel.RecentLaunches.Count > 0;
        HistoryEmptyState.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
        HistoryItems.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateActiveProcessVisibility()
    {
        ActiveGamesBanner.Visibility = ViewModel.ActiveProcesses.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void QuickContinueLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            await LaunchByIdAsync(quick.Id);
        }
    }

    private async void QuickContinueWorldLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick &&
            !string.IsNullOrWhiteSpace(ViewModel.QuickPlayWorldFolderName))
        {
            await LaunchByIdAsync(
                quick.Id,
                new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.SingleplayerWorld, ViewModel.QuickPlayWorldFolderName));
        }
    }

    private async void QuickContinueStop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            await StopByIdAsync(quick.Id);
        }
    }

    private void QuickContinueDetail_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(quick.Id, "overview"));
        }
    }

    private void QuickContinueOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is not { } quick) return;
        OpenDirectoryInExplorer(ViewModel.GetInstanceGameDirectory(quick));
    }

    private async void FeaturedInstanceLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId })
        {
            await LaunchByIdAsync(profileId);
        }
    }

    private void FeaturedInstanceDetail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId })
        {
            App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "overview"));
        }
    }

    private async void StopInstance_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId })
        {
            await StopByIdAsync(profileId);
        }
    }

    private async Task LaunchByIdAsync(Guid profileId, MinecraftQuickPlayTarget? quickPlayTarget = null)
    {
        var profile = ViewModel.ProfileSummaries.FirstOrDefault(item => item.Id == profileId);
        if (profile is null || profile.IsLaunching || profile.IsRunning) return;

        LoadErrorInfoBar.IsOpen = false;
        while (IsLoaded && !_isUnloaded)
        {
            try
            {
                await ViewModel.LaunchInstanceAsync(
                    profileId,
                    quickPlayTarget: quickPlayTarget,
                    confirmMemory: LaunchMemoryDialogs.CreateConfirmation(() => XamlRoot));
                return;
            }
            catch (LaunchMemoryDeclinedException)
            {
                return;
            }
            catch (Exception exception)
            {
                await App.CurrentApp.Logger.ErrorAsync("home.launch_failed", "Could not start Minecraft from HomePage.", exception);
                var retry = await LaunchRecoveryDialog.TryRecoverAsync(this, profileId, profile.Name, exception);
                if (retry == true) continue;
                if (retry is null && IsLoaded && !_isUnloaded)
                {
                    LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
                    AppLanguageService.SetInfoBarText(LoadErrorInfoBar, "无法启动 Minecraft", SensitiveDataRedactor.Redact(exception.Message));
                    LoadErrorInfoBar.IsOpen = true;
                }
                return;
            }
        }
    }

    private async Task StopByIdAsync(Guid profileId)
    {
        try
        {
            await ViewModel.StopInstanceAsync(profileId);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("home.stop_failed", "Could not stop Minecraft from HomePage.", exception);
            if (_isUnloaded) return;
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            AppLanguageService.SetInfoBarText(LoadErrorInfoBar, "无法停止进程", SensitiveDataRedactor.Redact(exception.Message));
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void CreateProfile_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library", "new");

    private void OpenImport_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library", "import");

    private void OpenLibrary_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library");

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("logs");

    private void OpenDiscover_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("discover");

    private void OpenScreenshots_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("screenshots");

    private void OpenDownloadSettings_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("settings", "downloads");

    private void OpenDataDirectory_Click(object sender, RoutedEventArgs e) =>
        OpenDirectoryInExplorer(ViewModel.DataDirectory);

    private void OpenDirectoryInExplorer(string directoryPath)
    {
        try
        {
            if (!InstanceIconPathHelper.TryResolveSafeDirectoryUnderRoot(ViewModel.DataDirectory, directoryPath, out var safePath))
            {
                throw new InvalidOperationException("目标目录超出当前数据目录范围或包含无效符号链接。");
            }

            Directory.CreateDirectory(safePath);
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(safePath);
            using var _ = Process.Start(startInfo);
            InteractionSounds.PlayFolder();
        }
        catch (Exception exception)
        {
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            AppLanguageService.SetInfoBarText(LoadErrorInfoBar, "无法打开目录", SensitiveDataRedactor.Redact(exception.Message));
            LoadErrorInfoBar.IsOpen = true;
        }
    }
}

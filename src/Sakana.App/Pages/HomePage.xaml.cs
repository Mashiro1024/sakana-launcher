using Sakana.Application;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sakana.App.Pages;

public sealed partial class HomePage : Page
{
    public HomePage() : this(App.CurrentApp.LauncherService, App.CurrentApp.MinecraftAccountService)
    {
    }

    public HomePage(ILauncherService launcherService, IMinecraftAccountService accountService)
    {
        ViewModel = new HomeViewModel(launcherService, accountService, DispatcherQueue.GetForCurrentThread());
        InitializeComponent();
        ViewModel.RecentLaunches.CollectionChanged += OnRecentLaunchesChanged;
        ViewModel.ActiveProcesses.CollectionChanged += OnActiveProcessesChanged;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    public HomeViewModel ViewModel { get; }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.RefreshAsync();
            EmptyProfilesState.Visibility = ViewModel.HasProfiles ? Visibility.Collapsed : Visibility.Visible;
            ProfilesSummaryPanel.Visibility = ViewModel.HasProfiles ? Visibility.Visible : Visibility.Collapsed;
            UpdateQuickContinueCard();
            UpdateHistoryVisibility();
            UpdateActiveProcessVisibility();
            if (!string.Equals(Services.AppLanguageService.CurrentLanguageId, Services.AppLocalizationCatalog.SimplifiedChineseId, StringComparison.Ordinal))
            {
                Services.AppLanguageService.ApplyToElementTree(this);
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("home.load_failed", "Could not load home page data.", exception);
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            LoadErrorInfoBar.Title = "首页数据加载失败";
            LoadErrorInfoBar.Message = "无法读取实例配置或启动记录。请检查本地数据目录，并查看 Sakana 日志。";
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.RecentLaunches.CollectionChanged -= OnRecentLaunchesChanged;
        ViewModel.ActiveProcesses.CollectionChanged -= OnActiveProcessesChanged;
        ViewModel.Dispose();
    }

    private void OnRecentLaunchesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateHistoryVisibility();

    private void OnActiveProcessesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateActiveProcessVisibility();
        UpdateQuickContinueCard();
    }

    private void UpdateQuickContinueCard()
    {
        var quick = ViewModel.QuickPlayInstance;
        if (quick is null)
        {
            QuickContinueCard.Visibility = Visibility.Collapsed;
            return;
        }

        QuickContinueCard.Visibility = Visibility.Visible;
        QuickContinueName.Text = quick.Name;
        QuickContinueVersion.Text = quick.VersionLabel;
        QuickContinueLaunchButton.Tag = quick.Id;
        QuickContinueStopButton.Tag = quick.Id;
        QuickContinueLaunchButton.Visibility = quick.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        QuickContinueLaunchButton.IsEnabled = !quick.IsLaunching;
        QuickContinueStopButton.Visibility = quick.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHistoryVisibility()
    {
        var hasHistory = ViewModel.RecentLaunches.Count > 0;
        HistoryEmptyState.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
        HistoryItems.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateActiveProcessVisibility()
    {
        var hasActiveProcesses = ViewModel.ActiveProcesses.Count > 0;
        ActiveProcessEmptyState.Visibility = hasActiveProcesses ? Visibility.Collapsed : Visibility.Visible;
        ActiveProcessItems.Visibility = hasActiveProcesses ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QuickContinueLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            await LaunchByIdAsync(quick.Id);
        }
    }

    private async void QuickContinueStop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            await StopByIdAsync(quick.Id);
        }
    }

    private async void StopInstance_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId })
        {
            await StopByIdAsync(profileId);
        }
    }

    private async Task LaunchByIdAsync(Guid profileId)
    {
        if (ViewModel.QuickPlayInstance is not { } profile || profile.Id != profileId) return;
        LoadErrorInfoBar.IsOpen = false;
        QuickContinueLaunchButton.IsEnabled = false;
        try
        {
            while (IsLoaded)
            {
                try
                {
                    await ViewModel.LaunchInstanceAsync(profileId, confirmMemory: LaunchMemoryDialogs.CreateConfirmation(() => XamlRoot));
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
                    if (retry is null && IsLoaded)
                    {
                        LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
                        AppLanguageService.SetInfoBarText(LoadErrorInfoBar, "无法启动 Minecraft", SensitiveDataRedactor.Redact(exception.Message));
                        LoadErrorInfoBar.IsOpen = true;
                    }
                    return;
                }
            }
        }
        finally
        {
            if (IsLoaded) UpdateQuickContinueCard();
        }
    }

    private async Task StopByIdAsync(Guid profileId)
    {
        try
        {
            await ViewModel.StopInstanceAsync(profileId);
            UpdateQuickContinueCard();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("home.stop_failed", "Could not stop Minecraft from HomePage.", exception);
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            LoadErrorInfoBar.Title = "无法停止进程";
            LoadErrorInfoBar.Message = exception.Message;
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void CreateProfile_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library");

    private void OpenLibrary_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library");

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("logs");

    private void OpenAccounts_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("accounts");

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("settings");

    private void OpenDownloads_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("downloads");

    private void OpenDiscover_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("discover");

    private void OpenSkins_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("skins");

    private void OpenImport_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library", "import");

    private void OpenDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dir = ViewModel.DataDirectory;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = dir,
            UseShellExecute = true
        });
        InteractionSounds.PlayFolder();
    }

    private void QuickContinueDetail_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.QuickPlayInstance is { } quick)
        {
            App.CurrentApp.RequestNavigation("instance-detail", new Services.InstanceDetailNavArgs(quick.Id, "overview"));
        }
    }
}

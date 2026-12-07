using System.Collections.Specialized;
using Sakana.Application;
using Sakana.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sakana.App.Pages;

public sealed partial class DownloadsPage : Page
{
    private readonly ILauncherService _launcherService;

    public DownloadsPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public DownloadsPage(ILauncherService launcherService)
    {
        _launcherService = launcherService;
        ViewModel = new DownloadsViewModel(launcherService, DispatcherQueue.GetForCurrentThread());
        InitializeComponent();
        if (App.CurrentApp.IsClassicLayout)
        {
            DownloadsBody.Padding = new Thickness(8);
            DownloadStack.Spacing = 8;
            TelemetryStrip.CornerRadius = new CornerRadius(0);
            EmptyState.CornerRadius = new CornerRadius(0);
        }
        ViewModel.Items.CollectionChanged += OnItemsChanged;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private async void ManualDownloads_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskItemViewModel { ProfileId: Guid profileId } }) return;

        try
        {
            await Services.CurseForgeManualDownloadsDialog.ShowAsync(_launcherService, profileId, XamlRoot);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("downloads.manual_list_failed", "Could not load the CurseForge download checklist.", exception);
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            LoadErrorInfoBar.Title = Services.AppLanguageService.T("无法读取下载状态");
            LoadErrorInfoBar.Message = Services.AppLanguageService.T(exception.Message);
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    public DownloadsViewModel ViewModel { get; }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.RefreshAsync();
            UpdateEmptyState();
            LoadErrorInfoBar.IsOpen = false;
            Services.AppLanguageService.ApplyToElementTree(this);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("downloads.load_failed", "Could not load installation status.", exception);
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            LoadErrorInfoBar.Title = "无法读取下载状态";
            LoadErrorInfoBar.Message = exception.Message;
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Items.CollectionChanged -= OnItemsChanged;
        ViewModel.Dispose();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid taskId })
        {
            ViewModel.CancelTask(taskId);
        }
    }

    private async void RetryTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskItemViewModel task } || task.ProfileId is not Guid profileId)
        {
            return;
        }

        LoadErrorInfoBar.IsOpen = false;
        try
        {
            await ViewModel.RetryProfileTaskAsync(profileId, task.Kind);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("downloads.retry_failed", "Could not retry download task.", exception);
            LoadErrorInfoBar.Severity = InfoBarSeverity.Error;
            LoadErrorInfoBar.Title = "重试任务失败";
            LoadErrorInfoBar.Message = exception.Message;
            LoadErrorInfoBar.IsOpen = true;
        }
    }

    private void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearCompleted();
        UpdateEmptyState();
    }

    private void OpenLibrary_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("library");

    private void OpenNetworkSettings_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("settings", "downloads");

    private void UpdateEmptyState()
    {
        var hasItems = ViewModel.Items.Count > 0;
        EmptyState.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        JobsList.Visibility = hasItems && !App.CurrentApp.IsClassicLayout ? Visibility.Visible : Visibility.Collapsed;
        ClassicJobs.Visibility = hasItems && App.CurrentApp.IsClassicLayout ? Visibility.Visible : Visibility.Collapsed;
    }
}

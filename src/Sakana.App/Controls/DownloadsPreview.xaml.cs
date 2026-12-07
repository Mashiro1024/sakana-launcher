using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sakana.App.Services;
using Sakana.App.ViewModels;

namespace Sakana.App.Controls;

public sealed partial class DownloadsPreview : UserControl
{
    private readonly HashSet<Guid> _retryingProfiles = [];
    private DownloadsViewModel? _viewModel;

    public DownloadsPreview()
    {
        InitializeComponent();
    }

    private async void Preview_Loaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) return;
        var viewModel = new DownloadsViewModel(App.CurrentApp.LauncherService, DispatcherQueue, previewOnly: true);
        _viewModel = viewModel;
        viewModel.Items.CollectionChanged += Tasks_CollectionChanged;
        PreviewTasks.ItemsSource = viewModel.Items;
        LoadingText.Visibility = Visibility.Visible;
        PreviewError.IsOpen = false;
        UpdateTaskVisibility();
        AppLanguageService.ApplyToElementTree(this);
        if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
        {
            AppFontService.ApplyToElementTree(this);
        }

        try
        {
            await viewModel.RefreshAsync();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("downloads.preview_load_failed", "Could not load the download preview.", exception);
            if (_viewModel == viewModel) ShowError("无法读取下载状态", exception);
        }
        finally
        {
            if (_viewModel == viewModel)
            {
                LoadingText.Visibility = Visibility.Collapsed;
                UpdateTaskVisibility();
            }
        }
    }

    private void Preview_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel) return;
        _viewModel = null;
        viewModel.Items.CollectionChanged -= Tasks_CollectionChanged;
        viewModel.Dispose();
        PreviewTasks.ItemsSource = null;
    }

    private void PreviewError_Closed(InfoBar sender, InfoBarClosedEventArgs args) => UpdateTaskVisibility();

    private void Tasks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateTaskVisibility();

    private void UpdateTaskVisibility()
    {
        var hasItems = _viewModel?.Items.Count > 0;
        TaskScroller.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = !hasItems && LoadingText.Visibility == Visibility.Collapsed && !PreviewError.IsOpen
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RetryTask_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel ||
            sender is not Button { Tag: DownloadTaskItemViewModel { ProfileId: Guid profileId } task } ||
            !_retryingProfiles.Add(profileId)) return;

        PreviewError.IsOpen = false;
        try
        {
            await viewModel.RetryProfileTaskAsync(profileId, task.Kind);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("downloads.retry_failed", "Could not retry download task.", exception);
            if (_viewModel == viewModel) ShowError("重试任务失败", exception);
        }
        finally
        {
            _retryingProfiles.Remove(profileId);
        }
    }

    private void ShowError(string title, Exception exception)
    {
        PreviewError.Title = AppLanguageService.T(title);
        PreviewError.Message = AppLanguageService.T(exception.Message);
        PreviewError.IsOpen = true;
    }
}

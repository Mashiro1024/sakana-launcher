using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using Windows.System;

namespace Sakana.App.Pages;

public sealed partial class LibraryPage
{
    private bool _isClassicLibrary;
    private bool _classicActionPending;
    private bool _classicViewReady;
    private bool _classicUpdateQueued;
    private bool _classicGroupsDirty;
    private ClassicLibraryNavArgs? _classicLocation;
    internal bool ClassicIcons { get; private set; }
    internal int ClassicVisibleCount => ViewModel.VisibleProfiles.Count;
    private ListViewBase ClassicInstanceView => ClassicIcons ? ClassicIconsView : ClassicList;
    internal InstanceCardViewModel? ClassicSelectedProfile => ClassicInstanceView.SelectedItem as InstanceCardViewModel;
    internal string? ClassicStatus => ClassicSelectedProfile is { } selected
        ? AppLanguageService.Format("{0} 个实例 · 已选中「{1}」", ClassicVisibleCount, selected.Name) : null;
    internal event Action<LibraryPage, bool>? ClassicLibraryChanged;

    private void ClassicProfilesRefreshed()
    {
        _classicGroupsDirty = true;
        UpdateClassicLibraryState();
    }

    private void ClassicSelection_Changed(object sender, SelectionChangedEventArgs e) => UpdateClassicLibraryState();

    private void UpdateClassicLibraryState()
    {
        if (!_isClassicLibrary || _isUnloaded || _classicUpdateQueued) return;
        _classicUpdateQueued = DispatcherQueue.TryEnqueue(PublishClassicLibraryState);
    }

    private void PublishClassicLibraryState()
    {
        _classicUpdateQueued = false;
        if (_isUnloaded) return;
        var refreshGroups = _classicGroupsDirty;
        _classicGroupsDirty = false;
        ClassicEmpty.Visibility = ClassicVisibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClassicLibraryChanged?.Invoke(this, refreshGroups);
    }

    private void RestoreClassicView()
    {
        if (_classicLocation?.ViewState is not { } saved) return;

        var list = ClassicInstanceView;
        var selected = ViewModel.VisibleProfiles.FirstOrDefault(profile => profile.Id == saved.SelectedProfileId);
        list.SelectedItem = selected;
        list.UpdateLayout();
        if (ClassicIcons == saved.Icons)
        {
            if (FindScrollViewer(list) is { } scrollViewer)
                scrollViewer.ChangeView(null, Math.Min(saved.VerticalOffset, scrollViewer.ScrollableHeight), null, disableAnimation: true);
        }
        else if (selected is not null)
        {
            list.ScrollIntoView(selected);
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer scrollViewer) return scrollViewer;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(parent, index)) is { } childScrollViewer)
                return childScrollViewer;
        }
        return null;
    }

    private void ApplyClassicView(InstanceCardViewModel? selected)
    {
        ClassicList.Visibility = ClassicDetailsHeader.Visibility = ClassicIcons ? Visibility.Collapsed : Visibility.Visible;
        ClassicIconsView.Visibility = ClassicIcons ? Visibility.Visible : Visibility.Collapsed;
        ClassicInstanceView.SelectedItem = selected;
        UpdateClassicLibraryState();
    }

    internal async void RunClassicCommand(string command, InstanceCardViewModel? targetProfile = null)
    {
        if (!_isClassicLibrary || _isUnloaded || _classicActionPending) return;
        ClassicErrorBar.IsOpen = false;
        try
        {
            switch (command)
            {
                case "new":
                    await CreateProfileAsync();
                    break;
                case "import":
                    await ImportModpackArchiveAsync();
                    break;
                case "list":
                case "icons":
                    var selected = ClassicSelectedProfile;
                    ClassicIcons = command == "icons";
                    var latest = UiPreferencesStore.Load(ViewModel.DataDirectory);
                    UiPreferencesStore.Save(ViewModel.DataDirectory, latest with { ClassicLibraryIcons = ClassicIcons });
                    ApplyClassicView(selected);
                    break;
                case "details":
                    if ((targetProfile ?? ClassicSelectedProfile) is { IsTransientImport: false } detail)
                        App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(detail.Id));
                    break;
                case "launch":
                    if ((targetProfile ?? ClassicSelectedProfile) is { } profile) await ClassicLaunchAsync(profile);
                    break;
                case "refresh":
                    await ViewModel.RefreshAsync();
                    break;
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.classic_command_failed", "Classic instance command failed.", exception);
            if (!_isUnloaded) ShowError("实例操作失败", string.Empty, exception.Message);
        }
    }

    private async Task ClassicLaunchAsync(InstanceCardViewModel profile)
    {
        if (_classicActionPending || _isUnloaded || profile.IsTransientImport || profile.IsRunning || profile.IsLaunching ||
            profile.ProfileState == InstanceProfileState.Installing) return;

        _classicActionPending = true;
        ClassicErrorBar.IsOpen = false;
        try
        {
            if (profile.ProfileState == InstanceProfileState.Installed)
            {
                await LaunchProfileByIdAsync(profile.Id);
                return;
            }

            var dialog = new ContentDialog
            {
                Title = AppLanguageService.T("安装实例"),
                Content = new TextBlock
                {
                    Text = AppLanguageService.Format("「{0}」尚未安装完成。要开始安装或继续之前的下载吗？", profile.Name),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = AppLanguageService.T("安装"),
                CloseButtonText = AppLanguageService.T("取消"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) == ContentDialogResult.Primary)
                await InstallCreatedProfileAsync(profile.Id);
        }
        finally
        {
            _classicActionPending = false;
        }
    }

    private static InstanceCardViewModel? ProfileFromSource(object? source, UIElement owner)
    {
        for (var current = source as DependencyObject; current is not null && !ReferenceEquals(current, owner);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { DataContext: InstanceCardViewModel profile }) return profile;
        }
        return null;
    }

    private void ClassicInstance_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is UIElement owner && ProfileFromSource(e.OriginalSource, owner) is { } profile)
        {
            e.Handled = true;
            RunClassicCommand("launch", profile);
        }
    }

    private void ClassicInstance_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ClassicSelectedProfile is not { } profile) return;
        e.Handled = true;
        RunClassicCommand("launch", profile);
    }

    private void ClassicInstance_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not Selector list || ProfileFromSource(e.OriginalSource, list) is not { } profile) return;
        list.SelectedItem = profile;
        var menu = new MenuFlyout();
        void Add(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = AppLanguageService.T(text) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (profile.IsTransientImport)
        {
            var importId = profile.Id;
            Add("取消导入", () => ViewModel.CancelInstall(importId));
        }
        else
        {
            Add("启动游戏", () => RunClassicCommand("launch", profile));
            Add("实例详情", () => RunClassicCommand("details", profile));
            menu.Items.Add(new MenuFlyoutSeparator());
            var tag = new Button { Tag = profile.Id };
            Add("重命名…", () => RenameProfile_Click(tag, new RoutedEventArgs()));
            Add("复制实例…", () => DuplicateProfile_Click(tag, new RoutedEventArgs()));
            Add("打开实例文件夹", () => OpenInstanceFolder_Click(tag, new RoutedEventArgs()));
        }
        e.Handled = true;
        menu.ShowAt(list, new FlyoutShowOptions { Position = e.GetPosition(list) });
    }
}

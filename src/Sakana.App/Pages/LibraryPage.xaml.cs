using Sakana.Application;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using System.Text.Json;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;

namespace Sakana.App.Pages;

public sealed partial class LibraryPage : Page
{
    private readonly DispatcherQueueTimer _runningElapsedTimer;
    private bool _updatingLibraryFilters;
    private IReadOnlyList<LibraryViewPreset> _savedLibraryViews = [];
    private UiPreferences _uiPreferences = new();
    private bool _isGridView = true;
    private string? _pendingNavigationAction;

    public LibraryPage() : this(App.CurrentApp.LauncherService, App.CurrentApp.MinecraftAccountService)
    {
    }

    public LibraryPage(ILauncherService launcherService, IMinecraftAccountService accountService)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        ViewModel = new LibraryViewModel(launcherService, accountService, dispatcher);
        _runningElapsedTimer = dispatcher.CreateTimer();
        _runningElapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _runningElapsedTimer.IsRepeating = true;
        _runningElapsedTimer.Tick += (_, _) =>
        {
            foreach (var card in ViewModel.Profiles)
            {
                if (card.IsRunning) card.RefreshElapsed();
            }
        };
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string action && !string.IsNullOrWhiteSpace(action))
        {
            _pendingNavigationAction = action;
        }
    }

    public LibraryViewModel ViewModel { get; }

    private bool _isUnloaded;

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        AppLanguageService.AttachDynamicContainer(ProfileItems);
        _uiPreferences = UiPreferencesStore.Load(ViewModel.DataDirectory);
        _isGridView = !string.Equals(_uiPreferences.LibraryViewMode, "list", StringComparison.OrdinalIgnoreCase);
        ApplyViewMode();

        try
        {
            await ViewModel.RefreshAsync();
            if (_isUnloaded) return;
            var showGuideByDefault = !ViewModel.HasProfiles && !_uiPreferences.LibraryGuideDismissed;
            PreviewInfoBar.IsOpen = showGuideByDefault;
            ShowGuideButton.Visibility = showGuideByDefault ? Visibility.Collapsed : Visibility.Visible;
            RefreshGroupFilterOptions();
            await RefreshSavedLibraryViewsAsync();
            if (_isUnloaded) return;
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            AppLanguageService.ApplyToElementTree(this);
            _runningElapsedTimer.Start();

            if (string.Equals(_pendingNavigationAction, "import", StringComparison.OrdinalIgnoreCase))
            {
                _pendingNavigationAction = null;
                await ImportModpackArchiveAsync();
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.load_failed", "Could not load instance profiles.", exception);
            ShowError("无法读取实例库", "请检查本地数据目录，并查看 Sakana 日志。", exception.Message);
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _runningElapsedTimer.Stop();
        ViewModel.Dispose();
    }

    private void OpenInstanceDetail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId } &&
            ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId)?.IsTransientImport != true)
        {
            App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "overview"));
        }
    }

    private void InstanceCard_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId } &&
            ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId)?.IsTransientImport != true)
        {
            App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "overview"));
        }
    }

    private void InstanceCard_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId } element)
        {
            e.Handled = true;
            ShowInstanceContextMenu(element, profileId);
        }
    }

    private void InstanceCard_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            border.BorderBrush = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush");
        }
    }

    private void InstanceCard_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            border.ClearValue(Border.BorderBrushProperty);
        }
    }

    private void MoreActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not Guid profileId)
        {
            return;
        }

        ShowInstanceContextMenu(button, profileId);
    }

    private void ShowInstanceContextMenu(FrameworkElement anchor, Guid profileId)
    {
        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null)
        {
            return;
        }

        var menu = new MenuFlyout();
        MenuFlyoutItem AddItem(string label, RoutedEventHandler handler, bool isEnabled = true, MenuFlyoutSubItem? parent = null)
        {
            var item = new MenuFlyoutItem { Text = label, Tag = profileId, IsEnabled = isEnabled };
            item.Click += handler;
            if (parent is null)
            {
                menu.Items.Add(item);
            }
            else
            {
                parent.Items.Add(item);
            }

            return item;
        }

        if (profile.IsTransientImport)
        {
            AddItem("取消导入", CancelInstall_Click);
            AppLanguageService.ApplyToMenuFlyout(menu);
            menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
            });
            return;
        }

        var busy = profile.IsRunning || profile.IsLaunching || profile.ProfileState == InstanceProfileState.Installing;
        AddItem("打开实例详情", OpenInstanceDetail_Click);

        if (profile.ProfileState == InstanceProfileState.Installing)
        {
            AddItem("取消安装", CancelInstall_Click);
        }
        else if (profile.ProfileState is InstanceProfileState.ProfileOnly or InstanceProfileState.Cancelled or InstanceProfileState.Failed)
        {
            AddItem(profile.ProfileState == InstanceProfileState.ProfileOnly ? "安装游戏文件" : "重新安装", InstallProfile_Click);
        }
        else if (profile.ProfileState == InstanceProfileState.Installed)
        {
            var quickLaunchMenu = new MenuFlyoutSubItem { Text = "快速启动" };
            quickLaunchMenu.Items.Add(new MenuFlyoutItem { Text = "正在读取快捷目标…", IsEnabled = false });
            quickLaunchMenu.IsEnabled = !busy;
            menu.Items.Add(quickLaunchMenu);
            if (!busy)
            {
                _ = PopulateQuickLaunchMenuAsync(quickLaunchMenu, profileId);
            }

            if (!string.IsNullOrWhiteSpace(profile.ModrinthProjectId))
            {
                AddItem("检查整合包更新…", UpdateModrinthPack_Click, !busy);
            }
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        AddItem("打开实例文件夹", OpenInstanceFolder_Click);
        AddItem("创建桌面快捷方式", CreateDesktopShortcut_Click);
        AddItem("复制实例…", DuplicateProfile_Click, !busy);
        AddItem("重命名…", RenameProfile_Click, !busy);
        menu.Items.Add(new MenuFlyoutSeparator());
        var deleteItem = AddItem("删除实例…", DeleteProfile_Click, !busy);
        if (busy)
        {
            ToolTipService.SetToolTip(deleteItem, "请先取消安装或停止游戏后再删除。");
        }

        AppLanguageService.ApplyToMenuFlyout(menu);
        menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
        });
    }

    private void FocusSearchAccelerator_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (OrganizationToolbar.Visibility == Visibility.Visible)
        {
            LibrarySearchBox.Focus(FocusState.Programmatic);
            args.Handled = true;
        }
    }

    private void NewInstanceAccelerator_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CreateProfile_Click(this, new RoutedEventArgs());
    }

    private async Task PopulateQuickLaunchMenuAsync(MenuFlyoutSubItem quickLaunchMenu, Guid profileId)
    {
        try
        {
            var worlds = await ViewModel.ListMinecraftWorldsAsync(profileId);
            var pinnedServers = (await ViewModel.ListServerBookmarksAsync(profileId))
                .Where(server => server.IsPinned)
                .ToArray();

            quickLaunchMenu.Items.Clear();
            var addedTarget = false;
            foreach (var worldName in worlds.Take(8))
            {
                var item = new MenuFlyoutItem { Text = $"世界 · {worldName}" };
                item.Click += async (_, _) => await LaunchProfileWithQuickPlayAsync(
                    profileId,
                    new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.SingleplayerWorld, worldName));
                quickLaunchMenu.Items.Add(item);
                addedTarget = true;
            }

            foreach (var server in pinnedServers.Take(8))
            {
                var item = new MenuFlyoutItem { Text = $"服务器 · {server.Name}" };
                item.Click += async (_, _) => await LaunchProfileWithQuickPlayAsync(
                    profileId,
                    new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.MultiplayerServer, server.Address));
                quickLaunchMenu.Items.Add(item);
                addedTarget = true;
            }

            if (addedTarget)
            {
                quickLaunchMenu.Items.Add(new MenuFlyoutSeparator());
            }
            else
            {
                quickLaunchMenu.Items.Add(new MenuFlyoutItem { Text = "暂无快捷目标", IsEnabled = false });
                quickLaunchMenu.Items.Add(new MenuFlyoutSeparator());
            }

            var manageItem = new MenuFlyoutItem { Text = "管理世界与服务器 →" };
            manageItem.Click += (_, _) => App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "worlds"));
            quickLaunchMenu.Items.Add(manageItem);
            AppLanguageService.ApplyToMenuFlyoutItems(quickLaunchMenu.Items);
        }
        catch (Exception exception)
        {
            quickLaunchMenu.Items.Clear();
            quickLaunchMenu.Items.Add(new MenuFlyoutItem { Text = "快捷目标读取失败", IsEnabled = false });
            var retryItem = new MenuFlyoutItem { Text = "打开实例详情 →" };
            retryItem.Click += (_, _) => App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "worlds"));
            quickLaunchMenu.Items.Add(retryItem);
            AppLanguageService.ApplyToMenuFlyoutItems(quickLaunchMenu.Items);
            await App.CurrentApp.Logger.ErrorAsync("quick_play.targets_load_failed", "Could not load the quick launch targets for an instance.", exception);
        }
    }

    private void PreviewInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        _uiPreferences = _uiPreferences with { LibraryGuideDismissed = true };
        UiPreferencesStore.Save(ViewModel.DataDirectory, _uiPreferences);
        ShowGuideButton.Visibility = Visibility.Visible;
    }

    private void ShowGuideButton_Click(object sender, RoutedEventArgs e)
    {
        PreviewInfoBar.IsOpen = true;
        _uiPreferences = _uiPreferences with { LibraryGuideDismissed = false };
        UiPreferencesStore.Save(ViewModel.DataDirectory, _uiPreferences);
        ShowGuideButton.Visibility = Visibility.Collapsed;
    }

    private void GridViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isGridView)
        {
            _isGridView = true;
            ApplyViewMode();
            _uiPreferences = _uiPreferences with { LibraryViewMode = "grid" };
            UiPreferencesStore.Save(ViewModel.DataDirectory, _uiPreferences);
        }
        else
        {
            GridViewButton.IsChecked = true;
        }
    }

    private void ListViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isGridView)
        {
            _isGridView = false;
            ApplyViewMode();
            _uiPreferences = _uiPreferences with { LibraryViewMode = "list" };
            UiPreferencesStore.Save(ViewModel.DataDirectory, _uiPreferences);
        }
        else
        {
            ListViewButton.IsChecked = true;
        }
    }

    private void ApplyViewMode()
    {
        GridViewButton.IsChecked = _isGridView;
        ListViewButton.IsChecked = !_isGridView;
        ProfileItems.Layout = (Layout)Resources[_isGridView ? "GridInstancesLayout" : "ListInstancesLayout"];
        ProfileItems.ItemTemplate = (DataTemplate)Resources[_isGridView ? "GridInstanceTemplate" : "ListInstanceTemplate"];
    }

    private void LibrarySearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_updatingLibraryFilters) return;
        ClearSavedLibraryViewSelection();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
    }

    private void LibraryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLibraryFilters || !IsLoaded) return;
        ClearSavedLibraryViewSelection();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
    }

    private void ClearLibraryFilters_Click(object sender, RoutedEventArgs e)
    {
        ClearSavedLibraryViewSelection();
        _updatingLibraryFilters = true;
        try
        {
            LibrarySearchBox.Text = string.Empty;
            GroupFilterComboBox.SelectedIndex = 0;
            TagFilterComboBox.SelectedIndex = 0;
            LoaderFilterComboBox.SelectedIndex = 0;
            StateFilterComboBox.SelectedIndex = 0;
            SortFilterComboBox.SelectedIndex = 0;
        }
        finally
        {
            _updatingLibraryFilters = false;
        }

        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
    }

    private void ApplyLibraryFilter()
    {
        var selectedGroup = (GroupFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var selectedTag = (TagFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var state = (StateFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var sort = (SortFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var loader = (LoaderFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        ViewModel.ApplyLibraryFilter(LibrarySearchBox.Text, selectedGroup, loader, state, sort, selectedTag);

        var flyoutFilterCount = 0;
        if (!string.IsNullOrWhiteSpace(selectedGroup)) flyoutFilterCount++;
        if (!string.IsNullOrWhiteSpace(state)) flyoutFilterCount++;
        if (!string.IsNullOrWhiteSpace(selectedTag)) flyoutFilterCount++;
        if (!string.IsNullOrWhiteSpace(sort) && !string.Equals(sort, "created-desc", StringComparison.OrdinalIgnoreCase)) flyoutFilterCount++;

        ActiveFilterBadge.Value = flyoutFilterCount;
        ActiveFilterBadge.Visibility = flyoutFilterCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        var hasAnyFilter = flyoutFilterCount > 0
            || !string.IsNullOrWhiteSpace(LibrarySearchBox.Text)
            || !string.IsNullOrWhiteSpace(loader);
        ClearFiltersButton.Visibility = hasAnyFilter ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshSavedLibraryViewsAsync(string? preferredName = null)
    {
        _savedLibraryViews = await ViewModel.GetLibraryViewPresetsAsync();
        _updatingLibraryFilters = true;
        try
        {
            SavedLibraryViewComboBox.Items.Clear();
            SavedLibraryViewComboBox.Items.Add(new ComboBoxItem { Content = "选择已保存的视图" });
            foreach (var preset in _savedLibraryViews.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                SavedLibraryViewComboBox.Items.Add(new ComboBoxItem { Content = preset.Name, Tag = preset });
            }

            var selected = string.IsNullOrWhiteSpace(preferredName)
                ? null
                : SavedLibraryViewComboBox.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => item.Tag is LibraryViewPreset preset && string.Equals(preset.Name, preferredName, StringComparison.OrdinalIgnoreCase));
            SavedLibraryViewComboBox.SelectedItem = selected ?? SavedLibraryViewComboBox.Items[0];
        }
        finally
        {
            _updatingLibraryFilters = false;
        }
    }

    private void SavedLibraryView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLibraryFilters || !IsLoaded || SavedLibraryViewComboBox.SelectedItem is not ComboBoxItem { Tag: LibraryViewPreset preset }) return;

        _updatingLibraryFilters = true;
        try
        {
            LibrarySearchBox.Text = preset.SearchQuery;
            SelectFilterItem(GroupFilterComboBox, preset.Group);
            SelectFilterItem(TagFilterComboBox, preset.Tag);
            SelectFilterItem(LoaderFilterComboBox, preset.Loader);
            SelectFilterItem(StateFilterComboBox, preset.State);
            SelectFilterItem(SortFilterComboBox, preset.SortOrder);
        }
        finally
        {
            _updatingLibraryFilters = false;
        }

        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
    }

    private static void SelectFilterItem(ComboBox comboBox, string? tag)
    {
        comboBox.SelectedItem = comboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            ?? comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private void ClearSavedLibraryViewSelection()
    {
        if (SavedLibraryViewComboBox.SelectedIndex <= 0) return;
        _updatingLibraryFilters = true;
        SavedLibraryViewComboBox.SelectedIndex = 0;
        _updatingLibraryFilters = false;
    }

    private async void SaveCurrentLibraryView_Click(object sender, RoutedEventArgs e)
    {
        var nameInput = new TextBox { Header = "视图名称", PlaceholderText = "例如：Fabric 生存实例", MaxLength = 50 };
        var dialog = new ContentDialog
        {
            Title = "保存当前实例视图",
            Content = nameInput,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        var name = nameInput.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("需要视图名称", "请输入一个名称后再保存。", AppLanguageService.T("实例视图名称不能为空。"));
            return;
        }

        try
        {
            var preset = new LibraryViewPreset(
                name,
                LibrarySearchBox.Text.Trim(),
                (GroupFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string,
                (TagFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string,
                (LoaderFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string,
                (StateFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string,
                (SortFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "created-desc");
            var presets = _savedLibraryViews
                .Where(item => !string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                .Append(preset)
                .ToArray();
            await ViewModel.SaveLibraryViewPresetsAsync(presets);
            await RefreshSavedLibraryViewsAsync(name);
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "视图已保存";
            RepairInfoBar.Message = AppLanguageService.Format("“{0}”已保存，可从实例库的视图列表快速切换。", name);
            RepairInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.view_preset_save_failed", "Could not save the instance library view.", exception);
            ShowError("无法保存视图", "请检查名称或查看 Sakana 日志。", exception.Message);
        }
    }

    private async void DeleteSavedLibraryView_Click(object sender, RoutedEventArgs e)
    {
        if (SavedLibraryViewComboBox.SelectedItem is not ComboBoxItem { Tag: LibraryViewPreset preset })
        {
            RepairInfoBar.Severity = InfoBarSeverity.Informational;
            RepairInfoBar.Title = "尚未选择视图";
            RepairInfoBar.Message = "先从“已保存的视图”列表中选择一个项目。";
            RepairInfoBar.IsOpen = true;
            return;
        }

        var dialog = new ContentDialog
        {
            Title = AppLanguageService.Format("删除视图“{0}”？", preset.Name),
            Content = "只会删除这组已保存的筛选条件，不会删除任何实例。",
            PrimaryButtonText = "删除视图",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        try
        {
            var presets = _savedLibraryViews.Where(item => !string.Equals(item.Name, preset.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            await ViewModel.SaveLibraryViewPresetsAsync(presets);
            await RefreshSavedLibraryViewsAsync();
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "视图已删除";
            RepairInfoBar.Message = AppLanguageService.Format("已删除“{0}”。实例和文件没有改动。", preset.Name);
            RepairInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.view_preset_delete_failed", "Could not remove the instance library view.", exception);
            ShowError("无法删除视图", "请查看 Sakana 日志。", exception.Message);
        }
    }

    private void RefreshGroupFilterOptions(string? preferredGroup = null)
    {
        var currentGroup = preferredGroup ?? (GroupFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var currentTag = (TagFilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        _updatingLibraryFilters = true;
        try
        {
            GroupFilterComboBox.Items.Clear();
            GroupFilterComboBox.Items.Add(new ComboBoxItem { Content = "全部实例", Tag = null });
            foreach (var group in ViewModel.GetGroupNames())
            {
                GroupFilterComboBox.Items.Add(new ComboBoxItem { Content = group, Tag = group });
            }

            var match = GroupFilterComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, currentGroup, StringComparison.OrdinalIgnoreCase));
            GroupFilterComboBox.SelectedItem = match ?? GroupFilterComboBox.Items[0];

            TagFilterComboBox.Items.Clear();
            TagFilterComboBox.Items.Add(new ComboBoxItem { Content = "全部标签", Tag = null });
            foreach (var tag in ViewModel.GetTagNames())
            {
                TagFilterComboBox.Items.Add(new ComboBoxItem { Content = tag, Tag = tag });
            }

            var tagMatch = TagFilterComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, currentTag, StringComparison.OrdinalIgnoreCase));
            TagFilterComboBox.SelectedItem = tagMatch ?? TagFilterComboBox.Items[0];
        }
        finally
        {
            _updatingLibraryFilters = false;
        }
    }

    private void UpdateLibraryListVisibility()
    {
        EmptyState.Visibility = ViewModel.HasProfiles ? Visibility.Collapsed : Visibility.Visible;
        OrganizationToolbar.Visibility = ViewModel.HasProfiles ? Visibility.Visible : Visibility.Collapsed;
        ProfileItems.Visibility = ViewModel.VisibleProfiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoResultsState.Visibility = ViewModel.HasProfiles && ViewModel.VisibleProfiles.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        LibraryCountText.Text = AppLanguageService.T(ViewModel.VisibleProfiles.Count == ViewModel.Profiles.Count
            ? $"{ViewModel.Profiles.Count} 个实例"
            : $"显示 {ViewModel.VisibleProfiles.Count} / {ViewModel.Profiles.Count} 个实例");
    }

    private async Task LaunchProfileWithQuickPlayAsync(Guid profileId, MinecraftQuickPlayTarget target)
    {
        ErrorInfoBar.IsOpen = false;
        try
        {
            if (!await ConfirmLaunchMemoryIfNeededAsync(profileId)) return;
            await ViewModel.LaunchProfileAsync(profileId, quickPlayTarget: target);
        }
        catch (MinecraftQuickPlayNotSupportedException exception)
        {
            await App.CurrentApp.Logger.InformationAsync("profile.quick_play_unavailable", exception.Message);
            var fallbackDialog = new ContentDialog
            {
                Title = "此 Minecraft 版本不支持快速启动",
                Content = new TextBlock
                {
                    Text = AppLanguageService.Format("Minecraft {0} 没有提供官方 Quick Play 参数。可以普通启动游戏，再从 Minecraft 菜单中选择世界或连接服务器。", exception.VersionId),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "普通启动",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            if (await DialogHelper.ShowSafeAsync(fallbackDialog, XamlRoot) == ContentDialogResult.Primary)
            {
                await LaunchProfileNormallyAsync(profileId, memoryWarningAlreadyConfirmed: true);
            }
        }
        catch (MinecraftAccountRequiredException exception)
        {
            await App.CurrentApp.Logger.InformationAsync("profile.launch_needs_account", exception.Message);
            App.CurrentApp.RequestNavigation("accounts");
        }
        catch (MinecraftClientIdNotAuthorizedException exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.launch_client_id_not_authorized", "Quick Play requires an authorized Minecraft API client ID.", exception);
            App.CurrentApp.RequestNavigation("accounts");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.quick_play_failed", "Minecraft Quick Play could not be started.", exception);
            ShowError("快速启动失败", "请检查 Minecraft 版本、账户和服务器地址。", exception.Message);
        }
    }

    private async Task LaunchProfileNormallyAsync(Guid profileId, bool memoryWarningAlreadyConfirmed = false)
    {
        try
        {
            if (!memoryWarningAlreadyConfirmed && !await ConfirmLaunchMemoryIfNeededAsync(profileId)) return;
            await ViewModel.LaunchProfileAsync(profileId);
        }
        catch (MinecraftAccountRequiredException exception)
        {
            await App.CurrentApp.Logger.InformationAsync("profile.launch_needs_account", exception.Message);
            App.CurrentApp.RequestNavigation("accounts");
        }
        catch (MinecraftClientIdNotAuthorizedException exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.launch_client_id_not_authorized", "The Minecraft account application is not authorized.", exception);
            App.CurrentApp.RequestNavigation("accounts");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.normal_launch_failed", "Minecraft could not be started without Quick Play.", exception);
            ShowError("无法普通启动", "请检查实例文件、账户和 Java 运行环境。", exception.Message);
        }
    }

    private async void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null)
        {
            return;
        }

        const string suffix = " - 副本";
        var namePrefixLength = Math.Max(1, 64 - suffix.Length);
        var suggestedName = profile.Name.Length > namePrefixLength
            ? profile.Name[..namePrefixLength] + suffix
            : profile.Name + suffix;
        var nameInput = new TextBox
        {
            Header = "新实例名称",
            Text = suggestedName,
            MaxLength = 64
        };
        var includeModsCheckBox = new CheckBox { Content = "模组与配置（mods / config）", IsChecked = true };
        var includePacksCheckBox = new CheckBox { Content = "资源包与光影包（resourcepacks / shaderpacks）", IsChecked = true };
        var includeWorldsCheckBox = new CheckBox { Content = "世界存档（saves）", IsChecked = true };
        var includeScreenshotsCheckBox = new CheckBox { Content = "游戏截图（screenshots）", IsChecked = true };
        var includeServersCheckBox = new CheckBox { Content = "服务器列表与收藏（servers.dat）", IsChecked = true };

        var details = new StackPanel { Spacing = 8, Width = 440 };
        details.Children.Add(nameInput);
        details.Children.Add(new TextBlock
        {
            Text = "选择要一起复制的实例内容：",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0)
        });
        details.Children.Add(includeModsCheckBox);
        details.Children.Add(includePacksCheckBox);
        details.Children.Add(includeWorldsCheckBox);
        details.Children.Add(includeScreenshotsCheckBox);
        details.Children.Add(includeServersCheckBox);
        details.Children.Add(new TextBlock
        {
            Text = "副本拥有独立目录，创建后与原实例互不影响。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetThemeBrush("SakanaMutedBrush")
        });

        var dialog = new ContentDialog
        {
            Title = AppLanguageService.Format("复制“{0}”", profile.Name),
            Content = details,
            PrimaryButtonText = "创建副本",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        var copyOptions = new InstanceCopyOptions(
            IncludeModsAndConfigs: includeModsCheckBox.IsChecked == true,
            IncludeResourceAndShaderPacks: includePacksCheckBox.IsChecked == true,
            IncludeWorlds: includeWorldsCheckBox.IsChecked == true,
            IncludeScreenshots: includeScreenshotsCheckBox.IsChecked == true,
            IncludeServerBookmarks: includeServersCheckBox.IsChecked == true);

        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var progressStatus = new TextBlock { Text = "正在准备复制…", TextWrapping = TextWrapping.Wrap };
        var progressDetails = new TextBlock
        {
            FontSize = 12,
            Foreground = GetThemeBrush("SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        var progressContent = new StackPanel { Spacing = 10 };
        progressContent.Children.Add(progressStatus);
        progressContent.Children.Add(progressBar);
        progressContent.Children.Add(progressDetails);
        var progressDialog = new ContentDialog
        {
            Title = "正在复制实例",
            Content = progressContent,
            CloseButtonText = "取消复制",
            XamlRoot = XamlRoot
        };
        using var cancellationSource = new CancellationTokenSource();
        var copyFinished = false;
        progressDialog.Closing += (_, _) =>
        {
            if (!copyFinished)
            {
                cancellationSource.Cancel();
            }
        };
        var uiDispatcher = DispatcherQueue.GetForCurrentThread();
        var progress = new Progress<InstanceCopyProgress>(update => uiDispatcher?.TryEnqueue(() =>
        {
            progressStatus.Text = update.Status;
            if (update.TotalBytes > 0)
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = Math.Clamp(update.BytesCopied * 100d / update.TotalBytes, 0, 100);
                progressDetails.Text = $"{FormatFileSize(update.BytesCopied)} / {FormatFileSize(update.TotalBytes)} · {update.FilesCopied:N0} / {update.TotalFiles:N0} 个文件";
            }
            else if (update.TotalFiles > 0)
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = update.FilesCopied * 100d / update.TotalFiles;
                progressDetails.Text = $"{update.FilesCopied:N0} / {update.TotalFiles:N0} 个文件";
            }
            else
            {
                progressBar.IsIndeterminate = true;
                progressDetails.Text = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(update.CurrentFile))
            {
                progressDetails.Text += $"\n{update.CurrentFile}";
            }
        }));

        try
        {
            InstanceProfile? duplicate = null;
            await DialogHelper.RunWithProgressDialogAsync(progressDialog, XamlRoot, async () =>
            {
                duplicate = await ViewModel.DuplicateProfileAsync(profileId, nameInput.Text, progress, cancellationSource.Token, copyOptions);
                copyFinished = true;
            });
            if (duplicate is null) return;

            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ErrorInfoBar.IsOpen = false;
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "实例副本已创建";
            RepairInfoBar.Message = AppLanguageService.Format("“{0}”保存在 {1}。", duplicate.Name, ViewModel.GetInstanceGameDirectory(duplicate.Id));
            RepairInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync("profile.duplicated", $"Duplicated instance {profile.Name} as {duplicate.Name}.");
        }
        catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
        {
            RepairInfoBar.Severity = InfoBarSeverity.Informational;
            RepairInfoBar.Title = "复制已取消";
            RepairInfoBar.Message = "未完成的副本已清理，原实例没有改动。";
            RepairInfoBar.IsOpen = true;
        }
        catch (ProfileNameInUseException)
        {
            ShowError("实例名称已存在", "请换一个名称再创建副本。", string.Empty);
            nameInput.Focus(FocusState.Programmatic);
        }
        catch (ArgumentException exception)
        {
            ShowError("实例名称无效", string.Empty, exception.Message);
            nameInput.Focus(FocusState.Programmatic);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.duplicate_failed", "The Minecraft instance could not be duplicated.", exception);
            ShowError("无法复制实例", "请检查磁盘空间后重试。原实例文件不会被修改。", exception.Message);
        }
    }

    private async void UpdateModrinthPack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId }) return;
        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null || string.IsNullOrWhiteSpace(profile.ModrinthProjectId)) return;

        try
        {
            var versions = await ViewModel.GetSupportedModrinthModpackVersionsAsync(profile.ModrinthProjectId);
            var candidates = versions
                .Where(version => !string.Equals(version.VersionId, profile.ModrinthPackVersionId, StringComparison.Ordinal))
                .ToArray();
            if (candidates.Length == 0)
            {
                RepairInfoBar.Severity = InfoBarSeverity.Informational;
                RepairInfoBar.Title = "没有其他兼容版本";
                RepairInfoBar.Message = "Modrinth 暂未提供这个整合包的其他可安装 .mrpack 版本。";
                RepairInfoBar.IsOpen = true;
                return;
            }

            var versionPicker = new ComboBox
            {
                Header = "选择整合包版本",
                MinWidth = 360,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            foreach (var version in candidates)
            {
                var games = version.GameVersions.Count <= 3
                    ? string.Join(", ", version.GameVersions)
                    : $"{string.Join(", ", version.GameVersions.Take(3))} 等 {version.GameVersions.Count} 个游戏版本";
                var loaders = string.Join(", ", version.Loaders);
                versionPicker.Items.Add(new ComboBoxItem
                {
                    Content = $"{version.VersionNumber} · Minecraft {games} · {loaders} · {FormatFileSize(version.SizeBytes)}",
                    Tag = version
                });
            }
            versionPicker.SelectedIndex = 0;

            var selectionDialog = new ContentDialog
            {
                Title = AppLanguageService.Format("检查“{0}”的 Modrinth 更新", profile.Name),
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = AppLanguageService.Format("当前来源版本：{0}。选择一个新版本后，Sakana 会比较整合包文件和本地修改。", profile.ModrinthPackVersionNumber ?? AppLanguageService.T("未知")),
                            TextWrapping = TextWrapping.Wrap
                        },
                        versionPicker
                    }
                },
                PrimaryButtonText = "下载并查看变更",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await DialogHelper.ShowSafeAsync(selectionDialog, XamlRoot) != ContentDialogResult.Primary ||
                versionPicker.SelectedItem is not ComboBoxItem { Tag: ModrinthModRelease selectedVersion })
            {
                return;
            }

            var archivePath = await ViewModel.DownloadModrinthModpackVersionAsync(selectedVersion.VersionId);
            var stagingDirectory = Path.GetDirectoryName(archivePath);
            try
            {
                var preview = await ViewModel.PreviewModrinthPackUpdateAsync(profileId, archivePath, selectedVersion.VersionNumber);
                var suggestedName = CreateUpdatedInstanceName(profile.Name, selectedVersion.VersionNumber);
                var nameInput = new TextBox
                {
                    Header = "更新副本名称（仅创建更新副本时使用）",
                    Text = suggestedName,
                    MaxLength = 40
                };
                var summary = new TextBlock
                {
                    Text = $"{preview.CurrentVersion} → {preview.NewVersion}\nMinecraft {preview.CurrentMinecraftVersion} → {preview.NewMinecraftVersion} · {GetLoaderLabel(preview.CurrentLoader)} → {GetLoaderLabel(preview.NewLoader)}\n新增 {preview.AddedCount} · 更新 {preview.UpdatedCount} · 移除 {preview.RemovedCount} · 旧实例有本地修改 {preview.LocallyChangedCount}",
                    TextWrapping = TextWrapping.Wrap
                };
                var details = new StackPanel { Spacing = 10 };
                details.Children.Add(nameInput);
                details.Children.Add(summary);
                if (preview.SupportsInPlaceUpdate)
                {
                    details.Children.Add(new TextBlock
                    {
                        Text = "就地更新会先暂存和校验文件。默认保留本地修改、世界存档、截图和游戏设置；整合包移除的文件也会留在实例中。",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = GetThemeBrush("SakanaMutedBrush")
                    });
                }
                else
                {
                    details.Children.Add(new TextBlock
                    {
                        Text = "此版本更改了 Minecraft 或加载器版本，不能就地更新；创建更新副本可以保留当前实例。",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = GetThemeBrush("SakanaMutedBrush")
                    });
                }

                var conflictChoices = new List<CheckBox>();
                if (preview.SupportsInPlaceUpdate && preview.ConflictCount > 0)
                {
                    details.Children.Add(new TextBlock
                    {
                        Text = $"本地冲突文件（{preview.ConflictCount}）· 勾选后才会覆盖",
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    });
                    var conflictsPanel = new StackPanel { Spacing = 4 };
                    foreach (var change in preview.Changes.Where(change => change.RequiresConflictChoice))
                    {
                        var choice = new CheckBox
                        {
                            Content = new TextBlock
                            {
                                Text = $"{change.Path}{(change.IsPersonalData ? " · 个人数据" : " · 本地修改")}",
                                TextTrimming = TextTrimming.CharacterEllipsis
                            },
                            Tag = change.Path,
                            IsChecked = false
                        };
                        conflictChoices.Add(choice);
                        conflictsPanel.Children.Add(choice);
                    }

                    details.Children.Add(new ScrollViewer
                    {
                        Content = conflictsPanel,
                        MaxHeight = 180,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    });
                }

                if (preview.Changes.Count > 0)
                {
                    var changesPanel = new StackPanel { Spacing = 4 };
                    foreach (var change in preview.Changes.Take(120))
                    {
                        var label = change.Kind switch
                        {
                            ModrinthPackChangeKind.Added => "新增",
                            ModrinthPackChangeKind.Updated => "更新",
                            ModrinthPackChangeKind.Removed => "移除",
                            _ => "本地改动"
                        };
                        var localLabel = change.IsPersonalData
                            ? " · 个人数据"
                            : change.Kind == ModrinthPackChangeKind.Added && change.HasLocalFile
                                ? " · 旧实例存在同名文件"
                            : change.HasLocalChanges
                                ? " · 旧实例中已修改"
                                : string.Empty;
                        changesPanel.Children.Add(new TextBlock
                        {
                            Text = $"{label} · {change.Path}{localLabel}",
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            FontSize = 12
                        });
                    }

                    if (preview.Changes.Count > 120)
                    {
                        changesPanel.Children.Add(new TextBlock
                        {
                            Text = $"另有 {preview.Changes.Count - 120} 项未展开。",
                            FontSize = 12
                        });
                    }

                    details.Children.Add(new ScrollViewer
                    {
                        Content = changesPanel,
                        MaxHeight = 260,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    });
                }

                details.Children.Add(new TextBlock
                {
                    Text = "就地更新不会删除旧版文件，也不会迁移世界存档、截图或其他个人数据。未勾选的本地冲突会保留原样。",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = GetThemeBrush("SakanaMutedBrush")
                });

                var previewDialog = new ContentDialog
                {
                    Title = "整合包变更预览",
                    Content = new ScrollViewer
                    {
                        Content = details,
                        MaxHeight = 520,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    },
                    PrimaryButtonText = preview.SupportsInPlaceUpdate ? "就地更新此实例" : "创建更新副本",
                    SecondaryButtonText = preview.SupportsInPlaceUpdate ? "创建更新副本" : null,
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot
                };
                var previewResult = await DialogHelper.ShowSafeAsync(previewDialog, XamlRoot);
                if (previewResult == ContentDialogResult.Primary && preview.SupportsInPlaceUpdate)
                {
                    var selectedConflicts = conflictChoices
                        .Where(choice => choice.IsChecked == true && choice.Tag is string)
                        .Select(choice => (string)choice.Tag!)
                        .ToArray();
                    if (selectedConflicts.Length > 0)
                    {
                        var confirmation = new ContentDialog
                        {
                            Title = "确认覆盖本地文件",
                            Content = AppLanguageService.Format("你选择覆盖 {0} 个本地修改文件。Sakana 会先备份这些文件；如果更新失败会尝试自动恢复。未勾选的冲突和整合包移除的文件会保留。", selectedConflicts.Length),
                            PrimaryButtonText = "覆盖所选文件并更新",
                            CloseButtonText = "返回",
                            DefaultButton = ContentDialogButton.Close
                        };
                        if (await DialogHelper.ShowSafeAsync(confirmation, XamlRoot) != ContentDialogResult.Primary) return;
                    }

                    var updateProgressDialog = new ContentDialog
                    {
                        Title = "正在更新整合包",
                        Content = new StackPanel
                        {
                            Spacing = 12,
                            Children =
                            {
                                new ProgressRing { IsActive = true, Width = 32, Height = 32 },
                                new TextBlock
                                {
                                    Text = "正在验证并暂存文件，然后安全应用更新。大型整合包可能需要一些时间。",
                                    TextWrapping = TextWrapping.Wrap
                                }
                            }
                        }
                    };
                    ModrinthModpackUpdateResult? updateResult = null;
                    await DialogHelper.RunWithProgressDialogAsync(updateProgressDialog, XamlRoot, async () =>
                    {
                        updateResult = await ViewModel.ApplyModrinthPackUpdateAsync(
                            profileId,
                            archivePath,
                            selectedVersion.VersionId,
                            selectedVersion.VersionNumber,
                            selectedConflicts);
                    });
                    if (updateResult is null) return;
                    RepairInfoBar.Severity = InfoBarSeverity.Success;
                    RepairInfoBar.Title = "整合包已就地更新";
                    RepairInfoBar.Message = AppLanguageService.Format("新增 {0} 个文件，更新 {1} 个文件；保留本地文件 {2} 个，保留整合包移除文件 {3} 个。", updateResult.InstalledFiles, updateResult.UpdatedFiles, updateResult.PreservedLocalFiles, updateResult.RetainedRemovedFiles);
                    RepairInfoBar.IsOpen = true;
                }
                else if (previewResult == ContentDialogResult.Secondary ||
                    (previewResult == ContentDialogResult.Primary && !preview.SupportsInPlaceUpdate))
                {
                    await ImportModrinthPackArchiveAsync(
                        archivePath,
                        profile.ModrinthProjectId,
                        selectedVersion.VersionId,
                        selectedVersion.VersionNumber,
                        nameInput.Text);
                }
            }
            finally
            {
                if (stagingDirectory is not null && Directory.Exists(stagingDirectory))
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The user can cancel the version picker, preview, or download.
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("modpack.update_failed", "The Modrinth pack update could not be completed.", exception);
            ShowError("无法完成整合包更新", "更新失败后 Sakana 会尝试恢复原文件。请查看错误详情；若提示恢复目录，请先保留该目录。", exception.Message);
        }
    }

    private static string CreateUpdatedInstanceName(string currentName, string versionNumber)
    {
        var suffix = $" - {versionNumber}";
        if (suffix.Length >= 40) suffix = suffix[..39];
        var prefixLength = Math.Max(1, 40 - suffix.Length);
        var prefix = currentName.Length > prefixLength ? currentName[..prefixLength] : currentName;
        return prefix + suffix;
    }

    private static string GetLoaderLabel(MinecraftLoaderType loaderType) => loaderType switch
    {
        MinecraftLoaderType.Fabric => "Fabric",
        MinecraftLoaderType.Quilt => "Quilt",
        MinecraftLoaderType.Forge => "Forge",
        MinecraftLoaderType.NeoForge => "NeoForge",
        _ => "原版"
    };

    private async void RenameProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null)
        {
            return;
        }

        var nameInput = new TextBox
        {
            Header = "实例名称",
            Text = profile.Name,
            MaxLength = 64
        };
        var dialog = new ContentDialog
        {
            Title = "重命名实例",
            Content = nameInput,
            PrimaryButtonText = "保存",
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
            await ViewModel.RenameProfileAsync(profileId, nameInput.Text);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "实例已重命名";
            RepairInfoBar.Message = AppLanguageService.Format("新名称：{0}", nameInput.Text.Trim());
            RepairInfoBar.IsOpen = true;
            ErrorInfoBar.IsOpen = false;
            await App.CurrentApp.Logger.InformationAsync("profile.renamed", $"Renamed instance {profile.Name} to {nameInput.Text.Trim()}.");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.rename_failed", "The Minecraft instance could not be renamed.", exception);
            ShowError("无法重命名实例", string.Empty, exception.Message);
        }
    }

    private void OpenInstanceFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        try
        {
            var instanceGameDirectory = ViewModel.GetInstanceGameDirectory(profileId);
            Directory.CreateDirectory(instanceGameDirectory);
            var startInfo = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = true };
            startInfo.ArgumentList.Add(instanceGameDirectory);
            Process.Start(startInfo);
        }
        catch (Exception exception)
        {
            ShowError("无法打开实例文件夹", "请检查实例数据目录是否可访问。", exception.Message);
        }
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null)
        {
            return;
        }

        var directory = ViewModel.GetInstanceGameDirectory(profileId);
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format("确定删除“{0}”及其实例文件吗？这会删除该实例的游戏文件、模组、配置、世界存档、资源包、光影包和存档内的数据包。", profile.Name),
            TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format("内容目录：{0}\nSakana 的共享下载缓存会保留；导入时复制到 Sakana 的整合包文件会删除，原始文件不会改动。", directory),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });

        var dialog = new ContentDialog
        {
            Title = "删除 Minecraft 实例？",
            Content = details,
            PrimaryButtonText = "删除实例和文件",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            var filesDeleted = await ViewModel.DeleteProfileAsync(profileId);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ErrorInfoBar.IsOpen = false;
            RepairInfoBar.Severity = filesDeleted ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            RepairInfoBar.Title = filesDeleted ? "实例和文件已删除" : "实例已删除，文件清理稍后重试";
            RepairInfoBar.Message = filesDeleted
                ? "实例已从列表移除，实例目录和导入副本已删除；共享下载缓存保留供其他实例复用。"
                : "实例已从列表移除。部分文件正被占用，Sakana 会在下次启动时重试清理。";
            RepairInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync(
                "profile.deleted",
                filesDeleted
                    ? $"Deleted instance {profile.Name} and its instance files."
                    : $"Removed instance {profile.Name}; some files remain queued for cleanup.");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.delete_failed", "The Minecraft instance could not be deleted.", exception);
            ShowError("无法删除实例", "请先取消安装或停止正在运行的 Minecraft，然后重试。", exception.Message);
        }
    }

    private async void ImportModpack_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ImportModpackArchiveAsync();
        }
        catch (OperationCanceledException)
        {
            // The native picker may report cancellation when the user dismisses it.
        }
        catch (Exception exception)
        {
            var details = exception is COMException comException
                ? $"HRESULT 0x{unchecked((uint)comException.HResult):X8}"
                : exception.Message;
            await App.CurrentApp.Logger.ErrorAsync(
                "modpack.import_flow_failed",
                $"The modpack import flow could not be opened. {details}",
                exception);
            ShowError("无法打开整合包导入", "文件选择器或导入窗口发生错误；Sakana 仍可继续使用。", details);
        }
    }

    private async Task ImportPrismArchiveFromPathAsync(string archivePath)
    {
        try
        {
            var desc = await App.CurrentApp.LauncherService.InspectPrismArchiveAsync(archivePath);
            var nameBox = new TextBox
            {
                Header = "实例名称",
                Text = desc.Name.Length > 64 ? desc.Name[..64] : desc.Name,
                MaxLength = 64
            };
            var loaderLabel = desc.LoaderType == MinecraftLoaderType.Vanilla
                ? "原版（Vanilla）"
                : $"{desc.LoaderType} {desc.LoaderVersion}";
            var contentTags = new List<string>();
            if (desc.HasWorlds) contentTags.Add("单人世界");
            if (desc.HasMods) contentTags.Add("模组");
            if (desc.HasResourcePacks) contentTags.Add("资源包");
            if (desc.HasShaderPacks) contentTags.Add("光影包");
            if (!string.IsNullOrWhiteSpace(desc.Notes)) contentTags.Add("实例备注");

            var installNowCheck = new CheckBox { Content = "导入后立即补全官方游戏与加载器文件（推荐）", IsChecked = true };
            var panel = new StackPanel { Spacing = 10, Width = 460 };
            panel.Children.Add(new TextBlock
            {
                Text = AppLanguageService.Format("检测到 Prism / MultiMC 实例：Minecraft {0} · {1}", desc.MinecraftVersion, AppLanguageService.T(loaderLabel)),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"共 {desc.FileCount:N0} 个游戏文件（{PlaytimeFormatter.FormatFileSize(desc.UncompressedBytes)}）" +
                    (contentTags.Count > 0 ? $" · 包含：{string.Join("、", contentTags)}" : string.Empty),
                FontSize = 12,
                Foreground = GetThemeBrush("SakanaMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(nameBox);
            panel.Children.Add(installNowCheck);

            var dialog = new ContentDialog
            {
                Title = "导入 Prism / MultiMC 实例",
                Content = panel,
                PrimaryButtonText = "开始导入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            var targetName = string.IsNullOrWhiteSpace(nameBox.Text) ? desc.Name : nameBox.Text.Trim();
            using var importCts = new CancellationTokenSource();
            var transientId = ViewModel.BeginTransientImportCard(
                targetName,
                desc.MinecraftVersion,
                desc.LoaderType,
                desc.LoaderVersion,
                "正在解压 Prism / MultiMC 实例…",
                importCts);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ErrorInfoBar.IsOpen = false;

            InstanceProfile created;
            try
            {
                created = await App.CurrentApp.LauncherService.ImportPrismArchiveAsync(archivePath, targetName, importCts.Token);
                ViewModel.CommitTransientImportCard(transientId, created, keepInstallingState: installNowCheck.IsChecked == true);
                RefreshGroupFilterOptions();
                ApplyLibraryFilter();
                UpdateLibraryListVisibility();
            }
            catch
            {
                ViewModel.RollbackTransientImportCard(transientId);
                ApplyLibraryFilter();
                UpdateLibraryListVisibility();
                throw;
            }

            if (installNowCheck.IsChecked == true)
            {
                RepairInfoBar.Severity = InfoBarSeverity.Success;
                RepairInfoBar.Title = "Prism / MultiMC 实例已导入";
                RepairInfoBar.Message = AppLanguageService.Format("实例「{0}」已加入实例库，正在补全核心与加载器文件…", created.Name);
                RepairInfoBar.IsOpen = true;
                try
                {
                    await ViewModel.InstallProfileAsync(created.Id);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception installEx)
                {
                    await App.CurrentApp.Logger.ErrorAsync("prism.install_failed", "Imported Prism instance installation failed.", installEx);
                    ShowError("核心文件补全失败", "实例已保留在实例库中，可稍后点击安装重试。", installEx.Message);
                }
            }
            else
            {
                RepairInfoBar.Severity = InfoBarSeverity.Success;
                RepairInfoBar.Title = "Prism / MultiMC 实例已导入";
                RepairInfoBar.Message = AppLanguageService.Format("实例「{0}」已加入实例库，可点击安装补全核心文件。", created.Name);
                RepairInfoBar.IsOpen = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("prism.import_failed", "The Prism/MultiMC archive could not be imported.", exception);
            ShowError("导入 Prism / MultiMC 实例失败", "无法解析或导入所选压缩包。", exception.Message);
        }
    }

    private async void ImportExternalMinecraft_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var defaultDotMc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
            var currentRoot = Directory.Exists(defaultDotMc) ? defaultDotMc : string.Empty;

            var pathBox = new TextBox
            {
                Header = ".minecraft 或 PCL2 / HMCL 目录",
                Text = currentRoot,
                PlaceholderText = @"例如 C:\Users\你的用户名\AppData\Roaming\.minecraft"
            };
            var browseBtn = new Button { Content = "浏览目录…", VerticalAlignment = VerticalAlignment.Bottom };
            var scanBtn = new Button { Content = "扫描版本", VerticalAlignment = VerticalAlignment.Bottom };
            var pathRow = new Grid { ColumnSpacing = 8 };
            pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pathRow.Children.Add(pathBox);
            Grid.SetColumn(browseBtn, 1);
            Grid.SetColumn(scanBtn, 2);
            pathRow.Children.Add(browseBtn);
            pathRow.Children.Add(scanBtn);

            var versionCombo = new ComboBox { Header = "检测到可导入的版本", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "请先选择目录并扫描" };
            var statusText = new TextBlock { FontSize = 12, Foreground = GetThemeBrush("SakanaMutedBrush"), TextWrapping = TextWrapping.Wrap };
            var nameBox = new TextBox { Header = "导入后的 Sakana 实例名称", MaxLength = 64 };
            var copyWorldsCheck = new CheckBox { Content = "复制单人世界存档 (saves)", IsChecked = true };
            var copyModsCheck = new CheckBox { Content = "复制模组 (mods)", IsChecked = true };
            var copyPacksCheck = new CheckBox { Content = "复制配置、资源包、光影、截图与服务器列表", IsChecked = true };
            var installNowCheck = new CheckBox { Content = "导入后立即补全游戏核心与加载器文件", IsChecked = true };

            async Task ScanCurrentRootAsync()
            {
                var dir = pathBox.Text?.Trim();
                versionCombo.Items.Clear();
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    statusText.Text = "请选择包含 versions 文件夹的 .minecraft 或 PCL2 目录。";
                    return;
                }

                statusText.Text = "正在扫描版本列表…";
                try
                {
                    var found = await App.CurrentApp.LauncherService.ScanExternalMinecraftDirectoryAsync(dir);
                    if (found.Count == 0)
                    {
                        statusText.Text = AppLanguageService.T("该目录下未发现可导入的 Minecraft 版本（未找到 versions/<版本>/<版本>.json）。");
                        return;
                    }

                    foreach (var c in found)
                    {
                        var loader = c.LoaderType == MinecraftLoaderType.Vanilla ? "原版" : $"{c.LoaderType} {c.LoaderVersion}";
                        var iso = c.IsVersionIsolated ? "版本隔离" : "共享目录";
                        versionCombo.Items.Add(new ComboBoxItem
                        {
                            Content = $"{c.VersionName} · MC {c.MinecraftVersion} · {loader} · {iso}（{c.WorldCount} 存档 / {c.ModCount} 模组）",
                            Tag = c
                        });
                    }

                    versionCombo.SelectedIndex = 0;
                    statusText.Text = AppLanguageService.Format("共扫描到 {0} 个版本。原目录文件只会被安全复制，不会被修改或删除。", found.Count);
                }
                catch (Exception ex)
                {
                    statusText.Text = AppLanguageService.Format("扫描失败：{0}", ex.Message);
                }
            }

            versionCombo.SelectionChanged += (_, _) =>
            {
                if (versionCombo.SelectedItem is ComboBoxItem { Tag: ExternalMinecraftVersionCandidate c })
                {
                    nameBox.Text = c.VersionName;
                }
            };

            browseBtn.Click += async (_, _) =>
            {
                try
                {
                    var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
                    var folderPicker = new FolderPicker(windowId);
                    var folder = await folderPicker.PickSingleFolderAsync();
                    if (folder is not null)
                    {
                        pathBox.Text = folder.Path;
                        await ScanCurrentRootAsync();
                    }
                }
                catch (Exception exception)
                {
                    statusText.Text = AppLanguageService.Format("无法选择目录：{0}", exception.Message);
                }
            };
            scanBtn.Click += async (_, _) => await ScanCurrentRootAsync();

            var panel = new StackPanel { Spacing = 10, Width = 520 };
            panel.Children.Add(pathRow);
            panel.Children.Add(statusText);
            panel.Children.Add(versionCombo);
            panel.Children.Add(nameBox);
            panel.Children.Add(copyWorldsCheck);
            panel.Children.Add(copyModsCheck);
            panel.Children.Add(copyPacksCheck);
            panel.Children.Add(installNowCheck);

            if (!string.IsNullOrWhiteSpace(currentRoot))
            {
                _ = ScanCurrentRootAsync();
            }

            var dialog = new ContentDialog
            {
                Title = "从 .minecraft / PCL2 版本目录导入",
                Content = panel,
                PrimaryButtonText = "复制并导入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            dialog.Resources["ContentDialogMaxWidth"] = 600d;

            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
                versionCombo.SelectedItem is not ComboBoxItem { Tag: ExternalMinecraftVersionCandidate selected })
            {
                return;
            }

            var targetName = string.IsNullOrWhiteSpace(nameBox.Text) ? selected.VersionName : nameBox.Text.Trim();
            using var importCts = new CancellationTokenSource();
            var transientId = ViewModel.BeginTransientImportCard(
                targetName,
                selected.MinecraftVersion,
                selected.LoaderType,
                selected.LoaderVersion,
                "正在复制 .minecraft 实例文件…",
                importCts);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ErrorInfoBar.IsOpen = false;

            InstanceProfile created;
            try
            {
                created = await App.CurrentApp.LauncherService.ImportExternalMinecraftVersionAsync(
                    selected,
                    targetName,
                    copyWorlds: copyWorldsCheck.IsChecked == true,
                    copyMods: copyModsCheck.IsChecked == true,
                    copyConfigAndPacks: copyPacksCheck.IsChecked == true,
                    cancellationToken: importCts.Token);
                ViewModel.CommitTransientImportCard(transientId, created, keepInstallingState: installNowCheck.IsChecked == true);
                RefreshGroupFilterOptions();
                ApplyLibraryFilter();
                UpdateLibraryListVisibility();
            }
            catch
            {
                ViewModel.RollbackTransientImportCard(transientId);
                ApplyLibraryFilter();
                UpdateLibraryListVisibility();
                throw;
            }

            if (installNowCheck.IsChecked == true)
            {
                _ = ViewModel.InstallProfileAsync(created.Id);
            }

            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "外部实例导入成功";
            RepairInfoBar.Message = installNowCheck.IsChecked == true
                ? AppLanguageService.Format("已将「{0}」导入 Sakana 并在后台补全运行核心。", created.Name)
                : AppLanguageService.Format("已将「{0}」导入 Sakana 实例库。", created.Name);
            RepairInfoBar.IsOpen = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowError("从 .minecraft / PCL2 导入失败", "无法复制或导入所选版本目录。", exception.Message);
        }
    }

    private void ManageMods_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "mods"));
    }

    private void BrowseModrinthPacks_Click(object sender, RoutedEventArgs e)
    {
        App.CurrentApp.RequestNavigation("discover", new DiscoverNavArgs(null, "modpack"));
    }

    private async Task ImportModpackArchiveAsync()
    {
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
        var picker = new FileOpenPicker(windowId);
        picker.FileTypeFilter.Add(".mrpack");
        picker.FileTypeFilter.Add(".sakanapack");
        picker.FileTypeFilter.Add(".zip");
        picker.CommitButtonText = "导入整合包 / 备份";

        var selectedFile = await picker.PickSingleFileAsync();
        if (selectedFile is null)
        {
            return;
        }

        await ImportArchiveByExtensionAsync(selectedFile.Path);
    }

    private async Task ImportCurseForgePackArchiveAsync(string archivePath)
    {
        CurseForgeModpackDescription description;
        try
        {
            description = await ViewModel.InspectCurseForgePackAsync(archivePath);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("curseforge.modpack_inspect_failed", "The selected CurseForge ZIP modpack could not be read.", exception);
            ShowError("无法读取 ZIP 整合包", "请选择 CurseForge 导出的 Minecraft 整合包 ZIP。", exception.Message);
            return;
        }

        var nameInput = new TextBox
        {
            Header = "实例名称",
            Text = description.Name.Length <= 64 ? description.Name : description.Name[..64],
            MaxLength = 64
        };
        var loaderName = description.LoaderType switch
        {
            MinecraftLoaderType.Fabric => $"Fabric Loader {description.LoaderVersion}",
            MinecraftLoaderType.Quilt => $"Quilt Loader {description.LoaderVersion}",
            MinecraftLoaderType.Forge => $"Forge {description.LoaderVersion}",
            MinecraftLoaderType.NeoForge => $"NeoForge {description.LoaderVersion}",
            _ => "原版（Vanilla）"
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(nameInput);
        content.Children.Add(new TextBlock
        {
            Text = $"CurseForge · {description.Author}\nMinecraft {description.MinecraftVersion} · {loaderName}\n文件 {description.Files.Count} 个，overrides 配置文件 {description.OverrideFiles} 个。",
            TextWrapping = TextWrapping.Wrap
        });
        var optionalChoices = new List<CheckBox>();
        var optionalFiles = description.Files.Where(file => !file.Required).ToArray();
        if (optionalFiles.Length > 0)
        {
            content.Children.Add(new TextBlock { Text = "可选文件", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var choicesPanel = new StackPanel { Spacing = 6 };
            foreach (var optionalFile in optionalFiles)
            {
                var choice = new CheckBox
                {
                    Content = $"项目 {optionalFile.ProjectId} · 文件 {optionalFile.FileId}",
                    Tag = $"{optionalFile.ProjectId}:{optionalFile.FileId}",
                    IsChecked = true
                };
                optionalChoices.Add(choice);
                choicesPanel.Children.Add(choice);
            }

            content.Children.Add(new ScrollViewer
            {
                Content = choicesPanel,
                MaxHeight = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            });
        }

        if (description.Files.Count > 0)
        {
            content.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Informational,
                Title = "纯本地解析 manifest.json",
                Message = "Sakana 会自动安装 Minecraft、对应加载器并解压 overrides 配置；CurseForge manifest.json 仅记录模组项目/文件 ID，不直接包含 JAR，安装后会列出清单供你从合法来源手动下载并导入。"
            });
        }

        var dialog = new ContentDialog
        {
            Title = "导入 CurseForge 整合包",
            Content = content,
            PrimaryButtonText = "导入并安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        InstanceProfile profile;
        using var importCts = new CancellationTokenSource();
        var transientId = ViewModel.BeginTransientImportCard(
            nameInput.Text,
            description.MinecraftVersion,
            description.LoaderType,
            description.LoaderVersion,
            "正在导入整合包归档…",
            importCts);
        RefreshGroupFilterOptions();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
        ErrorInfoBar.IsOpen = false;
        try
        {
            profile = await ViewModel.ImportCurseForgePackAsync(
                archivePath,
                nameInput.Text,
                optionalChoices.Where(choice => choice.IsChecked == true).Select(choice => (string)choice.Tag).ToArray(),
                cancellationToken: importCts.Token,
                replaceTransientId: transientId);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
        }
        catch (OperationCanceledException) when (importCts.IsCancellationRequested)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            return;
        }
        catch (ProfileNameInUseException)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ShowError("配置名称已存在", "请为这个整合包输入一个不同的实例名称。", string.Empty);
            return;
        }
        catch (Exception exception)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            await App.CurrentApp.Logger.ErrorAsync("curseforge.modpack_import_failed", "The CurseForge modpack could not be imported.", exception);
            ShowError("无法导入 ZIP 整合包", "Sakana 无法创建这个整合包实例。", exception.Message);
            return;
        }

        try
        {
            var manualDownloads = await ViewModel.InstallProfileAsync(profile.Id);
            await OfferCurseForgeManualDownloadsAsync(profile.Id, manualDownloads);
        }
        catch (OperationCanceledException)
        {
            // The import remains in the library and can be installed later.
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("curseforge.modpack_install_failed", "The imported CurseForge modpack could not be installed.", exception);
            ShowError("整合包安装失败", "实例已保存在实例库中，可稍后重试。", exception.Message);
        }
    }

    private async Task ImportModrinthPackArchiveAsync(
        string archivePath,
        string? modrinthProjectId = null,
        string? modrinthVersionId = null,
        string? modrinthVersionNumber = null,
        string? suggestedInstanceName = null)
    {

        ModrinthModpackDescription description;
        try
        {
            description = await ViewModel.InspectModrinthPackAsync(archivePath);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("modpack.inspect_failed", "The selected Modrinth modpack could not be read.", exception);
            ShowError("无法读取整合包", "请选择有效的 Modrinth .mrpack 文件。", exception.Message);
            return;
        }

        var nameInput = new TextBox
        {
            Header = "实例名称",
            Text = !string.IsNullOrWhiteSpace(suggestedInstanceName)
                ? suggestedInstanceName.Length <= 40 ? suggestedInstanceName : suggestedInstanceName[..40]
                : description.Name.Length <= 40 ? description.Name : description.Name[..40],
            MaxLength = 40
        };
        var loaderName = description.LoaderType switch
        {
            MinecraftLoaderType.Fabric => $"Fabric Loader {description.LoaderVersion}",
            MinecraftLoaderType.Quilt => $"Quilt Loader {description.LoaderVersion}",
            MinecraftLoaderType.Forge => $"Forge {description.LoaderVersion}",
            MinecraftLoaderType.NeoForge => $"NeoForge {description.LoaderVersion}",
            _ => "原版（Vanilla）"
        };
        var information = new TextBlock
        {
            Text = $"Minecraft {description.MinecraftVersion} · {loaderName}\n必需文件：{description.RequiredClientFiles} 个。整合包的配置文件和资源会安装到这个实例中。",
            TextWrapping = TextWrapping.Wrap
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(nameInput);
        content.Children.Add(information);
        if (!string.IsNullOrWhiteSpace(description.Summary))
        {
            content.Children.Add(new TextBlock { Text = description.Summary, TextWrapping = TextWrapping.Wrap });
        }

        var optionalChoices = new List<CheckBox>();
        if (description.OptionalFiles.Count > 0)
        {
            content.Children.Add(new TextBlock { Text = "可选文件（默认勾选，可按需取消）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var optionalFilesPanel = new StackPanel { Spacing = 6 };
            foreach (var optionalFile in description.OptionalFiles)
            {
                var checkBox = new CheckBox
                {
                    Content = $"{optionalFile.Path} · {FormatFileSize(optionalFile.Size)}",
                    Tag = optionalFile.Path,
                    IsChecked = true
                };
                optionalChoices.Add(checkBox);
                optionalFilesPanel.Children.Add(checkBox);
            }

            content.Children.Add(new ScrollViewer
            {
                Content = optionalFilesPanel,
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            });
        }
        else
        {
            content.Children.Add(new TextBlock
            {
                Text = "此整合包没有可选客户端文件。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12
            });
        }

        var dialog = new ContentDialog
        {
            Title = "导入 Modrinth 整合包",
            Content = content,
            PrimaryButtonText = "导入并安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        var selectedOptionalFiles = optionalChoices
            .Where(checkBox => checkBox.IsChecked == true)
            .Select(checkBox => (string)checkBox.Tag)
            .ToArray();
        InstanceProfile profile;
        using var importCts = new CancellationTokenSource();
        var transientId = ViewModel.BeginTransientImportCard(
            nameInput.Text,
            description.MinecraftVersion,
            description.LoaderType,
            description.LoaderVersion,
            "正在导入整合包归档…",
            importCts);
        RefreshGroupFilterOptions();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
        ErrorInfoBar.IsOpen = false;
        try
        {
            profile = await ViewModel.ImportModrinthPackAsync(
                archivePath,
                nameInput.Text,
                selectedOptionalFiles,
                cancellationToken: importCts.Token,
                modrinthProjectId: modrinthProjectId,
                modrinthVersionId: modrinthVersionId,
                modrinthVersionNumber: modrinthVersionNumber,
                replaceTransientId: transientId);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
        }
        catch (OperationCanceledException) when (importCts.IsCancellationRequested)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            return;
        }
        catch (ProfileNameInUseException)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ShowError("配置名称已存在", "请为这个整合包输入一个不同的实例名称。", string.Empty);
            return;
        }
        catch (Exception exception)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            await App.CurrentApp.Logger.ErrorAsync("modpack.import_failed", "The Modrinth modpack could not be imported.", exception);
            ShowError("无法导入整合包", "Sakana 无法创建这个整合包实例。", exception.Message);
            return;
        }

        try
        {
            await ViewModel.InstallProfileAsync(profile.Id);
        }
        catch (OperationCanceledException)
        {
            // Installation can be cancelled from the instance card or downloads page.
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("modpack.install_failed", "The imported Modrinth modpack could not be installed.", exception);
            ShowError("整合包安装失败", "实例已保存在实例库中，可稍后重试。", exception.Message);
        }
    }

    private static string FormatFileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var size = (double)bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.#} {units[unit]}";
    }

    private async void CreateProfile_Click(object sender, RoutedEventArgs e)
    {
        var nameInput = new TextBox { Text = "我的世界", PlaceholderText = "例如：生存世界", MaxLength = 40 };
        var filteredVersions = new ObservableCollection<MinecraftGameVersion>();
        var versionSearchInput = new TextBox
        {
            PlaceholderText = "搜索版本号，例如：1.21.4 或 25w15a",
            MaxLength = 40
        };
        var includeSnapshotsCheck = new CheckBox { Content = "显示快照版（Snapshot）", IsChecked = false, MinWidth = 0 };
        var includeHistoricalCheck = new CheckBox { Content = "显示远古版（Beta/Alpha）", IsChecked = false, MinWidth = 0 };
        var versionTypeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        versionTypeRow.Children.Add(includeSnapshotsCheck);
        versionTypeRow.Children.Add(includeHistoricalCheck);
        var installImmediatelyCheck = new CheckBox { Content = "创建后立即安装游戏文件与 Java 运行时（推荐）", IsChecked = true };
        var versionInput = new ComboBox
        {
            ItemsSource = filteredVersions,
            DisplayMemberPath = nameof(MinecraftGameVersion.Id),
            IsTextSearchEnabled = true,
            MaxDropDownHeight = 360,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var versionStatus = new TextBlock
        {
            Text = "正在读取 Minecraft 版本列表…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        var retryVersionLoadButton = new Button
        {
            Content = "重试加载版本",
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed
        };
        ContentDialog dialog = null!;

        var vanillaLoaderItem = new ComboBoxItem { Content = "原版（Vanilla）", Tag = MinecraftLoaderType.Vanilla };
        var fabricLoaderItem = new ComboBoxItem { Content = "Fabric", Tag = MinecraftLoaderType.Fabric };
        var quiltLoaderItem = new ComboBoxItem { Content = "Quilt", Tag = MinecraftLoaderType.Quilt };
        var forgeLoaderItem = new ComboBoxItem { Content = "Forge", Tag = MinecraftLoaderType.Forge };
        var neoForgeLoaderItem = new ComboBoxItem { Content = "NeoForge", Tag = MinecraftLoaderType.NeoForge };
        var loaderInput = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = vanillaLoaderItem
        };
        loaderInput.Items.Add(vanillaLoaderItem);
        loaderInput.Items.Add(fabricLoaderItem);
        loaderInput.Items.Add(quiltLoaderItem);
        loaderInput.Items.Add(forgeLoaderItem);
        loaderInput.Items.Add(neoForgeLoaderItem);
        loaderInput.SelectedItem = vanillaLoaderItem;

        var loaderVersionInput = new ComboBox
        {
            DisplayMemberPath = nameof(MinecraftLoaderVersion.Version),
            IsTextSearchEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        var loaderVersionStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var loadingCancellation = new CancellationTokenSource();
        var loadingToken = loadingCancellation.Token;
        CancellationTokenSource? activeLoaderRefreshCts = null;
        var loaderRefreshSequence = 0;

        async Task RefreshLoaderVersionsAsync()
        {
            if (loadingToken.IsCancellationRequested) return;

            var loaderType = (loaderInput.SelectedItem as ComboBoxItem)?.Tag;
            var selectedVersion = versionInput.SelectedItem as MinecraftGameVersion;
            var showLoader = loaderType is MinecraftLoaderType.Fabric or MinecraftLoaderType.Quilt or MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge;
            var loaderName = loaderType?.ToString() ?? "加载器";
            loaderVersionInput.Visibility = showLoader ? Visibility.Visible : Visibility.Collapsed;
            loaderVersionStatus.Visibility = showLoader ? Visibility.Visible : Visibility.Collapsed;

            activeLoaderRefreshCts?.Cancel();
            activeLoaderRefreshCts?.Dispose();
            activeLoaderRefreshCts = null;
            var requestId = ++loaderRefreshSequence;

            if (!showLoader || selectedVersion is null || loaderType is not MinecraftLoaderType selectedLoaderType)
            {
                return;
            }

            var requestCts = CancellationTokenSource.CreateLinkedTokenSource(loadingToken);
            requestCts.CancelAfter(TimeSpan.FromSeconds(15));
            activeLoaderRefreshCts = requestCts;
            var requestToken = requestCts.Token;

            loaderVersionInput.IsEnabled = false;
            loaderVersionInput.ItemsSource = null;
            loaderVersionStatus.Text = $"正在读取兼容的 {loaderName} Loader 版本…";
            try
            {
                await ViewModel.LoadLoaderVersionsAsync(selectedLoaderType, selectedVersion.Id, requestToken);
                if (requestId != loaderRefreshSequence || loadingToken.IsCancellationRequested)
                {
                    return;
                }

                loaderVersionInput.ItemsSource = ViewModel.AvailableLoaderVersions;
                loaderVersionInput.SelectedItem = ViewModel.AvailableLoaderVersions.FirstOrDefault(item => item.IsStable)
                    ?? ViewModel.AvailableLoaderVersions.FirstOrDefault();
                loaderVersionStatus.Text = loaderVersionInput.SelectedItem is null
                    ? $"Minecraft {selectedVersion.Id} 暂无可用的 {loaderName} Loader 版本。"
                    : $"已加载 {ViewModel.AvailableLoaderVersions.Count} 个版本，默认选择最新稳定版。";
            }
            catch (OperationCanceledException) when (requestId != loaderRefreshSequence || loadingToken.IsCancellationRequested)
            {
                // Superseded by a newer selection or the dialog was closed.
                return;
            }
            catch (Exception exception)
            {
                if (requestId != loaderRefreshSequence || loadingToken.IsCancellationRequested)
                {
                    return;
                }

                loaderVersionInput.ItemsSource = null;
                loaderVersionStatus.Text = exception is OperationCanceledException
                    ? $"读取 {loaderName} 版本超时，请切换版本重试或检查网络设置。"
                    : $"无法读取 {loaderName} 版本：{exception.Message}";
            }
            finally
            {
                if (requestId == loaderRefreshSequence && !loadingToken.IsCancellationRequested)
                {
                    loaderVersionInput.IsEnabled = true;
                }
            }
        }

        loaderInput.SelectionChanged += async (_, _) => await RefreshLoaderVersionsAsync();
        var filteringVersions = false;
        versionSearchInput.TextChanged += async (_, _) =>
        {
            if (loadingToken.IsCancellationRequested) return;

            var previousSelection = (versionInput.SelectedItem as MinecraftGameVersion)?.Id;
            var query = versionSearchInput.Text.Trim();
            var matchingVersions = ViewModel.AvailableVersions
                .Where(item => item.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            filteringVersions = true;
            filteredVersions.Clear();
            foreach (var item in matchingVersions)
            {
                filteredVersions.Add(item);
            }

            versionInput.SelectedItem = matchingVersions.FirstOrDefault(item => item.Id == previousSelection)
                ?? matchingVersions.FirstOrDefault();
            filteringVersions = false;

            var currentSelection = (versionInput.SelectedItem as MinecraftGameVersion)?.Id;
            if (!string.Equals(previousSelection, currentSelection, StringComparison.Ordinal))
            {
                await RefreshLoaderVersionsAsync();
            }

            if (!loadingToken.IsCancellationRequested)
            {
                dialog.IsPrimaryButtonEnabled = versionInput.SelectedItem is not null;
            }
        };
        versionInput.SelectionChanged += async (_, _) =>
        {
            if (!filteringVersions)
            {
                await RefreshLoaderVersionsAsync();
            }
        };
        async Task LoadVersionOptionsAsync()
        {
            if (loadingToken.IsCancellationRequested) return;

            dialog.IsPrimaryButtonEnabled = false;
            retryVersionLoadButton.IsEnabled = false;
            retryVersionLoadButton.Visibility = Visibility.Collapsed;
            versionStatus.Text = "正在读取 Minecraft 版本列表…";
            try
            {
                using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(loadingToken);
                attemptCancellation.CancelAfter(TimeSpan.FromSeconds(20));
                await ViewModel.LoadAvailableVersionsAsync(
                    attemptCancellation.Token,
                    includeSnapshots: includeSnapshotsCheck.IsChecked == true,
                    includeHistorical: includeHistoricalCheck.IsChecked == true);
                if (loadingToken.IsCancellationRequested) return;

                var query = versionSearchInput.Text.Trim();
                var matchingVersions = ViewModel.AvailableVersions
                    .Where(item => item.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                filteringVersions = true;
                filteredVersions.Clear();
                foreach (var item in matchingVersions)
                {
                    filteredVersions.Add(item);
                }

                versionInput.SelectedItem = matchingVersions.FirstOrDefault(version => version.IsLatestRelease)
                    ?? matchingVersions.FirstOrDefault();
                filteringVersions = false;
                dialog.IsPrimaryButtonEnabled = versionInput.SelectedItem is not null;
                versionStatus.Text = matchingVersions.Length == 0
                    ? "没有匹配的版本，请修改搜索或勾选快照/远古版。"
                    : $"已加载 {ViewModel.AvailableVersions.Count} 个可用版本。";
            }
            catch (OperationCanceledException) when (loadingToken.IsCancellationRequested)
            {
                // The dialog was closed while the request was in flight.
            }
            catch (Exception exception)
            {
                filteringVersions = false;
                versionStatus.Text = exception is OperationCanceledException
                    ? "读取版本列表超时，请检查网络后重试。"
                    : $"无法读取版本列表：{exception.Message}";
                retryVersionLoadButton.Visibility = Visibility.Visible;
                await App.CurrentApp.Logger.ErrorAsync("versions.load_failed", "Could not load the official Minecraft release manifest.", exception);
            }
            finally
            {
                retryVersionLoadButton.IsEnabled = true;
            }
        }

        Task currentVersionLoad = Task.CompletedTask;
        retryVersionLoadButton.Click += async (_, _) =>
        {
            currentVersionLoad = LoadVersionOptionsAsync();
            await currentVersionLoad;
        };
        includeSnapshotsCheck.Checked += async (_, _) => { currentVersionLoad = LoadVersionOptionsAsync(); await currentVersionLoad; };
        includeSnapshotsCheck.Unchecked += async (_, _) => { currentVersionLoad = LoadVersionOptionsAsync(); await currentVersionLoad; };
        includeHistoricalCheck.Checked += async (_, _) => { currentVersionLoad = LoadVersionOptionsAsync(); await currentVersionLoad; };
        includeHistoricalCheck.Unchecked += async (_, _) => { currentVersionLoad = LoadVersionOptionsAsync(); await currentVersionLoad; };

        var fields = new StackPanel { Spacing = 10 };
        fields.Children.Add(new TextBlock { Text = "配置名称" });
        fields.Children.Add(nameInput);
        fields.Children.Add(new TextBlock { Text = "Minecraft 版本" });
        fields.Children.Add(versionTypeRow);
        fields.Children.Add(versionSearchInput);
        fields.Children.Add(versionStatus);
        fields.Children.Add(retryVersionLoadButton);
        fields.Children.Add(versionInput);
        fields.Children.Add(new TextBlock { Text = "游戏加载器" });
        fields.Children.Add(loaderInput);
        fields.Children.Add(loaderVersionInput);
        fields.Children.Add(loaderVersionStatus);
        fields.Children.Add(installImmediatelyCheck);
        fields.Children.Add(new TextBlock
        {
            Text = "安装会下载游戏文件与匹配的 Java 运行时。Fabric、Quilt、Forge 和 NeoForge 实例还会安装对应加载器；启动游戏仍需连接 Minecraft Java 账户。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });

        dialog = new ContentDialog
        {
            Title = "新建 Minecraft 实例",
            Content = fields,
            PrimaryButtonText = "创建配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot
        };

        currentVersionLoad = LoadVersionOptionsAsync();
        ContentDialogResult? dialogResult;
        try
        {
            dialogResult = await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
        }
        finally
        {
            loadingCancellation.Cancel();
            activeLoaderRefreshCts?.Dispose();
            await currentVersionLoad;
            loadingCancellation.Dispose();
        }

        if (dialogResult != ContentDialogResult.Primary)
        {
            return;
        }

        if (versionInput.SelectedItem is not MinecraftGameVersion version)
        {
            ShowError("请选择 Minecraft 版本", "版本列表中没有可用项目。", string.Empty);
            return;
        }

        if ((loaderInput.SelectedItem as ComboBoxItem)?.Tag is not MinecraftLoaderType loaderType)
        {
            ShowError("请选择游戏加载器", "加载器选项无效。", string.Empty);
            return;
        }

        var requiresLoaderVersion = loaderType is MinecraftLoaderType.Fabric or MinecraftLoaderType.Quilt or MinecraftLoaderType.Forge or MinecraftLoaderType.NeoForge;
        var loaderVersion = requiresLoaderVersion
            ? (loaderVersionInput.SelectedItem as MinecraftLoaderVersion)?.Version
            : null;
        if (requiresLoaderVersion && string.IsNullOrWhiteSpace(loaderVersion))
        {
            ShowError(AppLanguageService.Format("没有可用的 {0} Loader", loaderType), "请检查网络连接和 Minecraft 版本后重试。", string.Empty);
            return;
        }

        try
        {
            var createdProfile = await ViewModel.CreateProfileAsync(nameInput.Text, version.Id, loaderType, loaderVersion);
            ErrorInfoBar.IsOpen = false;
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();

            if (installImmediatelyCheck.IsChecked == true)
            {
                _ = InstallCreatedProfileAsync(createdProfile.Id);
            }
        }
        catch (ProfileNameInUseException)
        {
            ShowError("配置名称已存在", "请换一个名称再试。", string.Empty);
            nameInput.Focus(FocusState.Programmatic);
        }
        catch (ArgumentException exception)
        {
            ShowError("配置资料有误", string.Empty, exception.Message);
            nameInput.Focus(FocusState.Programmatic);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.create_failed", "Could not save an instance profile.", exception);
            ShowError("无法创建配置", "保存失败。请查看 Sakana 日志后重试。", exception.Message);
        }
    }

    private async Task InstallCreatedProfileAsync(Guid profileId)
    {
        try
        {
            var manualDownloads = await ViewModel.InstallProfileAsync(profileId);
            await OfferCurseForgeManualDownloadsAsync(profileId, manualDownloads);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.auto_install_failed", "Auto-installation after instance creation failed.", exception);
            ShowError("自动安装未完成", "实例已创建，但安装游戏文件时出现问题，可点击卡片上的「安装」重试。", exception.Message);
        }
    }

    private async void InstallProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        ErrorInfoBar.IsOpen = false;
        try
        {
            var manualDownloads = await ViewModel.InstallProfileAsync(profileId);
            await OfferCurseForgeManualDownloadsAsync(profileId, manualDownloads);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is initiated by the user from the install card or downloads page.
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.install_failed", "The Minecraft files could not be installed.", exception);
            ShowError("安装失败", "请查看下载中心或 Sakana 日志，然后重试。", exception.Message);
        }
    }

    private void CancelInstall_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid profileId })
        {
            ViewModel.CancelInstall(profileId);
        }
    }

    private async Task OfferCurseForgeManualDownloadsAsync(Guid profileId, IReadOnlyList<CurseForgeManualDownload> manualDownloads)
    {
        if (manualDownloads.Count == 0)
        {
            return;
        }

        using var dialogCancellation = new CancellationTokenSource();
        var lookupCancellationToken = dialogCancellation.Token;
        var lookupTask = Task.CompletedTask;
        var linkError = new InfoBar { Severity = InfoBarSeverity.Error };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format(
                "Minecraft、加载器和整合包配置已安装。还有 {0} 个模组需要手动下载。逐个打开 CurseForge 文件页，下载 JAR 后选择文件导入。",
                manualDownloads.Count),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(linkError);

        const int pageSize = 50;
        var pageIndex = 0;
        var pageCount = (manualDownloads.Count + pageSize - 1) / pageSize;
        var linksPanel = new StackPanel { Spacing = 4 };
        var pageLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var previousPageButton = new Button { Content = "上一页" };
        var nextPageButton = new Button { Content = "下一页" };

        void SetFileButtonsEnabled(bool enabled)
        {
            foreach (var button in linksPanel.Children.OfType<Button>())
            {
                button.IsEnabled = enabled;
            }

            previousPageButton.IsEnabled = enabled && pageIndex > 0;
            nextPageButton.IsEnabled = enabled && pageIndex + 1 < pageCount;
        }

        void ShowLinkError(string title, CurseForgeManualDownload file)
        {
            linkError.Title = AppLanguageService.T(title);
            linkError.Message = AppLanguageService.Format(
                "项目 {0} · 文件 {1}。请重试。", file.ProjectId, file.FileId);
            linkError.IsOpen = true;
        }

        async Task OpenFilePageAsync(CurseForgeManualDownload file, Button button)
        {
            linkError.IsOpen = false;
            SetFileButtonsEnabled(false);
            var originalLabel = button.Content;
            button.Content = AppLanguageService.T("正在查找 CurseForge 文件页…");
            Uri? pageUri = null;
            try
            {
                pageUri = await App.CurrentApp.CurseForgeFilePageResolver.ResolveAsync(
                    file.ProjectId, file.FileId, lookupCancellationToken);
                lookupCancellationToken.ThrowIfCancellationRequested();

                if (pageUri is null)
                {
                    ShowLinkError("找不到 CurseForge 文件页", file);
                }
                else if (!await Windows.System.Launcher.LaunchUriAsync(pageUri) &&
                         !lookupCancellationToken.IsCancellationRequested)
                {
                    ShowLinkError("无法打开 CurseForge 页面", file);
                }
            }
            catch (OperationCanceledException) when (lookupCancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!lookupCancellationToken.IsCancellationRequested)
                {
                    ShowLinkError(pageUri is null ? "找不到 CurseForge 文件页" : "无法打开 CurseForge 页面", file);
                    await App.CurrentApp.Logger.ErrorAsync(
                        "curseforge.manual_page_open_failed", "A CurseForge file page could not be resolved or opened.", exception);
                }
            }
            finally
            {
                if (!lookupCancellationToken.IsCancellationRequested)
                {
                    button.Content = originalLabel;
                    SetFileButtonsEnabled(true);
                }
            }
        }

        void RenderManualDownloadPage()
        {
            linkError.IsOpen = false;
            linksPanel.Children.Clear();
            foreach (var file in manualDownloads.Skip(pageIndex * pageSize).Take(pageSize))
            {
                var openPageButton = new Button
                {
                    Content = AppLanguageService.Format("项目 {0} · 文件 {1} ↗", file.ProjectId, file.FileId),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                openPageButton.Click += (_, _) =>
                {
                    if (lookupTask.IsCompleted && !lookupCancellationToken.IsCancellationRequested)
                    {
                        lookupTask = OpenFilePageAsync(file, openPageButton);
                    }
                };
                linksPanel.Children.Add(openPageButton);
            }

            pageLabel.Text = AppLanguageService.Format(
                "第 {0} / {1} 页 · 共 {2} 个文件", pageIndex + 1, pageCount, manualDownloads.Count);
            SetFileButtonsEnabled(true);
        }

        previousPageButton.Click += (_, _) =>
        {
            if (pageIndex > 0) pageIndex--;
            RenderManualDownloadPage();
        };
        nextPageButton.Click += (_, _) =>
        {
            if (pageIndex + 1 < pageCount) pageIndex++;
            RenderManualDownloadPage();
        };
        RenderManualDownloadPage();
        var pageNavigation = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        pageNavigation.Children.Add(previousPageButton);
        pageNavigation.Children.Add(pageLabel);
        pageNavigation.Children.Add(nextPageButton);

        content.Children.Add(new ScrollViewer
        {
            Content = linksPanel,
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        content.Children.Add(pageNavigation);

        var dialog = new ContentDialog
        {
            Title = "需要从 CurseForge 手动下载",
            Content = content,
            PrimaryButtonText = "选择已下载的 JAR",
            CloseButtonText = "稍后处理",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        dialog.Closed += (_, _) => dialogCancellation.Cancel();
        var dialogResult = await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
        dialogCancellation.Cancel();
        await lookupTask;
        if (dialogResult != ContentDialogResult.Primary)
        {
            return;
        }

        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
        var picker = new FileOpenPicker(windowId);
        picker.FileTypeFilter.Add(".jar");
        picker.CommitButtonText = AppLanguageService.T("导入到实例");
        var selectedFiles = await picker.PickMultipleFilesAsync();
        if (selectedFiles.Count == 0)
        {
            return;
        }

        try
        {
            var result = await ViewModel.ImportLocalModsAsync(profileId, selectedFiles.Select(file => file.Path).ToArray());
            ErrorInfoBar.Severity = InfoBarSeverity.Informational;
            ErrorInfoBar.Title = "手动下载的模组已导入";
            ErrorInfoBar.Message = AppLanguageService.Format("已导入 {0} 个模组；跳过同名文件 {1} 个。", result.ImportedCount, result.SkippedDuplicateCount);
            ErrorInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("curseforge.manual_mod_import_failed", "Manually downloaded CurseForge mods could not be imported.", exception);
            ShowError("无法导入手动下载的模组", "请选择已下载的 Minecraft 模组 JAR 文件。", exception.Message);
        }
    }

    private void LaunchSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "settings"));
    }

    private async void LaunchSplitButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (sender.Tag is Guid profileId)
        {
            await LaunchProfileByIdAsync(profileId);
        }
    }

    private void QuickLaunchFlyout_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu)
        {
            return;
        }

        if (ResolveProfileId(menu.Target) is not Guid id)
        {
            return;
        }

        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == id);
        if (profile is null)
        {
            return;
        }

        var busy = profile.IsRunning || profile.IsLaunching || profile.ProfileState == InstanceProfileState.Installing;
        menu.Items.Clear();
        menu.Items.Add(new MenuFlyoutItem { Text = AppLanguageService.T("正在读取快捷目标…"), IsEnabled = false });
        if (!busy)
        {
            _ = PopulateQuickLaunchSplitMenuAsync(menu, id, profile.SupportsModManagement);
        }
    }

    private static Guid? ResolveProfileId(DependencyObject? target)
    {
        var current = target;
        while (current is not null)
        {
            if (current is FrameworkElement element)
            {
                if (element.Tag is Guid id)
                {
                    return id;
                }

                if (element.DataContext is InstanceCardViewModel card)
                {
                    return card.Id;
                }
            }

            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private async Task PopulateQuickLaunchSplitMenuAsync(MenuFlyout menu, Guid profileId, bool supportsModManagement)
    {
        try
        {
            var worlds = await ViewModel.ListMinecraftWorldsAsync(profileId);
            var pinnedServers = (await ViewModel.ListServerBookmarksAsync(profileId))
                .Where(server => server.IsPinned)
                .ToArray();

            menu.Items.Clear();
            var addedTarget = false;
            foreach (var worldName in worlds.Take(6))
            {
                var item = new MenuFlyoutItem { Text = $"直达世界 · {worldName}" };
                item.Click += async (_, _) => await LaunchProfileWithQuickPlayAsync(
                    profileId,
                    new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.SingleplayerWorld, worldName));
                menu.Items.Add(item);
                addedTarget = true;
            }

            foreach (var server in pinnedServers.Take(6))
            {
                var item = new MenuFlyoutItem { Text = $"直达服务器 · {server.Name}" };
                item.Click += async (_, _) => await LaunchProfileWithQuickPlayAsync(
                    profileId,
                    new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.MultiplayerServer, server.Address));
                menu.Items.Add(item);
                addedTarget = true;
            }

            if (!addedTarget)
            {
                menu.Items.Add(new MenuFlyoutItem { Text = "暂无直达世界或置顶服务器", IsEnabled = false });
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var detailWorldsItem = new MenuFlyoutItem { Text = "管理世界与服务器 →" };
            detailWorldsItem.Click += (_, _) => App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "worlds"));
            menu.Items.Add(detailWorldsItem);
            AppLanguageService.ApplyToMenuFlyout(menu);
        }
        catch (Exception exception)
        {
            menu.Items.Clear();
            menu.Items.Add(new MenuFlyoutItem { Text = "快捷目标读取失败", IsEnabled = false });
            var detailWorldsItem = new MenuFlyoutItem { Text = "打开实例详情 →" };
            detailWorldsItem.Click += (_, _) => App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "worlds"));
            menu.Items.Add(detailWorldsItem);
            AppLanguageService.ApplyToMenuFlyout(menu);
            await App.CurrentApp.Logger.ErrorAsync("quick_play.targets_load_failed", "Could not load the quick launch targets for an instance.", exception);
        }
    }

    private async Task LaunchProfileByIdAsync(Guid profileId)
    {
        ErrorInfoBar.IsOpen = false;
        try
        {
            if (!await ConfirmLaunchMemoryIfNeededAsync(profileId)) return;
            await ViewModel.LaunchProfileAsync(profileId);
        }
        catch (MinecraftAccountRequiredException exception)
        {
            await App.CurrentApp.Logger.InformationAsync("profile.launch_needs_account", exception.Message);
            App.CurrentApp.RequestNavigation("accounts");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.launch_failed", "Minecraft could not be started.", exception);
            ShowError("启动失败", "请检查账户、游戏文件和 Java 运行时状态。", exception.Message);
        }
    }

    private async void StopProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId })
        {
            return;
        }

        try
        {
            await ViewModel.StopProfileAsync(profileId);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("profile.stop_failed", "Minecraft could not be stopped.", exception);
            ShowError("无法停止游戏", "请稍后重试。", exception.Message);
        }
    }

    private void ShowError(string title, string message, string details)
    {
        ErrorInfoBar.Title = title;
        ErrorInfoBar.Message = string.IsNullOrWhiteSpace(details)
            ? message
            : string.IsNullOrWhiteSpace(message)
                ? details
                : $"{AppLanguageService.T(message)} {details}";
        ErrorInfoBar.IsOpen = true;
    }

    private Brush GetThemeBrush(string key) => ThemeBrushHelper.GetBrush(this, key);

    private async Task<bool> ConfirmLaunchMemoryIfNeededAsync(Guid profileId)
    {
        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null || profile.UseAutomaticMemory || !TryGetPhysicalMemory(out var memory))
        {
            return true;
        }

        var availableMb = (long)(memory.AvailablePhysicalBytes / (1024UL * 1024UL));
        var totalMb = (long)(memory.TotalPhysicalBytes / (1024UL * 1024UL));
        var recommendedMaxMb = (int)Math.Clamp(availableMb / 2, 1024, 16384);
        if (profile.MaxMemoryMb <= recommendedMaxMb && profile.MaxMemoryMb <= availableMb)
        {
            return true;
        }

        var javaRuntime = string.IsNullOrWhiteSpace(profile.EffectiveJavaExecutablePath)
            ? AppLanguageService.T("按 Minecraft 版本自动匹配；缺少兼容版本时会按需下载")
            : profile.EffectiveJavaExecutablePath;
        var dialog = new ContentDialog
        {
            Title = "此实例的内存上限偏高",
            Content = new TextBlock
            {
                Text = AppLanguageService.Format("系统物理内存：{0}；当前可用：{1}。按当前可用内存估算，建议 Java 最大堆不超过 {2}；此实例设置为 {3}。Java 堆之外还需要给 Windows、显卡和其他程序留出内存。\n\nJava 运行时：{4}\n\n继续启动可能造成系统变慢或游戏启动失败。", FormatMemory(totalMb), FormatMemory(availableMb), FormatMemory(recommendedMaxMb), FormatMemory(profile.MaxMemoryMb), javaRuntime),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "仍然启动",
            CloseButtonText = "取消启动",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        var result = await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
        if (result != ContentDialogResult.Primary)
        {
            return false;
        }

        await App.CurrentApp.Logger.InformationAsync(
            "profile.launch_memory_warning_acknowledged",
            $"The user continued launching profile {profileId} with a configured Java heap of {profile.MaxMemoryMb} MB, above the estimated recommendation of {recommendedMaxMb} MB.");
        return true;
    }

    private static string FormatMemory(long megabytes) =>
        megabytes >= 1024
            ? $"{megabytes / 1024d:F1} GB ({megabytes:N0} MB)"
            : $"{megabytes:N0} MB";

    private static bool TryGetPhysicalMemory(out PhysicalMemoryStatus status)
    {
        status = new PhysicalMemoryStatus { Length = (uint)Marshal.SizeOf<PhysicalMemoryStatus>() };
        if (!OperatingSystem.IsWindows() || !GlobalMemoryStatusEx(ref status) ||
            status.TotalPhysicalBytes == 0 || status.AvailablePhysicalBytes == 0)
        {
            status = default;
            return false;
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PhysicalMemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysicalBytes;
        public ulong AvailablePhysicalBytes;
        public ulong TotalPageFileBytes;
        public ulong AvailablePageFileBytes;
        public ulong TotalVirtualBytes;
        public ulong AvailableVirtualBytes;
        public ulong AvailableExtendedVirtualBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref PhysicalMemoryStatus buffer);
}

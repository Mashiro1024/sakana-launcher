using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sakana.App.Services;
using Windows.System;

namespace Sakana.App;

public sealed class ClassicFolderItem : INotifyPropertyChanged
{
    private bool _isExpanded;

    public ClassicFolderItem(string destination, string label, string displayLabel, string glyph, string? group = null)
    {
        Destination = destination;
        Label = label;
        DisplayLabel = displayLabel;
        Glyph = glyph;
        Group = group;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Destination { get; }
    public string Label { get; }
    public string DisplayLabel { get; }
    public string Glyph { get; }
    public string? Group { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }

    public ObservableCollection<ClassicFolderItem> Children { get; } = [];

    public override string ToString() => DisplayLabel;
}

public sealed partial class ClassicWorkspace : UserControl
{
    private const double MinimumFolderWidth = 128;
    private const double MaximumFolderWidth = 360;
    private const double MinimumContentWidth = 400;
    private const double FolderKeyboardStep = 16;
    private const int MaxDeferredSelectionSyncAttempts = 12;

    private readonly ObservableCollection<ClassicFolderItem> _rootFolders = [];
    private ClassicFolderItem _library;
    private string _folderLanguage;
    private string[] _groups = [];
    private string _destination = "library";
    private string? _group;
    private ClassicSettingsHistory? _settingsHistory;
    private string? _instanceName;
    private bool _icons;
    private double _preferredFolderWidth;
    private double _dragFolderWidth;
    private ClassicFolderItem? _selectedFolder;
    private bool _pendingSelectionSync;
    private bool _layoutUpdatedHooked;
    private bool _selectionDispatchQueued;
    private int _selectionSyncAttempts;

    public ClassicWorkspace()
    {
        InitializeComponent();
        _folderLanguage = AppLanguageService.CurrentLanguageId;
        _library = BuildFolders(expandLibrary: true);
        _preferredFolderWidth = FolderColumn.Width.Value;
        WorkspaceGrid.SizeChanged += WorkspaceGrid_SizeChanged;
        Folders.Loaded += (_, _) => ScheduleSelectionSync();
        Unloaded += (_, _) => SetPendingSelectionSync(false);
        RefreshSplitterLanguage();
    }

    private void WorkspaceGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Width != e.PreviousSize.Width)
        {
            // A temporary clamp must not erase the width chosen before narrowing the window.
            ApplyFolderWidth(_preferredFolderWidth);
        }
    }

    private void FolderSplitter_DragStarted(object sender, DragStartedEventArgs e)
    {
        _dragFolderWidth = FolderColumn.Width.Value;
    }

    private void FolderSplitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _dragFolderWidth += e.HorizontalChange;
        ResizeFolder(_dragFolderWidth);
    }

    private void FolderSplitter_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        var step = e.Key == VirtualKey.Left ? -FolderKeyboardStep : FolderKeyboardStep;
        ResizeFolder(FolderColumn.Width.Value + step);
        e.Handled = true;
    }

    private void ResizeFolder(double requested)
    {
        var previousWidth = FolderColumn.Width.Value;
        var width = ApplyFolderWidth(requested);
        if (previousWidth != width)
        {
            _preferredFolderWidth = width;
        }
    }

    private double ApplyFolderWidth(double requested)
    {
        var available = Math.Max(0, WorkspaceGrid.ActualWidth - SplitterColumn.Width.Value);
        var min = Math.Min(MinimumFolderWidth, available / 3);
        var max = Math.Clamp(available - MinimumContentWidth, min, MaximumFolderWidth);
        var width = Math.Clamp(Math.Round(requested), min, max);
        if (FolderColumn.Width.Value != width)
        {
            FolderColumn.Width = new GridLength(width);
        }
        return width;
    }

    private void RefreshSplitterLanguage()
    {
        var label = AppLanguageService.T("调整文件夹栏宽度");
        AutomationProperties.SetName(FolderSplitter, label);
        ToolTipService.SetToolTip(FolderSplitter, label);
    }

    private ClassicFolderItem BuildFolders(bool expandLibrary)
    {
        var library = MakeFolder("library", "游戏库");
        library.IsExpanded = expandLibrary;
        library.Children.Add(MakeFolder("library", "全部实例"));
        foreach (var group in _groups)
            library.Children.Add(MakeFolder("library", string.Empty, group));

        _rootFolders.Add(library);
        foreach (var (destination, label) in new (string, string)[]
        {
            ("discover", "发现"), ("downloads", "下载"), ("skins", "皮肤"),
            ("logs", "日志"), ("screenshots", "截图"), ("accounts", "账户"), ("settings", "设置")
        })
            _rootFolders.Add(MakeFolder(destination, label));
        return library;
    }

    internal UIElement DragRegion => CaptionArea;
    internal Grid ContentHost => FrameHost;
    internal event Action<string, object?>? DestinationRequested;
    internal event Action<string>? CommandRequested;

    private static ClassicFolderItem MakeFolder(string destination, string label, string? group = null)
    {
        var displayLabel = group ?? AppLanguageService.T(label);
        var glyph = GetFolderGlyph(destination, label, group);
        return new ClassicFolderItem(destination, label, displayLabel, glyph, group);
    }

    private static string GetFolderGlyph(string destination, string label, string? group) => destination switch
    {
        "library" when group is not null || label == "全部实例" => "\uE8B7",
        "library" => "\uE8F1",
        "discover" => "\uE774",
        "downloads" => "\uE896",
        "skins" => "\uE716",
        "logs" => "\uE8FD",
        "screenshots" => "\uE8B9",
        "accounts" => "\uE77B",
        "settings" => "\uE713",
        _ => "\uE8B7"
    };

    private IEnumerable<ClassicFolderItem> EnumerateFolders()
    {
        foreach (var root in _rootFolders)
        {
            yield return root;
            foreach (var child in root.Children)
            {
                yield return child;
            }
        }
    }

    internal void SetGroups(IEnumerable<string> groups)
    {
        var next = groups.ToArray();
        if (_groups.SequenceEqual(next, StringComparer.Ordinal)) return;
        _groups = next;
        while (_library.Children.Count > 1)
        {
            _library.Children.RemoveAt(_library.Children.Count - 1);
        }
        foreach (var group in next)
            _library.Children.Add(MakeFolder("library", string.Empty, group));

        UpdateSelection();
    }

    internal void UpdateNavigation(string destination, string? group, ClassicSettingsHistory? settingsHistory,
        string? instanceName, bool back, bool forward)
    {
        _destination = destination;
        _group = group;
        _settingsHistory = settingsHistory;
        _instanceName = instanceName;
        BackButton.IsEnabled = back;
        ForwardButton.IsEnabled = forward;
        UpButton.IsEnabled = destination == "instance-detail" || group is not null || settingsHistory?.ParentSection is not null;
        SetInstanceState(null, false, null, _icons);
        UpdateSelection();
        UpdateAddress();
    }

    internal void SetInstanceState(int? count, bool hasSelection, string? status, bool icons)
    {
        _icons = icons;
        LaunchButton.IsEnabled = LaunchMenuItem.IsEnabled = DetailsButton.IsEnabled = DetailsMenuItem.IsEnabled = hasSelection;
        ListMenuItem.IsEnabled = IconsMenuItem.IsEnabled = count.HasValue;
        ListMenuItem.IsChecked = !icons;
        IconsMenuItem.IsChecked = icons;
        StatusText.Text = status ?? (count.HasValue
            ? AppLanguageService.Format("{0} 个实例", count.Value)
            : AppLanguageService.T(GetDestinationLabel()));
        ViewText.Text = AppLanguageService.T(count.HasValue ? (icons ? "大图标" : "详细列表") : "经典布局");
    }

    internal void SetDetailLaunchState(bool canLaunch)
    {
        LaunchButton.IsEnabled = LaunchMenuItem.IsEnabled = canLaunch;
    }

    internal void RefreshLanguage()
    {
        AutomationProperties.SetName(Folders, AppLanguageService.T("文件夹"));
        RefreshSplitterLanguage();
        if (_folderLanguage != AppLanguageService.CurrentLanguageId)
        {
            // Replace labels together so WinUI never translates a realized node's content in place.
            _folderLanguage = AppLanguageService.CurrentLanguageId;
            var expanded = _library.IsExpanded;
            _rootFolders.Clear();
            _library = BuildFolders(expanded);
            UpdateSelection();
        }
        // Keep generated menu and tree containers out of the general localization walk.
        string[] headings = ["文件", "查看", "工具", "帮助"];
        for (var i = 0; i < headings.Length; i++)
        {
            var menu = ClassicMenuBar.Items[i];
            menu.Title = AppLanguageService.T(headings[i]);
            AppLanguageService.ApplyToMenuFlyoutItems(menu.Items);
        }
        UpdateAddress();
    }

    private void UpdateSelection()
    {
        var destination = _destination == "instance-detail" ? "library" : _destination;
        var item = EnumerateFolders().FirstOrDefault(folder => !ReferenceEquals(folder, _library) &&
            folder.Destination == destination && folder.Group == _group);
        if (item is null && destination == "library")
        {
            item = _library.Children.FirstOrDefault();
        }

        _selectedFolder = item;
        _selectionSyncAttempts = 0;
        if (item is null)
        {
            SetPendingSelectionSync(false);
            return;
        }

        EnsureLibraryExpandedFor(item);
        // Always update TreeView.SelectedItem immediately so even virtualized off-screen items
        // do not keep the previous folder highlighted.
        Folders.SelectedItem = item;
        SetPendingSelectionSync(true);
        if (!TryApplySelectionNow(item))
        {
            ScheduleSelectionSync();
        }
    }

    private void SetPendingSelectionSync(bool pending)
    {
        _pendingSelectionSync = pending;
        if (pending && !_layoutUpdatedHooked)
        {
            Folders.LayoutUpdated += Folders_LayoutUpdated;
            _layoutUpdatedHooked = true;
        }
        else if (!pending && _layoutUpdatedHooked)
        {
            Folders.LayoutUpdated -= Folders_LayoutUpdated;
            _layoutUpdatedHooked = false;
        }
    }

    private void EnsureLibraryExpandedFor(ClassicFolderItem item)
    {
        if (!_library.Children.Contains(item)) return;
        _library.IsExpanded = true;
        if (FindFolderContainer(_library) is { IsExpanded: false } libraryContainer)
        {
            libraryContainer.IsExpanded = true;
        }
    }

    private bool TryApplySelectionNow(ClassicFolderItem item)
    {
        if (!Folders.IsLoaded || Folders.ActualHeight <= 0)
        {
            return false;
        }

        EnsureLibraryExpandedFor(item);
        var container = FindFolderContainer(item);
        if (container is null || !container.IsLoaded)
        {
            TryScrollItemIntoView(item);
            return false;
        }

        if (!container.IsSelected || !ReferenceEquals(Folders.SelectedItem, item))
        {
            // WinUI 3 TreeView caches SelectedItem even before nested child containers materialize,
            // leaving TreeViewList unselected; clear and re-apply once the child TreeViewItem exists.
            if (ReferenceEquals(Folders.SelectedItem, item))
            {
                Folders.SelectedItem = null;
            }

            Folders.SelectedItem = item;
            if (!container.IsSelected && Folders.NodeFromContainer(container) is { } node)
            {
                Folders.SelectedNode = node;
            }

            if (!container.IsSelected)
            {
                container.IsSelected = true;
            }
        }

        if (container.IsSelected)
        {
            SetPendingSelectionSync(false);
            container.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return true;
        }

        return false;
    }

    private void TryScrollItemIntoView(ClassicFolderItem item)
    {
        if (FindDescendant<ListViewBase>(Folders) is not { } listControl) return;
        foreach (var entry in listControl.Items)
        {
            if (ReferenceEquals(entry, item) || (entry is TreeViewNode node && ReferenceEquals(node.Content, item)))
            {
                listControl.ScrollIntoView(entry);
                return;
            }
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }

        return null;
    }

    private void FolderItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (_pendingSelectionSync)
        {
            ScheduleSelectionSync();
        }
    }

    private void Folders_LayoutUpdated(object? sender, object e)
    {
        if (_pendingSelectionSync && _selectedFolder is not null && Folders.ActualHeight > 0)
        {
            ScheduleSelectionSync();
        }
    }

    private void ScheduleSelectionSync()
    {
        if (!_pendingSelectionSync || _selectionDispatchQueued || _selectedFolder is null) return;
        _selectionDispatchQueued = true;
        var enqueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _selectionDispatchQueued = false;
            if (!_pendingSelectionSync || _selectedFolder is null) return;
            if (!TryApplySelectionNow(_selectedFolder) && Folders.ActualHeight > 0)
            {
                if (++_selectionSyncAttempts >= MaxDeferredSelectionSyncAttempts)
                {
                    SetPendingSelectionSync(false);
                }
            }
        });
        if (!enqueued)
        {
            _selectionDispatchQueued = false;
            SetPendingSelectionSync(false);
        }
    }

    private TreeViewItem? FindFolderContainer(ClassicFolderItem target)
    {
        if (Folders.ContainerFromItem(target) is TreeViewItem direct)
        {
            return direct;
        }

        return FindTreeViewItemRecursive(Folders, target);
    }

    private TreeViewItem? FindTreeViewItemRecursive(DependencyObject root, ClassicFolderItem target)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TreeViewItem tvi &&
                (ReferenceEquals(Folders.ItemFromContainer(tvi), target) || ReferenceEquals(tvi.DataContext, target)))
            {
                return tvi;
            }

            var match = FindTreeViewItemRecursive(child, target);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private string GetDestinationLabel() => _destination switch
    {
        "library" => "游戏库",
        "instance-detail" => "实例详情",
        _ => EnumerateFolders().FirstOrDefault(folder => folder.Destination == _destination)?.Label ?? "经典布局"
    };

    private void UpdateAddress()
    {
        var parts = new List<string> { "Sakana" };
        if (_destination is "library" or "instance-detail")
        {
            parts.Add(AppLanguageService.T("游戏库"));
            parts.Add(_group ?? AppLanguageService.T("全部实例"));
            if (_destination == "instance-detail") parts.Add(_instanceName ?? AppLanguageService.T("实例详情"));
        }
        else
        {
            parts.Add(AppLanguageService.T(GetDestinationLabel()));
            if (_settingsHistory is not null)
                parts.AddRange(_settingsHistory.PathLabels.Select(label => AppLanguageService.T(label)));
        }
        AddressText.Text = string.Join(" \\ ", parts);
        ToolTipService.SetToolTip(AddressText, AddressText.Text);
    }

    private void Folders_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not ClassicFolderItem item) return;
        DestinationRequested?.Invoke(item.Destination, item.Group is { } group ? new ClassicLibraryNavArgs(group) : null);
    }

    private void MenuCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string command }) CommandRequested?.Invoke(command);
    }

    private void ToolCommand_Click(object sender, RoutedEventArgs e) => MenuCommand_Click(sender, e);
}

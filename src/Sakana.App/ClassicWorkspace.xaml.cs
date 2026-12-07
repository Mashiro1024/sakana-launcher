using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Sakana.App.Services;
using Windows.System;

namespace Sakana.App;

public sealed partial class ClassicWorkspace : UserControl
{
    private const double MinimumFolderWidth = 128;
    private const double MaximumFolderWidth = 360;
    private const double MinimumContentWidth = 400;
    private const double FolderKeyboardStep = 16;

    private readonly Dictionary<TreeViewNode, (string Destination, string Label, string? Group)> _routes = new();
    private TreeViewNode _library;
    private string _folderLanguage;
    private string[] _groups = [];
    private string _destination = "library";
    private string? _group;
    private ClassicSettingsHistory? _settingsHistory;
    private string? _instanceName;
    private bool _icons;
    private double _preferredFolderWidth;
    private double _dragFolderWidth;

    public ClassicWorkspace()
    {
        InitializeComponent();
        _folderLanguage = AppLanguageService.CurrentLanguageId;
        _library = BuildFolders(expandLibrary: true);
        _preferredFolderWidth = FolderColumn.Width.Value;
        WorkspaceGrid.SizeChanged += WorkspaceGrid_SizeChanged;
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

    private TreeViewNode BuildFolders(bool expandLibrary)
    {
        var library = MakeNode("library", "游戏库");
        library.IsExpanded = expandLibrary;
        library.Children.Add(MakeNode("library", "全部实例"));
        foreach (var group in _groups)
            library.Children.Add(MakeNode("library", string.Empty, group));

        Folders.RootNodes.Add(library);
        foreach (var (destination, label) in new (string, string)[]
        {
            ("discover", "发现"), ("downloads", "下载"), ("skins", "皮肤"),
            ("logs", "日志"), ("screenshots", "截图"), ("accounts", "账户"), ("settings", "设置")
        })
            Folders.RootNodes.Add(MakeNode(destination, label));
        return library;
    }

    internal UIElement DragRegion => CaptionArea;
    internal Grid ContentHost => FrameHost;
    internal event Action<string, object?>? DestinationRequested;
    internal event Action<string>? CommandRequested;

    private TreeViewNode MakeNode(string destination, string label, string? group = null)
    {
        var node = new TreeViewNode { Content = group ?? AppLanguageService.T(label) };
        _routes[node] = (destination, label, group);
        return node;
    }

    internal void SetGroups(IEnumerable<string> groups)
    {
        var next = groups.ToArray();
        if (_groups.SequenceEqual(next, StringComparer.Ordinal)) return;
        _groups = next;
        while (_library.Children.Count > 1)
        {
            _routes.Remove(_library.Children[^1]);
            _library.Children.RemoveAt(_library.Children.Count - 1);
        }
        foreach (var group in next)
            _library.Children.Add(MakeNode("library", string.Empty, group));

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

    internal void RefreshLanguage()
    {
        AutomationProperties.SetName(Folders, AppLanguageService.T("文件夹"));
        RefreshSplitterLanguage();
        if (_folderLanguage != AppLanguageService.CurrentLanguageId)
        {
            // Replace labels together so WinUI never translates a realized node's content in place.
            _folderLanguage = AppLanguageService.CurrentLanguageId;
            var expanded = _library.IsExpanded;
            Folders.RootNodes.Clear();
            _routes.Clear();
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
        var item = _routes.FirstOrDefault(pair => pair.Key != _library &&
            pair.Value.Destination == destination && pair.Value.Group == _group).Key;
        if (item is not null) Folders.SelectedItem = item;
    }

    private string GetDestinationLabel() => _destination switch
    {
        "library" => "游戏库",
        "instance-detail" => "实例详情",
        _ => _routes.Values.FirstOrDefault(route => route.Destination == _destination).Label ?? "经典布局"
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
        if (args.InvokedItem is not TreeViewNode node || !_routes.TryGetValue(node, out var route)) return;
        DestinationRequested?.Invoke(route.Destination, route.Group is { } group ? new ClassicLibraryNavArgs(group) : null);
    }

    private void MenuCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string command }) CommandRequested?.Invoke(command);
    }

    private void ToolCommand_Click(object sender, RoutedEventArgs e) => MenuCommand_Click(sender, e);
}

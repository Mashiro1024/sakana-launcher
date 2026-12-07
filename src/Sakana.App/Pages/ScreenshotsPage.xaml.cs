using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Application;
using Sakana.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace Sakana.App.Pages;

public sealed partial class ScreenshotsPage : Page
{
    private readonly ILauncherService _launcherService;
    private readonly SemaphoreSlim _thumbThrottle = new(4, 4);
    private readonly Dictionary<SelectorItem, ThumbnailRequest> _thumbnails = [];
    private IReadOnlyList<InstanceProfile> _profiles = [];
    private List<ScreenshotItemViewModel> _allLoadedScreenshots = [];
    private bool _isLoading;
    private long _refreshGeneration;

    public ScreenshotsPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public ScreenshotsPage(ILauncherService launcherService)
    {
        _launcherService = launcherService;
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += (_, _) =>
        {
            Interlocked.Increment(ref _refreshGeneration);
            ClearThumbnails();
        };
    }

    private ObservableCollection<ScreenshotItemViewModel> Screenshots { get; set; } = [];

    private sealed class ThumbnailRequest(ScreenshotItemViewModel item)
    {
        internal ScreenshotItemViewModel Item { get; } = item;
        internal CancellationTokenSource? Loading { get; set; } = new();

        internal void Release()
        {
            Loading?.Cancel();
            Item.ImageSource = null;
        }
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _isLoading = true;
            _profiles = await _launcherService.ListProfilesAsync();
            if (!IsLoaded) return;
            InstancePicker.Items.Clear();
            InstancePicker.Items.Add(new ComboBoxItem { Content = AppLanguageService.T("全部实例"), Tag = null });
            foreach (var p in _profiles)
            {
                InstancePicker.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p });
            }

            InstancePicker.SelectedIndex = 0;
            _isLoading = false;
            await RefreshScreenshotsAsync();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("screenshots.load_failed", "Could not load Minecraft screenshot instances.", exception);
            EmptyTitle.Text = AppLanguageService.T("无法读取截图");
            EmptyDescription.Text = exception.Message;
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async void InstancePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading)
        {
            await RefreshScreenshotsAsync();
        }
    }

    private void SortPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_isLoading)
        {
            ApplyFilterAndSort();
        }
    }

    private void ScreenshotSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && !_isLoading)
        {
            ApplyFilterAndSort();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshScreenshotsAsync();

    private async Task RefreshScreenshotsAsync()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        SetVisibleScreenshots([]);
        _allLoadedScreenshots.Clear();
        if (_profiles.Count == 0)
        {
            EmptyTitle.Text = AppLanguageService.T("还没有实例");
            EmptyDescription.Text = AppLanguageService.T("创建 Minecraft 实例后，游戏截图会按实例整理在这里。");
            EmptyState.Visibility = Visibility.Visible;
            ScreenshotCountText.Text = AppLanguageService.T("暂无实例。");
            return;
        }

        var selectedProfile = (InstancePicker.SelectedItem as ComboBoxItem)?.Tag as InstanceProfile;
        var targetProfiles = selectedProfile is null ? _profiles : [selectedProfile];
        var showInstanceName = selectedProfile is null;

        EmptyState.Visibility = Visibility.Visible;
        EmptyTitle.Text = AppLanguageService.T("正在读取截图…");
        EmptyDescription.Text = AppLanguageService.T("Sakana 正在扫描截图文件。");

        List<ScreenshotItemViewModel> screenshots;
        try
        {
            screenshots = await Task.Run(() =>
            {
                var found = new List<ScreenshotItemViewModel>();
                foreach (var profile in targetProfiles)
                {
                    var screenshotDirectory = Path.Combine(
                        _launcherService.DataDirectory,
                        "instances",
                        InstanceDirectoryName.ForProfile(profile),
                        "game",
                        "screenshots");
                    if (!Directory.Exists(screenshotDirectory)) continue;

                    foreach (var path in Directory.EnumerateFiles(screenshotDirectory))
                    {
                        var extension = Path.GetExtension(path);
                        if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                            extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(new ScreenshotItemViewModel(path, profile.Id, profile.Name, showInstanceName));
                        }
                    }
                }

                return found;
            });
        }
        catch (Exception exception)
        {
            if (generation == Volatile.Read(ref _refreshGeneration))
            {
                EmptyTitle.Text = AppLanguageService.T("无法读取截图");
                EmptyDescription.Text = exception.Message;
                EmptyState.Visibility = Visibility.Visible;
            }
            return;
        }

        if (generation != Volatile.Read(ref _refreshGeneration))
        {
            return;
        }

        _allLoadedScreenshots = screenshots;

        ApplyFilterAndSort();
    }

    private void ApplyFilterAndSort()
    {
        var query = ScreenshotSearchBox.Text?.Trim() ?? string.Empty;
        var oldestFirst = string.Equals((SortPicker.SelectedItem as ComboBoxItem)?.Tag as string, "oldest", StringComparison.OrdinalIgnoreCase);

        IEnumerable<ScreenshotItemViewModel> filtered = _allLoadedScreenshots;
        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(item =>
                item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.InstanceName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        filtered = oldestFirst
            ? filtered.OrderBy(item => item.CapturedAt)
            : filtered.OrderByDescending(item => item.CapturedAt);

        SetVisibleScreenshots(filtered);

        ScreenshotCountText.Text = _allLoadedScreenshots.Count == 0
            ? AppLanguageService.T("按实例与时间浏览游戏截图，可一键设为实例图标。")
            : AppLanguageService.Format("共 {0} 张截图（点击可查看大图、重命名或设为实例图标）", Screenshots.Count);

        EmptyState.Visibility = Screenshots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = AppLanguageService.T(_allLoadedScreenshots.Count == 0 ? "暂无截图" : "没有匹配的截图");
        EmptyDescription.Text = AppLanguageService.T(_allLoadedScreenshots.Count == 0
            ? "在游戏中按 F2 截图，保存的图片会显示在这里。"
            : "尝试清空搜索词或切换实例。");
    }

    private void SetVisibleScreenshots(IEnumerable<ScreenshotItemViewModel> items)
    {
        ClearThumbnails();
        Screenshots = new ObservableCollection<ScreenshotItemViewModel>(items);
        ScreenshotGrid.ItemsSource = Screenshots;
    }

    private void ClearThumbnails()
    {
        foreach (var request in _thumbnails.Values) request.Release();
        _thumbnails.Clear();
    }

    private void ScreenshotGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (_thumbnails.TryGetValue(container, out var previous))
        {
            if (!args.InRecycleQueue && ReferenceEquals(previous.Item, args.Item)) return;
            _thumbnails.Remove(container);
            previous.Release();
        }

        if (args.InRecycleQueue || !IsLoaded || args.Item is not ScreenshotItemViewModel item) return;
        var request = new ThumbnailRequest(item);
        _thumbnails.Add(container, request);
        _ = LoadThumbnailAsync(request);
    }

    private async Task LoadThumbnailAsync(ThumbnailRequest request)
    {
        using var loading = request.Loading!;
        var cancellationToken = loading.Token;
        try
        {
            await _thumbThrottle.WaitAsync(cancellationToken);
            try
            {
                var thumbnail = await ScreenshotItemViewModel.LoadBitmapAsync(
                    request.Item.Path, decodePixelWidth: 420, cancellationToken);
                if (!cancellationToken.IsCancellationRequested) request.Item.ImageSource = thumbnail;
            }
            finally
            {
                _thumbThrottle.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("screenshots.image_failed", $"Could not preview screenshot {request.Item.FileName}.", exception);
        }
        finally
        {
            request.Loading = null;
        }
    }

    private async void ScreenshotGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ScreenshotItemViewModel clicked)
        {
            return;
        }

        var currentIndex = Screenshots.IndexOf(clicked);
        if (currentIndex < 0)
        {
            return;
        }

        var preview = new Image
        {
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
            MaxWidth = 880,
            MaxHeight = 520,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var counterText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        };
        var feedbackText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        };

        var prevButton = new Button { Content = "← 上一张" };
        var nextButton = new Button { Content = "下一张 →" };
        var setIconButton = new Button { Content = "设为实例图标", Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SakanaPrimaryButtonStyle"] };
        var copyButton = new Button { Content = "复制图片" };
        var renameToggleButton = new Button { Content = "重命名" };
        var locateButton = new Button { Content = "定位文件" };
        var deleteButton = new Button { Content = "删除" };

        var renameBox = new TextBox { PlaceholderText = "输入新的文件名（不含扩展名）", Width = 260, MaxLength = 120 };
        var renameConfirmButton = new Button { Content = "确认重命名" };
        var renameCancelButton = new Button { Content = "取消" };
        var renamePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Visibility = Visibility.Collapsed
        };
        renamePanel.Children.Add(renameBox);
        renamePanel.Children.Add(renameConfirmButton);
        renamePanel.Children.Add(renameCancelButton);

        var deleteConfirmText = new TextBlock
        {
            Text = "确认永久删除这张截图？",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaErrorBrush")
        };
        var deleteConfirmButton = new Button { Content = "确认删除" };
        var deleteCancelButton = new Button { Content = "取消" };
        var deleteConfirmPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Visibility = Visibility.Collapsed
        };
        deleteConfirmPanel.Children.Add(deleteConfirmText);
        deleteConfirmPanel.Children.Add(deleteConfirmButton);
        deleteConfirmPanel.Children.Add(deleteCancelButton);

        var navRow = new Grid { ColumnSpacing = 8 };
        navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftNav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftNav.Children.Add(prevButton);
        leftNav.Children.Add(nextButton);
        leftNav.Children.Add(counterText);

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        rightActions.Children.Add(setIconButton);
        rightActions.Children.Add(copyButton);
        rightActions.Children.Add(renameToggleButton);
        rightActions.Children.Add(locateButton);
        rightActions.Children.Add(deleteButton);
        Grid.SetColumn(rightActions, 2);

        navRow.Children.Add(leftNav);
        navRow.Children.Add(rightActions);

        var rootPanel = new StackPanel { Spacing = 10, MaxWidth = 880 };
        rootPanel.Children.Add(new Border
        {
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            Padding = new Thickness(8),
            MinHeight = 320,
            Child = preview
        });
        rootPanel.Children.Add(navRow);
        rootPanel.Children.Add(renamePanel);
        rootPanel.Children.Add(deleteConfirmPanel);
        rootPanel.Children.Add(feedbackText);

        var dialog = new ContentDialog
        {
            Title = clicked.FileName,
            Content = rootPanel,
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = 960d;

        async Task ShowIndexAsync(int index)
        {
            if (Screenshots.Count == 0)
            {
                dialog.Hide();
                return;
            }

            currentIndex = Math.Clamp(index, 0, Screenshots.Count - 1);
            var item = Screenshots[currentIndex];
            dialog.Title = item.FileName;
            counterText.Text = $"{currentIndex + 1} / {Screenshots.Count} · {item.CapturedAtLabel}";
            prevButton.IsEnabled = currentIndex > 0;
            nextButton.IsEnabled = currentIndex < Screenshots.Count - 1;
            renamePanel.Visibility = Visibility.Collapsed;
            deleteConfirmPanel.Visibility = Visibility.Collapsed;
            feedbackText.Text = string.Empty;

            try
            {
                preview.Source = await ScreenshotItemViewModel.LoadBitmapAsync(item.Path);
            }
            catch (Exception exception)
            {
                feedbackText.Text = AppLanguageService.Format("无法预览此图片：{0}", exception.Message);
            }
        }

        prevButton.Click += async (_, _) => await ShowIndexAsync(currentIndex - 1);
        nextButton.Click += async (_, _) => await ShowIndexAsync(currentIndex + 1);

        setIconButton.Click += async (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            var item = Screenshots[currentIndex];
            try
            {
                await _launcherService.SetProfileIconAsync(item.ProfileId, item.Path);
                feedbackText.Text = AppLanguageService.Format("已将此截图设为实例「{0}」的图标。", item.InstanceName);
                ActionInfoBar.Severity = InfoBarSeverity.Success;
                ActionInfoBar.Message = AppLanguageService.Format("已将 {0} 设为实例「{1}」的图标。", item.FileName, item.InstanceName);
                ActionInfoBar.IsOpen = true;
            }
            catch (Exception exception)
            {
                feedbackText.Text = AppLanguageService.Format("设置图标失败：{0}", exception.Message);
            }
        };

        copyButton.Click += async (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            var item = Screenshots[currentIndex];
            try
            {
                var bytes = await File.ReadAllBytesAsync(item.Path);
                var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var package = new DataPackage();
                package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                Clipboard.SetContent(package);
                feedbackText.Text = AppLanguageService.T("已将截图复制到剪贴板。");
            }
            catch (Exception exception)
            {
                feedbackText.Text = AppLanguageService.Format("复制失败：{0}", exception.Message);
            }
        };

        locateButton.Click += (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            var item = Screenshots[currentIndex];
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Path.GetFullPath(item.Path)}\"") { UseShellExecute = true });
            InteractionSounds.PlayFolder();
        };

        renameToggleButton.Click += (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            deleteConfirmPanel.Visibility = Visibility.Collapsed;
            renameBox.Text = Path.GetFileNameWithoutExtension(Screenshots[currentIndex].FileName);
            renamePanel.Visibility = Visibility.Visible;
            renameBox.Focus(FocusState.Programmatic);
            renameBox.SelectAll();
        };
        renameCancelButton.Click += (_, _) => renamePanel.Visibility = Visibility.Collapsed;
        renameConfirmButton.Click += async (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            var item = Screenshots[currentIndex];
            var newStem = renameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(newStem) || newStem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                feedbackText.Text = AppLanguageService.T("文件名包含非法字符或为空，请重新输入。");
                return;
            }

            var extension = Path.GetExtension(item.Path);
            var directory = Path.GetDirectoryName(item.Path)!;
            var newPath = Path.Combine(directory, newStem + extension);
            if (string.Equals(newPath, item.Path, StringComparison.Ordinal))
            {
                renamePanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (File.Exists(newPath) && !string.Equals(newPath, item.Path, StringComparison.OrdinalIgnoreCase))
            {
                feedbackText.Text = AppLanguageService.T("同目录下已存在同名截图文件。");
                return;
            }

            try
            {
                if (string.Equals(newPath, item.Path, StringComparison.OrdinalIgnoreCase))
                {
                    var tempPath = Path.Combine(directory, $".rename-{Guid.NewGuid():N}{extension}");
                    File.Move(item.Path, tempPath);
                    File.Move(tempPath, newPath);
                }
                else
                {
                    File.Move(item.Path, newPath);
                }

                item.UpdateRenamedPath(newPath);
                dialog.Title = item.FileName;
                renamePanel.Visibility = Visibility.Collapsed;
                feedbackText.Text = AppLanguageService.Format("截图已重命名为 {0}。", item.FileName);
                ActionInfoBar.Severity = InfoBarSeverity.Success;
                ActionInfoBar.Message = AppLanguageService.Format("截图已重命名为 {0}。", item.FileName);
                ActionInfoBar.IsOpen = true;
            }
            catch (Exception exception)
            {
                feedbackText.Text = AppLanguageService.Format("重命名失败：{0}", exception.Message);
            }
        };

        deleteButton.Click += (_, _) =>
        {
            renamePanel.Visibility = Visibility.Collapsed;
            deleteConfirmPanel.Visibility = Visibility.Visible;
        };
        deleteCancelButton.Click += (_, _) => deleteConfirmPanel.Visibility = Visibility.Collapsed;
        deleteConfirmButton.Click += async (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= Screenshots.Count) return;
            var item = Screenshots[currentIndex];
            try
            {
                if (File.Exists(item.Path))
                {
                    File.Delete(item.Path);
                }

                Screenshots.RemoveAt(currentIndex);
                _allLoadedScreenshots.Remove(item);
                ScreenshotCountText.Text = _allLoadedScreenshots.Count == 0
                    ? AppLanguageService.T("按实例与时间浏览游戏截图，可一键设为实例图标。")
                    : AppLanguageService.Format("共 {0} 张截图（点击可查看大图、重命名或设为实例图标）", Screenshots.Count);
                EmptyState.Visibility = Screenshots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ActionInfoBar.Severity = InfoBarSeverity.Success;
                ActionInfoBar.Message = AppLanguageService.Format("已删除截图：{0}。", item.FileName);
                ActionInfoBar.IsOpen = true;
                if (Screenshots.Count == 0)
                {
                    dialog.Hide();
                }
                else
                {
                    await ShowIndexAsync(Math.Min(currentIndex, Screenshots.Count - 1));
                }
            }
            catch (Exception exception)
            {
                feedbackText.Text = AppLanguageService.Format("删除失败：{0}", exception.Message);
            }
        };

        try
        {
            await ShowIndexAsync(currentIndex);
            await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("screenshots.viewer_failed", "Could not open screenshot viewer dialog.", exception);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var selectedProfile = (InstancePicker.SelectedItem as ComboBoxItem)?.Tag as InstanceProfile;
        string directory;
        if (selectedProfile is not null)
        {
            directory = Path.Combine(
                _launcherService.DataDirectory,
                "instances",
                InstanceDirectoryName.ForProfile(selectedProfile),
                "game",
                "screenshots");
        }
        else if (Screenshots.Count > 0)
        {
            directory = Path.GetDirectoryName(Screenshots[0].Path) ?? Path.Combine(_launcherService.DataDirectory, "instances");
        }
        else
        {
            directory = Path.Combine(_launcherService.DataDirectory, "instances");
        }

        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }
}

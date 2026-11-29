using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.Domain;

namespace Sakana.App.Pages;

public sealed partial class DiscoverPage : Page
{
    private const int PageSize = 12;

    private readonly ILauncherService _launcherService;
    private IReadOnlyList<InstanceProfile> _profiles = [];
    private HashSet<string> _installedProjectIds = new(StringComparer.OrdinalIgnoreCase);
    private Guid? _requestedTargetProfileId;
    private string _activeCategory = "modpack";
    private int _currentOffset;
    private int _totalHits;
    private bool _suppressEvents;
    private bool _isUnloaded;
    private int _searchGeneration;

    public DiscoverPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public DiscoverPage(ILauncherService launcherService)
    {
        _launcherService = launcherService;
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        Interlocked.Increment(ref _searchGeneration);
        ActualThemeChanged -= Page_ActualThemeChanged;
    }

    private async void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isUnloaded) return;
        try
        {
            await ExecuteSearchAsync(resetOffset: false);
        }
        catch
        {
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is DiscoverNavArgs args)
        {
            _requestedTargetProfileId = args.TargetProfileId;
            _activeCategory = string.IsNullOrWhiteSpace(args.InitialCategory) ? "modpack" : args.InitialCategory;
        }
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        try
        {
            await LoadProfilesAndFiltersAsync();
            SelectCategoryItem(_activeCategory);
            UpdateFilterBarVisibility();
        }
        finally
        {
            _suppressEvents = false;
        }

        await ExecuteSearchAsync(resetOffset: true);
    }

    private void SelectCategoryItem(string category)
    {
        CategoryBar.SelectedItem = category switch
        {
            "mod" => CatMod,
            "shader" => CatShader,
            "resourcepack" => CatResourcePack,
            "datapack" => CatDataPack,
            _ => CatModpack
        };
    }

    private async Task LoadProfilesAndFiltersAsync()
    {
        _profiles = await _launcherService.ListProfilesAsync();

        // Populate Modpack Game Version filter
        PackVersionFilter.Items.Clear();
        PackVersionFilter.Items.Add(new ComboBoxItem { Content = AppLanguageService.T("全部版本"), Tag = string.Empty });
        try
        {
            var releases = await _launcherService.GetReleaseVersionsAsync();
            foreach (var v in releases.Take(24))
            {
                PackVersionFilter.Items.Add(new ComboBoxItem { Content = v.Id, Tag = v.Id });
            }
        }
        catch
        {
        }

        PackVersionFilter.SelectedIndex = 0;

        // Populate Target Instance picker
        TargetInstanceComboBox.Items.Clear();
        ComboBoxItem? selected = null;
        foreach (var profile in _profiles)
        {
            var loaderLabel = profile.LoaderType == MinecraftLoaderType.Vanilla ? "原版" : profile.LoaderType.ToString();
            var item = new ComboBoxItem
            {
                Content = $"{profile.Name}（{profile.VersionId} · {loaderLabel}）",
                Tag = profile
            };
            TargetInstanceComboBox.Items.Add(item);
            if (_requestedTargetProfileId == profile.Id)
            {
                selected = item;
            }
        }

        if (selected is null && TargetInstanceComboBox.Items.Count > 0)
        {
            selected = TargetInstanceComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => i.Tag is InstanceProfile p && p.LoaderType != MinecraftLoaderType.Vanilla)
                ?? (ComboBoxItem)TargetInstanceComboBox.Items[0];
        }

        if (selected is not null)
        {
            TargetInstanceComboBox.SelectedItem = selected;
        }

        await UpdateTargetWorldPickerAsync();
    }

    private async Task UpdateTargetWorldPickerAsync()
    {
        if (_activeCategory != "datapack" || TargetInstanceComboBox.SelectedItem is not ComboBoxItem { Tag: InstanceProfile profile })
        {
            TargetWorldComboBox.Visibility = Visibility.Collapsed;
            return;
        }

        TargetWorldComboBox.Visibility = Visibility.Visible;
        try
        {
            var worlds = await _launcherService.ListMinecraftWorldsAsync(profile.Id);
            TargetWorldComboBox.ItemsSource = worlds;
            if (worlds.Count > 0)
            {
                TargetWorldComboBox.SelectedIndex = 0;
            }
        }
        catch
        {
            TargetWorldComboBox.ItemsSource = Array.Empty<string>();
        }
    }

    private void UpdateFilterBarVisibility()
    {
        var isModpack = _activeCategory == "modpack";
        ModpackFilterRow.Visibility = isModpack ? Visibility.Visible : Visibility.Collapsed;
        TargetInstanceRow.Visibility = isModpack ? Visibility.Collapsed : Visibility.Visible;
        TargetWorldComboBox.Visibility = _activeCategory == "datapack" ? Visibility.Visible : Visibility.Collapsed;

        if (!isModpack && TargetInstanceComboBox.SelectedItem is ComboBoxItem { Tag: InstanceProfile profile })
        {
            if (_activeCategory == "mod" && profile.LoaderType == MinecraftLoaderType.Vanilla)
            {
                TargetInstanceHintText.Text = "所选实例为原版，无法安装模组，请切换加载器实例。";
            }
            else
            {
                TargetInstanceHintText.Text = $"已自动匹配 Minecraft {profile.VersionId}";
            }
        }
        else if (!isModpack)
        {
            TargetInstanceHintText.Text = "请先在「实例库」创建一个实例。";
        }
    }

    private async void CategoryBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        _activeCategory = item.Tag?.ToString() ?? "modpack";
        UpdateFilterBarVisibility();
        await UpdateTargetWorldPickerAsync();
        await ExecuteSearchAsync(resetOffset: true);
    }

    private async void TargetInstanceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        UpdateFilterBarVisibility();
        await UpdateTargetWorldPickerAsync();
        await ExecuteSearchAsync(resetOffset: true);
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_suppressEvents)
        {
            await ExecuteSearchAsync(resetOffset: true);
        }
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e) => await ExecuteSearchAsync(resetOffset: true);

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await ExecuteSearchAsync(resetOffset: true);
        }
    }

    private async void PrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentOffset >= PageSize)
        {
            _currentOffset -= PageSize;
            await ExecuteSearchAsync(resetOffset: false);
        }
    }

    private async void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentOffset + PageSize < _totalHits)
        {
            _currentOffset += PageSize;
            await ExecuteSearchAsync(resetOffset: false);
        }
    }

    private async Task ExecuteSearchAsync(bool resetOffset)
    {
        if (resetOffset)
        {
            _currentOffset = 0;
        }

        var generation = ++_searchGeneration;
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        var sort = (SortComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "relevance";

        SearchProgressRing.IsActive = true;
        SearchProgressRing.Visibility = Visibility.Visible;
        DiscoverInfoBar.IsOpen = false;
        ResultsPanel.Children.Clear();
        EmptyResultText.Visibility = Visibility.Collapsed;

        try
        {
            ModrinthProjectSearchPage page;
            InstanceProfile? targetProfile = (TargetInstanceComboBox.SelectedItem as ComboBoxItem)?.Tag as InstanceProfile;

            if (_activeCategory == "modpack")
            {
                var gameVersion = (PackVersionFilter.SelectedItem as ComboBoxItem)?.Tag as string;
                var loader = (PackLoaderFilter.SelectedItem as ComboBoxItem)?.Tag as string;
                page = await _launcherService.SearchModrinthModpacksAsync(
                    query,
                    sort,
                    _currentOffset,
                    gameVersion: string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion,
                    loader: string.IsNullOrWhiteSpace(loader) ? null : loader);
            }
            else
            {
                if (targetProfile is null)
                {
                    ResultSummaryText.Text = "暂无目标实例";
                    EmptyResultText.Text = "请先在「实例库」创建一个实例，再回到这里安装模组或资源包。";
                    EmptyResultText.Visibility = Visibility.Visible;
                    UpdatePaginationControls(0);
                    return;
                }

                if (_activeCategory == "mod")
                {
                    page = await _launcherService.SearchModrinthModsAsync(targetProfile.Id, query, sort, _currentOffset);
                }
                else
                {
                    var kind = _activeCategory switch
                    {
                        "shader" => ModrinthContentKind.ShaderPack,
                        "datapack" => ModrinthContentKind.DataPack,
                        _ => ModrinthContentKind.ResourcePack
                    };
                    page = await _launcherService.SearchModrinthContentAsync(targetProfile.Id, kind, query, sort, _currentOffset);
                }
            }

            if (generation != _searchGeneration) return;

            await RefreshInstalledProjectIdsAsync(targetProfile);
            if (generation != _searchGeneration) return;

            _totalHits = page.TotalHits;
            ResultSummaryText.Text = AppLanguageService.T($"共找到 {page.TotalHits:N0} 个兼容项目");
            EmptyResultText.Visibility = page.Projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdatePaginationControls(page.TotalHits);

            foreach (var project in page.Projects)
            {
                ResultsPanel.Children.Add(BuildProjectCard(project, targetProfile));
            }

            AppLanguageService.ApplyToElementTree(ResultsPanel);
        }
        catch (Exception exception)
        {
            if (generation != _searchGeneration) return;
            ResultSummaryText.Text = AppLanguageService.T("搜索失败");
            ShowInfoBar(InfoBarSeverity.Error, AppLanguageService.T("无法加载 Modrinth 内容"), exception.Message);
            UpdatePaginationControls(0);
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                SearchProgressRing.IsActive = false;
                SearchProgressRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void UpdatePaginationControls(int totalHits)
    {
        var pageNum = (_currentOffset / PageSize) + 1;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalHits / (double)PageSize));
        PageIndicatorText.Text = AppLanguageService.T($"第 {pageNum} / {totalPages} 页");
        PrevPageButton.IsEnabled = _currentOffset > 0;
        NextPageButton.IsEnabled = _currentOffset + PageSize < totalHits;
    }

    private async Task RefreshInstalledProjectIdsAsync(InstanceProfile? targetProfile)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_activeCategory == "modpack")
            {
                _profiles = await _launcherService.ListProfilesAsync();
                foreach (var p in _profiles)
                {
                    if (!string.IsNullOrWhiteSpace(p.ModrinthProjectId))
                    {
                        ids.Add(p.ModrinthProjectId);
                    }
                }
            }
            else if (_activeCategory == "mod" && targetProfile is not null)
            {
                var tracked = await _launcherService.GetTrackedModrinthModsAsync(targetProfile.Id);
                foreach (var m in tracked)
                {
                    ids.Add(m.ProjectId);
                }
            }
        }
        catch
        {
        }

        _installedProjectIds = ids;
    }

    private Border BuildProjectCard(ModrinthModProject project, InstanceProfile? targetProfile)
    {
        var isInstalled = _installedProjectIds.Contains(project.ProjectId);
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Icon
        var iconContainer = new Border
        {
            Width = 54,
            Height = 54,
            CornerRadius = new CornerRadius(12),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            VerticalAlignment = VerticalAlignment.Top
        };
        if (!string.IsNullOrWhiteSpace(project.IconUrl) && Uri.TryCreate(project.IconUrl, UriKind.Absolute, out var iconUri))
        {
            iconContainer.Child = new Image { Source = new BitmapImage(iconUri), Width = 54, Height = 54, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        }
        else
        {
            iconContainer.Child = new SymbolIcon(Symbol.Globe) { Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush") };
        }

        grid.Children.Add(iconContainer);

        // Info
        var info = new StackPanel { Spacing = 5 };
        var titleGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Left, ColumnSpacing = 8 };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.Children.Add(new TextBlock
        {
            Text = project.Title,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var titleTrailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (isInstalled)
        {
            titleTrailing.Children.Add(new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSuccessSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "已安装",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush")
                }
            });
        }

        titleTrailing.Children.Add(new TextBlock
        {
            Text = $"by {project.Author} · {FormatDownloads(project.Downloads)} 下载",
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(titleTrailing, 1);
        titleGrid.Children.Add(titleTrailing);
        info.Children.Add(titleGrid);

        info.Children.Add(new TextBlock
        {
            Text = project.Description,
            FontSize = 13,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (project.Categories.Count > 0)
        {
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var cat in project.Categories.Take(5))
            {
                chips.Children.Add(new Border
                {
                    Padding = new Thickness(8, 2, 8, 2),
                    CornerRadius = new CornerRadius(8),
                    Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                    Child = new TextBlock
                    {
                        Text = cat,
                        FontSize = 11,
                        Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
                    }
                });
            }

            info.Children.Add(chips);
        }

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        // Actions
        var actions = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, MinWidth = 108 };
        var installBtn = new Button
        {
            Content = isInstalled ? (_activeCategory == "modpack" ? "再次安装" : "重新安装") : (_activeCategory == "modpack" ? "安装整合包" : "一键安装"),
            Style = isInstalled ? null : (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"],
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        installBtn.Click += async (_, _) => await InstallProjectAsync(project, targetProfile, pickVersion: false, installBtn);
        actions.Children.Add(installBtn);

        var secondaryRow = new Grid { ColumnSpacing = 6 };
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var detailBtn = new Button { Content = "详情", HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5, 8, 5) };
        detailBtn.Click += async (_, _) => await ShowProjectDetailsDialogAsync(project, targetProfile, installBtn);
        var versionBtn = new Button { Content = "版本", HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5, 8, 5) };
        versionBtn.Click += async (_, _) => await InstallProjectAsync(project, targetProfile, pickVersion: true, installBtn);
        Grid.SetColumn(versionBtn, 1);
        secondaryRow.Children.Add(detailBtn);
        secondaryRow.Children.Add(versionBtn);
        actions.Children.Add(secondaryRow);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border
        {
            Padding = new Thickness(16, 14, 16, 14),
            CornerRadius = new CornerRadius(12),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "SakanaStrokeBrush"),
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private async Task ShowProjectDetailsDialogAsync(ModrinthModProject project, InstanceProfile? targetProfile, Button installBtn)
    {
        var bodyPanel = new StackPanel { Spacing = 12, Width = 620 };
        var loadingRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        loadingRow.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
        loadingRow.Children.Add(new TextBlock { Text = "正在从 Modrinth 加载项目详情与画廊…", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") });
        bodyPanel.Children.Add(loadingRow);

        var dialog = new ContentDialog
        {
            Title = project.Title,
            Content = new ScrollViewer { Content = bodyPanel, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = _activeCategory == "modpack" ? "安装整合包" : "一键安装",
            SecondaryButtonText = "选择版本",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720d;

        _ = Task.Run(async () =>
        {
            try
            {
                var details = await _launcherService.GetModrinthProjectDetailsAsync(project.ProjectId);
                if (_isUnloaded) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isUnloaded) RenderProjectDetailsIntoPanel(bodyPanel, project, details);
                });
            }
            catch (Exception ex)
            {
                if (_isUnloaded) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isUnloaded) return;
                    bodyPanel.Children.Clear();
                    bodyPanel.Children.Add(new TextBlock { Text = $"加载详情失败：{ex.Message}", TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaErrorBrush") });
                });
            }
        });

        var result = await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
        if (result == ContentDialogResult.Primary)
        {
            await InstallProjectAsync(project, targetProfile, pickVersion: false, installBtn);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await InstallProjectAsync(project, targetProfile, pickVersion: true, installBtn);
        }
    }

    private void RenderProjectDetailsIntoPanel(StackPanel panel, ModrinthModProject summary, ModrinthProjectDetails details)
    {
        panel.Children.Clear();

        // Top metadata & stats
        var metaText = $"作者：{summary.Author} · {FormatDownloads(details.Downloads)} 次下载 · {details.Followers:N0} 人关注";
        if (!string.IsNullOrWhiteSpace(details.LicenseId)) metaText += $" · 许可：{details.LicenseId}";
        panel.Children.Add(new TextBlock
        {
            Text = metaText,
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        // Environment & links bar
        var envRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(details.ClientSide))
        {
            envRow.Children.Add(BuildMiniBadge($"客户端：{FormatSideLabel(details.ClientSide)}"));
        }
        if (!string.IsNullOrWhiteSpace(details.ServerSide))
        {
            envRow.Children.Add(BuildMiniBadge($"服务端：{FormatSideLabel(details.ServerSide)}"));
        }
        if (details.Loaders.Count > 0)
        {
            envRow.Children.Add(BuildMiniBadge("加载器：" + string.Join(" / ", details.Loaders.Take(4))));
        }
        panel.Children.Add(envRow);

        // Quick External Links
        var linksRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var projectSlugOrId = string.IsNullOrWhiteSpace(details.Slug) ? details.ProjectId : details.Slug;
        var modrinthPath = details.ProjectType switch
        {
            "modpack" => "modpack",
            "shader" => "shader",
            "resourcepack" => "resourcepack",
            "datapack" => "datapack",
            _ => "mod"
        };
        AddExternalLinkButton(linksRow, "在 Modrinth 查看", $"https://modrinth.com/{modrinthPath}/{projectSlugOrId}");
        if (!string.IsNullOrWhiteSpace(details.SourceUrl)) AddExternalLinkButton(linksRow, "源代码", details.SourceUrl);
        if (!string.IsNullOrWhiteSpace(details.IssuesUrl)) AddExternalLinkButton(linksRow, "问题反馈", details.IssuesUrl);
        if (!string.IsNullOrWhiteSpace(details.WikiUrl)) AddExternalLinkButton(linksRow, "Wiki", details.WikiUrl);
        panel.Children.Add(linksRow);

        // Gallery strip
        if (details.Gallery.Count > 0)
        {
            var galleryStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var img in details.Gallery.Take(5))
            {
                if (!Uri.TryCreate(img.Url, UriKind.Absolute, out var uri)) continue;
                var frame = new Border
                {
                    Width = 220,
                    Height = 124,
                    CornerRadius = new CornerRadius(10),
                    Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                    Child = new Image { Source = new BitmapImage(uri) { DecodePixelWidth = 360 }, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill }
                };
                if (!string.IsNullOrWhiteSpace(img.Title)) ToolTipService.SetToolTip(frame, img.Title);
                galleryStrip.Children.Add(frame);
            }

            if (galleryStrip.Children.Count > 0)
            {
                panel.Children.Add(new ScrollViewer
                {
                    Content = galleryStrip,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
                });
            }
        }

        // Description summary + readable body
        panel.Children.Add(new TextBlock
        {
            Text = details.Description,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
        });

        var cleanBody = CleanMarkdownBody(details.Body);
        if (!string.IsNullOrWhiteSpace(cleanBody))
        {
            panel.Children.Add(new Border
            {
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                Child = new TextBlock
                {
                    Text = cleanBody,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
                }
            });
        }
    }

    private Border BuildMiniBadge(string text) => new()
    {
        Padding = new Thickness(8, 3, 8, 3),
        CornerRadius = new CornerRadius(8),
        Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") }
    };

    private static void AddExternalLinkButton(StackPanel container, string label, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
        var btn = new Button { Content = label, Padding = new Thickness(10, 4, 10, 4) };
        btn.Click += async (_, _) => { try { await Windows.System.Launcher.LaunchUriAsync(uri); } catch { } };
        container.Children.Add(btn);
    }

    private static string FormatSideLabel(string side) => side.ToLowerInvariant() switch
    {
        "required" => "必需",
        "optional" => "可选",
        "unsupported" => "不支持",
        _ => side
    };

    private static string CleanMarkdownBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var stripped = System.Text.RegularExpressions.Regex.Replace(body, @"<[^>]+>", " ");
        stripped = System.Text.RegularExpressions.Regex.Replace(stripped, @"!\[[^\]]*\]\([^)]*\)", string.Empty);
        stripped = System.Text.RegularExpressions.Regex.Replace(stripped, @"\[([^\]]+)\]\([^)]*\)", "$1");
        var lines = stripped.Split(["\r\n", "\n"], StringSplitOptions.None)
            .Select(l => l.TrimStart('#', ' ').TrimEnd())
            .ToList();
        var compact = string.Join("\n", lines);
        compact = System.Text.RegularExpressions.Regex.Replace(compact, @"\n{3,}", "\n\n").Trim();
        return compact.Length > 2400 ? compact[..2400] + "\n…（完整说明请点击上方「在 Modrinth 查看」）" : compact;
    }

    private async Task InstallProjectAsync(ModrinthModProject project, InstanceProfile? targetProfile, bool pickVersion, Button triggerButton)
    {
        try
        {
            triggerButton.IsEnabled = false;
            var originalLabel = triggerButton.Content;
            triggerButton.Content = "查询版本…";

            if (_activeCategory == "modpack")
            {
                var versions = await _launcherService.GetSupportedModrinthModpackVersionsAsync(project.ProjectId);
                if (versions.Count == 0)
                {
                    ShowInfoBar(InfoBarSeverity.Warning, "没有兼容版本", AppLanguageService.Format("整合包「{0}」暂无支持的整合包发布版本。", project.Title));
                    triggerButton.Content = originalLabel;
                    return;
                }

                await ShowInstallModpackDialogAsync(project, versions);
                triggerButton.Content = originalLabel;
                return;
            }

            if (targetProfile is null)
            {
                ShowInfoBar(InfoBarSeverity.Warning, "请先选择目标实例", "没有可安装的目标实例。");
                triggerButton.Content = originalLabel;
                return;
            }

            IReadOnlyList<ModrinthModRelease> releases = _activeCategory == "mod"
                ? await _launcherService.GetCompatibleModrinthVersionsAsync(targetProfile.Id, project.ProjectId)
                : await _launcherService.GetCompatibleModrinthContentVersionsAsync(targetProfile.Id, GetContentKind(), project.ProjectId);

            if (releases.Count == 0)
            {
                ShowInfoBar(InfoBarSeverity.Warning, "暂无兼容版本", AppLanguageService.Format("「{0}」暂无兼容实例「{1}」（{2}）的发布版本。", project.Title, targetProfile.Name, targetProfile.VersionId));
                triggerButton.Content = originalLabel;
                return;
            }

            ModrinthModRelease? chosen = releases[0];
            if (pickVersion)
            {
                chosen = await PickReleaseDialogAsync(project.Title, releases);
                if (chosen is null)
                {
                    triggerButton.Content = originalLabel;
                    return;
                }
            }

            triggerButton.Content = "正在安装…";
            if (_activeCategory == "mod")
            {
                var result = await _launcherService.InstallModrinthVersionAsync(targetProfile.Id, chosen.VersionId);
                _installedProjectIds.Add(project.ProjectId);
                triggerButton.Content = "已安装";
                ShowInfoBar(
                    InfoBarSeverity.Success,
                    AppLanguageService.Format("已安装模组「{0}」", project.Title),
                    AppLanguageService.Format("安装到「{0}」成功：新增 {1} 个文件（含自动前置依赖），跳过重复 {2} 个。", targetProfile.Name, result.InstalledCount, result.SkippedDuplicateCount));
            }
            else
            {
                var kind = GetContentKind();
                var worldName = kind == ModrinthContentKind.DataPack ? TargetWorldComboBox.SelectedItem as string : null;
                if (kind == ModrinthContentKind.DataPack && string.IsNullOrWhiteSpace(worldName))
                {
                    ShowInfoBar(InfoBarSeverity.Warning, "请选择目标世界", "数据包需要安装到具体的单人世界存档中。");
                    triggerButton.Content = originalLabel;
                    return;
                }

                var result = await _launcherService.InstallModrinthContentVersionAsync(targetProfile.Id, kind, chosen.VersionId, worldName);
                triggerButton.Content = "已安装";
                ShowInfoBar(
                    InfoBarSeverity.Success,
                    AppLanguageService.Format("已安装「{0}」", project.Title),
                    AppLanguageService.Format("文件 {0} 已安装到实例「{1}」。", result.FileName, targetProfile.Name));
            }
        }
        catch (Exception exception)
        {
            ShowInfoBar(InfoBarSeverity.Error, AppLanguageService.Format("安装「{0}」失败", project.Title), exception.Message);
            triggerButton.Content = _activeCategory == "modpack" ? "安装整合包" : "一键安装";
        }
        finally
        {
            triggerButton.IsEnabled = true;
        }
    }

    private async Task ShowInstallModpackDialogAsync(ModrinthModProject project, IReadOnlyList<ModrinthModRelease> versions)
    {
        var nameBox = new TextBox { Header = "新实例名称", Text = project.Title };
        var versionCombo = new ComboBox { Header = "选择整合包版本", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var v in versions.Take(30))
        {
            var gameVers = string.Join("/", v.GameVersions.Take(2));
            var loaders = string.Join("/", v.Loaders.Take(2));
            versionCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{v.VersionNumber} · MC {gameVers} · {loaders}",
                Tag = v
            });
        }

        versionCombo.SelectedIndex = 0;
        var installNowCheck = new CheckBox { Content = "导入后立即安装游戏与模组文件（推荐）", IsChecked = true };

        var panel = new StackPanel { Spacing = 12, Width = 440 };
        panel.Children.Add(nameBox);
        panel.Children.Add(versionCombo);
        panel.Children.Add(installNowCheck);

        var dialog = new ContentDialog
        {
            Title = $"安装整合包 · {project.Title}",
            Content = panel,
            PrimaryButtonText = "下载并导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            versionCombo.SelectedItem is not ComboBoxItem { Tag: ModrinthModRelease chosen })
        {
            return;
        }

        ShowInfoBar(InfoBarSeverity.Informational, "正在下载整合包", AppLanguageService.Format("正在下载「{0} {1}」…", project.Title, chosen.VersionNumber));
        var archivePath = await _launcherService.DownloadModrinthModpackVersionAsync(chosen.VersionId);
        _ = await _launcherService.InspectModrinthPackAsync(archivePath);
        var created = await _launcherService.ImportModrinthPackAsync(
            archivePath,
            string.IsNullOrWhiteSpace(nameBox.Text) ? project.Title : nameBox.Text.Trim(),
            Array.Empty<string>(),
            modrinthProjectId: project.ProjectId,
            modrinthVersionId: chosen.VersionId,
            modrinthVersionNumber: chosen.VersionNumber);

        if (installNowCheck.IsChecked == true)
        {
            _ = _launcherService.InstallProfileAsync(created.Id);
            ShowInfoBar(InfoBarSeverity.Success, "整合包已开始安装", AppLanguageService.Format("已创建实例「{0}」并在后台安装文件，可在「下载」页或实例详情查看进度。", created.Name));
        }
        else
        {
            ShowInfoBar(InfoBarSeverity.Success, "整合包已导入", AppLanguageService.Format("实例「{0}」已加入实例库。", created.Name));
        }

        App.CurrentApp.RequestNavigation("instance-detail", new InstanceDetailNavArgs(created.Id, "overview"));
    }

    private async Task<ModrinthModRelease?> PickReleaseDialogAsync(string projectTitle, IReadOnlyList<ModrinthModRelease> releases)
    {
        var combo = new ComboBox { Header = "选择兼容版本", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var r in releases.Take(40))
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{r.VersionNumber} ({r.VersionType}) · {r.PublishedAt.ToLocalTime():yyyy/MM/dd} · {PlaytimeFormatter.FormatFileSize(r.SizeBytes)}",
                Tag = r
            });
        }

        combo.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            Title = $"选择版本 · {projectTitle}",
            Content = new StackPanel { Width = 440, Children = { combo } },
            PrimaryButtonText = "安装此版本",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        return await DialogHelper.ShowSafeAsync(dialog, XamlRoot) == ContentDialogResult.Primary && combo.SelectedItem is ComboBoxItem { Tag: ModrinthModRelease chosen }
            ? chosen
            : null;
    }

    private ModrinthContentKind GetContentKind() => _activeCategory switch
    {
        "shader" => ModrinthContentKind.ShaderPack,
        "datapack" => ModrinthContentKind.DataPack,
        _ => ModrinthContentKind.ResourcePack
    };

    private static string FormatDownloads(long downloads) => downloads switch
    {
        >= 1_000_000 => $"{downloads / 1_000_000.0:0.0}M",
        >= 1_000 => $"{downloads / 1_000.0:0.0}K",
        _ => downloads.ToString("N0")
    };

    private void ShowInfoBar(InfoBarSeverity severity, string title, string message)
    {
        DiscoverInfoBar.Severity = severity;
        AppLanguageService.SetInfoBarText(DiscoverInfoBar, title, message);
        DiscoverInfoBar.IsOpen = true;
    }
}

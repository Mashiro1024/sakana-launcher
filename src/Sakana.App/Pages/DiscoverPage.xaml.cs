using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.Domain;

namespace Sakana.App.Pages;

public sealed partial class DiscoverPage : Page
{
    private readonly ILauncherService _launcherService;
    private HashSet<string> _installedProjectIds = new(StringComparer.OrdinalIgnoreCase);
    private Guid? _requestedTargetProfileId;
    private string _activeCategory = "modpack";
    private SearchRequest? _currentSearch;
    private ModrinthProjectSearchPage? _currentPage;
    private SearchSession? _searchSession;
    private Storyboard? _pageTransition;
    private bool _isSearching;

    private HistoryEntry? _historyEntry;

    internal sealed record HistoryEntry(DiscoverNavArgs? Args)
    {
        internal SearchSnapshot? Snapshot { get; set; }
    }

    internal sealed record SearchRequest(string Query, string Sort, string Category, InstanceProfile? Target, string? GameVersion, string? Loader);
    internal sealed record SearchSnapshot(SearchRequest Search, ModrinthProjectSearchPage Page, HashSet<string> InstalledProjects,
        double ScrollOffset, string? TargetWorld);
    private bool _suppressEvents;
    private bool _isUnloaded;
    private int _worldPickerGeneration;

    private InstanceProfile? SelectedTarget => (TargetInstanceComboBox.SelectedItem as ComboBoxItem)?.Tag as InstanceProfile;

    private sealed class SearchSession(DiscoverPage owner, SearchRequest search) : IDisposable
    {
        private const int PreloadRadius = 2;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Dictionary<int, Task<ModrinthProjectSearchPage>> _pages = [];

        public SearchRequest Search { get; } = search;
        public CancellationToken Token => _lifetime.Token;

        public void Seed(ModrinthProjectSearchPage page) => _pages[page.Offset] = Task.FromResult(page);

        public Task<ModrinthProjectSearchPage> GetPageAsync(int offset)
        {
            if (_pages.TryGetValue(offset, out var page) && !page.IsFaulted && !page.IsCanceled)
            {
                return page;
            }

            return _pages[offset] = owner.FetchPageAsync(Search, offset, Token);
        }

        public void PreloadAround(ModrinthProjectSearchPage page)
        {
            if (page.Limit <= 0) return;

            var first = Math.Max(0, page.Offset - PreloadRadius * page.Limit);
            var last = Math.Min((page.PageCount - 1) * page.Limit, page.Offset + PreloadRadius * page.Limit);
            foreach (var (offset, task) in _pages.ToArray())
            {
                // Keep in-flight requests until they finish so a click can reuse them.
                if (task.IsCompleted && (offset < first || offset > last)) _pages.Remove(offset);
            }

            for (var distance = 1; distance <= PreloadRadius; distance++)
            {
                var next = page.Offset + distance * page.Limit;
                var previous = page.Offset - distance * page.Limit;
                if (next <= last) _ = PreloadAsync(next);
                if (previous >= first) _ = PreloadAsync(previous);
            }
        }

        private async Task PreloadAsync(int offset)
        {
            try
            {
                await GetPageAsync(offset);
            }
            catch (Exception)
            {
                // A speculative request is silent. The next explicit request can retry it.
            }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }

    public DiscoverPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public DiscoverPage(ILauncherService launcherService)
    {
        _launcherService = launcherService;
        InitializeComponent();
        if (App.CurrentApp.IsClassicLayout)
        {
            DiscoverHeader.Margin = new Thickness(8, 6, 8, 6);
            SearchContent.Padding = new Thickness(8, 0, 8, 8);
            CategoryCapsule.CornerRadius = SearchBox.CornerRadius = FiltersButton.CornerRadius = new CornerRadius(0);
            Pager.CornerRadius = PrevPageButton.CornerRadius = NextPageButton.CornerRadius = new CornerRadius(0);
            Pager.HorizontalAlignment = HorizontalAlignment.Right;
            Pager.Padding = new Thickness(4, 2, 4, 2);
            Pager.Margin = new Thickness(0, 4, 8, 6);
            ApplyClassicChromeBrushes();
            Grid.SetRow(Pager, 2);
            Grid.SetRow(DiscoverInfoBar, 3);
        }
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _searchSession?.Dispose();
        _searchSession = null;
        _pageTransition?.Stop();
        ActualThemeChanged -= Page_ActualThemeChanged;
    }

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (App.CurrentApp.IsClassicLayout)
        {
            ApplyClassicChromeBrushes();
        }

        if (!_isUnloaded && _currentPage is { } page && _currentSearch is { } search)
        {
            RenderProjects(page, search.Target);
        }
    }

    private void ApplyClassicChromeBrushes()
    {
        var borderBrush = ThemeBrushHelper.GetBrush(this, "ClassicShadowBrush");
        Pager.BorderBrush = borderBrush;
        CategoryCapsule.BorderBrush = borderBrush;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _historyEntry = e.Parameter as HistoryEntry;
        if ((_historyEntry?.Args ?? e.Parameter as DiscoverNavArgs) is { } args)
        {
            _requestedTargetProfileId = args.TargetProfileId;
            _activeCategory = string.IsNullOrWhiteSpace(args.InitialCategory) ? "modpack" : args.InitialCategory;
        }
        if (_historyEntry?.Snapshot is { } saved)
        {
            _activeCategory = saved.Search.Category;
            _requestedTargetProfileId = saved.Search.Target?.Id;
        }
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        if (_historyEntry is not null && _currentSearch is { } search && _currentPage is { } page)
        {
            _historyEntry.Snapshot = new SearchSnapshot(search, page, _installedProjectIds, ResultsScrollViewer.VerticalOffset,
                search.Category == "datapack" ? TargetWorldComboBox.SelectedItem as string : null);
        }
        base.OnNavigatingFrom(e);
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        AutomationProperties.SetName(PrevPageButton, AppLanguageService.T("上一页"));
        AutomationProperties.SetName(NextPageButton, AppLanguageService.T("下一页"));
        AutomationProperties.SetName(TargetInstanceComboBox, AppLanguageService.T("目标实例"));
        AutomationProperties.SetName(TargetWorldComboBox, AppLanguageService.T("目标世界"));
        var saved = _historyEntry?.Snapshot;
        var savedVersion = saved?.Search.GameVersion;
        try
        {
            _suppressEvents = true;
            try
            {
                SelectCategoryItem(_activeCategory);
                if (saved is not null)
                {
                    SearchBox.Text = saved.Search.Query;
                    SelectFilter(SortComboBox, saved.Search.Sort);
                    SelectFilter(PackLoaderFilter, saved.Search.Loader);
                    if (!string.IsNullOrEmpty(savedVersion))
                    {
                        PackVersionFilter.Items.Add(new ComboBoxItem { Content = savedVersion, Tag = savedVersion });
                        SelectFilter(PackVersionFilter, savedVersion);
                    }
                }

                await LoadTargetInstancesAsync(saved?.TargetWorld);
                if (_isUnloaded) return;
                UpdateFilterControls();

                var target = SelectedTarget;
                var canRestoreTarget = target is not null && saved?.Search.Target is { } previousTarget &&
                    target.Id == previousTarget.Id && target.VersionId == previousTarget.VersionId &&
                    target.LoaderType == previousTarget.LoaderType && target.State == previousTarget.State;
                if (saved is not null && (saved.Search.Category == "modpack" || canRestoreTarget))
                {
                    var restoredSearch = saved.Search with { Target = target };
                    _currentPage = saved.Page;
                    _currentSearch = restoredSearch;
                    _installedProjectIds = saved.InstalledProjects;
                    _searchSession = new SearchSession(this, restoredSearch);
                    _searchSession.Seed(saved.Page);
                    ShowSearchResults(saved.Page, target);
                    UpdatePaginationControls();
                    ResultsScrollViewer.UpdateLayout();
                    ResultsScrollViewer.ChangeView(null, saved.ScrollOffset, null, disableAnimation: true);
                    _searchSession.PreloadAround(saved.Page);

                    var restoredSession = _searchSession;
                    var installed = await GetInstalledProjectIdsAsync(restoredSearch.Category, target, restoredSession.Token);
                    if (!_isUnloaded && _searchSession == restoredSession && _currentPage is { } current &&
                        !_installedProjectIds.SetEquals(installed))
                    {
                        _installedProjectIds = installed;
                        RenderProjects(current, target);
                    }
                }
            }
            finally
            {
                _suppressEvents = false;
            }

            if (_isUnloaded) return;
            await Task.WhenAll(LoadModpackVersionOptionsAsync(savedVersion),
                _currentPage is null ? StartSearchAsync() : Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("discover.page_load_failed", "Failed to initialize Discover page.", exception);
            if (!_isUnloaded)
            {
                ShowInfoBar(InfoBarSeverity.Error, "无法加载 Modrinth 内容", exception.Message);
            }
        }
    }

    private void DiscoverHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var availableWidth = DiscoverHeader.ActualWidth;
        if (availableWidth <= 0) return;

        SearchTools.Width = Math.Min(344, availableWidth);
        var twoRows = CategoryCapsule.ActualWidth + SearchTools.Width + 12 > availableWidth;
        Grid.SetRow(SearchTools, twoRows ? 1 : 0);
        SearchTools.Margin = new Thickness(0, twoRows ? 8 : 0, 0, 0);

        var compact = availableWidth < 640;
        Grid.SetRow(TargetPickers, compact ? 1 : 0);
        Grid.SetColumn(TargetPickers, compact ? 0 : 1);
        Grid.SetColumnSpan(TargetPickers, compact ? 2 : 1);
        TargetPickers.Margin = new Thickness(0, compact ? 4 : 0, 0, 0);
    }

    private static string? SelectedFilter(ComboBox picker) => (picker.SelectedItem as ComboBoxItem)?.Tag as string;

    private static void SelectFilter(ComboBox picker, string? value)
    {
        if (picker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value)) is { } option)
        {
            picker.SelectedItem = option;
        }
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

    private async Task LoadModpackVersionOptionsAsync(string? savedVersion)
    {
        try
        {
            var releases = await _launcherService.GetReleaseVersionsAsync();
            if (_isUnloaded) return;
            foreach (var v in releases.Take(24).Where(v => v.Id != savedVersion))
            {
                PackVersionFilter.Items.Add(new ComboBoxItem { Content = v.Id, Tag = v.Id });
            }
        }
        catch
        {
        }
    }

    private async Task LoadTargetInstancesAsync(string? preferredWorld)
    {
        var profiles = await _launcherService.ListProfilesAsync();
        if (_isUnloaded) return;

        TargetInstanceComboBox.Items.Clear();
        var nameTemplate = (DataTemplate)Resources["DiscoverTargetNameTemplate"];
        ComboBoxItem? selected = null;
        foreach (var profile in profiles)
        {
            var loaderLabel = profile.LoaderType == MinecraftLoaderType.Vanilla ? AppLanguageService.T("原版") : profile.LoaderType.ToString();
            var item = new ComboBoxItem
            {
                Content = $"{profile.Name}（{profile.VersionId} · {loaderLabel}）",
                ContentTemplate = nameTemplate,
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
        TargetInstanceComboBox.IsEnabled = selected is not null;

        await UpdateTargetWorldPickerAsync(selected is { Tag: InstanceProfile selectedProfile } && selectedProfile.Id == _requestedTargetProfileId
            ? preferredWorld
            : null);
    }

    private async Task UpdateTargetWorldPickerAsync(string? preferredWorld = null)
    {
        var generation = ++_worldPickerGeneration;
        TargetWorldComboBox.ItemsSource = null;
        TargetWorldComboBox.IsEnabled = false;
        ToolTipService.SetToolTip(TargetWorldComboBox, null);
        if (_activeCategory != "datapack" || SelectedTarget is not { } profile)
        {
            TargetWorldPicker.Visibility = Visibility.Collapsed;
            return;
        }

        TargetWorldPicker.Visibility = Visibility.Visible;
        try
        {
            var worlds = await _launcherService.ListMinecraftWorldsAsync(profile.Id);
            if (_isUnloaded || generation != _worldPickerGeneration) return;

            TargetWorldComboBox.ItemsSource = worlds;
            TargetWorldComboBox.IsEnabled = worlds.Count > 0;
            if (preferredWorld is not null && worlds.Contains(preferredWorld))
            {
                TargetWorldComboBox.SelectedItem = preferredWorld;
            }
            else if (worlds.Count > 0)
            {
                TargetWorldComboBox.SelectedIndex = 0;
            }
        }
        catch
        {
            // The picker stays empty when the target's worlds cannot be listed.
        }
    }

    private void UpdateFilterControls()
    {
        var isModpack = _activeCategory == "modpack";
        ModpackFilterRow.Visibility = isModpack ? Visibility.Visible : Visibility.Collapsed;
        TargetPickers.Visibility = isModpack ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(TargetInstanceComboBox, (TargetInstanceComboBox.SelectedItem as ComboBoxItem)?.Content);

        var count = SelectedFilter(SortComboBox) is { } sort && sort != "relevance" ? 1 : 0;
        if (isModpack)
        {
            if (!string.IsNullOrEmpty(SelectedFilter(PackVersionFilter))) count++;
            if (!string.IsNullOrEmpty(SelectedFilter(PackLoaderFilter))) count++;
        }

        ActiveFilterBadge.Value = count;
        ActiveFilterBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(FiltersButton, count > 0
            ? AppLanguageService.Format("筛选与排序（已启用 {0} 项）", count)
            : AppLanguageService.T("筛选与排序"));

    }

    private async void CategoryBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        _activeCategory = item.Tag?.ToString() ?? "modpack";
        var worldUpdate = UpdateTargetWorldPickerAsync();
        UpdateFilterControls();
        await Task.WhenAll(StartSearchAsync(), worldUpdate);
    }

    private async void TargetInstanceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        var worldUpdate = UpdateTargetWorldPickerAsync();
        UpdateFilterControls();
        await Task.WhenAll(StartSearchAsync(), worldUpdate);
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_suppressEvents)
        {
            UpdateFilterControls();
            await StartSearchAsync();
        }
    }

    private void TargetWorldComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox picker) ToolTipService.SetToolTip(picker, picker.SelectedItem);
    }

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        await StartSearchAsync();

    private async void PrevPage_Click(object sender, RoutedEventArgs e) => await NavigatePageAsync(_currentPage?.PreviousOffset);

    private async void NextPage_Click(object sender, RoutedEventArgs e) => await NavigatePageAsync(_currentPage?.NextOffset);

    private async Task NavigatePageAsync(int? offset)
    {
        if (_isSearching || offset is not int nextOffset || _searchSession is not { } session || _currentPage is not { } previous)
        {
            return;
        }

        DiscoverInfoBar.IsOpen = false;
        try
        {
            var request = session.GetPageAsync(nextOffset);
            if (!request.IsCompleted) SetSearchBusy(true);
            var page = await request;
            if (_searchSession != session) return;

            _currentPage = page;
            ShowSearchResults(page, session.Search.Target);
            ResultsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            var direction = Math.Sign(nextOffset - previous.Offset);
            AnimateResults(direction);
            if (direction != 0)
            {
                InteractionSounds.PlayNavigation(backward: direction < 0);
            }
            session.PreloadAround(page);
        }
        catch (Exception exception)
        {
            if (_searchSession == session)
            {
                ShowInfoBar(InfoBarSeverity.Error, "无法加载 Modrinth 内容", exception.Message);
            }
        }
        finally
        {
            if (_searchSession == session) SetSearchBusy(false);
        }
    }

    private Task StartSearchAsync()
    {
        if (_isUnloaded || _suppressEvents) return Task.CompletedTask;

        var search = new SearchRequest(
            SearchBox.Text.Trim(),
            SelectedFilter(SortComboBox) ?? "relevance",
            _activeCategory,
            SelectedTarget,
            SelectedFilter(PackVersionFilter),
            SelectedFilter(PackLoaderFilter));
        return ExecuteSearchAsync(search);
    }

    private async Task ExecuteSearchAsync(SearchRequest search)
    {
        var previous = _searchSession;
        var session = new SearchSession(this, search);
        _searchSession = session;
        previous?.Dispose();
        _pageTransition?.Stop();
        DiscoverInfoBar.IsOpen = false;
        _currentPage = null;
        _currentSearch = null;
        ResultsPanel.Children.Clear();
        EmptyResultText.Visibility = Visibility.Collapsed;
        SetSearchBusy(true);

        try
        {
            if (search.Category != "modpack" && search.Target is null)
            {
                ResultSummaryText.Text = AppLanguageService.T("暂无目标实例");
                EmptyResultText.Text = AppLanguageService.T("请先在「实例库」创建一个实例，再回到这里安装模组或资源包。");
                EmptyResultText.Visibility = Visibility.Visible;
                return;
            }
            if (search.Category == "mod" && search.Target?.LoaderType == MinecraftLoaderType.Vanilla)
            {
                ResultSummaryText.Text = AppLanguageService.T("没有找到匹配的 Modrinth 内容。");
                EmptyResultText.Text = AppLanguageService.T("所选实例为原版，无法安装模组，请切换加载器实例。");
                EmptyResultText.Visibility = Visibility.Visible;
                return;
            }

            ResultSummaryText.Text = AppLanguageService.T("正在连接 Modrinth…");
            var page = await session.GetPageAsync(0);
            if (_searchSession != session) return;
            session.PreloadAround(page);
            var installedProjectIds = await GetInstalledProjectIdsAsync(search.Category, search.Target, session.Token);
            if (_searchSession != session) return;

            _installedProjectIds = installedProjectIds;
            _currentSearch = search;
            _currentPage = page;
            ShowSearchResults(page, search.Target);
            ResultsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (Exception exception)
        {
            if (_searchSession != session) return;
            ResultSummaryText.Text = AppLanguageService.T("搜索失败");
            ShowInfoBar(InfoBarSeverity.Error, "无法加载 Modrinth 内容", exception.Message);
        }
        finally
        {
            if (_searchSession == session) SetSearchBusy(false);
        }
    }

    private async Task<ModrinthProjectSearchPage> FetchPageAsync(SearchRequest search, int offset, CancellationToken cancellationToken)
    {
        if (search.Category == "modpack")
        {
            return await _launcherService.SearchModrinthModpacksAsync(
                search.Query, search.Sort, offset, cancellationToken,
                gameVersion: string.IsNullOrWhiteSpace(search.GameVersion) ? null : search.GameVersion,
                loader: string.IsNullOrWhiteSpace(search.Loader) ? null : search.Loader);
        }

        var targetId = search.Target!.Id;
        if (search.Category == "mod")
        {
            return await _launcherService.SearchModrinthModsAsync(targetId, search.Query, search.Sort, offset, cancellationToken);
        }

        var kind = search.Category switch
        {
            "shader" => ModrinthContentKind.ShaderPack,
            "datapack" => ModrinthContentKind.DataPack,
            _ => ModrinthContentKind.ResourcePack
        };
        return await _launcherService.SearchModrinthContentAsync(targetId, kind, search.Query, search.Sort, offset, cancellationToken);
    }

    private void SetSearchBusy(bool busy)
    {
        _isSearching = busy;
        SearchProgressRing.IsActive = busy;
        SearchProgressRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdatePaginationControls();
    }

    private void AnimateResults(int direction)
    {
        _pageTransition?.Stop();
        if (direction == 0 || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;

        var offset = new TranslateTransform();
        ResultsPanel.RenderTransform = offset;
        var slide = new DoubleAnimation
        {
            From = direction * 32,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation { From = 0.25, To = 1, Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(slide, offset);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));
        Storyboard.SetTarget(fade, ResultsPanel);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        _pageTransition = new Storyboard { FillBehavior = FillBehavior.Stop };
        _pageTransition.Children.Add(slide);
        _pageTransition.Children.Add(fade);
        _pageTransition.Begin();
    }

    private void ShowSearchResults(ModrinthProjectSearchPage page, InstanceProfile? target)
    {
        ResultSummaryText.Text = AppLanguageService.Format("共找到 {0:N0} 个兼容项目", page.TotalHits);
        EmptyResultText.Text = AppLanguageService.T("没有找到匹配的 Modrinth 内容。");
        EmptyResultText.Visibility = page.Projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderProjects(page, target);
    }

    private void RenderProjects(ModrinthProjectSearchPage page, InstanceProfile? target)
    {
        ResultsPanel.Children.Clear();
        ResultsPanel.Spacing = App.CurrentApp.IsClassicLayout ? 0 : 10;
        foreach (var project in page.Projects)
        {
            ResultsPanel.Children.Add(BuildProjectCard(project, target));
        }
        AppLanguageService.ApplyToElementTree(ResultsPanel);
    }

    private void UpdatePaginationControls()
    {
        var showPager = _currentPage is { PageCount: > 1 };
        Pager.Visibility = showPager ? Visibility.Visible : Visibility.Collapsed;
        // A short scrollable tail keeps the final card clear of the overlay at the bottom.
        SearchContent.Padding = App.CurrentApp.IsClassicLayout
            ? new Thickness(8, 0, 8, 6)
            : new Thickness(24, 0, 24, showPager ? 48 : 24);
        if (_currentPage is { } page)
        {
            PageIndicatorText.Text = $"{page.PageNumber} / {page.PageCount}";
            AutomationProperties.SetName(PageIndicatorText,
                AppLanguageService.Format("第 {0} / {1} 页", page.PageNumber, page.PageCount));
        }
        PrevPageButton.IsEnabled = _currentPage?.PreviousOffset is not null;
        NextPageButton.IsEnabled = _currentPage?.NextOffset is not null;
    }

    private async Task<HashSet<string>> GetInstalledProjectIdsAsync(string category, InstanceProfile? targetProfile, CancellationToken cancellationToken = default)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (category == "modpack")
            {
                var profiles = await _launcherService.ListProfilesAsync(cancellationToken);
                foreach (var p in profiles)
                {
                    if (!string.IsNullOrWhiteSpace(p.ModrinthProjectId))
                    {
                        ids.Add(p.ModrinthProjectId);
                    }
                }
            }
            else if (category == "mod" && targetProfile is not null)
            {
                var tracked = await _launcherService.GetTrackedModrinthModsAsync(targetProfile.Id, cancellationToken);
                foreach (var m in tracked)
                {
                    ids.Add(m.ProjectId);
                }
            }
        }
        catch
        {
        }

        return ids;
    }

    private Border BuildProjectCard(ModrinthModProject project, InstanceProfile? targetProfile)
    {
        var classic = App.CurrentApp.IsClassicLayout;
        var isInstalled = _installedProjectIds.Contains(project.ProjectId);
        var grid = new Grid { ColumnSpacing = classic ? 8 : 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Icon
        var iconSize = classic ? 32 : 54;
        var iconContainer = new Border
        {
            Width = iconSize,
            Height = iconSize,
            CornerRadius = ClassicAppearance.CornerRadius(12),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            VerticalAlignment = VerticalAlignment.Top
        };
        if (!string.IsNullOrWhiteSpace(project.IconUrl) && Uri.TryCreate(project.IconUrl, UriKind.Absolute, out var iconUri))
        {
            iconContainer.Child = new Image { Source = new BitmapImage(iconUri), Width = iconSize, Height = iconSize, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        }
        else
        {
            iconContainer.Child = new SymbolIcon(Symbol.Globe) { Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush") };
        }

        grid.Children.Add(iconContainer);

        // Info
        var info = new StackPanel { Spacing = classic ? 2 : 5 };
        var titleGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Left, ColumnSpacing = 8 };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.Children.Add(new TextBlock
        {
            Text = project.Title,
            FontSize = classic ? 14 : 16,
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
                CornerRadius = ClassicAppearance.CornerRadius(10),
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
                    CornerRadius = ClassicAppearance.CornerRadius(8),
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
        var actions = new StackPanel { Orientation = Orientation.Vertical, Spacing = classic ? 2 : 6, VerticalAlignment = VerticalAlignment.Center, MinWidth = 108 };
        var installBtn = new Button
        {
            Content = isInstalled ? (_activeCategory == "modpack" ? "再次安装" : "重新安装") : (_activeCategory == "modpack" ? "安装整合包" : "一键安装"),
            Style = isInstalled ? null : (Style)Microsoft.UI.Xaml.Application.Current.Resources["SakanaPrimaryButtonStyle"],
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
            Padding = classic ? new Thickness(8, 4, 8, 4) : new Thickness(16, 14, 16, 14),
            CornerRadius = ClassicAppearance.CornerRadius(12),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "SakanaStrokeBrush"),
            BorderThickness = classic ? new Thickness(0, 0, 0, 1) : new Thickness(1),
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
                    CornerRadius = ClassicAppearance.CornerRadius(10),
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
                CornerRadius = ClassicAppearance.CornerRadius(10),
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
        CornerRadius = ClassicAppearance.CornerRadius(8),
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
        var category = _activeCategory;
        var worldName = category == "datapack" ? TargetWorldComboBox.SelectedItem as string : null;
        if (category == "datapack" && string.IsNullOrWhiteSpace(worldName))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "请选择目标世界", "数据包需要安装到具体的单人世界存档中。");
            return;
        }

        var originalLabel = triggerButton.Content;
        try
        {
            triggerButton.IsEnabled = false;
            triggerButton.Content = "查询版本…";

            if (category == "modpack")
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

            var kind = GetContentKind(category);
            IReadOnlyList<ModrinthModRelease> releases = category == "mod"
                ? await _launcherService.GetCompatibleModrinthVersionsAsync(targetProfile.Id, project.ProjectId)
                : await _launcherService.GetCompatibleModrinthContentVersionsAsync(targetProfile.Id, kind, project.ProjectId);

            if (_isUnloaded || category != _activeCategory || targetProfile.Id != SelectedTarget?.Id ||
                (category == "datapack" && worldName != (TargetWorldComboBox.SelectedItem as string)))
            {
                triggerButton.Content = originalLabel;
                return;
            }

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
            if (category == "mod")
            {
                var result = await _launcherService.InstallModrinthVersionAsync(targetProfile.Id, chosen.VersionId);
                if (_currentSearch is { Category: "mod", Target.Id: var currentTargetId } && currentTargetId == targetProfile.Id)
                {
                    _installedProjectIds.Add(project.ProjectId);
                }
                triggerButton.Content = "已安装";
                ShowInfoBar(
                    InfoBarSeverity.Success,
                    AppLanguageService.Format("已安装模组「{0}」", project.Title),
                    AppLanguageService.Format("安装到「{0}」成功：新增 {1} 个文件（含自动前置依赖），跳过重复 {2} 个。", targetProfile.Name, result.InstalledCount, result.SkippedDuplicateCount));
            }
            else
            {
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
            triggerButton.Content = originalLabel;
        }
        finally
        {
            triggerButton.IsEnabled = true;
        }
    }

    private async Task ShowInstallModpackDialogAsync(ModrinthModProject project, IReadOnlyList<ModrinthModRelease> versions)
    {
        var nameBox = new TextBox
        {
            Header = "新实例名称",
            Text = InstanceDirectoryName.SuggestForModpack(project.Title),
            MaxLength = InstanceDirectoryName.MaximumLength
        };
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

        if (!await DialogHelper.ShowInstanceNameFormAsync(dialog, this, nameBox, validateUntrimmedName: true) ||
            versionCombo.SelectedItem is not ComboBoxItem { Tag: ModrinthModRelease chosen })
        {
            return;
        }

        ShowInfoBar(InfoBarSeverity.Informational, "正在下载整合包", AppLanguageService.Format("正在下载「{0} {1}」…", project.Title, chosen.VersionNumber));
        var archivePath = await _launcherService.DownloadModrinthModpackVersionAsync(chosen.VersionId);
        InstanceProfile created;
        try
        {
            _ = await _launcherService.InspectModrinthPackAsync(archivePath);
            created = await _launcherService.ImportModrinthPackAsync(
                archivePath,
                nameBox.Text.Trim(),
                Array.Empty<string>(),
                modrinthProjectId: project.ProjectId,
                modrinthVersionId: chosen.VersionId,
                modrinthVersionNumber: chosen.VersionNumber);
        }
        finally
        {
            TryCleanupTemporaryModpackDownload(archivePath);
        }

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

    private void TryCleanupTemporaryModpackDownload(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            return;
        }

        try
        {
            var fullArchive = Path.GetFullPath(archivePath);
            var importTempRoot = Path.GetFullPath(Path.Combine(_launcherService.DataDirectory, "downloads", "modrinth-pack-import"));
            var parentDir = Path.GetDirectoryName(fullArchive);
            if (parentDir is not null &&
                parentDir.StartsWith(importTempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(parentDir))
            {
                Directory.Delete(parentDir, recursive: true);
                return;
            }

            if (File.Exists(fullArchive))
            {
                File.Delete(fullArchive);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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

    private static ModrinthContentKind GetContentKind(string category) => category switch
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

using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sakana.App.Services;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.App.ViewModels;

public sealed class HomeInstanceSummary : ViewModelBase
{
    private bool _isRunning;
    private bool _isLaunching;
    private bool _isPrimaryRecent;
    private readonly InstanceProfileState _state;
    private ImageSource? _iconImage;

    public HomeInstanceSummary(
        Guid id,
        string name,
        string versionId,
        MinecraftLoaderType loaderType,
        string subtitleText,
        InstanceProfileState state,
        string? minecraftAccountUuid,
        string directoryName,
        string? iconFileName,
        DateTimeOffset? lastPlayedAtUtc,
        bool isRunning)
    {
        Id = id;
        Name = name;
        VersionId = versionId;
        LoaderType = loaderType;
        SubtitleText = subtitleText;
        _state = state;
        MinecraftAccountUuid = minecraftAccountUuid;
        DirectoryName = directoryName;
        IconFileName = iconFileName;
        LastPlayedAtUtc = lastPlayedAtUtc;
        _isRunning = isRunning;
    }

    public Guid Id { get; }
    public string Name { get; }
    public string VersionId { get; }
    public MinecraftLoaderType LoaderType { get; }
    public string SubtitleText { get; }
    public string? MinecraftAccountUuid { get; }
    public string DirectoryName { get; }
    public string? IconFileName { get; }
    public DateTimeOffset? LastPlayedAtUtc { get; }

    public string LoaderLabel => HomePresentationHelper.FormatLoaderLabel(LoaderType, AppLanguageService.CurrentLanguageId);
    public string MinecraftVersionLabel => $"Minecraft {VersionId}";

    public InstanceProfileState State => _state;

    public bool IsPrimaryRecent
    {
        get => _isPrimaryRecent;
        set
        {
            if (_isPrimaryRecent == value) return;
            _isPrimaryRecent = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecentBadgeVisibility));
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            NotifyActionStateChanged();
        }
    }

    public bool IsLaunching
    {
        get => _isLaunching;
        set
        {
            if (_isLaunching == value) return;
            _isLaunching = value;
            NotifyActionStateChanged();
        }
    }

    /// <summary>Optional user-selected custom icon image; null uses Sakana's Fluent loader/Vanilla vector icon.</summary>
    public ImageSource? IconImage
    {
        get => _iconImage;
        set
        {
            if (ReferenceEquals(_iconImage, value)) return;
            _iconImage = value;
            OnPropertyChanged();
        }
    }

    public string StateLabel => AppLanguageService.T(_isLaunching
        ? "正在启动…"
        : _isRunning
            ? "正在运行"
            : _state switch
            {
                InstanceProfileState.Installed => "环境已就绪",
                InstanceProfileState.Installing => "正在安装",
                InstanceProfileState.Failed => "安装失败",
                InstanceProfileState.Cancelled => "已取消",
                _ => "待安装"
            });

    public Visibility RecentBadgeVisibility => _isPrimaryRecent && _state == InstanceProfileState.Installed && !_isRunning && !_isLaunching
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility RunningBadgeVisibility => _isRunning || _isLaunching
        ? Visibility.Visible
        : Visibility.Collapsed;

    // Only surface a status pill for active/error non-installed states; plain ProfileOnly already shows the Install button.
    public Visibility PendingBadgeVisibility =>
        _state is InstanceProfileState.Installing or InstanceProfileState.Failed or InstanceProfileState.Cancelled &&
        !_isRunning && !_isLaunching
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility LaunchButtonVisibility => _state == InstanceProfileState.Installed && !_isRunning
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool LaunchButtonEnabled => !_isLaunching;

    public Visibility StopButtonVisibility => _isRunning
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility InstallLinkVisibility => _state != InstanceProfileState.Installed
        ? Visibility.Visible
        : Visibility.Collapsed;

    private void NotifyActionStateChanged()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsLaunching));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(RecentBadgeVisibility));
        OnPropertyChanged(nameof(RunningBadgeVisibility));
        OnPropertyChanged(nameof(PendingBadgeVisibility));
        OnPropertyChanged(nameof(LaunchButtonVisibility));
        OnPropertyChanged(nameof(LaunchButtonEnabled));
        OnPropertyChanged(nameof(StopButtonVisibility));
    }
}

public sealed class HomeViewModel : ViewModelBase, IDisposable
{
    private const int MaxHomeRecentLaunches = 5;

    private readonly ILauncherService _launcherService;
    private readonly IMinecraftAccountService _accountService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _elapsedTimer;
    private readonly HashSet<Guid> _launchingIds = [];
    private readonly Dictionary<Guid, DateTimeOffset> _lastLaunchByInstance = [];
    private CancellationTokenSource? _refreshCts;

    private bool _hasProfiles;
    private string _greetingText = AppLanguageService.T("欢迎回来");
    private string _downloadSourceOptionText = HomePresentationHelper.FormatDownloadSourceOption(DownloadSourcePreference.Auto, AppLanguageService.CurrentLanguageId);
    private string _storageValueText = AppLanguageService.T("正在统计…");
    private bool _storageLoaded;
    private string _totalPlaytimeValueText = AppLanguageService.T("尚未记录时长");
    private string _featuredCountText = string.Empty;
    private string _quickContinueKickerText = AppLanguageService.T("继续游玩");
    private string? _quickPlayWorldFolderName;
    private string _quickPlayWorldChipText = string.Empty;
    private HomeInstanceSummary? _quickPlayInstance;
    private int _refreshGeneration;
    private int _historyGeneration;
    private bool _disposed;

    public HomeViewModel(
        ILauncherService launcherService,
        IMinecraftAccountService accountService,
        DispatcherQueue dispatcherQueue)
    {
        _launcherService = launcherService;
        _accountService = accountService;
        _dispatcherQueue = dispatcherQueue;
        _elapsedTimer = _dispatcherQueue.CreateTimer();
        _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _elapsedTimer.IsRepeating = true;
        _elapsedTimer.Tick += (_, _) =>
        {
            foreach (var proc in ActiveProcesses)
            {
                proc.RefreshElapsed();
            }
        };
        _launcherService.GameProcessStatusChanged += OnGameProcessStatusChanged;
    }

    public string DataDirectory => _launcherService.DataDirectory;

    public ObservableCollection<InstanceProfile> Profiles { get; } = [];
    public ObservableCollection<HomeInstanceSummary> ProfileSummaries { get; } = [];
    public ObservableCollection<HomeInstanceSummary> FeaturedInstances { get; } = [];
    public ObservableCollection<LaunchHistoryCardViewModel> RecentLaunches { get; } = [];
    public ObservableCollection<ActiveGameProcessViewModel> ActiveProcesses { get; } = [];

    public bool HasProfiles
    {
        get => _hasProfiles;
        private set
        {
            if (_hasProfiles == value) return;
            _hasProfiles = value;
            OnPropertyChanged();
        }
    }

    public string GreetingText
    {
        get => _greetingText;
        private set { if (_greetingText == value) return; _greetingText = value; OnPropertyChanged(); }
    }

    public string DownloadSourceOptionText
    {
        get => _downloadSourceOptionText;
        private set { if (_downloadSourceOptionText == value) return; _downloadSourceOptionText = value; OnPropertyChanged(); }
    }

    public string StorageValueText
    {
        get => _storageValueText;
        private set { if (_storageValueText == value) return; _storageValueText = value; OnPropertyChanged(); }
    }

    public string TotalPlaytimeValueText
    {
        get => _totalPlaytimeValueText;
        private set { if (_totalPlaytimeValueText == value) return; _totalPlaytimeValueText = value; OnPropertyChanged(); }
    }

    public string FeaturedCountText
    {
        get => _featuredCountText;
        private set { if (_featuredCountText == value) return; _featuredCountText = value; OnPropertyChanged(); }
    }

    public string QuickContinueKickerText
    {
        get => _quickContinueKickerText;
        private set { if (_quickContinueKickerText == value) return; _quickContinueKickerText = value; OnPropertyChanged(); }
    }

    public string? QuickPlayWorldFolderName
    {
        get => _quickPlayWorldFolderName;
        private set
        {
            if (_quickPlayWorldFolderName == value) return;
            _quickPlayWorldFolderName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(QuickPlayWorldVisibility));
        }
    }

    public string QuickPlayWorldChipText
    {
        get => _quickPlayWorldChipText;
        private set { if (_quickPlayWorldChipText == value) return; _quickPlayWorldChipText = value; OnPropertyChanged(); }
    }

    public Visibility QuickPlayWorldVisibility => !string.IsNullOrWhiteSpace(_quickPlayWorldFolderName)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public HomeInstanceSummary? QuickPlayInstance
    {
        get => _quickPlayInstance;
        private set
        {
            if (ReferenceEquals(_quickPlayInstance, value)) return;
            if (_quickPlayInstance is not null)
            {
                _quickPlayInstance.PropertyChanged -= OnQuickPlayInstancePropertyChanged;
            }

            _quickPlayInstance = value;
            if (_quickPlayInstance is not null)
            {
                _quickPlayInstance.PropertyChanged += OnQuickPlayInstancePropertyChanged;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasQuickPlayInstance));
            NotifyQuickPlayPropertiesChanged();
        }
    }

    public bool HasQuickPlayInstance => _quickPlayInstance is not null;
    public Visibility QuickContinueCardVisibility => _quickPlayInstance is not null ? Visibility.Visible : Visibility.Collapsed;
    public string QuickPlayName => _quickPlayInstance?.Name ?? string.Empty;
    public MinecraftLoaderType QuickPlayLoaderType => _quickPlayInstance?.LoaderType ?? MinecraftLoaderType.Vanilla;
    public string QuickPlayLoaderLabel => _quickPlayInstance?.LoaderLabel ?? string.Empty;
    public string QuickPlayVersionLabel => _quickPlayInstance?.MinecraftVersionLabel ?? string.Empty;
    public ImageSource? QuickPlayIconImage => _quickPlayInstance?.IconImage;
    public Visibility QuickPlayLaunchButtonVisibility => _quickPlayInstance is { IsRunning: false } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility QuickPlayStopButtonVisibility => _quickPlayInstance is { IsRunning: true } ? Visibility.Visible : Visibility.Collapsed;
    public bool QuickPlayLaunchButtonEnabled => _quickPlayInstance is { IsLaunching: false, IsRunning: false };

    private void OnQuickPlayInstancePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        NotifyQuickPlayPropertiesChanged();
    }

    private void NotifyQuickPlayPropertiesChanged()
    {
        OnPropertyChanged(nameof(QuickContinueCardVisibility));
        OnPropertyChanged(nameof(QuickPlayName));
        OnPropertyChanged(nameof(QuickPlayLoaderType));
        OnPropertyChanged(nameof(QuickPlayLoaderLabel));
        OnPropertyChanged(nameof(QuickPlayVersionLabel));
        OnPropertyChanged(nameof(QuickPlayIconImage));
        OnPropertyChanged(nameof(QuickPlayLaunchButtonVisibility));
        OnPropertyChanged(nameof(QuickPlayStopButtonVisibility));
        OnPropertyChanged(nameof(QuickPlayLaunchButtonEnabled));
    }

    public void UpdateGreetingFromAccounts(IReadOnlyList<MinecraftAccountInfo> accounts)
    {
        if (_disposed) return;
        var active = accounts.FirstOrDefault(a => a.IsActive) ?? accounts.FirstOrDefault();
        GreetingText = HomePresentationHelper.FormatGreeting(
            active?.PlayerName,
            DateTime.Now.Hour,
            AppLanguageService.CurrentLanguageId);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        var generation = ++_refreshGeneration;
        var previousCts = _refreshCts;
        var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _refreshCts = refreshCts;
        try { previousCts?.Cancel(); } catch { }
        previousCts?.Dispose();
        var token = refreshCts.Token;

        if (!_storageLoaded)
        {
            StorageValueText = AppLanguageService.T("正在统计…");
        }

        // Fetch all required data BEFORE clearing any ObservableCollection so overlapping refreshes
        // or errors never flash the empty state or leave FeaturedInstances stuck empty.
        var listed = await _launcherService.ListProfilesAsync(token);
        IReadOnlyDictionary<Guid, InstancePlaytimeStats> playtimeStats;
        try
        {
            playtimeStats = await _launcherService.GetInstancePlaytimeStatsAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            playtimeStats = new Dictionary<Guid, InstancePlaytimeStats>();
        }

        IReadOnlyList<MinecraftLaunchHistoryEntry> recentHistory;
        try
        {
            recentHistory = await _launcherService.GetLaunchHistoryAsync(MaxHomeRecentLaunches, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            recentHistory = [];
        }

        if (_disposed || generation != _refreshGeneration || token.IsCancellationRequested) return;

        var activeProcesses = _launcherService.GetActiveGameProcesses();
        var runningIds = activeProcesses.Select(process => process.InstanceId).ToHashSet();

        Profiles.Clear();
        ProfileSummaries.Clear();
        FeaturedInstances.Clear();
        _lastLaunchByInstance.Clear();

        foreach (var (instanceId, stats) in playtimeStats)
        {
            if (stats.LastPlayedAtUtc is { } lastPlayed)
            {
                _lastLaunchByInstance[instanceId] = lastPlayed;
            }
        }

        foreach (var profile in listed)
        {
            Profiles.Add(profile);
            playtimeStats.TryGetValue(profile.Id, out var stats);
            var subtitle = BuildInstanceSubtitle(profile, stats);
            var summary = new HomeInstanceSummary(
                profile.Id,
                profile.Name,
                profile.VersionId,
                profile.LoaderType,
                subtitle,
                profile.State,
                profile.MinecraftAccountUuid,
                InstanceDirectoryName.ForProfile(profile),
                profile.IconFileName,
                stats?.LastPlayedAtUtc,
                runningIds.Contains(profile.Id))
            {
                IsLaunching = _launchingIds.Contains(profile.Id)
            };
            ProfileSummaries.Add(summary);
        }

        HasProfiles = Profiles.Count > 0;
        FeaturedCountText = HasProfiles
            ? AppLanguageService.Format("共 {0} 个", Profiles.Count)
            : string.Empty;

        ActiveProcesses.Clear();
        var profilesById = Profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
        foreach (var process in activeProcesses)
        {
            var instanceName = profilesById.TryGetValue(process.InstanceId, out var name) ? name : null;
            ActiveProcesses.Add(new ActiveGameProcessViewModel(process, instanceName));
        }

        UpdateElapsedTimerState();
        ApplyLaunchHistory(recentHistory, profilesById, runningIds);
        RecordLaunchHistoryTimestamps(recentHistory);

        var quickCandidate = RebuildFeaturedAndQuickPlay(runningIds, forceResetQuickPlayWorld: true);

        var totalDuration = TimeSpan.FromTicks(playtimeStats.Values.Sum(s => s.TotalPlaytime.Ticks));
        var totalLaunches = playtimeStats.Values.Sum(s => s.LaunchCount);
        TotalPlaytimeValueText = totalLaunches > 0
            ? PlaytimeFormatter.FormatDuration(totalDuration)
            : AppLanguageService.T("尚未记录时长");

        await RefreshGreetingAndDownloadSourceAsync(generation, token);
        if (_disposed || generation != _refreshGeneration || token.IsCancellationRequested) return;

        _ = RefreshStorageUsageBackgroundAsync(generation, token);
        _ = LoadCustomIconsBackgroundAsync(generation, token);
        if (quickCandidate is not null)
        {
            _ = LoadQuickPlayWorldBackgroundAsync(quickCandidate, generation, token);
        }
    }

    public async Task LaunchInstanceAsync(
        Guid profileId,
        CancellationToken cancellationToken = default,
        MinecraftQuickPlayTarget? quickPlayTarget = null,
        LaunchMemoryConfirmation? confirmMemory = null)
    {
        var summary = ProfileSummaries.FirstOrDefault(item => item.Id == profileId)
            ?? throw new KeyNotFoundException("找不到所选的 Minecraft 实例。");
        if (!_launchingIds.Add(profileId))
        {
            return;
        }

        summary.IsLaunching = true;
        try
        {
            var session = await _accountService.GetSessionForAccountAsync(
                LauncherSettings.MicrosoftOAuthClientId,
                summary.MinecraftAccountUuid,
                cancellationToken);
            if (session is null)
            {
                throw new MinecraftAccountRequiredException(summary.MinecraftAccountUuid is null
                    ? "请先连接 Microsoft 账户，再启动 Minecraft。"
                    : "此实例指定的账户需要重新登录。请在账户页重新连接后再启动。", summary.MinecraftAccountUuid);
            }

            var process = await _launcherService.LaunchGameAsync(
                profileId,
                session,
                cancellationToken,
                quickPlayTarget: quickPlayTarget,
                confirmMemory: confirmMemory);
            if (!process.HasExited)
            {
                var liveSummary = ProfileSummaries.FirstOrDefault(item => item.Id == profileId) ?? summary;
                liveSummary.IsRunning = true;
            }
        }
        finally
        {
            _launchingIds.Remove(profileId);
            summary.IsLaunching = false;
            var liveSummary = ProfileSummaries.FirstOrDefault(item => item.Id == profileId);
            if (liveSummary is not null)
            {
                liveSummary.IsLaunching = false;
            }
        }
    }

    public Task StopInstanceAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        _launcherService.StopGameAsync(profileId, cancellationToken);

    public string GetInstanceGameDirectory(HomeInstanceSummary summary)
    {
        var instanceRoot = Path.Combine(DataDirectory, "instances", summary.DirectoryName);
        var gameDir = Path.Combine(instanceRoot, "game");
        return Directory.Exists(gameDir) ? gameDir : instanceRoot;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _elapsedTimer.Stop();
        var cts = _refreshCts;
        _refreshCts = null;
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        if (_quickPlayInstance is not null)
        {
            _quickPlayInstance.PropertyChanged -= OnQuickPlayInstancePropertyChanged;
        }
        _launcherService.GameProcessStatusChanged -= OnGameProcessStatusChanged;
    }

    private static string BuildInstanceSubtitle(InstanceProfile profile, InstancePlaytimeStats? stats)
    {
        var parts = new List<string>(3)
        {
            $"Minecraft {profile.VersionId}",
            HomePresentationHelper.FormatLoaderLabel(profile.LoaderType, AppLanguageService.CurrentLanguageId)
        };

        var chip = PlaytimeFormatter.FormatCompactChip(stats);
        if (!string.IsNullOrEmpty(chip))
        {
            parts.Add(chip);
        }

        return string.Join(" · ", parts);
    }

    private void ClearQuickPlayWorld()
    {
        QuickPlayWorldFolderName = null;
        QuickPlayWorldChipText = string.Empty;
    }

    private void UpdateElapsedTimerState()
    {
        if (_disposed) return;
        if (ActiveProcesses.Count > 0)
        {
            if (!_elapsedTimer.IsRunning) _elapsedTimer.Start();
        }
        else if (_elapsedTimer.IsRunning)
        {
            _elapsedTimer.Stop();
        }
    }

    private async Task RefreshGreetingAndDownloadSourceAsync(int generation, CancellationToken cancellationToken)
    {
        var lang = AppLanguageService.CurrentLanguageId;
        try
        {
            var accounts = await _accountService.GetAccountsAsync(LauncherSettings.MicrosoftOAuthClientId, cancellationToken);
            if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;
            var active = accounts.FirstOrDefault(a => a.IsActive) ?? accounts.FirstOrDefault();
            GreetingText = HomePresentationHelper.FormatGreeting(active?.PlayerName, DateTime.Now.Hour, lang);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;
            GreetingText = HomePresentationHelper.FormatGreeting(null, DateTime.Now.Hour, lang);
        }

        try
        {
            var settings = await _launcherService.GetSettingsAsync(cancellationToken);
            if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;
            DownloadSourceOptionText = HomePresentationHelper.FormatDownloadSourceOption(settings.DownloadSource, lang);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;
            DownloadSourceOptionText = HomePresentationHelper.FormatDownloadSourceOption(DownloadSourcePreference.Auto, lang);
        }
    }

    private async Task RefreshStorageUsageBackgroundAsync(int generation, CancellationToken cancellationToken)
    {
        try
        {
            var summary = await _launcherService.GetLocalStorageSummaryAsync(cancellationToken);
            if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;
            var formattedSize = PlaytimeFormatter.FormatFileSize(summary.TotalBytes);
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || generation != _refreshGeneration) return;
                _storageLoaded = true;
                StorageValueText = formattedSize;
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer refresh or page unload.
        }
        catch
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || generation != _refreshGeneration) return;
                _storageLoaded = true;
                StorageValueText = "—";
            });
        }
    }

    private async Task LoadQuickPlayWorldBackgroundAsync(HomeInstanceSummary quick, int generation, CancellationToken cancellationToken)
    {
        try
        {
            var supports = await _launcherService.SupportsQuickPlayAsync(quick.VersionId, cancellationToken);
            if (!supports || _disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;

            var worlds = await _launcherService.ListMinecraftWorldDetailsAsync(quick.Id, cancellationToken);
            var latestWorld = worlds
                .OrderByDescending(w => w.LastPlayedUtc ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
            if (latestWorld is null || _disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested) return;

            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || generation != _refreshGeneration || !ReferenceEquals(QuickPlayInstance, quick)) return;
                QuickPlayWorldFolderName = latestWorld.FolderName;
                QuickPlayWorldChipText = AppLanguageService.Format("直达存档：{0}", latestWorld.DisplayName);
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer refresh or page unload.
        }
        catch
        {
            // Optional quick-play chip; silently stay hidden when unavailable.
        }
    }

    private async Task LoadCustomIconsBackgroundAsync(int generation, CancellationToken cancellationToken)
    {
        var targets = new List<HomeInstanceSummary>(FeaturedInstances);
        if (QuickPlayInstance is { } quick && !targets.Contains(quick))
        {
            targets.Add(quick);
        }

        var withCustomIcon = targets.Where(t => !string.IsNullOrWhiteSpace(t.IconFileName) && t.IconImage is null).ToList();
        if (withCustomIcon.Count == 0) return;

        var dataDir = DataDirectory;
        Dictionary<Guid, string> resolved;
        try
        {
            resolved = await Task.Run(() =>
            {
                var map = new Dictionary<Guid, string>();
                foreach (var item in withCustomIcon)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (InstanceIconPathHelper.TryResolveSafeIconPath(dataDir, item.DirectoryName, item.IconFileName, out var path))
                    {
                        map[item.Id] = path;
                    }
                }
                return map;
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || generation != _refreshGeneration || cancellationToken.IsCancellationRequested || resolved.Count == 0) return;

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || generation != _refreshGeneration) return;
            foreach (var item in withCustomIcon)
            {
                if (!resolved.TryGetValue(item.Id, out var imagePath)) continue;
                try
                {
                    var bitmap = new BitmapImage
                    {
                        DecodePixelWidth = 144,
                        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                        UriSource = new Uri(Path.GetFullPath(imagePath), UriKind.Absolute)
                    };
                    item.IconImage = bitmap;
                }
                catch
                {
                    item.IconImage = null;
                }
            }
        });
    }

    private void ApplyLaunchHistory(
        IReadOnlyList<MinecraftLaunchHistoryEntry> history,
        IReadOnlyDictionary<Guid, string> profilesById,
        IReadOnlySet<Guid> runningIds)
    {
        RecentLaunches.Clear();
        foreach (var entry in history)
        {
            var instanceName = profilesById.TryGetValue(entry.InstanceId, out var name)
                ? name
                : AppLanguageService.T("实例配置");
            RecentLaunches.Add(new LaunchHistoryCardViewModel(
                entry,
                instanceName,
                runningIds.Contains(entry.InstanceId) && entry.EndedAtUtc is null));
        }
    }

    private void OnGameProcessStatusChanged(MinecraftGameProcessStatus status)
    {
        _dispatcherQueue.TryEnqueue(() => ApplyGameProcessStatus(status));
    }

    private void RecordLaunchHistoryTimestamps(IReadOnlyList<MinecraftLaunchHistoryEntry> history)
    {
        foreach (var entry in history)
        {
            if (!_lastLaunchByInstance.TryGetValue(entry.InstanceId, out var existing) || entry.StartedAtUtc > existing)
            {
                _lastLaunchByInstance[entry.InstanceId] = entry.StartedAtUtc;
            }
        }
    }

    private HomeInstanceSummary? RebuildFeaturedAndQuickPlay(IReadOnlySet<Guid> runningIds, bool forceResetQuickPlayWorld)
    {
        if (Profiles.Count == 0)
        {
            FeaturedInstances.Clear();
            QuickPlayInstance = null;
            QuickContinueKickerText = AppLanguageService.T("继续游玩");
            ClearQuickPlayWorld();
            return null;
        }

        var summariesById = ProfileSummaries.ToDictionary(item => item.Id);

        // Fetch one extra slot so Strategy 6A still has up to MaxHomeFeaturedInstances after excluding the Focus Card instance.
        var orderedProfiles = HomePresentationHelper.OrderForHome(
            Profiles,
            runningIds,
            _lastLaunchByInstance,
            HomePresentationHelper.MaxHomeFeaturedInstances + 1);

        var quickProfile = orderedProfiles.FirstOrDefault(p => p.State == InstanceProfileState.Installed)
            ?? Profiles.FirstOrDefault(p => p.State == InstanceProfileState.Installed);
        var quickCandidate = quickProfile is not null && summariesById.TryGetValue(quickProfile.Id, out var foundQuick)
            ? foundQuick
            : null;

        var featuredProfiles = HomePresentationHelper.SelectFeaturedForHome(
            orderedProfiles,
            quickCandidate?.Id,
            Profiles.Count,
            HomePresentationHelper.MaxHomeFeaturedInstances);

        var nextFeatured = new List<HomeInstanceSummary>(featuredProfiles.Count);
        foreach (var profile in featuredProfiles)
        {
            if (summariesById.TryGetValue(profile.Id, out var summary))
            {
                nextFeatured.Add(summary);
            }
        }

        var featuredOrderChanged = FeaturedInstances.Count != nextFeatured.Count ||
            FeaturedInstances.Where((item, index) => item.Id != nextFeatured[index].Id).Any();
        if (featuredOrderChanged)
        {
            FeaturedInstances.Clear();
            foreach (var item in nextFeatured)
            {
                FeaturedInstances.Add(item);
            }
        }

        var previousQuick = QuickPlayInstance;
        QuickPlayInstance = quickCandidate;

        foreach (var summary in ProfileSummaries)
        {
            summary.IsPrimaryRecent = false;
        }

        if (quickCandidate is not null)
        {
            DateTimeOffset? lastPlayed = quickCandidate.LastPlayedAtUtc;
            if (_lastLaunchByInstance.TryGetValue(quickCandidate.Id, out var fromHistory) &&
                (lastPlayed is null || fromHistory > lastPlayed))
            {
                lastPlayed = fromHistory;
            }

            quickCandidate.IsPrimaryRecent = lastPlayed is not null;
            QuickContinueKickerText = lastPlayed is { } playedAt
                ? AppLanguageService.Format("继续游玩 · 上次运行 {0}", playedAt.ToLocalTime().ToString("MM/dd HH:mm"))
                : AppLanguageService.T("继续游玩");
        }
        else
        {
            QuickContinueKickerText = AppLanguageService.T("继续游玩");
        }

        if (forceResetQuickPlayWorld || !ReferenceEquals(previousQuick, quickCandidate))
        {
            ClearQuickPlayWorld();
        }

        return quickCandidate;
    }

    private void ApplyGameProcessStatus(MinecraftGameProcessStatus status)
    {
        if (_disposed)
        {
            return;
        }

        var summary = ProfileSummaries.FirstOrDefault(item => item.Id == status.InstanceId);
        if (summary is not null)
        {
            summary.IsRunning = status.State == MinecraftGameProcessState.Running;
        }

        var current = ActiveProcesses.FirstOrDefault(process => process.InstanceId == status.InstanceId);
        if (status.State == MinecraftGameProcessState.Running)
        {
            if (!_lastLaunchByInstance.TryGetValue(status.InstanceId, out var prevStarted) || status.StartedAtUtc > prevStarted)
            {
                _lastLaunchByInstance[status.InstanceId] = status.StartedAtUtc;
            }

            if (current is null)
            {
                var instanceName = Profiles.FirstOrDefault(p => p.Id == status.InstanceId)?.Name;
                ActiveProcesses.Add(new ActiveGameProcessViewModel(status, instanceName));
            }
        }
        else if (current is not null)
        {
            ActiveProcesses.Remove(current);
        }

        UpdateElapsedTimerState();

        var previousQuick = QuickPlayInstance;
        var runningIds = ActiveProcesses.Select(process => process.InstanceId).ToHashSet();
        var nextQuick = RebuildFeaturedAndQuickPlay(runningIds, forceResetQuickPlayWorld: false);
        var token = _refreshCts?.Token ?? CancellationToken.None;
        if (!ReferenceEquals(previousQuick, nextQuick) && nextQuick is not null)
        {
            _ = LoadQuickPlayWorldBackgroundAsync(nextQuick, _refreshGeneration, token);
        }

        // Ensure newly promoted FeaturedInstances/QuickPlayInstance have custom icons loaded if set.
        if (FeaturedInstances.Any(i => !string.IsNullOrWhiteSpace(i.IconFileName) && i.IconImage is null) ||
            (nextQuick is { IconImage: null } && !string.IsNullOrWhiteSpace(nextQuick.IconFileName)))
        {
            _ = LoadCustomIconsBackgroundAsync(_refreshGeneration, token);
        }

        _ = RefreshLaunchHistoryAfterProcessChangeAsync();
    }

    private async Task RefreshLaunchHistoryAfterProcessChangeAsync()
    {
        if (_disposed) return;
        var historyGeneration = ++_historyGeneration;
        var refreshGeneration = _refreshGeneration;
        try
        {
            var history = await _launcherService.GetLaunchHistoryAsync(MaxHomeRecentLaunches);
            if (_disposed || historyGeneration != _historyGeneration || refreshGeneration != _refreshGeneration) return;

            var runningIds = _launcherService.GetActiveGameProcesses()
                .Select(process => process.InstanceId)
                .ToHashSet();
            var profilesById = Profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
            ApplyLaunchHistory(history, profilesById, runningIds);
            RecordLaunchHistoryTimestamps(history);
            RebuildFeaturedAndQuickPlay(runningIds, forceResetQuickPlayWorld: false);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync(
                "home.launch_history_refresh_failed",
                "Could not refresh recent game launches after a process state change.",
                exception);
        }
    }
}

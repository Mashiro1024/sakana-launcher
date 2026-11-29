using System.Collections.ObjectModel;
using Sakana.Application;
using Sakana.Domain;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Sakana.App.ViewModels;

public sealed class HomeInstanceSummary : ViewModelBase
{
    private bool _isRunning;
    private bool _isLaunching;
    private InstanceProfileState _state;

    public HomeInstanceSummary(
        Guid id,
        string name,
        string versionLabel,
        InstanceProfileState state,
        string? minecraftAccountUuid,
        bool isRunning)
    {
        Id = id;
        Name = name;
        VersionLabel = versionLabel;
        _state = state;
        MinecraftAccountUuid = minecraftAccountUuid;
        _isRunning = isRunning;
    }

    public Guid Id { get; }
    public string Name { get; }
    public string VersionLabel { get; }
    public string? MinecraftAccountUuid { get; }

    public InstanceProfileState State => _state;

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

    public string StateLabel => Services.AppLanguageService.T(_isLaunching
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

    public Visibility ReadyVisibility => _state == InstanceProfileState.Installed && !_isRunning && !_isLaunching
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility RunningVisibility => _isRunning || _isLaunching
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility PendingVisibility => _state != InstanceProfileState.Installed && !_isRunning && !_isLaunching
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

    public Visibility DetailButtonVisibility => _state == InstanceProfileState.Installed
        ? Visibility.Visible
        : Visibility.Collapsed;

    private void NotifyActionStateChanged()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsLaunching));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(ReadyVisibility));
        OnPropertyChanged(nameof(RunningVisibility));
        OnPropertyChanged(nameof(PendingVisibility));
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
    private bool _hasProfiles;
    private string _profileCountText = "你的实例配置会显示在这里。";
    private string _totalInstancesCountText = "0";
    private string _readyInstancesCountText = "0";
    private string _pendingInstancesCountText = "0";
    private string _pendingInstancesHintText = "全部已就绪";
    private string _loaderBreakdownText = "暂无实例";
    private HomeInstanceSummary? _quickPlayInstance;
    private string _accountNameText = "检查账户中…";
    private string _accountStatusText = "点击管理 Microsoft 账户";
    private int _accountBadgeState; // 0 = muted, 1 = ready, 2 = warning
    private Microsoft.UI.Xaml.Media.ImageSource? _accountAvatarImage;
    private string _totalPlaytimeText = "累计游玩 0 分钟";
    private string _totalLaunchSummaryText = "尚未开始游戏";
    private string _networkSourceText = "下载源：自动优选";
    private string _storageUsageText = "正在统计本地存储…";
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

    public string AccountNameText
    {
        get => _accountNameText;
        private set { if (_accountNameText == value) return; _accountNameText = value; OnPropertyChanged(); }
    }

    public string AccountStatusText
    {
        get => _accountStatusText;
        private set { if (_accountStatusText == value) return; _accountStatusText = value; OnPropertyChanged(); }
    }

    public Visibility AccountReadyVisibility => _accountBadgeState == 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AccountWarningVisibility => _accountBadgeState == 2 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AccountMutedVisibility => _accountBadgeState == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Microsoft.UI.Xaml.Media.ImageSource? AccountAvatarImage
    {
        get => _accountAvatarImage;
        private set
        {
            if (ReferenceEquals(_accountAvatarImage, value)) return;
            _accountAvatarImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AccountAvatarImageVisibility));
            OnPropertyChanged(nameof(AccountAvatarFallbackVisibility));
        }
    }

    public Visibility AccountAvatarImageVisibility => _accountAvatarImage is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AccountAvatarFallbackVisibility => _accountAvatarImage is null ? Visibility.Visible : Visibility.Collapsed;

    public string TotalPlaytimeText
    {
        get => _totalPlaytimeText;
        private set { if (_totalPlaytimeText == value) return; _totalPlaytimeText = value; OnPropertyChanged(); }
    }

    public string TotalLaunchSummaryText
    {
        get => _totalLaunchSummaryText;
        private set { if (_totalLaunchSummaryText == value) return; _totalLaunchSummaryText = value; OnPropertyChanged(); }
    }

    public string NetworkSourceText
    {
        get => _networkSourceText;
        private set { if (_networkSourceText == value) return; _networkSourceText = value; OnPropertyChanged(); }
    }

    public string StorageUsageText
    {
        get => _storageUsageText;
        private set { if (_storageUsageText == value) return; _storageUsageText = value; OnPropertyChanged(); }
    }

    public ObservableCollection<InstanceProfile> Profiles { get; } = [];
    public ObservableCollection<HomeInstanceSummary> ProfileSummaries { get; } = [];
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

    public string ProfileCountText
    {
        get => _profileCountText;
        private set
        {
            if (_profileCountText == value) return;
            _profileCountText = value;
            OnPropertyChanged();
        }
    }

    public string TotalInstancesCountText
    {
        get => _totalInstancesCountText;
        private set { if (_totalInstancesCountText == value) return; _totalInstancesCountText = value; OnPropertyChanged(); }
    }

    public string ReadyInstancesCountText
    {
        get => _readyInstancesCountText;
        private set { if (_readyInstancesCountText == value) return; _readyInstancesCountText = value; OnPropertyChanged(); }
    }

    public string PendingInstancesCountText
    {
        get => _pendingInstancesCountText;
        private set { if (_pendingInstancesCountText == value) return; _pendingInstancesCountText = value; OnPropertyChanged(); }
    }

    public string PendingInstancesHintText
    {
        get => _pendingInstancesHintText;
        private set { if (_pendingInstancesHintText == value) return; _pendingInstancesHintText = value; OnPropertyChanged(); }
    }

    public string LoaderBreakdownText
    {
        get => _loaderBreakdownText;
        private set { if (_loaderBreakdownText == value) return; _loaderBreakdownText = value; OnPropertyChanged(); }
    }

    public HomeInstanceSummary? QuickPlayInstance
    {
        get => _quickPlayInstance;
        private set
        {
            if (ReferenceEquals(_quickPlayInstance, value)) return;
            _quickPlayInstance = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasQuickPlayInstance));
        }
    }

    public bool HasQuickPlayInstance => _quickPlayInstance is not null;

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Profiles.Clear();
        ProfileSummaries.Clear();
        var listed = await _launcherService.ListProfilesAsync(cancellationToken);
        IReadOnlyDictionary<Guid, InstancePlaytimeStats> playtimeStats;
        try
        {
            playtimeStats = await _launcherService.GetInstancePlaytimeStatsAsync(cancellationToken);
        }
        catch
        {
            playtimeStats = new Dictionary<Guid, InstancePlaytimeStats>();
        }

        var activeProcesses = _launcherService.GetActiveGameProcesses();
        var runningIds = activeProcesses.Select(process => process.InstanceId).ToHashSet();

        foreach (var profile in listed)
        {
            Profiles.Add(profile);

            var versionLabel = profile.LoaderType switch
            {
                MinecraftLoaderType.Fabric => $"Minecraft {profile.VersionId} · Fabric",
                MinecraftLoaderType.Quilt => $"Minecraft {profile.VersionId} · Quilt",
                MinecraftLoaderType.Forge => $"Minecraft {profile.VersionId} · Forge",
                MinecraftLoaderType.NeoForge => $"Minecraft {profile.VersionId} · NeoForge",
                _ => $"Minecraft {profile.VersionId}"
            };

            if (playtimeStats.TryGetValue(profile.Id, out var stats))
            {
                var chip = Services.PlaytimeFormatter.FormatCompactChip(stats);
                if (!string.IsNullOrEmpty(chip))
                {
                    versionLabel += $" · {chip}";
                }
            }

            ProfileSummaries.Add(new HomeInstanceSummary(
                profile.Id,
                profile.Name,
                versionLabel,
                profile.State,
                profile.MinecraftAccountUuid,
                runningIds.Contains(profile.Id)));
        }

        HasProfiles = Profiles.Count > 0;
        var readyCount = Profiles.Count(profile => profile.State == InstanceProfileState.Installed);
        var installingCount = Profiles.Count(profile => profile.State == InstanceProfileState.Installing);
        var failedCount = Profiles.Count(profile => profile.State == InstanceProfileState.Failed);
        var pendingCount = Profiles.Count - readyCount;
        ProfileCountText = Services.AppLanguageService.T(HasProfiles
            ? $"共 {Profiles.Count} 个实例，{readyCount} 个已就绪"
            : "你的实例配置会显示在这里。");
        TotalInstancesCountText = Profiles.Count.ToString();
        ReadyInstancesCountText = readyCount.ToString();
        PendingInstancesCountText = pendingCount.ToString();
        PendingInstancesHintText = Services.AppLanguageService.T(pendingCount == 0
            ? "全部可直接启动"
            : installingCount > 0
                ? $"{installingCount} 个安装中"
                : failedCount > 0
                    ? $"{failedCount} 个安装失败"
                    : $"{pendingCount} 个待安装");

        var loaderCounts = Profiles
            .GroupBy(p => p.LoaderType)
            .OrderByDescending(g => g.Count())
            .Select(g => Services.AppLanguageService.T($"{g.Count()} {(g.Key switch
            {
                MinecraftLoaderType.Fabric => "Fabric",
                MinecraftLoaderType.Quilt => "Quilt",
                MinecraftLoaderType.Forge => "Forge",
                MinecraftLoaderType.NeoForge => "NeoForge",
                _ => "原版"
            })}"))
            .ToArray();
        LoaderBreakdownText = loaderCounts.Length > 0 ? string.Join(" · ", loaderCounts) : Services.AppLanguageService.T("暂无实例");

        ActiveProcesses.Clear();
        var profilesById = Profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
        foreach (var process in activeProcesses)
        {
            var instanceName = profilesById.TryGetValue(process.InstanceId, out var name) ? name : null;
            ActiveProcesses.Add(new ActiveGameProcessViewModel(process, instanceName));
        }

        UpdateElapsedTimerState();

        await RefreshLaunchHistoryAsync(cancellationToken);

        // Aggregate playtime & launcher overview stats
        var totalDuration = TimeSpan.FromTicks(playtimeStats.Values.Sum(s => s.TotalPlaytime.Ticks));
        var totalLaunches = playtimeStats.Values.Sum(s => s.LaunchCount);
        TotalPlaytimeText = totalLaunches > 0
            ? Services.AppLanguageService.T($"累计游玩 {Services.PlaytimeFormatter.FormatDurationRaw(totalDuration)}")
            : Services.AppLanguageService.T("累计游玩 0 分钟");
        TotalLaunchSummaryText = totalLaunches > 0
            ? Services.AppLanguageService.T($"共启动 {totalLaunches} 次 · {Profiles.Count} 个实例")
            : Services.AppLanguageService.Format("共 {0} 个实例 · 尚未启动游戏", Profiles.Count);

        await RefreshOverviewAccountAndNetworkAsync(cancellationToken);
        _ = RefreshStorageUsageBackgroundAsync();

        // Pick most recently launched installed instance, else first installed instance
        HomeInstanceSummary? preferred = null;
        foreach (var historyEntry in RecentLaunches)
        {
            preferred = ProfileSummaries.FirstOrDefault(summary =>
                summary.Id == historyEntry.InstanceId && summary.State == InstanceProfileState.Installed);
            if (preferred is not null)
            {
                break;
            }
        }

        QuickPlayInstance = preferred ?? ProfileSummaries.FirstOrDefault(summary => summary.State == InstanceProfileState.Installed);
    }

    public async Task LaunchInstanceAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var summary = ProfileSummaries.FirstOrDefault(item => item.Id == profileId)
            ?? throw new KeyNotFoundException("找不到所选的 Minecraft 实例。");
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
                    : "此实例指定的账户需要重新登录。请在账户页重新连接后再启动。");
            }

            var process = await _launcherService.LaunchGameAsync(profileId, session, cancellationToken);
            if (!process.HasExited)
            {
                summary.IsRunning = true;
            }
        }
        finally
        {
            summary.IsLaunching = false;
        }
    }

    public Task StopInstanceAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        _launcherService.StopGameAsync(profileId, cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _elapsedTimer.Stop();
        _launcherService.GameProcessStatusChanged -= OnGameProcessStatusChanged;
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

    private async Task RefreshOverviewAccountAndNetworkAsync(CancellationToken cancellationToken)
    {
        try
        {
            var accounts = await _accountService.GetAccountsAsync(LauncherSettings.MicrosoftOAuthClientId, cancellationToken);
            var active = accounts.FirstOrDefault(a => a.IsActive) ?? accounts.FirstOrDefault();
            if (active is null)
            {
                AccountNameText = Services.AppLanguageService.T("未登录账户");
                AccountStatusText = Services.AppLanguageService.T("点击前往连接 Microsoft 正版账户");
                AccountAvatarImage = null;
                SetAccountBadgeState(0);
            }
            else if (active.NeedsVerification)
            {
                AccountNameText = active.PlayerName;
                AccountStatusText = Services.AppLanguageService.T("登录已过期 · 点击重新验证");
                SetAccountBadgeState(2);
                _ = LoadHomeAccountAvatarAsync(active.PlayerUuid, active.PlayerName);
            }
            else
            {
                AccountNameText = active.PlayerName;
                AccountStatusText = Services.AppLanguageService.T(accounts.Count > 1 ? $"Microsoft 已就绪 · 共 {accounts.Count} 个账户" : "Microsoft 正版已就绪");
                SetAccountBadgeState(1);
                _ = LoadHomeAccountAvatarAsync(active.PlayerUuid, active.PlayerName);
            }
        }
        catch
        {
            AccountNameText = Services.AppLanguageService.T("账户状态不可用");
            AccountStatusText = Services.AppLanguageService.T("点击前往账户页查看");
            SetAccountBadgeState(0);
        }

        try
        {
            var settings = await _launcherService.GetSettingsAsync(cancellationToken);
            var resolved = App.CurrentApp.NetworkRuntimeOptions?.ResolvedAutoSource;
            NetworkSourceText = Services.AppLanguageService.T(settings.DownloadSource switch
            {
                DownloadSourcePreference.Auto => resolved switch
                {
                    DownloadSourcePreference.BmclApi => "下载源：自动优选（BMCLAPI）",
                    DownloadSourcePreference.Official => "下载源：自动优选（官方源）",
                    _ => "下载源：自动测速优选"
                },
                DownloadSourcePreference.BmclApi => "下载源：BMCLAPI 镜像",
                _ => "下载源：官方源"
            });
        }
        catch
        {
            NetworkSourceText = Services.AppLanguageService.T("下载源：自动优选");
        }
    }

    private async Task RefreshStorageUsageBackgroundAsync()
    {
        try
        {
            var summary = await _launcherService.GetLocalStorageSummaryAsync();
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed) return;
                StorageUsageText = Services.AppLanguageService.T($"本地数据占用 {Services.PlaytimeFormatter.FormatFileSize(summary.TotalBytes)}");
            });
        }
        catch
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed) return;
                StorageUsageText = Services.AppLanguageService.T("点击查看下载中心与网络状态");
            });
        }
    }

    private async Task LoadHomeAccountAvatarAsync(string playerUuid, string playerName)
    {
        try
        {
            var image = await App.CurrentApp.PlayerAvatarService.GetAvatarImageAsync(playerUuid, playerName);
            if (!_disposed && image is not null)
            {
                AccountAvatarImage = image;
            }
        }
        catch
        {
        }
    }

    private void SetAccountBadgeState(int state)
    {
        if (_accountBadgeState == state) return;
        _accountBadgeState = state;
        OnPropertyChanged(nameof(AccountReadyVisibility));
        OnPropertyChanged(nameof(AccountWarningVisibility));
        OnPropertyChanged(nameof(AccountMutedVisibility));
    }

    private async Task RefreshLaunchHistoryAsync(CancellationToken cancellationToken = default)
    {
        var runningIds = _launcherService.GetActiveGameProcesses()
            .Select(process => process.InstanceId)
            .ToHashSet();
        var profilesById = Profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
        var history = await _launcherService.GetLaunchHistoryAsync(MaxHomeRecentLaunches, cancellationToken);

        RecentLaunches.Clear();
        foreach (var entry in history)
        {
            var instanceName = profilesById.TryGetValue(entry.InstanceId, out var name)
                ? name
                : "实例配置";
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
        _ = RefreshLaunchHistoryAfterProcessChangeAsync();
    }

    private async Task RefreshLaunchHistoryAfterProcessChangeAsync()
    {
        try
        {
            await RefreshLaunchHistoryAsync();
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

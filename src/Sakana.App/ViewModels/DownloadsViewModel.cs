using System.Collections.ObjectModel;
using Sakana.Application;
using Sakana.Domain;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Sakana.App.ViewModels;

public sealed class DownloadTaskItemViewModel : ViewModelBase
{
    private LauncherDownloadTask _task;

    public DownloadTaskItemViewModel(LauncherDownloadTask task)
    {
        _task = task;
    }

    public Guid TaskId => _task.TaskId;
    public Guid? ProfileId => _task.ProfileId;
    public LauncherDownloadTaskKind Kind => _task.Kind;
    public LauncherDownloadTaskState State => _task.State;
    public string Title => _task.Title;
    public string Subtitle => _task.Subtitle;
    public double PercentComplete => _task.PercentComplete;
    public bool IsIndeterminate => IsUnknownProgress(_task);
    private static bool IsUnknownProgress(LauncherDownloadTask task) =>
        task.State == LauncherDownloadTaskState.Running &&
        (task.FileTotalPending || (task.FilesTotal == 0 && task.PercentComplete <= 0.1));

    public string FilesText => _task.FileTotalPending
        ? _task.State == LauncherDownloadTaskState.Running
            ? Services.AppLanguageService.Format("已完成 {0:N0} 个文件 · 正在统计总数", _task.FilesCompleted)
            : _task.FilesCompleted > 0 ? Services.AppLanguageService.Format("已完成 {0:N0} 个文件", _task.FilesCompleted) : string.Empty
        : _task.FilesTotal > 0
            ? Services.AppLanguageService.Format("总文件数 {0:N0}/{1:N0}", _task.FilesCompleted, _task.FilesTotal)
            : string.Empty;
    public Visibility FilesVisibility => (_task.FileTotalPending
        ? _task.State == LauncherDownloadTaskState.Running || _task.FilesCompleted > 0
        : _task.FilesTotal > 0) ? Visibility.Visible : Visibility.Collapsed;
    public string StageText => _task.State == LauncherDownloadTaskState.AwaitingManualDownloads
        ? Services.AppLanguageService.Format("还需手动导入 {0} 个文件", _task.PendingManualDownloadCount)
        : Services.AppLanguageService.T(_task.StageText);
    public string? CurrentFile => _task.CurrentFile;
    public string? ErrorMessage => _task.ErrorMessage is { } message ? Services.AppLanguageService.T(message) : null;
    public DateTimeOffset StartedAtUtc => _task.StartedAtUtc;

    public string TimeLabel => Services.AppLanguageService.T(_task.CompletedAtUtc is DateTimeOffset done
        ? $"完成于 {done.ToLocalTime():HH:mm:ss}"
        : $"开始于 {_task.StartedAtUtc.ToLocalTime():HH:mm:ss}");

    public string KindLabel => Services.AppLanguageService.T(_task.Kind switch
    {
        LauncherDownloadTaskKind.InstanceRepair => "校验修复",
        LauncherDownloadTaskKind.JavaRuntime => "Java 运行时",
        LauncherDownloadTaskKind.ModrinthModpack => "Modrinth 整合包",
        LauncherDownloadTaskKind.ModrinthContent => "Modrinth 内容",
        _ => "实例安装"
    });

    public string BadgeText => Services.AppLanguageService.T(_task.State switch
    {
        LauncherDownloadTaskState.Running => "进行中",
        LauncherDownloadTaskState.Completed => "已完成",
        LauncherDownloadTaskState.Cancelled => "已取消",
        LauncherDownloadTaskState.Resumable => "可继续",
        LauncherDownloadTaskState.AwaitingManualDownloads => "等待手动下载",
        _ => "失败"
    });

    public Visibility RunningBadgeVisibility => _task.State == LauncherDownloadTaskState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompletedBadgeVisibility => _task.State == LauncherDownloadTaskState.Completed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarningBadgeVisibility => _task.State is LauncherDownloadTaskState.Cancelled or LauncherDownloadTaskState.Resumable or
        LauncherDownloadTaskState.AwaitingManualDownloads ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorBadgeVisibility => _task.State == LauncherDownloadTaskState.Failed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PreviewBadgeVisibility => _task.State == LauncherDownloadTaskState.Failed ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ProgressVisibility => _task.State == LauncherDownloadTaskState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CurrentFileVisibility => _task.State == LauncherDownloadTaskState.Running && !string.IsNullOrWhiteSpace(_task.CurrentFile)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility ErrorVisibility => !string.IsNullOrWhiteSpace(_task.ErrorMessage) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CancelVisibility => _task.State == LauncherDownloadTaskState.Running && _task.CanCancel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => _task.CanRetry && _task.ProfileId is not null
        ? Visibility.Visible
        : Visibility.Collapsed;
    public string RetryLabel => Services.AppLanguageService.T(_task.State != LauncherDownloadTaskState.Resumable ? "重试"
        : _task.Kind == LauncherDownloadTaskKind.InstanceRepair ? "继续修复" : "继续安装");
    public string ManualDownloadsLabel => Services.AppLanguageService.T("查看待下载文件");
    public Visibility ManualDownloadsVisibility => _task.State == LauncherDownloadTaskState.AwaitingManualDownloads
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string TransferMetricsText
    {
        get
        {
            if (_task.State != LauncherDownloadTaskState.Running) return string.Empty;
            var parts = new List<string>();
            if (_task.TotalBytes > 0)
            {
                parts.Add($"{Services.PlaytimeFormatter.FormatFileSize(_task.BytesDownloaded)} / {Services.PlaytimeFormatter.FormatFileSize(_task.TotalBytes)}");
            }
            if (_task.BytesPerSecond > 1)
            {
                parts.Add(FormatSpeed(_task.BytesPerSecond));
            }
            if (_task.EstimatedRemainingSeconds is int eta and > 0)
            {
                parts.Add(Services.AppLanguageService.Format("预计剩余 {0}", FormatEta(eta)));
            }

            return string.Join(" · ", parts);
        }
    }

    public Visibility TransferMetricsVisibility => string.IsNullOrEmpty(TransferMetricsText) ? Visibility.Collapsed : Visibility.Visible;

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:0} B/s";
        if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024d:0.0} KB/s";
        return $"{bytesPerSecond / (1024d * 1024d):0.00} MB/s";
    }

    public void SyncLiveTelemetry(double liveBytesPerSecond, int activeConnections, bool syncActiveDownloadSpeed)
    {
        if (_task.State != LauncherDownloadTaskState.Running)
        {
            return;
        }

        if (activeConnections == 0 && liveBytesPerSecond < 1)
        {
            if (_task.BytesPerSecond > 0 || _task.EstimatedRemainingSeconds is not null)
            {
                _task = _task with { BytesPerSecond = 0, EstimatedRemainingSeconds = null };
                OnPropertyChanged(nameof(TransferMetricsText));
                OnPropertyChanged(nameof(TransferMetricsVisibility));
            }

            return;
        }

        if (syncActiveDownloadSpeed &&
            _task.TotalBytes > 0 &&
            _task.StageText.StartsWith("正在下载", StringComparison.Ordinal))
        {
            int? etaSec = liveBytesPerSecond > 512 && _task.TotalBytes > _task.BytesDownloaded
                ? (int)Math.Clamp((_task.TotalBytes - _task.BytesDownloaded) / liveBytesPerSecond, 1, 86400)
                : null;
            _task = _task with { BytesPerSecond = liveBytesPerSecond, EstimatedRemainingSeconds = etaSec };
            OnPropertyChanged(nameof(TransferMetricsText));
            OnPropertyChanged(nameof(TransferMetricsVisibility));
        }
    }

    private static string FormatEta(int totalSeconds)
    {
        if (totalSeconds < 60) return Services.AppLanguageService.Format("{0} 秒", totalSeconds);
        if (totalSeconds < 3600) return Services.AppLanguageService.Format("{0} 分 {1} 秒", totalSeconds / 60, totalSeconds % 60);
        return Services.AppLanguageService.Format("{0} 小时 {1} 分", totalSeconds / 3600, (totalSeconds % 3600) / 60);
    }

    public void Update(LauncherDownloadTask task)
    {
        var previous = _task;
        _task = task;
        var stateChanged = previous.State != task.State;
        if (stateChanged)
        {
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(BadgeText));
            OnPropertyChanged(nameof(PreviewBadgeVisibility));
            OnPropertyChanged(nameof(RunningBadgeVisibility));
            OnPropertyChanged(nameof(CompletedBadgeVisibility));
            OnPropertyChanged(nameof(WarningBadgeVisibility));
            OnPropertyChanged(nameof(ErrorBadgeVisibility));
            OnPropertyChanged(nameof(ProgressVisibility));
            OnPropertyChanged(nameof(CancelVisibility));
            OnPropertyChanged(nameof(RetryVisibility));
            OnPropertyChanged(nameof(RetryLabel));
            OnPropertyChanged(nameof(ManualDownloadsVisibility));
            OnPropertyChanged(nameof(CurrentFileVisibility));
            OnPropertyChanged(nameof(TimeLabel));
            OnPropertyChanged(nameof(TransferMetricsText));
            OnPropertyChanged(nameof(TransferMetricsVisibility));
        }

        if (previous.Title != task.Title) OnPropertyChanged(nameof(Title));
        if (previous.Subtitle != task.Subtitle) OnPropertyChanged(nameof(Subtitle));
        if (previous.PercentComplete != task.PercentComplete) OnPropertyChanged(nameof(PercentComplete));
        if (IsUnknownProgress(previous) != IsUnknownProgress(task)) OnPropertyChanged(nameof(IsIndeterminate));
        if (stateChanged || previous.FilesCompleted != task.FilesCompleted || previous.FilesTotal != task.FilesTotal ||
            previous.FileTotalPending != task.FileTotalPending)
        {
            OnPropertyChanged(nameof(FilesText));
            OnPropertyChanged(nameof(FilesVisibility));
        }

        if (stateChanged || previous.StageText != task.StageText || previous.PendingManualDownloadCount != task.PendingManualDownloadCount)
        {
            OnPropertyChanged(nameof(StageText));
        }
        if (previous.CurrentFile != task.CurrentFile)
        {
            OnPropertyChanged(nameof(CurrentFile));
            if (string.IsNullOrWhiteSpace(previous.CurrentFile) != string.IsNullOrWhiteSpace(task.CurrentFile))
            {
                OnPropertyChanged(nameof(CurrentFileVisibility));
            }
        }

        if (previous.ErrorMessage != task.ErrorMessage)
        {
            OnPropertyChanged(nameof(ErrorMessage));
            OnPropertyChanged(nameof(ErrorVisibility));
        }

        if (!stateChanged && (previous.CompletedAtUtc != task.CompletedAtUtc || previous.StartedAtUtc != task.StartedAtUtc))
        {
            OnPropertyChanged(nameof(TimeLabel));
        }

        if (!stateChanged && (previous.CanCancel != task.CanCancel)) OnPropertyChanged(nameof(CancelVisibility));
        if (!stateChanged && (previous.CanRetry != task.CanRetry)) OnPropertyChanged(nameof(RetryVisibility));
        if (!stateChanged &&
            (previous.BytesDownloaded != task.BytesDownloaded ||
             previous.TotalBytes != task.TotalBytes ||
             Math.Abs(previous.BytesPerSecond - task.BytesPerSecond) >= 1 ||
             previous.EstimatedRemainingSeconds != task.EstimatedRemainingSeconds))
        {
            OnPropertyChanged(nameof(TransferMetricsText));
            OnPropertyChanged(nameof(TransferMetricsVisibility));
        }
    }
}

public sealed class DownloadsViewModel : ViewModelBase, IDisposable
{
    private readonly ILauncherService _launcherService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _telemetryTimer;
    private readonly bool _previewOnly;
    private bool _hasItems;
    private string _summaryText = "当前没有活动或历史任务";
    private bool _hasClearableItems;
    private string _liveSpeedText = "0 B/s";
    private string _activeDownloadConnectionsText = Services.AppLanguageService.Format(
        "{0} / {1} 个连接", 0, LauncherSettings.Default.MaxConcurrentDownloads);
    private string _downloadSourceStatusText = Services.AppLanguageService.T("暂无活跃下载");
    private string _downloadSourceToolTip = string.Empty;
    private bool _disposed;

    public DownloadsViewModel(ILauncherService launcherService, DispatcherQueue dispatcherQueue, bool previewOnly = false)
    {
        _launcherService = launcherService;
        _dispatcherQueue = dispatcherQueue;
        _previewOnly = previewOnly;
        _telemetryTimer = _dispatcherQueue.CreateTimer();
        _telemetryTimer.Interval = TimeSpan.FromMilliseconds(500);
        _telemetryTimer.IsRepeating = true;
        _telemetryTimer.Tick += (_, _) => RefreshTelemetry();
        _launcherService.DownloadTaskChanged += OnDownloadTaskChanged;
    }

    public ObservableCollection<DownloadTaskItemViewModel> Items { get; } = [];

    public string LiveSpeedText
    {
        get => _liveSpeedText;
        private set { if (_liveSpeedText == value) return; _liveSpeedText = value; OnPropertyChanged(); }
    }

    public string ActiveDownloadConnectionsText
    {
        get => _activeDownloadConnectionsText;
        private set { if (_activeDownloadConnectionsText == value) return; _activeDownloadConnectionsText = value; OnPropertyChanged(); }
    }

    public string DownloadSourceStatusText
    {
        get => _downloadSourceStatusText;
        private set { if (_downloadSourceStatusText == value) return; _downloadSourceStatusText = value; OnPropertyChanged(); }
    }

    public string DownloadSourceToolTip
    {
        get => _downloadSourceToolTip;
        private set { if (_downloadSourceToolTip == value) return; _downloadSourceToolTip = value; OnPropertyChanged(); }
    }

    public bool HasItems
    {
        get => _hasItems;
        private set
        {
            if (_hasItems == value) return;
            _hasItems = value;
            OnPropertyChanged();
        }
    }

    public bool HasClearableItems
    {
        get => _hasClearableItems;
        private set
        {
            if (_hasClearableItems == value) return;
            _hasClearableItems = value;
            OnPropertyChanged();
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set
        {
            if (_summaryText == value) return;
            _summaryText = value;
            OnPropertyChanged();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var profiles = await _launcherService.ListProfilesAsync(cancellationToken);
        if (_disposed) return;
        Items.Clear();
        var sessionTasks = _launcherService.GetDownloadTasks();
        var profilesById = profiles.ToDictionary(profile => profile.Id);
        var trackedProfileIds = new HashSet<Guid>();
        foreach (var sessionTask in sessionTasks)
        {
            var task = sessionTask;
            if (task.ProfileId is Guid pid)
            {
                if (!profilesById.TryGetValue(pid, out var profile)) continue;
                trackedProfileIds.Add(pid);
                if (task.State is LauncherDownloadTaskState.Resumable or LauncherDownloadTaskState.AwaitingManualDownloads)
                {
                    task = task with { Title = profile.Name };
                }
            }

            if (IncludesTask(task)) Items.Add(new DownloadTaskItemViewModel(task));
        }

        // Also surface failed/cancelled/interrupted instances from previous sessions so users can retry directly here,
        // without cluttering the task panel with already-installed historical instances.
        foreach (var profile in profiles.Where(p =>
                     p.State is InstanceProfileState.Installing or InstanceProfileState.Failed or InstanceProfileState.Cancelled &&
                     !trackedProfileIds.Contains(p.Id)))
        {
            var subtitle = profile.LoaderType == MinecraftLoaderType.Vanilla
                ? $"Minecraft {profile.VersionId}"
                : $"Minecraft {profile.VersionId} · {profile.LoaderType} {profile.LoaderVersion}";
            var state = profile.State switch
            {
                InstanceProfileState.Installing => LauncherDownloadTaskState.Running,
                InstanceProfileState.Cancelled => LauncherDownloadTaskState.Cancelled,
                _ when profile.LastError == "Installation was interrupted when Sakana closed." => LauncherDownloadTaskState.Resumable,
                _ => LauncherDownloadTaskState.Failed
            };
            var task = new LauncherDownloadTask(
                profile.Id,
                profile.Id,
                LauncherDownloadTaskKind.InstanceInstall,
                profile.Name,
                subtitle,
                state,
                0,
                state == LauncherDownloadTaskState.Cancelled ? "上次安装已取消" : "上次安装未完成",
                null,
                state == LauncherDownloadTaskState.Resumable ? null : profile.LastError,
                profile.CreatedAtUtc,
                CanRetry: state != LauncherDownloadTaskState.Running);
            if (IncludesTask(task)) Items.Add(new DownloadTaskItemViewModel(task));
        }

        UpdateSummary();
        if (_previewOnly) return;
        RefreshTelemetry();
        if (!_disposed && !_telemetryTimer.IsRunning)
        {
            _telemetryTimer.Start();
        }
    }

    private bool IncludesTask(LauncherDownloadTask task) => !_previewOnly ||
        task.State is LauncherDownloadTaskState.Running or LauncherDownloadTaskState.Failed or
            LauncherDownloadTaskState.Resumable or LauncherDownloadTaskState.AwaitingManualDownloads ||
        task.State == LauncherDownloadTaskState.Cancelled && task.CanRetry;

    private void RefreshTelemetry()
    {
        if (_disposed) return;
        var snap = _launcherService.GetDownloadTelemetry();
        LiveSpeedText = DownloadTaskItemViewModel.FormatSpeed(snap.BytesPerSecond);
        ActiveDownloadConnectionsText = Services.AppLanguageService.Format(
            "{0} / {1} 个连接", snap.ActiveConnections, snap.MaxConcurrency);

        var runningItems = Items.Where(item => item.State == LauncherDownloadTaskState.Running).ToArray();
        var singleActiveDownload = runningItems.Length == 1;
        foreach (var item in runningItems)
        {
            item.SyncLiveTelemetry(snap.BytesPerSecond, snap.ActiveConnections, singleActiveDownload);
        }

        var net = App.CurrentApp.NetworkRuntimeOptions;
        if (net is not null)
        {
            var sourcePreference = Services.AppLanguageService.T(net.DownloadSource switch
            {
                DownloadSourcePreference.Official => "仅使用官方源",
                DownloadSourcePreference.BmclApi => "使用镜像源",
                _ => "官方优先，镜像备用"
            });
            var activeSource = (snap.OfficialConnections > 0, snap.MirrorConnections > 0) switch
            {
                (true, true) => "官方源 + 镜像源",
                (true, false) => "官方源",
                (false, true) => "镜像源",
                _ => snap.ActiveConnections > 0 ? "正在建立下载连接…" : "暂无活跃下载"
            };
            var showsBmclCooldown = net.DownloadSource is not DownloadSourcePreference.Official && net.IsMirrorCircuitOpen;
            DownloadSourceStatusText = Services.AppLanguageService.T(activeSource);
            DownloadSourceToolTip = showsBmclCooldown
                ? $"{sourcePreference}\n{Services.AppLanguageService.T("BMCLAPI 连续异常，正在冷却。")}"
                : sourcePreference;
        }
    }

    public void CancelTask(Guid taskId) => _launcherService.CancelDownloadTask(taskId);

    public async Task RetryProfileTaskAsync(Guid profileId, LauncherDownloadTaskKind kind)
    {
        if (kind == LauncherDownloadTaskKind.InstanceRepair)
        {
            await _launcherService.RepairProfileAsync(profileId);
        }
        else
        {
            await _launcherService.InstallProfileAsync(profileId);
        }
    }

    public void ClearCompleted()
    {
        _launcherService.ClearCompletedDownloadTasks();
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].State.IsClearable())
            {
                Items.RemoveAt(i);
            }
        }

        UpdateSummary();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _telemetryTimer.Stop();
        _launcherService.DownloadTaskChanged -= OnDownloadTaskChanged;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _pendingTaskUpdates = new();
    private int _taskFlushScheduled;

    private void OnDownloadTaskChanged(LauncherDownloadTask task)
    {
        if (_disposed) return;
        _pendingTaskUpdates[task.TaskId] = 0;
        if (Interlocked.Exchange(ref _taskFlushScheduled, 1) != 0)
        {
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(FlushPendingTaskUpdates))
        {
            Interlocked.Exchange(ref _taskFlushScheduled, 0);
        }
    }

    private void FlushPendingTaskUpdates()
    {
        Interlocked.Exchange(ref _taskFlushScheduled, 0);
        if (_disposed) return;

        var pendingTaskIds = _pendingTaskUpdates.Keys.ToArray().Where(id => _pendingTaskUpdates.TryRemove(id, out _)).ToArray();
        var tasks = _launcherService.GetDownloadTasks().ToDictionary(task => task.TaskId);
        var anyChanged = false;
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            var item = Items[index];
            if (item.State is LauncherDownloadTaskState.Resumable or LauncherDownloadTaskState.AwaitingManualDownloads &&
                item.TaskId != item.ProfileId && !tasks.ContainsKey(item.TaskId))
            {
                Items.RemoveAt(index);
                anyChanged = true;
            }
        }

        foreach (var taskId in pendingTaskIds)
        {
            if (!tasks.TryGetValue(taskId, out var task))
            {
                continue;
            }

            var existing = Items.FirstOrDefault(item => item.TaskId == task.TaskId);
            if (existing is not null)
            {
                anyChanged = true;
                if (IncludesTask(task)) existing.Update(task);
                else Items.Remove(existing);
                continue;
            }

            // A task may have already finished when the dispatcher receives its first update.
            if (task.ProfileId is Guid profileId)
            {
                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    var item = Items[i];
                    if (item.ProfileId != profileId || item.Kind != task.Kind || item.StartedAtUtc > task.StartedAtUtc) continue;
                    var isPlaceholder = item.TaskId == profileId;
                    var isStaleRetryable = task.State is (LauncherDownloadTaskState.Running or LauncherDownloadTaskState.Completed) &&
                        item.State is (LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled) && !tasks.ContainsKey(item.TaskId);
                    if (!isPlaceholder && !isStaleRetryable) continue;

                    Items.RemoveAt(i);
                    anyChanged = true;
                }
            }

            if (IncludesTask(task))
            {
                Items.Insert(0, new DownloadTaskItemViewModel(task));
                anyChanged = true;
            }
        }

        if (anyChanged)
        {
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        HasItems = Items.Count > 0;
        var running = Items.Count(i => i.State == LauncherDownloadTaskState.Running);
        var completed = Items.Count(i => i.State == LauncherDownloadTaskState.Completed);
        var failed = Items.Count(i => i.State is LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled);
        var waiting = Items.Count - running - completed - failed;
        HasClearableItems = completed + failed > 0;
        SummaryText = waiting > 0
            ? Services.AppLanguageService.Format("进行中 {0} · 待处理 {1} · 已完成 {2} · 失败/取消 {3}", running, waiting, completed, failed)
            : Services.AppLanguageService.T(HasItems
                ? $"进行中 {running} · 已完成 {completed} · 失败/取消 {failed}"
                : "当前没有活动或待重试的下载任务");
    }
}

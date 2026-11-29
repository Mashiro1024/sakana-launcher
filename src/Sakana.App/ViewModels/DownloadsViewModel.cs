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
    public bool IsIndeterminate => _task.State == LauncherDownloadTaskState.Running && _task.PercentComplete <= 0.1;
    public string StageText => Services.AppLanguageService.T(_task.StageText);
    public string? CurrentFile => _task.CurrentFile;
    public string? ErrorMessage => _task.ErrorMessage;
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
        _ => "失败"
    });

    public Visibility RunningBadgeVisibility => _task.State == LauncherDownloadTaskState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompletedBadgeVisibility => _task.State == LauncherDownloadTaskState.Completed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarningBadgeVisibility => _task.State == LauncherDownloadTaskState.Cancelled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorBadgeVisibility => _task.State == LauncherDownloadTaskState.Failed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => _task.State == LauncherDownloadTaskState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CurrentFileVisibility => _task.State == LauncherDownloadTaskState.Running && !string.IsNullOrWhiteSpace(_task.CurrentFile)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility ErrorVisibility => !string.IsNullOrWhiteSpace(_task.ErrorMessage) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CancelVisibility => _task.State == LauncherDownloadTaskState.Running && _task.CanCancel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => _task.State is LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled && _task.CanRetry && _task.ProfileId is not null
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
            OnPropertyChanged(nameof(RunningBadgeVisibility));
            OnPropertyChanged(nameof(CompletedBadgeVisibility));
            OnPropertyChanged(nameof(WarningBadgeVisibility));
            OnPropertyChanged(nameof(ErrorBadgeVisibility));
            OnPropertyChanged(nameof(ProgressVisibility));
            OnPropertyChanged(nameof(CancelVisibility));
            OnPropertyChanged(nameof(RetryVisibility));
            OnPropertyChanged(nameof(CurrentFileVisibility));
            OnPropertyChanged(nameof(TimeLabel));
            OnPropertyChanged(nameof(TransferMetricsText));
            OnPropertyChanged(nameof(TransferMetricsVisibility));
        }

        if (previous.Title != task.Title) OnPropertyChanged(nameof(Title));
        if (previous.Subtitle != task.Subtitle) OnPropertyChanged(nameof(Subtitle));
        if (Math.Abs(previous.PercentComplete - task.PercentComplete) >= 0.05 || stateChanged)
        {
            OnPropertyChanged(nameof(PercentComplete));
            var prevIndet = previous.State == LauncherDownloadTaskState.Running && previous.PercentComplete <= 0.1;
            var nextIndet = task.State == LauncherDownloadTaskState.Running && task.PercentComplete <= 0.1;
            if (prevIndet != nextIndet || stateChanged) OnPropertyChanged(nameof(IsIndeterminate));
        }

        if (previous.StageText != task.StageText) OnPropertyChanged(nameof(StageText));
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
    private bool _hasItems;
    private string _summaryText = "当前没有活动或历史任务";
    private bool _hasClearableItems;
    private string _liveSpeedText = "0 B/s";
    private string _activeThreadsText = "0 / 8 线程";
    private string _downloadSourceStatusText = "自动优选";
    private string _downloadSourceToolTip = "自动优选";
    private bool _disposed;

    public DownloadsViewModel(ILauncherService launcherService, DispatcherQueue dispatcherQueue)
    {
        _launcherService = launcherService;
        _dispatcherQueue = dispatcherQueue;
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

    public string ActiveThreadsText
    {
        get => _activeThreadsText;
        private set { if (_activeThreadsText == value) return; _activeThreadsText = value; OnPropertyChanged(); }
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
        Items.Clear();

        var sessionTasks = _launcherService.GetDownloadTasks();
        var trackedProfileIds = new HashSet<Guid>();
        foreach (var task in sessionTasks)
        {
            if (task.ProfileId is Guid pid)
            {
                trackedProfileIds.Add(pid);
            }

            Items.Add(new DownloadTaskItemViewModel(task));
        }

        // Also surface failed/cancelled/interrupted instances from previous sessions so users can retry directly here,
        // without cluttering the task panel with already-installed historical instances.
        var profiles = await _launcherService.ListProfilesAsync(cancellationToken);
        if (_disposed) return;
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
                _ => LauncherDownloadTaskState.Failed
            };
            Items.Add(new DownloadTaskItemViewModel(new LauncherDownloadTask(
                profile.Id,
                profile.Id,
                LauncherDownloadTaskKind.InstanceInstall,
                profile.Name,
                subtitle,
                state,
                0,
                state == LauncherDownloadTaskState.Cancelled ? "上次安装已取消" : "上次安装未完成",
                null,
                profile.LastError,
                profile.CreatedAtUtc,
                CanCancel: state == LauncherDownloadTaskState.Running,
                CanRetry: state != LauncherDownloadTaskState.Running)));
        }

        UpdateSummary();
        RefreshTelemetry();
        if (!_disposed && !_telemetryTimer.IsRunning)
        {
            _telemetryTimer.Start();
        }
    }

    private void RefreshTelemetry()
    {
        if (_disposed) return;
        var snap = _launcherService.GetDownloadTelemetry();
        LiveSpeedText = DownloadTaskItemViewModel.FormatSpeed(snap.BytesPerSecond);
        ActiveThreadsText = Services.AppLanguageService.T($"{snap.ActiveConnections} / {snap.MaxConcurrency} 线程");

        var runningItems = Items.Where(item => item.State == LauncherDownloadTaskState.Running).ToArray();
        var singleActiveDownload = runningItems.Length == 1;
        foreach (var item in runningItems)
        {
            item.SyncLiveTelemetry(snap.BytesPerSecond, snap.ActiveConnections, singleActiveDownload);
        }

        var net = App.CurrentApp.NetworkRuntimeOptions;
        if (net is not null)
        {
            var baseLabel = net.DownloadSource switch
            {
                DownloadSourcePreference.Auto => net.ResolvedAutoSource switch
                {
                    DownloadSourcePreference.BmclApi => net.LastBmclApiLatencyMs is int ms
                        ? $"自动优选 · BMCLAPI ({ms} ms)"
                        : "自动优选 · BMCLAPI",
                    DownloadSourcePreference.Official => net.LastOfficialLatencyMs is int ms
                        ? $"自动优选 · 官方源 ({ms} ms)"
                        : "自动优选 · 官方源",
                    _ => "自动测速优选（待触发）"
                },
                DownloadSourcePreference.BmclApi => "BMCLAPI 国内镜像",
                _ => "官方源"
            };
            DownloadSourceStatusText = Services.AppLanguageService.T(net.IsMirrorCircuitOpen
                ? $"{baseLabel} · 暂切官方源"
                : baseLabel);
            DownloadSourceToolTip = Services.AppLanguageService.T(net.IsMirrorCircuitOpen
                ? $"{baseLabel} · 镜像连续异常已触发熔断，当前请求暂切官方源，冷却后自动恢复。"
                : baseLabel);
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
            if (Items[i].State != LauncherDownloadTaskState.Running)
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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, LauncherDownloadTask> _pendingTaskUpdates = new();
    private int _taskFlushScheduled;

    private void OnDownloadTaskChanged(LauncherDownloadTask task)
    {
        if (_disposed) return;
        _pendingTaskUpdates[task.TaskId] = task;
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

        var anyChanged = false;
        foreach (var taskId in _pendingTaskUpdates.Keys.ToArray())
        {
            if (!_pendingTaskUpdates.TryRemove(taskId, out var task))
            {
                continue;
            }

            anyChanged = true;
            var existing = Items.FirstOrDefault(item => item.TaskId == task.TaskId);
            if (existing is not null)
            {
                existing.Update(task);
            }
            else
            {
                // Replace any prior failed/cancelled or placeholder rows for the same profile & kind when retrying.
                if (task.ProfileId is Guid pid)
                {
                    for (var i = Items.Count - 1; i >= 0; i--)
                    {
                        var item = Items[i];
                        var isPlaceholder = item.TaskId == pid && item.ProfileId == pid;
                        var isStaleRetryable = task.State == LauncherDownloadTaskState.Running &&
                                               item.ProfileId == pid &&
                                               item.Kind == task.Kind &&
                                               item.State is LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled;
                        if (isPlaceholder || isStaleRetryable)
                        {
                            Items.RemoveAt(i);
                        }
                    }
                }

                Items.Insert(0, new DownloadTaskItemViewModel(task));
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
        HasClearableItems = completed + failed > 0;
        SummaryText = Services.AppLanguageService.T(HasItems
            ? $"进行中 {running} · 已完成 {completed} · 失败/取消 {failed}"
            : "当前没有活动或待重试的下载任务");
    }
}

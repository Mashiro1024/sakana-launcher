using Sakana.Application;
using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Domain;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

namespace Sakana.App.Pages;

public sealed partial class LogsPage : Page
{
    private const int MaxVisibleLines = 5000;
    private readonly ILauncherService _launcherService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _batchFlushTimer;
    private readonly List<MinecraftGameProcessOutput> _pendingIncoming = [];
    private readonly List<MinecraftGameProcessOutput> _loadedEntries = [];
    private List<FormattedLogLine> _formattedLines = [];
    private int? _lastExitCode;
    private bool _isLoading;
    private long _loadGeneration;
    private Guid? _requestedInstanceId;

    public LogsPage() : this(App.CurrentApp.LauncherService)
    {
    }

    public LogsPage(ILauncherService launcherService)
    {
        _launcherService = launcherService;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _batchFlushTimer = _dispatcherQueue.CreateTimer();
        _batchFlushTimer.Interval = TimeSpan.FromMilliseconds(100);
        _batchFlushTimer.IsRepeating = false;
        _batchFlushTimer.Tick += (_, _) => FlushPendingIncomingEntries();

        InitializeComponent();
        _launcherService.GameOutputReceived += OnGameOutputReceived;
        _launcherService.GameProcessStatusChanged += OnGameProcessStatusChanged;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    public ObservableCollection<GameOutputLineViewModel> VisibleLogLines { get; } = [];

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is Guid instanceId)
        {
            _requestedInstanceId = instanceId;
        }
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _isLoading = true;
            var profiles = await _launcherService.ListProfilesAsync();
            InstancePicker.ItemsSource = profiles;
            var activeInstanceIds = _launcherService.GetActiveGameProcesses().Select(item => item.InstanceId).ToHashSet();
            InstancePicker.SelectedItem =
                (_requestedInstanceId is Guid requestedId ? profiles.FirstOrDefault(item => item.Id == requestedId) : null)
                ?? profiles.FirstOrDefault(item => activeInstanceIds.Contains(item.Id))
                ?? profiles.FirstOrDefault();
            _isLoading = false;
            ClearLogButtonState();
            await LoadSelectedLogAsync();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("logs.load_failed", "Could not load instance game logs.", exception);
            LogStatusText.Text = AppLanguageService.Format("无法加载日志：{0}", exception.Message);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private bool _isUnloaded;

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _batchFlushTimer.Stop();
        _launcherService.GameOutputReceived -= OnGameOutputReceived;
        _launcherService.GameProcessStatusChanged -= OnGameProcessStatusChanged;
        ActualThemeChanged -= Page_ActualThemeChanged;
    }

    private void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isUnloaded) return;
        ApplyFiltersAndRender();
    }

    private async void InstancePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading)
        {
            _lastExitCode = null;
            await LoadSelectedLogAsync();
        }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadSelectedLogAsync();

    private async Task LoadSelectedLogAsync()
    {
        if (InstancePicker.SelectedItem is not InstanceProfile profile)
        {
            _loadedEntries.Clear();
            _formattedLines = [];
            ApplyFiltersAndRender();
            UpdateCrashDiagnosis();
            LogStatusText.Text = AppLanguageService.T("实例库中还没有实例。");
            ClearLogButtonState();
            return;
        }

        var generation = Interlocked.Increment(ref _loadGeneration);
        LogStatusText.Text = AppLanguageService.T("正在读取日志…");
        try
        {
            var entries = await _launcherService.ReadInstanceGameOutputLogAsync(profile.Id, MaxVisibleLines);
            var history = await _launcherService.GetLaunchHistoryAsync(20);
            var latestLaunch = history.FirstOrDefault(entry => entry.InstanceId == profile.Id);

            if (generation != Volatile.Read(ref _loadGeneration))
            {
                return;
            }

            _lastExitCode = latestLaunch?.ExitCode;
            _loadedEntries.Clear();
            _loadedEntries.AddRange(entries.TakeLast(MaxVisibleLines));
            RebuildFormattedLines();
            ApplyFiltersAndRender();
            UpdateCrashDiagnosis();
            UpdateStatusBarText(profile);
            ClearLogButtonState();
            if (AutoScrollCheckBox.IsChecked == true)
            {
                ScrollToTail();
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("logs.read_failed", "Could not read the selected instance console log.", exception);
            LogStatusText.Text = AppLanguageService.Format("读取日志失败：{0}", exception.Message);
        }
    }

    private static string GetEntryKey(MinecraftGameProcessOutput entry) =>
        $"{entry.Output.Timestamp.UtcDateTime.Ticks}|{entry.Output.Stream}|{entry.Output.Text}";

    private void OnGameOutputReceived(MinecraftGameProcessOutput entry)
    {
        lock (_pendingIncoming)
        {
            _pendingIncoming.Add(entry);
        }

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            if (!_batchFlushTimer.IsRunning)
            {
                _batchFlushTimer.Start();
            }
        });
    }

    private void FlushPendingIncomingEntries()
    {
        if (_isUnloaded) return;
        List<MinecraftGameProcessOutput> batch;
        lock (_pendingIncoming)
        {
            if (_pendingIncoming.Count == 0) return;
            batch = [.. _pendingIncoming];
            _pendingIncoming.Clear();
        }

        if (InstancePicker.SelectedItem is not InstanceProfile profile)
        {
            return;
        }

        var matched = new List<MinecraftGameProcessOutput>(batch.Count);
        foreach (var entry in batch)
        {
            if (entry.InstanceId != profile.Id) continue;
            if (_loadedEntries.Count > 0 && GetEntryKey(_loadedEntries[^1]) == GetEntryKey(entry)) continue;
            _loadedEntries.Add(entry);
            matched.Add(entry);
        }

        if (matched.Count == 0)
        {
            return;
        }

        if (_loadedEntries.Count > MaxVisibleLines)
        {
            _loadedEntries.RemoveRange(0, _loadedEntries.Count - MaxVisibleLines);
        }

        var rawMode = RawLogCheckBox?.IsChecked == true;
        var newlyFormatted = MinecraftLogFormatter.FormatEntries(matched, profile.Name, rawMode);
        _formattedLines.AddRange(newlyFormatted);
        if (_formattedLines.Count > MaxVisibleLines)
        {
            _formattedLines.RemoveRange(0, _formattedLines.Count - MaxVisibleLines);
        }

        // Incremental append to virtualized ListView (never Clear+Re-add 5000 items!)
        var query = SearchInput?.Text.Trim() ?? string.Empty;
        var levelTag = (LevelFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        foreach (var line in newlyFormatted)
        {
            if (MatchesFilter(line, query, levelTag))
            {
                VisibleLogLines.Add(new GameOutputLineViewModel(line, this));
            }
        }

        while (VisibleLogLines.Count > MaxVisibleLines)
        {
            VisibleLogLines.RemoveAt(0);
        }

        if (EmptyLogText is not null)
        {
            EmptyLogText.Visibility = VisibleLogLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateCrashDiagnosis();
        UpdateStatusBarText(profile);
        if (AutoScrollCheckBox.IsChecked == true)
        {
            ScrollToTail();
        }
    }

    private static bool MatchesFilter(FormattedLogLine line, string query, string levelTag)
    {
        if (levelTag == "warn" && line.Level is not (MinecraftLogLevel.Warn or MinecraftLogLevel.Error)) return false;
        if (levelTag == "error" && line.Level != MinecraftLogLevel.Error) return false;
        if (query.Length > 0 &&
            !line.FormattedText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !line.RawText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void OnGameProcessStatusChanged(MinecraftGameProcessStatus status)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            if (InstancePicker.SelectedItem is not InstanceProfile profile || profile.Id != status.InstanceId)
            {
                return;
            }

            _lastExitCode = status.State == MinecraftGameProcessState.Running ? null : status.ExitCode;
            UpdateCrashDiagnosis();
            UpdateStatusBarText(profile);
            ClearLogButtonState();
        });
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e) => ApplyFiltersAndRender();

    private void LevelFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyFiltersAndRender();
        }
    }

    private void RawLogCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildFormattedLines();
        ApplyFiltersAndRender();
        if (InstancePicker.SelectedItem is InstanceProfile profile)
        {
            UpdateStatusBarText(profile);
        }
    }

    private void RebuildFormattedLines()
    {
        var profile = InstancePicker?.SelectedItem as InstanceProfile;
        var rawMode = RawLogCheckBox?.IsChecked == true;
        _formattedLines = MinecraftLogFormatter.FormatEntries(
            _loadedEntries,
            profile?.Name ?? "Minecraft",
            rawMode).ToList();
    }

    private void ApplyFiltersAndRender()
    {
        var query = SearchInput?.Text.Trim() ?? string.Empty;
        var levelTag = (LevelFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        VisibleLogLines.Clear();
        foreach (var line in _formattedLines)
        {
            if (levelTag == "warn" && line.Level is not (MinecraftLogLevel.Warn or MinecraftLogLevel.Error))
            {
                continue;
            }

            if (levelTag == "error" && line.Level != MinecraftLogLevel.Error)
            {
                continue;
            }

            if (query.Length > 0 &&
                !line.FormattedText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !line.RawText.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            VisibleLogLines.Add(new GameOutputLineViewModel(line, this));
        }

        if (EmptyLogText is not null)
        {
            EmptyLogText.Visibility = VisibleLogLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            AppLanguageService.SetText(EmptyLogText, _loadedEntries.Count == 0
                ? "这个实例还没有保存过游戏日志。启动 Minecraft 后，格式化后的控制台输出会显示在这里。"
                : "当前筛选条件下没有匹配的日志行。");
        }
    }

    private void UpdateCrashDiagnosis()
    {
        var diagnosis = MinecraftLogFormatter.Diagnose(_formattedLines, _lastExitCode, AppLanguageService.CurrentLanguageId);
        if (diagnosis is null)
        {
            CrashDiagnosisInfoBar.IsOpen = false;
            return;
        }

        var message = diagnosis.Summary + "\n" + AppLanguageService.Format("排查建议：{0}", diagnosis.SuggestedAction);
        if (!string.IsNullOrWhiteSpace(diagnosis.EvidenceLine))
        {
            message += "\n" + AppLanguageService.Format("关键报错：{0}", diagnosis.EvidenceLine);
        }

        CrashDiagnosisInfoBar.Severity = InfoBarSeverity.Error;
        CrashDiagnosisInfoBar.Title = diagnosis.Title;
        CrashDiagnosisInfoBar.Message = message;
        CrashDiagnosisInfoBar.IsOpen = true;
    }

    private void UpdateStatusBarText(InstanceProfile profile)
    {
        var active = _launcherService.GetActiveGameProcesses().Any(item => item.InstanceId == profile.Id);
        var warnCount = _formattedLines.Count(line => line.Level == MinecraftLogLevel.Warn);
        var errorCount = _formattedLines.Count(line => line.Level == MinecraftLogLevel.Error);
        LogStatusText.Text = MinecraftLogFormatter.FormatStatus(
            profile.Name, _formattedLines.Count, warnCount, errorCount, active, _lastExitCode, AppLanguageService.CurrentLanguageId);
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (VisibleLogLines.Count == 0)
        {
            return;
        }

        var package = new DataPackage();
        var rawText = string.Join(Environment.NewLine, VisibleLogLines.Select(line => line.Text));
        package.SetText(SensitiveDataRedactor.Redact(rawText));
        Clipboard.SetContent(package);
        LogStatusText.Text = AppLanguageService.Format("已复制 {0:N0} 条脱敏日志到剪贴板。", VisibleLogLines.Count);
    }

    private async void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        if (InstancePicker.SelectedItem is not InstanceProfile profile)
        {
            return;
        }

        if (_launcherService.GetActiveGameProcesses().Any(item => item.InstanceId == profile.Id))
        {
            LogStatusText.Text = AppLanguageService.T("请先停止游戏，再清空日志。");
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                Title = "清空游戏日志？",
                Content = AppLanguageService.Format("将删除“{0}”保存的 Sakana 控制台日志。此操作无法撤销。", profile.Name),
                PrimaryButtonText = "清空日志",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
            {
                return;
            }

            await _launcherService.ClearInstanceGameOutputLogAsync(profile.Id);
            _loadedEntries.Clear();
            _formattedLines = [];
            _lastExitCode = null;
            ApplyFiltersAndRender();
            UpdateCrashDiagnosis();
            LogStatusText.Text = AppLanguageService.T("已清空此实例的日志。");
        }
        catch (Exception exception)
        {
            LogStatusText.Text = AppLanguageService.Format("清空失败：{0}", exception.Message);
        }
    }

    private void ClearLogButtonState()
    {
        var running = InstancePicker.SelectedItem is InstanceProfile profile &&
                      _launcherService.GetActiveGameProcesses().Any(item => item.InstanceId == profile.Id);
        ClearLogButton.IsEnabled = !running;
    }

    private void ScrollToTail_Click(object sender, RoutedEventArgs e) => ScrollToTail();

    private void ScrollToTail()
    {
        if (VisibleLogLines.Count > 0)
        {
            LogListView.ScrollIntoView(VisibleLogLines[^1]);
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        if (InstancePicker.SelectedItem is not InstanceProfile profile)
        {
            return;
        }

        var directory = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(profile), "logs");
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }
}

using Sakana.Application;
using Sakana.Domain;

namespace Sakana.App.ViewModels;

public sealed class SettingsViewModel(ILauncherService launcherService) : ViewModelBase
{
    public string DataDirectory => launcherService.DataDirectory;

    public ThemePreference Theme { get; private set; } = LauncherSettings.Default.Theme;

    public AfterLaunchBehavior AfterLaunchBehavior { get; private set; } = AfterLaunchBehavior.KeepOpen;

    public GlobalLaunchSettings GlobalLaunchSettings { get; private set; } = GlobalLaunchSettings.Default;

    public int MaxConcurrentDownloads { get; private set; } = LauncherSettings.Default.MaxConcurrentDownloads;

    public int MaxConnectionsPerFile { get; private set; } = LauncherSettings.Default.MaxConnectionsPerFile;

    public DownloadSourcePreference DownloadSource { get; private set; } = DownloadSourcePreference.Official;

    public string ProxyAddress { get; private set; } = string.Empty;

    public string ProxyUsername { get; private set; } = string.Empty;

    public bool HasProxyCredentials { get; private set; }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var settings = await launcherService.GetSettingsAsync(cancellationToken);
        var proxyStatus = await launcherService.GetProxyCredentialStatusAsync(cancellationToken);
        Theme = settings.Theme;
        AfterLaunchBehavior = settings.AfterLaunchBehavior;
        GlobalLaunchSettings = settings.GlobalLaunchSettings;
        MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
        MaxConnectionsPerFile = settings.MaxConnectionsPerFile;
        DownloadSource = settings.DownloadSource;
        ProxyAddress = settings.ProxyAddress;
        ProxyUsername = proxyStatus.Username;
        HasProxyCredentials = proxyStatus.HasCredentials;
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(AfterLaunchBehavior));
        OnPropertyChanged(nameof(GlobalLaunchSettings));
        OnPropertyChanged(nameof(MaxConcurrentDownloads));
        OnPropertyChanged(nameof(MaxConnectionsPerFile));
        OnPropertyChanged(nameof(DownloadSource));
        OnPropertyChanged(nameof(ProxyAddress));
        OnPropertyChanged(nameof(ProxyUsername));
        OnPropertyChanged(nameof(HasProxyCredentials));
    }

    public async Task SaveThemeAsync(ThemePreference theme, CancellationToken cancellationToken = default)
    {
        await launcherService.SaveThemeAsync(theme, cancellationToken);
        Theme = theme;
        OnPropertyChanged(nameof(Theme));
    }

    public async Task SaveAfterLaunchBehaviorAsync(AfterLaunchBehavior behavior, CancellationToken cancellationToken = default)
    {
        await launcherService.SaveAfterLaunchBehaviorAsync(behavior, cancellationToken);
        AfterLaunchBehavior = behavior;
        OnPropertyChanged(nameof(AfterLaunchBehavior));
    }

    public async Task SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings settings, CancellationToken cancellationToken = default)
    {
        await launcherService.SaveGlobalLaunchSettingsAsync(settings, cancellationToken);
        GlobalLaunchSettings = settings;
        OnPropertyChanged(nameof(GlobalLaunchSettings));
    }

    public async Task SaveDownloadConcurrencyAsync(
        int maxConcurrentDownloads,
        int maxConnectionsPerFile,
        CancellationToken cancellationToken = default)
    {
        await launcherService.SaveDownloadConcurrencyAsync(maxConcurrentDownloads, maxConnectionsPerFile, cancellationToken);
        MaxConcurrentDownloads = maxConcurrentDownloads;
        MaxConnectionsPerFile = maxConnectionsPerFile;
        OnPropertyChanged(nameof(MaxConcurrentDownloads));
        OnPropertyChanged(nameof(MaxConnectionsPerFile));
    }

    public async Task SaveNetworkSettingsAsync(
        DownloadSourcePreference downloadSource,
        string proxyAddress,
        string? proxyUsername = null,
        string? proxyPassword = null,
        bool clearProxyCredentials = false,
        CancellationToken cancellationToken = default)
    {
        await launcherService.SaveNetworkSettingsAsync(
            downloadSource,
            proxyAddress,
            proxyUsername,
            proxyPassword,
            clearProxyCredentials,
            cancellationToken);
        var settings = await launcherService.GetSettingsAsync(cancellationToken);
        var proxyStatus = await launcherService.GetProxyCredentialStatusAsync(cancellationToken);
        DownloadSource = settings.DownloadSource;
        ProxyAddress = settings.ProxyAddress;
        ProxyUsername = proxyStatus.Username;
        HasProxyCredentials = proxyStatus.HasCredentials;
        OnPropertyChanged(nameof(DownloadSource));
        OnPropertyChanged(nameof(ProxyAddress));
        OnPropertyChanged(nameof(ProxyUsername));
        OnPropertyChanged(nameof(HasProxyCredentials));
    }

    public Task<LocalStorageSummary> GetLocalStorageSummaryAsync(CancellationToken cancellationToken = default) =>
        launcherService.GetLocalStorageSummaryAsync(cancellationToken);

    public Task<LocalDataCleanupResult> CleanupLocalDataAsync(
        bool clearDownloadCache,
        bool clearOrphanPartFiles,
        bool clearOldLogs,
        CancellationToken cancellationToken = default) =>
        launcherService.CleanupLocalDataAsync(clearDownloadCache, clearOrphanPartFiles, clearOldLogs, cancellationToken);

    public Task<IReadOnlyList<JavaInstallation>> DetectJavaInstallationsAsync(CancellationToken cancellationToken = default) =>
        launcherService.DetectJavaInstallationsAsync(cancellationToken);

    public Task<JavaInstallation> InstallJavaRuntimeAsync(
        int majorVersion,
        IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        launcherService.InstallJavaRuntimeAsync(majorVersion, progress, cancellationToken);

    public Task<bool> UninstallManagedJavaRuntimeAsync(
        string executablePath,
        CancellationToken cancellationToken = default) =>
        launcherService.UninstallManagedJavaRuntimeAsync(executablePath, cancellationToken);
}

namespace Sakana.Domain;

public enum AfterLaunchBehavior
{
    KeepOpen = 0,
    MinimizeToTaskbar = 1,
    MinimizeToTray = 2
}

public sealed record LauncherSettings(ThemePreference Theme, GlobalLaunchSettings GlobalLaunchSettings)
{
    public int MaxConcurrentDownloads { get; init; } = DownloadConcurrencyOptions.DefaultMaxConcurrentDownloads;
    public int MaxConnectionsPerFile { get; init; } = DownloadConcurrencyOptions.DefaultConnectionsPerFile;
    public IReadOnlyList<LibraryViewPreset> LibraryViewPresets { get; init; } = [];
    public DownloadSourcePreference DownloadSource { get; init; } = DownloadSourcePreference.Auto;
    public string ProxyAddress { get; init; } = string.Empty;
    public AfterLaunchBehavior AfterLaunchBehavior { get; init; } = AfterLaunchBehavior.KeepOpen;

    // Public desktop-client identifier; it is not a secret.
    public const string MicrosoftOAuthClientId = "712e578b-fa02-4b96-8a6f-d163bce3a247";
    public static LauncherSettings Default { get; } = new(ThemePreference.System, GlobalLaunchSettings.Default);
}

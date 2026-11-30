using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;
using Microsoft.UI.Xaml;

namespace Sakana.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private Window? _window;
    private HttpClient? _httpClient;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
    }

    private void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        if (Logger is not null)
        {
            _ = Logger.ErrorAsync("app.unhandled_exception", e.Message, e.Exception);
        }
    }

    public static App CurrentApp => (App)Current;

    public ILauncherService LauncherService { get; private set; } = null!;

    public ISakanaLogger Logger { get; private set; } = null!;

    public IMinecraftAccountService MinecraftAccountService { get; private set; } = null!;

    public LocalSkinWardrobeService SkinWardrobeService { get; private set; } = null!;

    public Services.PlayerAvatarCacheService PlayerAvatarService { get; private set; } = null!;

    internal CurseForgeFilePageResolver CurseForgeFilePageResolver { get; private set; } = null!;

    public NetworkRuntimeOptions NetworkRuntimeOptions { get; private set; } = null!;

    public string? StartupLaunchTarget { get; private set; }

    public IntPtr WindowHandle => _window is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(_window);

    public void BringMainWindowToForeground()
    {
        if (_window is null) return;
        var hwnd = WindowHandle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, 9); // SW_RESTORE
            }

            SetForegroundWindow(hwnd);
            _window.Activate();
        }
        catch
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public event Action<string, object?>? NavigationRequested;

    public event Action<ThemePreference>? ThemeChanged;

    public event Action<string>? FontChanged;

    public event Action<string>? LanguageChanged;

    public event Action? AccountStateChanged;

    public void RequestNavigation(string destination, object? parameter = null) =>
        NavigationRequested?.Invoke(destination, parameter);

    public void NotifyThemeChanged(ThemePreference theme) => ThemeChanged?.Invoke(theme);

    public void NotifyFontChanged(string fontId)
    {
        Services.AppFontService.ApplyToApplicationResources(fontId);
        FontChanged?.Invoke(fontId);
    }

    public void NotifyLanguageChanged(string languageId)
    {
        Services.AppLanguageService.SetCurrentLanguage(languageId);
        LanguageChanged?.Invoke(languageId);
    }

    public void NotifyAccountStateChanged() => AccountStateChanged?.Invoke();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupLaunchTarget = ParseLaunchArgument(Environment.GetCommandLineArgs());

        var store = new SqliteLauncherStore();
        LauncherSettings settings;
        try
        {
            try
            {
                settings = await InitializeServicesAsync(store);
            }
            catch (Exception exception) when (store.UsesCustomDataDirectory && IsStorageUnavailable(exception))
            {
                _httpClient?.Dispose();
                store = new SqliteLauncherStore(useDefaultDataDirectory: true);
                settings = await InitializeServicesAsync(store);
                await Logger.ErrorAsync("app.custom_storage_unavailable", "Sakana started using its default data directory.", exception);
            }
        }
        catch (Exception exception)
        {
            if (Logger is not null)
            {
                await Logger.ErrorAsync("app.startup_failed", "Sakana could not initialize its local data store.", exception);
            }

            _window = new Window
            {
                Title = "Sakana Launcher",
                Content = new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Margin = new Thickness(24),
                    Text = Services.AppLanguageService.T("无法初始化 Sakana 数据目录。") + Environment.NewLine +
                        SensitiveDataRedactor.Redact(exception.Message),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            _window.Activate();
            return;
        }

        var uiPreferences = Services.UiPreferencesStore.Load(store.DataDirectory);
        Services.AppLanguageService.SetCurrentLanguage(uiPreferences.AppLanguageId);
        Services.AppFontService.ApplyToApplicationResources(uiPreferences.AppFontId);

        _window = new MainWindow(settings.Theme);
        _window.Activate();

        if (!string.IsNullOrWhiteSpace(StartupLaunchTarget))
        {
            _ = TryAutoLaunchFromShortcutAsync(StartupLaunchTarget);
        }
    }

    private static bool IsStorageUnavailable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException ||
        exception is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 8 or 10 or 14 };

    private async Task<LauncherSettings> InitializeServicesAsync(SqliteLauncherStore store)
    {
        Logger = new JsonFileSakanaLogger(store.DataDirectory);
        var downloadConcurrencyOptions = new DownloadConcurrencyOptions();
        NetworkRuntimeOptions = new NetworkRuntimeOptions();
        var networkRuntimeOptions = NetworkRuntimeOptions;
        _httpClient = SakanaNetworkHandler.CreateHttpClient(networkRuntimeOptions);
        CurseForgeFilePageResolver = new CurseForgeFilePageResolver(_httpClient, networkRuntimeOptions);

        var metadataClient = new MojangMetadataClient(_httpClient, store.DataDirectory);
        var fabricLoaderCatalog = new FabricMetaClient(_httpClient);
        var quiltLoaderCatalog = new QuiltMetaClient(_httpClient);
        var forgeNeoForgeLoaderCatalog = new ForgeNeoForgeMetaClient(_httpClient, store.DataDirectory, networkRuntimeOptions);
        var javaRuntimeManager = new MojangJavaRuntimeManager(_httpClient, store.DataDirectory, downloadConcurrencyOptions);
        var modrinthModpackService = new ModrinthModpackService(_httpClient, downloadConcurrencyOptions);
        var curseForgeModpackService = new CurseForgeModpackService(_httpClient, networkRuntimeOptions, downloadConcurrencyOptions);
        var localModService = new LocalFabricModService(store.DataDirectory);
        var localPackService = new LocalMinecraftPackService(store.DataDirectory);
        var localMinecraftWorldService = new LocalMinecraftWorldService(store.DataDirectory);
        var localMinecraftServerService = new LocalMinecraftServerService(store.DataDirectory);
        var minecraftServerStatusService = new MinecraftServerStatusService();
        var modrinthModCatalog = new ModrinthModCatalog(_httpClient, store.DataDirectory, localModService, localPackService, downloadConcurrencyOptions);
        var installer = new MinecraftInstaller(_httpClient, store.DataDirectory, metadataClient, fabricLoaderCatalog, quiltLoaderCatalog, forgeNeoForgeLoaderCatalog, javaRuntimeManager, modrinthModpackService, curseForgeModpackService, downloadConcurrencyOptions, networkRuntimeOptions);
        var launchPlanner = new MinecraftLaunchPlanner(store.DataDirectory, metadataClient, javaRuntimeManager);
        var credentialStore = new WindowsDpapiMicrosoftCredentialStore(store.DataDirectory);
        var proxyCredentialStore = new WindowsDpapiProxyCredentialStore(store.DataDirectory);
        MinecraftAccountService = new MicrosoftMinecraftAccountService(_httpClient, credentialStore);
        SkinWardrobeService = new LocalSkinWardrobeService(store.DataDirectory);
        PlayerAvatarService = new Services.PlayerAvatarCacheService(MinecraftAccountService, store.DataDirectory);
        LauncherService = new LauncherService(
            store,
            metadataClient,
            fabricLoaderCatalog,
            quiltLoaderCatalog,
            forgeNeoForgeLoaderCatalog,
            modrinthModpackService,
            curseForgeModpackService,
            modrinthModCatalog,
            localModService,
            localPackService,
            localMinecraftWorldService,
            localMinecraftServerService,
            minecraftServerStatusService,
            javaRuntimeManager,
            installer,
            launchPlanner,
            new MinecraftProcessRunner(),
            Logger,
            downloadConcurrencyOptions,
            networkRuntimeOptions,
            proxyCredentialStore);
        await LauncherService.InitializeAsync();
        var settings = await LauncherService.GetSettingsAsync();
        downloadConcurrencyOptions.MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
        downloadConcurrencyOptions.MaxConnectionsPerFile = settings.MaxConnectionsPerFile;
        networkRuntimeOptions.DownloadSource = settings.DownloadSource;
        networkRuntimeOptions.ProxyAddress = settings.ProxyAddress;
        await Logger.InformationAsync("app.started", "Sakana Launcher started.");
        return settings;
    }

    private async Task TryAutoLaunchFromShortcutAsync(string target)
    {
        try
        {
            var profiles = await LauncherService.ListProfilesAsync();
            InstanceProfile? matched = Guid.TryParse(target, out var id)
                ? profiles.FirstOrDefault(p => p.Id == id)
                : profiles.FirstOrDefault(p => string.Equals(p.Name, target, StringComparison.OrdinalIgnoreCase));

            if (matched is null || matched.State != InstanceProfileState.Installed)
            {
                RequestNavigation("library");
                return;
            }

            var session = await MinecraftAccountService.GetSessionForAccountAsync(
                LauncherSettings.MicrosoftOAuthClientId,
                matched.MinecraftAccountUuid);
            if (session is null)
            {
                RequestNavigation("accounts");
                return;
            }

            await LauncherService.LaunchGameAsync(matched.Id, session);
            await Logger.InformationAsync("app.cli_launch_succeeded", $"Launched instance {matched.Name} via shortcut.");
        }
        catch (Exception exception)
        {
            await Logger.ErrorAsync("app.cli_launch_failed", $"Could not auto-launch target '{target}'.", exception);
        }
    }

    private static string? ParseLaunchArgument(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--launch", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1].Trim();
            }

            if (args[i].StartsWith("--launch=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i]["--launch=".Length..].Trim();
            }
        }

        return null;
    }
}

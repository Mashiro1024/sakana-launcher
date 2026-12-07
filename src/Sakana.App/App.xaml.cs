using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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

    public StorageRootConfig StorageConfig { get; private set; } = null!;

    public ISakanaLogger Logger { get; private set; } = null!;

    public IMinecraftAccountService MinecraftAccountService { get; private set; } = null!;

    public LocalSkinWardrobeService SkinWardrobeService { get; private set; } = null!;

    public Services.PlayerAvatarCacheService PlayerAvatarService { get; private set; } = null!;

    internal CurseForgeFilePageResolver CurseForgeFilePageResolver { get; private set; } = null!;

    public NetworkRuntimeOptions NetworkRuntimeOptions { get; private set; } = null!;

    public string? StartupLaunchTarget { get; private set; }

    public IntPtr WindowHandle => _window is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(_window);

    // Called on the UI thread while the launcher has exclusive access to game data.
    // Keeps the exclusive data lock held until the main window has closed to prevent
    // concurrent downloads or launches racing Velopack's exit-and-apply handoff.
    internal Task ScheduleUpdateAndCloseAsync(Action scheduleUpdate)
    {
        var window = _window ?? throw new InvalidOperationException(Services.AppLanguageService.T("启动器窗口不可用，无法重启更新。"));
        var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(object sender, WindowEventArgs args)
        {
            window.Closed -= OnClosed;
            closedTcs.TrySetResult();
        }

        window.Closed += OnClosed;
        try
        {
            scheduleUpdate();
            if (window is MainWindow mainWindow)
            {
                mainWindow.CloseForUpdate();
            }
            else
            {
                window.Close();
            }
        }
        catch
        {
            window.Closed -= OnClosed;
            throw;
        }

        return closedTcs.Task;
    }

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

    public event Action<IReadOnlyList<MinecraftAccountInfo>>? AccountStateChanged;
    internal event Action<bool>? LayoutChanged;
    internal bool IsClassicLayout { get; private set; }
    private ResourceDictionary? _classicContentResources;

    internal void SetClassicLayout(bool useClassic)
    {
        if (IsClassicLayout == useClassic) return;
        ApplyLayoutResources(useClassic);
        var dataDirectory = LauncherService.DataDirectory;
        var preferences = Services.UiPreferencesStore.Load(dataDirectory);
        Services.UiPreferencesStore.Save(dataDirectory, preferences with { UseClassicLayout = useClassic });
        LayoutChanged?.Invoke(useClassic);
    }

    private void ApplyLayoutResources(bool useClassic)
    {
        if (useClassic && _classicContentResources is null)
        {
            _classicContentResources = new ResourceDictionary { Source = new Uri("ms-appx:///Themes/ClassicContent.xaml") };
            Resources.MergedDictionaries.Add(_classicContentResources);
        }
        else if (!useClassic && _classicContentResources is not null)
        {
            Resources.MergedDictionaries.Remove(_classicContentResources);
            _classicContentResources = null;
        }

        IsClassicLayout = useClassic;
    }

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


    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupLaunchTarget = ParseLaunchArgument(Environment.GetCommandLineArgs());

        Window? startupWindow = null;
        using var startupCancellation = new CancellationTokenSource();
        StorageSelection selection;
        LauncherSettings settings;
        try
        {
            uint packageNameLength = 0;
            // An MSIX package's executable files are read-only. Use its writable local data folder.
            const int insufficientBuffer = 122;
            var packageData = GetCurrentPackageFullName(ref packageNameLength, IntPtr.Zero) == insufficientBuffer
                ? Windows.Storage.ApplicationData.Current.LocalFolder.Path : null;
            StorageConfig = new StorageRootConfig(AppContext.BaseDirectory, packageDataDirectory: packageData);
            selection = await PrepareStorageAsync();
            try
            {
                settings = await InitializeServicesAsync(selection.Store);
            }
            catch (Exception exception) when (selection.Store.UsesCustomDataDirectory && IsStorageUnavailable(exception))
            {
                _httpClient?.Dispose();
                selection = await PrepareStorageAsync(useDefaultDataDirectory: true);
                settings = await InitializeServicesAsync(selection.Store);
                await Logger.ErrorAsync("app.custom_storage_unavailable", "Sakana started using its default data directory.", exception);
            }

            if (selection.CustomStorageUnavailableError is { } customUnavailable)
            {
                await Logger.ErrorAsync("app.custom_storage_unavailable", "Sakana started using its default data directory because the configured custom storage root was unavailable.", customUnavailable);
            }

            if (selection.MigrationError is { } migrationError)
            {
                await Logger.ErrorAsync("app.storage_migration_failed", "Sakana started using its original data directory.", migrationError);
            }
        }
        catch (OperationCanceledException) when (startupCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            if (startupCancellation.IsCancellationRequested) return;
            if (Logger is not null)
            {
                await Logger.ErrorAsync("app.startup_failed", "Sakana could not initialize its local data store.", exception);
            }

            _window = new Window
            {
                Title = "Sakana Launcher",
                Content = new TextBlock
                {
                    Margin = new Thickness(24),
                    Text = Services.AppLanguageService.T("无法初始化 Sakana 数据目录。") + Environment.NewLine +
                        SensitiveDataRedactor.Redact(exception.Message),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            _window.Activate();
            CloseStartupWindow();
            return;
        }

        if (startupCancellation.IsCancellationRequested) return;
        var store = selection.Store;
        var uiPreferences = Services.UiPreferencesStore.Load(store.DataDirectory);
        ApplyLayoutResources(uiPreferences.UseClassicLayout);
        Services.AppLanguageService.SetCurrentLanguage(uiPreferences.AppLanguageId);
        Services.AppFontService.ApplyToApplicationResources(uiPreferences.AppFontId);
        Services.InteractionSounds.IsEnabled = uiPreferences.InteractionSoundsEnabled;

        _window = new MainWindow(settings.Theme);
        _window.Activate();
        CloseStartupWindow();

        if (selection.MigrationError is not null || selection.CustomStorageUnavailableError is not null)
        {
            var content = (FrameworkElement)_window.Content;
            var customStorageUnavailable = selection.CustomStorageUnavailableError is not null;
            if (content.IsLoaded)
            {
                _ = customStorageUnavailable
                    ? ShowCustomStorageUnavailableWarningAsync(content, store.DataDirectory)
                    : ShowMigrationWarningAsync(content, store.DataDirectory);
            }
            else
            {
                content.Loaded += ShowWarningOnLoad;
                void ShowWarningOnLoad(object sender, RoutedEventArgs args)
                {
                    content.Loaded -= ShowWarningOnLoad;
                    _ = customStorageUnavailable
                        ? ShowCustomStorageUnavailableWarningAsync(content, store.DataDirectory)
                        : ShowMigrationWarningAsync(content, store.DataDirectory);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(StartupLaunchTarget))
        {
            _ = TryAutoLaunchFromShortcutAsync(StartupLaunchTarget);
        }

        void CancelStartup(object sender, WindowEventArgs args) => startupCancellation.Cancel();

        void CloseStartupWindow()
        {
            if (startupWindow is null) return;
            startupWindow.Closed -= CancelStartup;
            startupWindow.Close();
        }

        async Task<StorageSelection> PrepareStorageAsync(bool useDefaultDataDirectory = false)
        {
            var token = startupCancellation.Token;
            var preparation = Task.Run(() => StorageRootMigration.Prepare(StorageConfig, useDefaultDataDirectory, token), token);
            if (startupWindow is null && await Task.WhenAny(preparation, Task.Delay(450)) != preparation)
            {
                var panel = new StackPanel { Margin = new Thickness(24), Spacing = 16 };
                panel.Children.Add(new TextBlock
                {
                    Text = Services.AppLanguageService.T("正在准备游戏数据，请稍候。"),
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new ProgressBar { IsIndeterminate = true });
                startupWindow = new Window { Title = "Sakana Launcher", Content = panel };
                startupWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32(460, 180));
                startupWindow.Closed += CancelStartup;
                startupWindow.Activate();
            }

            var result = await preparation;
            token.ThrowIfCancellationRequested();
            return result;
        }
    }

    private static Task<ContentDialogResult?> ShowCustomStorageUnavailableWarningAsync(FrameworkElement content, string fallbackDirectory) =>
        Services.DialogHelper.ShowSafeAsync(new ContentDialog
        {
            Title = Services.AppLanguageService.T("自定义数据目录不可用"),
            Content = new TextBlock
            {
                Text = Services.AppLanguageService.Format("已配置的自定义数据目录当前无法访问（例如外置磁盘未连接）。本次已临时使用默认目录，原配置已保留：\n{0}", fallbackDirectory),
                TextWrapping = TextWrapping.Wrap
            },
            CloseButtonText = Services.AppLanguageService.T("确定")
        }, content.XamlRoot, waitIfBusy: true);

    private static Task<ContentDialogResult?> ShowMigrationWarningAsync(FrameworkElement content, string originalDirectory) =>
        Services.DialogHelper.ShowSafeAsync(new ContentDialog
        {
            Title = Services.AppLanguageService.T("未能迁移游戏数据"),
            Content = new TextBlock
            {
                Text = Services.AppLanguageService.Format("本次继续使用原数据目录。下次启动时将重试。\n{0}", originalDirectory),
                TextWrapping = TextWrapping.Wrap
            },
            CloseButtonText = Services.AppLanguageService.T("确定")
        }, content.XamlRoot, waitIfBusy: true);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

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
        var accountService = new MicrosoftMinecraftAccountService(_httpClient, credentialStore);
        accountService.AccountsChanged += accounts => AccountStateChanged?.Invoke(accounts);
        MinecraftAccountService = accountService;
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

            await LauncherService.LaunchGameAsync(matched.Id, session,
                confirmMemory: Services.LaunchMemoryDialogs.CreateConfirmation(() => (_window?.Content as FrameworkElement)?.XamlRoot));
            await Logger.InformationAsync("app.cli_launch_succeeded", $"Launched instance {matched.Name} via shortcut.");
        }
        catch (LaunchMemoryDeclinedException)
        {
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

using Sakana.Application;
using Sakana.Domain;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Sakana.Infrastructure;

public sealed class SqliteLauncherStore : ILauncherStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private volatile bool _initialized;

    internal const string DatabaseFileName = "Sakana.db";

    public SqliteLauncherStore(string dataDirectory) : this(dataDirectory, DatabaseFileName)
    {
    }

    internal SqliteLauncherStore(string dataDirectory, string databaseFileName, bool usesCustomDataDirectory = false)
    {
        DataDirectory = dataDirectory;
        UsesCustomDataDirectory = usesCustomDataDirectory;
        var databasePath = Path.Combine(dataDirectory, databaseFileName);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DataDirectory { get; }
    public bool UsesCustomDataDirectory { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initializeLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(Path.Combine(DataDirectory, "instances"));
            Directory.CreateDirectory(Path.Combine(DataDirectory, "shared", "assets"));
            Directory.CreateDirectory(Path.Combine(DataDirectory, "shared", "libraries"));
            Directory.CreateDirectory(Path.Combine(DataDirectory, "runtimes"));
            Directory.CreateDirectory(Path.Combine(DataDirectory, "downloads"));
            var logsDir = Path.Combine(DataDirectory, "logs");
            Directory.CreateDirectory(logsDir);
            WindowsSecureVault.TryRestrictPathToCurrentUser(logsDir);

            await using var connection = await OpenConnectionAsync(cancellationToken);
            var dbFilePath = new SqliteConnectionStringBuilder(_connectionString).DataSource;
            WindowsSecureVault.TryRestrictPathToCurrentUser(dbFilePath);

            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            RestrictSqliteSidecars(dbFilePath);

            await using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA user_version;";
            var schemaVersion = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            if (schemaVersion is < 0 or > 16)
            {
                throw new InvalidOperationException($"Sakana database version {schemaVersion} is not supported by this app.");
            }

            if (schemaVersion == 0)
            {
                command.CommandText = """
                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT NOT NULL PRIMARY KEY,
                    Value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS InstanceProfiles (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    VersionId TEXT NOT NULL,
                    State TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    LastError TEXT NULL
                );
                PRAGMA user_version = 2;
                """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 2;
            }

            if (schemaVersion == 1)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN LastError TEXT NULL;
                    PRAGMA user_version = 2;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 2;
            }

            if (schemaVersion == 2)
            {
                command.CommandText = """
                    UPDATE InstanceProfiles
                    SET State = 'Failed', LastError = 'The matching Java runtime has not been installed yet. Retry this installation.'
                    WHERE State = 'Installed';
                    PRAGMA user_version = 3;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 3;
            }

            if (schemaVersion == 3)
            {
                command.CommandText = """
                    CREATE TABLE LaunchHistory (
                        Id TEXT NOT NULL PRIMARY KEY,
                        InstanceId TEXT NOT NULL,
                        VersionId TEXT NOT NULL,
                        StartedAtUtc TEXT NOT NULL,
                        EndedAtUtc TEXT NULL,
                        ExitCode INTEGER NULL
                    );
                    CREATE INDEX IX_LaunchHistory_StartedAtUtc ON LaunchHistory (StartedAtUtc DESC);
                    PRAGMA user_version = 4;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 4;
            }

            if (schemaVersion == 4)
            {
                command.CommandText = """
                    PRAGMA user_version = 5;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 5;
            }

            if (schemaVersion == 5)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN MinMemoryMb INTEGER NOT NULL DEFAULT 512;
                    ALTER TABLE InstanceProfiles ADD COLUMN MaxMemoryMb INTEGER NOT NULL DEFAULT 4096;
                    PRAGMA user_version = 6;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 6;
            }

            if (schemaVersion == 6)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN LoaderType TEXT NOT NULL DEFAULT 'Vanilla';
                    ALTER TABLE InstanceProfiles ADD COLUMN LoaderVersion TEXT NULL;
                    PRAGMA user_version = 7;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 7;
            }

            if (schemaVersion == 7)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN ModrinthPackPath TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN ModrinthSelectedOptionalFilesJson TEXT NOT NULL DEFAULT '[]';
                    PRAGMA user_version = 8;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 8;
            }

            if (schemaVersion == 8)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN UseAutomaticMemory INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE InstanceProfiles ADD COLUMN JavaExecutablePath TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN CustomJavaArguments TEXT NOT NULL DEFAULT '';
                    ALTER TABLE InstanceProfiles ADD COLUMN CustomEnvironmentVariablesJson TEXT NOT NULL DEFAULT '{}';
                    ALTER TABLE InstanceProfiles ADD COLUMN Fullscreen INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE InstanceProfiles ADD COLUMN WindowWidth INTEGER NOT NULL DEFAULT 854;
                    ALTER TABLE InstanceProfiles ADD COLUMN WindowHeight INTEGER NOT NULL DEFAULT 480;
                    PRAGMA user_version = 9;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 9;
            }

            if (schemaVersion == 9)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN UseGlobalLaunchSettings INTEGER NOT NULL DEFAULT 0;
                    DELETE FROM AppSettings WHERE Key = 'MicrosoftClientId';
                    PRAGMA user_version = 10;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 10;
            }

            if (schemaVersion == 10)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN CurseForgePackPath TEXT NULL;
                    PRAGMA user_version = 11;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 11;
            }

            if (schemaVersion == 11)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN ModrinthProjectId TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN ModrinthPackVersionId TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN ModrinthPackVersionNumber TEXT NULL;
                    PRAGMA user_version = 12;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 12;
            }

            if (schemaVersion == 12)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN GroupName TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN TagsJson TEXT NOT NULL DEFAULT '[]';
                    ALTER TABLE InstanceProfiles ADD COLUMN IconFileName TEXT NULL;
                    PRAGMA user_version = 13;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 13;
            }

            if (schemaVersion == 13)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN MinecraftAccountUuid TEXT NULL;
                    PRAGMA user_version = 14;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 14;
            }

            if (schemaVersion == 14)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN PreLaunchCommand TEXT NOT NULL DEFAULT '';
                    ALTER TABLE InstanceProfiles ADD COLUMN PostExitCommand TEXT NOT NULL DEFAULT '';
                    PRAGMA user_version = 15;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                schemaVersion = 15;
            }

            if (schemaVersion == 15)
            {
                command.CommandText = """
                    ALTER TABLE InstanceProfiles ADD COLUMN InstallCheckpoint TEXT NULL;
                    ALTER TABLE InstanceProfiles ADD COLUMN CurseForgeDownloadChecklist TEXT NULL;
                    PRAGMA user_version = 16;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializeLock.Release();
        }
    }

    public async Task<LauncherSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSettingsAsync(connection, null, cancellationToken);
    }

    private static async Task<LauncherSettings> ReadSettingsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Key, Value FROM AppSettings WHERE Key IN ('Theme', 'GlobalLaunchSettings', 'MaxConcurrentDownloads', 'MaxConnectionsPerFile', 'LibraryViewPresets', 'DownloadSource', 'ProxyAddress', 'AfterLaunchBehavior');";

        string? themeValue = null;
        GlobalLaunchSettings? globalLaunchSettings = null;
        var maxConcurrentDownloads = LauncherSettings.Default.MaxConcurrentDownloads;
        var maxConnectionsPerFile = LauncherSettings.Default.MaxConnectionsPerFile;
        IReadOnlyList<LibraryViewPreset> libraryViewPresets = [];
        var downloadSource = DownloadSourcePreference.Auto;
        var proxyAddress = string.Empty;
        var afterLaunchBehavior = AfterLaunchBehavior.KeepOpen;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetString(0) == "Theme")
                {
                    themeValue = reader.GetString(1);
                }
                else if (reader.GetString(0) == "GlobalLaunchSettings")
                {
                    try
                    {
                        globalLaunchSettings = JsonSerializer.Deserialize<GlobalLaunchSettings>(reader.GetString(1));
                    }
                    catch (JsonException)
                    {
                        globalLaunchSettings = null;
                    }
                }
                else if (reader.GetString(0) == "MaxConcurrentDownloads" &&
                         int.TryParse(reader.GetString(1), out var parsedConcurrency) &&
                         parsedConcurrency is >= 1 and <= 256)
                {
                    maxConcurrentDownloads = parsedConcurrency;
                }
                else if (reader.GetString(0) == "MaxConnectionsPerFile" &&
                         int.TryParse(reader.GetString(1), out var parsedConnectionsPerFile))
                {
                    maxConnectionsPerFile = Math.Clamp(parsedConnectionsPerFile, 1, DownloadConcurrencyOptions.MaximumConnectionsPerFile);
                }
                else if (reader.GetString(0) == "LibraryViewPresets")
                {
                    try
                    {
                        libraryViewPresets = (JsonSerializer.Deserialize<List<LibraryViewPreset>>(reader.GetString(1)) ?? [])
                            .Where(preset => preset is not null &&
                                             !string.IsNullOrWhiteSpace(preset.Name) &&
                                             preset.Name.Length <= 50 &&
                                             preset.SearchQuery is not null &&
                                             preset.SearchQuery.Length <= 200 &&
                                             preset.SortOrder is "created-desc" or "name-asc" or "name-desc" or "version-desc")
                            .Take(30)
                            .ToArray();
                    }
                    catch (JsonException)
                    {
                        libraryViewPresets = [];
                    }
                }
                else if (reader.GetString(0) == "DownloadSource")
                {
                    var storedSource = reader.GetString(1);
                    if (storedSource.Trim().Equals("MainlandChina", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadSource = DownloadSourcePreference.BmclApi;
                    }
                    else if (Enum.TryParse<DownloadSourcePreference>(storedSource, ignoreCase: true, out var parsedSource))
                    {
                        downloadSource = NormalizeDownloadSourceValue(parsedSource);
                    }
                }
                else if (reader.GetString(0) == "ProxyAddress")
                {
                    proxyAddress = reader.GetString(1).Trim();
                }
                else if (reader.GetString(0) == "AfterLaunchBehavior" &&
                         Enum.TryParse<AfterLaunchBehavior>(reader.GetString(1), ignoreCase: true, out var parsedBehavior))
                {
                    afterLaunchBehavior = parsedBehavior;
                }
            }
        }

        var theme = Enum.TryParse<ThemePreference>(themeValue, ignoreCase: true, out var parsedTheme) && Enum.IsDefined(parsedTheme)
            ? parsedTheme
            : LauncherSettings.Default.Theme;
        return new LauncherSettings(theme, globalLaunchSettings ?? GlobalLaunchSettings.Default)
        {
            MaxConcurrentDownloads = maxConcurrentDownloads,
            MaxConnectionsPerFile = maxConnectionsPerFile,
            LibraryViewPresets = libraryViewPresets,
            DownloadSource = downloadSource,
            ProxyAddress = proxyAddress,
            AfterLaunchBehavior = afterLaunchBehavior
        };
    }

    private static DownloadSourcePreference NormalizeDownloadSourceValue(DownloadSourcePreference source)
    {
        const int legacyMainlandSource = 3;
        if ((int)source == legacyMainlandSource)
        {
            return DownloadSourcePreference.BmclApi;
        }

        return Enum.IsDefined(source) ? source : DownloadSourcePreference.Auto;
    }

    public Task SaveSettingsAsync(LauncherSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UpdateSettingsAsync(_ => settings, cancellationToken);
    }

    public async Task UpdateSettingsAsync(
        Func<LauncherSettings, LauncherSettings> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var settings = update(await ReadSettingsAsync(connection, transaction, cancellationToken));

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AppSettings (Key, Value) VALUES ('Theme', $theme)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('GlobalLaunchSettings', $launchSettings)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('MaxConcurrentDownloads', $maxConcurrentDownloads)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('MaxConnectionsPerFile', $maxConnectionsPerFile)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('LibraryViewPresets', $libraryViewPresets)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('DownloadSource', $downloadSource)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('ProxyAddress', $proxyAddress)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            INSERT INTO AppSettings (Key, Value) VALUES ('AfterLaunchBehavior', $afterLaunchBehavior)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$theme", settings.Theme.ToString());
        command.Parameters.AddWithValue("$launchSettings", JsonSerializer.Serialize(settings.GlobalLaunchSettings));
        command.Parameters.AddWithValue("$maxConcurrentDownloads", Math.Clamp(settings.MaxConcurrentDownloads, 1, 256).ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$maxConnectionsPerFile", Math.Clamp(settings.MaxConnectionsPerFile, 1, DownloadConcurrencyOptions.MaximumConnectionsPerFile).ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$libraryViewPresets", JsonSerializer.Serialize(settings.LibraryViewPresets));
        command.Parameters.AddWithValue("$downloadSource", NormalizeDownloadSourceValue(settings.DownloadSource).ToString());
        command.Parameters.AddWithValue("$proxyAddress", settings.ProxyAddress?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("$afterLaunchBehavior", settings.AfterLaunchBehavior.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UpdateSettingsAsync(current => current with { GlobalLaunchSettings = settings }, cancellationToken);
    }

    public async Task<IReadOnlyList<InstanceProfile>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Name, VersionId, State, CreatedAtUtc, LastError, MinMemoryMb, MaxMemoryMb, LoaderType, LoaderVersion, ModrinthPackPath, ModrinthSelectedOptionalFilesJson,
                   UseAutomaticMemory, JavaExecutablePath, CustomJavaArguments, CustomEnvironmentVariablesJson, Fullscreen, WindowWidth, WindowHeight, UseGlobalLaunchSettings,
                   ModrinthProjectId, ModrinthPackVersionId, ModrinthPackVersionNumber, GroupName, TagsJson, IconFileName, MinecraftAccountUuid, CurseForgePackPath, PreLaunchCommand, PostExitCommand
            FROM InstanceProfiles
            ORDER BY CreatedAtUtc DESC;
            """;

        var profiles = new List<InstanceProfile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            profiles.Add(ReadProfile(reader));
        }

        return profiles;
    }

    public async Task<InstanceProfile?> GetProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Name, VersionId, State, CreatedAtUtc, LastError, MinMemoryMb, MaxMemoryMb, LoaderType, LoaderVersion, ModrinthPackPath, ModrinthSelectedOptionalFilesJson,
                   UseAutomaticMemory, JavaExecutablePath, CustomJavaArguments, CustomEnvironmentVariablesJson, Fullscreen, WindowWidth, WindowHeight, UseGlobalLaunchSettings,
                   ModrinthProjectId, ModrinthPackVersionId, ModrinthPackVersionNumber, GroupName, TagsJson, IconFileName, MinecraftAccountUuid, CurseForgePackPath, PreLaunchCommand, PostExitCommand
            FROM InstanceProfiles
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProfile(reader) : null;
    }

    public async Task SetProfileStateAsync(
        Guid profileId,
        InstanceProfileState state,
        string? error,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstanceProfiles
            SET State = $state, LastError = $error
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$state", state.ToString());
        command.Parameters.AddWithValue("$error", error is null ? DBNull.Value : SensitiveDataRedactor.Redact(error));
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetInstanceLaunchSettingsAsync(
        Guid profileId,
        InstanceLaunchSettings settings,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstanceProfiles
            SET MinMemoryMb = $minMemoryMb, MaxMemoryMb = $maxMemoryMb,
                UseAutomaticMemory = $useAutomaticMemory, JavaExecutablePath = $javaExecutablePath,
                CustomJavaArguments = $customJavaArguments, CustomEnvironmentVariablesJson = $customEnvironmentVariablesJson,
                Fullscreen = $fullscreen, WindowWidth = $windowWidth, WindowHeight = $windowHeight,
                UseGlobalLaunchSettings = $useGlobalSettings,
                MinecraftAccountUuid = $minecraftAccountUuid,
                PreLaunchCommand = $preLaunchCommand,
                PostExitCommand = $postExitCommand
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$minMemoryMb", settings.MinMemoryMb);
        command.Parameters.AddWithValue("$maxMemoryMb", settings.MaxMemoryMb);
        command.Parameters.AddWithValue("$useAutomaticMemory", settings.UseAutomaticMemory ? 1 : 0);
        command.Parameters.AddWithValue("$javaExecutablePath", (object?)settings.JavaExecutablePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$customJavaArguments", settings.CustomJavaArguments);
        command.Parameters.AddWithValue("$customEnvironmentVariablesJson", JsonSerializer.Serialize(settings.CustomEnvironmentVariables));
        command.Parameters.AddWithValue("$fullscreen", settings.Fullscreen ? 1 : 0);
        command.Parameters.AddWithValue("$windowWidth", settings.WindowWidth);
        command.Parameters.AddWithValue("$windowHeight", settings.WindowHeight);
        command.Parameters.AddWithValue("$useGlobalSettings", settings.UseGlobalSettings ? 1 : 0);
        command.Parameters.AddWithValue("$minecraftAccountUuid", (object?)settings.MinecraftAccountUuid ?? DBNull.Value);
        command.Parameters.AddWithValue("$preLaunchCommand", settings.PreLaunchCommand ?? string.Empty);
        command.Parameters.AddWithValue("$postExitCommand", settings.PostExitCommand ?? string.Empty);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected instance profile no longer exists.");
        }
    }

    public async Task<InstanceInstallationRecovery> GetInstallationRecoveryAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, InstallCheckpoint, CurseForgeDownloadChecklist FROM InstanceProfiles WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadInstallationRecovery(reader)
            : throw new KeyNotFoundException("The selected instance profile no longer exists.");
    }

    public async Task<IReadOnlyDictionary<Guid, InstanceInstallationRecovery>> ListInstallationRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, InstallCheckpoint, CurseForgeDownloadChecklist FROM InstanceProfiles
            WHERE InstallCheckpoint IS NOT NULL OR CurseForgeDownloadChecklist IS NOT NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<Guid, InstanceInstallationRecovery>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Guid.Parse(reader.GetString(0)), ReadInstallationRecovery(reader));
        }

        return result;
    }

    private static InstanceInstallationRecovery ReadInstallationRecovery(SqliteDataReader reader) => new(
        TryDeserializeRecovery<InstanceInstallCheckpoint>(reader.IsDBNull(1) ? null : reader.GetString(1)),
        TryDeserializeRecovery<CurseForgeDownloadChecklist>(reader.IsDBNull(2) ? null : reader.GetString(2)));

    private static T? TryDeserializeRecovery<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void RestrictSqliteSidecars(string dbFilePath)
    {
        foreach (var sidecar in new[] { dbFilePath + "-wal", dbFilePath + "-shm" })
        {
            if (File.Exists(sidecar))
            {
                WindowsSecureVault.TryRestrictPathToCurrentUser(sidecar);
            }
        }
    }

    public async Task SaveInstallationRecoveryAsync(
        Guid profileId, InstanceProfileState state, string? error, InstanceInstallationRecovery recovery,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstanceProfiles SET State = $state, LastError = $error,
                InstallCheckpoint = $checkpoint, CurseForgeDownloadChecklist = $checklist
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        command.Parameters.AddWithValue("$state", state.ToString());
        command.Parameters.AddWithValue("$error", error is null ? DBNull.Value : SensitiveDataRedactor.Redact(error));
        command.Parameters.AddWithValue("$checkpoint", recovery.Checkpoint is { } checkpoint
            ? JsonSerializer.Serialize(checkpoint with { Error = checkpoint.Error is { } message ? SensitiveDataRedactor.Redact(message) : null })
            : DBNull.Value);
        command.Parameters.AddWithValue("$checklist", recovery.ManualDownloads is null ? DBNull.Value : JsonSerializer.Serialize(recovery.ManualDownloads));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected instance profile no longer exists.");
        }
    }

    public async Task RecoverInterruptedInstallationsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM InstanceProfiles WHERE State = 'Installing';";
        var interrupted = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) interrupted.Add(Guid.Parse(reader.GetString(0)));
        }

        command.CommandText = """
            UPDATE InstanceProfiles
            SET State = CASE WHEN json_valid(InstallCheckpoint) AND json_extract(InstallCheckpoint, '$.IsRepair') = 1 THEN 'Installed' ELSE 'Failed' END,
                LastError = CASE WHEN json_valid(InstallCheckpoint) AND json_extract(InstallCheckpoint, '$.IsRepair') = 1 THEN NULL
                                 ELSE 'Installation was interrupted when Sakana closed.' END
            WHERE State = 'Installing' AND Id = $id;
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var profileId in interrupted)
        {
            using var lease = InstanceInstallationLease.TryAcquire(DataDirectory, profileId);
            if (lease is null) continue;

            id.Value = profileId.ToString("D");
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<bool> TryCreateProfileAsync(InstanceProfile profile, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO InstanceProfiles (
                Id, Name, VersionId, State, CreatedAtUtc, MinMemoryMb, MaxMemoryMb, LoaderType, LoaderVersion,
                ModrinthPackPath, ModrinthSelectedOptionalFilesJson, UseAutomaticMemory, JavaExecutablePath,
                CustomJavaArguments, CustomEnvironmentVariablesJson, Fullscreen, WindowWidth, WindowHeight,
                UseGlobalLaunchSettings, ModrinthProjectId, ModrinthPackVersionId, ModrinthPackVersionNumber,
                GroupName, TagsJson, IconFileName, MinecraftAccountUuid, CurseForgePackPath, PreLaunchCommand, PostExitCommand)
            VALUES (
                $id, $name, $version, $state, $created, $minMemoryMb, $maxMemoryMb, $loaderType, $loaderVersion,
                $modrinthPackPath, $modrinthSelectedOptionalFilesJson, $useAutomaticMemory, $javaExecutablePath,
                $customJavaArguments, $customEnvironmentVariablesJson, $fullscreen, $windowWidth, $windowHeight,
                $useGlobalSettings, $modrinthProjectId, $modrinthPackVersionId, $modrinthPackVersionNumber,
                $groupName, $tagsJson, $iconFileName, $minecraftAccountUuid, $curseForgePackPath, $preLaunchCommand, $postExitCommand)
            ON CONFLICT(Name) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", profile.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", profile.Name);
        command.Parameters.AddWithValue("$version", profile.VersionId);
        command.Parameters.AddWithValue("$state", profile.State.ToString());
        command.Parameters.AddWithValue("$created", profile.CreatedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$minMemoryMb", profile.MinMemoryMb);
        command.Parameters.AddWithValue("$maxMemoryMb", profile.MaxMemoryMb);
        command.Parameters.AddWithValue("$loaderType", profile.LoaderType.ToString());
        command.Parameters.AddWithValue("$loaderVersion", (object?)profile.LoaderVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$modrinthPackPath", (object?)profile.ModrinthPackPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$modrinthSelectedOptionalFilesJson", profile.ModrinthSelectedOptionalFilesJson);
        command.Parameters.AddWithValue("$useAutomaticMemory", profile.UseAutomaticMemory ? 1 : 0);
        command.Parameters.AddWithValue("$javaExecutablePath", (object?)profile.JavaExecutablePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$customJavaArguments", profile.CustomJavaArguments ?? string.Empty);
        command.Parameters.AddWithValue("$customEnvironmentVariablesJson", string.IsNullOrWhiteSpace(profile.CustomEnvironmentVariablesJson) ? "{}" : profile.CustomEnvironmentVariablesJson);
        command.Parameters.AddWithValue("$fullscreen", profile.Fullscreen ? 1 : 0);
        command.Parameters.AddWithValue("$windowWidth", profile.WindowWidth);
        command.Parameters.AddWithValue("$windowHeight", profile.WindowHeight);
        command.Parameters.AddWithValue("$useGlobalSettings", profile.UseGlobalLaunchSettings ? 1 : 0);
        command.Parameters.AddWithValue("$modrinthProjectId", (object?)profile.ModrinthProjectId ?? DBNull.Value);
        command.Parameters.AddWithValue("$modrinthPackVersionId", (object?)profile.ModrinthPackVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$modrinthPackVersionNumber", (object?)profile.ModrinthPackVersionNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$groupName", (object?)profile.GroupName ?? DBNull.Value);
        command.Parameters.AddWithValue("$tagsJson", profile.TagsJson);
        command.Parameters.AddWithValue("$iconFileName", (object?)profile.IconFileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$minecraftAccountUuid", (object?)profile.MinecraftAccountUuid ?? DBNull.Value);
        command.Parameters.AddWithValue("$curseForgePackPath", (object?)profile.CurseForgePackPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$preLaunchCommand", profile.PreLaunchCommand ?? string.Empty);
        command.Parameters.AddWithValue("$postExitCommand", profile.PostExitCommand ?? string.Empty);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SetInstanceOrganizationAsync(Guid profileId, string? groupName, string tagsJson, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE InstanceProfiles SET GroupName = $groupName, TagsJson = $tagsJson WHERE Id = $id;";
        command.Parameters.AddWithValue("$groupName", (object?)groupName ?? DBNull.Value);
        command.Parameters.AddWithValue("$tagsJson", tagsJson);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected instance profile no longer exists.");
        }
    }

    public async Task SetProfileIconAsync(Guid profileId, string? iconFileName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE InstanceProfiles SET IconFileName = $iconFileName WHERE Id = $id;";
        command.Parameters.AddWithValue("$iconFileName", (object?)iconFileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected instance profile no longer exists.");
        }
    }

    public async Task UpdateProfileVersionAndLoaderAsync(
        Guid profileId,
        string versionId,
        MinecraftLoaderType loaderType,
        string? loaderVersion,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstanceProfiles
            SET VersionId = $versionId,
                LoaderType = $loaderType,
                LoaderVersion = $loaderVersion,
                State = 'ProfileOnly',
                LastError = NULL,
                ModrinthPackPath = NULL,
                ModrinthProjectId = NULL,
                ModrinthPackVersionId = NULL,
                ModrinthPackVersionNumber = NULL,
                CurseForgePackPath = NULL,
                InstallCheckpoint = NULL,
                CurseForgeDownloadChecklist = NULL
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$versionId", versionId);
        command.Parameters.AddWithValue("$loaderType", loaderType.ToString());
        command.Parameters.AddWithValue("$loaderVersion", (object?)loaderVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected instance profile no longer exists.");
        }
    }

    public async Task UpdateModrinthPackSourceAsync(
        Guid profileId,
        string packPath,
        string versionId,
        string versionNumber,
        string selectedOptionalFilesJson,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE InstanceProfiles
            SET ModrinthPackPath = $packPath,
                ModrinthPackVersionId = $versionId,
                ModrinthPackVersionNumber = $versionNumber,
                ModrinthSelectedOptionalFilesJson = $selectedOptionalFilesJson,
                InstallCheckpoint = NULL
            WHERE Id = $id AND ModrinthProjectId IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$packPath", packPath);
        command.Parameters.AddWithValue("$versionId", versionId);
        command.Parameters.AddWithValue("$versionNumber", versionNumber);
        command.Parameters.AddWithValue("$selectedOptionalFilesJson", selectedOptionalFilesJson);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException("The selected Modrinth-linked instance profile no longer exists.");
        }
    }

    public async Task<bool> TryRenameProfileAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE OR IGNORE InstanceProfiles
            SET Name = $name
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        await using (var historyCommand = connection.CreateCommand())
        {
            historyCommand.Transaction = transaction;
            historyCommand.CommandText = "DELETE FROM LaunchHistory WHERE InstanceId = $id;";
            historyCommand.Parameters.AddWithValue("$id", profileId.ToString("D"));
            await historyCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var profileCommand = connection.CreateCommand())
        {
            profileCommand.Transaction = transaction;
            profileCommand.CommandText = "DELETE FROM InstanceProfiles WHERE Id = $id;";
            profileCommand.Parameters.AddWithValue("$id", profileId.ToString("D"));
            if (await profileCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new KeyNotFoundException("The selected instance profile no longer exists.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task AddLaunchHistoryAsync(
        MinecraftLaunchHistoryEntry entry,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO LaunchHistory (Id, InstanceId, VersionId, StartedAtUtc, EndedAtUtc, ExitCode)
            VALUES ($id, $instanceId, $versionId, $startedAt, $endedAt, $exitCode);
            """;
        command.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
        command.Parameters.AddWithValue("$instanceId", entry.InstanceId.ToString("D"));
        command.Parameters.AddWithValue("$versionId", entry.VersionId);
        command.Parameters.AddWithValue("$startedAt", FormatUtc(entry.StartedAtUtc));
        var endedAt = (object?)entry.EndedAtUtc?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? DBNull.Value;
        command.Parameters.AddWithValue("$endedAt", endedAt);
        command.Parameters.AddWithValue("$exitCode", (object?)entry.ExitCode ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CompleteLaunchHistoryAsync(
        Guid launchId,
        DateTimeOffset endedAtUtc,
        int? exitCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE LaunchHistory
            SET EndedAtUtc = $endedAt, ExitCode = $exitCode
            WHERE Id = $id AND EndedAtUtc IS NULL;
            """;
        command.Parameters.AddWithValue("$endedAt", FormatUtc(endedAtUtc));
        command.Parameters.AddWithValue("$exitCode", (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", launchId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MinecraftLaunchHistoryEntry>> ListLaunchHistoryAsync(
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Launch history page size must be between 1 and 200.");
        }

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, InstanceId, VersionId, StartedAtUtc, EndedAtUtc, ExitCode
            FROM LaunchHistory
            ORDER BY StartedAtUtc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var entries = new List<MinecraftLaunchHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new MinecraftLaunchHistoryEntry(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
                reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture),
                reader.IsDBNull(5) ? null : reader.GetInt32(5)));
        }

        return entries;
    }

    public async Task<IReadOnlyDictionary<Guid, InstancePlaytimeStats>> GetPlaytimeStatsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT InstanceId, StartedAtUtc, EndedAtUtc FROM LaunchHistory;";

        var totals = new Dictionary<Guid, (TimeSpan Total, int Count, DateTimeOffset? LastPlayed)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!Guid.TryParse(reader.GetString(0), out var instanceId))
            {
                continue;
            }

            if (!DateTimeOffset.TryParse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var startedAt))
            {
                continue;
            }

            TimeSpan sessionDuration = TimeSpan.Zero;
            if (!reader.IsDBNull(2) &&
                DateTimeOffset.TryParse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var endedAt) &&
                endedAt >= startedAt)
            {
                var delta = endedAt - startedAt;
                if (delta <= TimeSpan.FromDays(14))
                {
                    sessionDuration = delta;
                }
            }

            if (totals.TryGetValue(instanceId, out var existing))
            {
                var last = existing.LastPlayed is null || startedAt > existing.LastPlayed ? startedAt : existing.LastPlayed;
                totals[instanceId] = (existing.Total + sessionDuration, existing.Count + 1, last);
            }
            else
            {
                totals[instanceId] = (sessionDuration, 1, startedAt);
            }
        }

        return totals.ToDictionary(
            pair => pair.Key,
            pair => new InstancePlaytimeStats(pair.Key, pair.Value.Total, pair.Value.Count, pair.Value.LastPlayed));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken);
        }
    }

    public async Task CheckpointDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task BackupDatabaseToAsync(string targetPath, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await WriteDatabaseSnapshotAsync(connection, targetPath, cancellationToken);
    }

    internal static async Task WriteDatabaseSnapshotAsync(
        SqliteConnection connection,
        string targetPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var fullPath = Path.GetFullPath(targetPath);
        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO $path;";
            command.Parameters.AddWithValue("$path", temporaryPath);
            await command.ExecuteNonQueryAsync(cancellationToken);
            WindowsSecureVault.TryRestrictPathToCurrentUser(temporaryPath);
            File.Move(temporaryPath, fullPath);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static void RelocateMigratedPaths(string database, string source, string staging, string target)
    {
        string? CopiedPath(string? value, string folder)
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)) return null;
            try
            {
                var originalFolder = Path.Combine(source, folder);
                var relative = Path.GetRelativePath(originalFolder, Path.GetFullPath(value));
                if (relative is "." or ".." || Path.IsPathRooted(relative) ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    !File.Exists(Path.Combine(staging, folder, relative))) return null;
                return Path.Combine(folder, relative);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        connection.CreateFunction("relocate_pack", (string? path) => CopiedPath(path, "imports")?.Replace(Path.DirectorySeparatorChar, '/'));
        connection.CreateFunction("relocate_java", (string? path) => CopiedPath(path, "runtimes") is { } copied ? Path.Combine(target, copied) : null);

        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version >= 8)
        {
            command.CommandText = """
                UPDATE InstanceProfiles SET ModrinthPackPath = relocate_pack(ModrinthPackPath)
                WHERE relocate_pack(ModrinthPackPath) IS NOT NULL;
                """;
            command.ExecuteNonQuery();
        }

        if (version >= 9)
        {
            command.CommandText = """
                UPDATE InstanceProfiles SET JavaExecutablePath = relocate_java(JavaExecutablePath)
                WHERE relocate_java(JavaExecutablePath) IS NOT NULL;
                UPDATE AppSettings SET Value = json_set(Value, '$.JavaExecutablePath', relocate_java(json_extract(Value, '$.JavaExecutablePath')))
                WHERE Key = 'GlobalLaunchSettings'
                    AND CASE WHEN json_valid(Value)
                        THEN relocate_java(json_extract(Value, '$.JavaExecutablePath')) IS NOT NULL ELSE 0 END;
                """;
            command.ExecuteNonQuery();
        }

        if (version >= 11)
        {
            command.CommandText = """
                UPDATE InstanceProfiles SET CurseForgePackPath = relocate_pack(CurseForgePackPath)
                WHERE relocate_pack(CurseForgePackPath) IS NOT NULL;
                """;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static InstanceProfile ReadProfile(SqliteDataReader reader)
    {
        var validLoader = Enum.TryParse<MinecraftLoaderType>(reader.GetString(8), out var loader) &&
            Enum.IsDefined(loader);
        return new InstanceProfile(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            validLoader ? ParseStoredEnum(reader.GetString(3), InstanceProfileState.Failed) : InstanceProfileState.Failed,
            DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : SensitiveDataRedactor.Redact(reader.GetString(5)),
            reader.GetInt32(6),
            reader.GetInt32(7),
            validLoader ? loader : MinecraftLoaderType.Vanilla,
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetString(11),
            reader.GetInt32(12) != 0,
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.GetString(14),
            reader.GetString(15),
            reader.GetInt32(16) != 0,
            reader.GetInt32(17),
            reader.GetInt32(18),
            reader.GetInt32(19) != 0,
            reader.IsDBNull(20) ? null : reader.GetString(20),
            reader.IsDBNull(21) ? null : reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetString(22),
            reader.IsDBNull(23) ? null : reader.GetString(23),
            reader.GetString(24),
            reader.IsDBNull(25) ? null : reader.GetString(25),
            reader.IsDBNull(26) ? null : reader.GetString(26),
            reader.IsDBNull(27) ? null : reader.GetString(27),
            reader.IsDBNull(28) ? string.Empty : reader.GetString(28),
            reader.IsDBNull(29) ? string.Empty : reader.GetString(29));
    }

    private static TEnum ParseStoredEnum<TEnum>(string value, TEnum fallback)
        where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;

    private static string FormatUtc(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}

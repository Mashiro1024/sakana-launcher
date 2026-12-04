using Microsoft.Data.Sqlite;
using Sakana.App.Services;
using Sakana.Domain;
using Sakana.Infrastructure;

namespace Sakana.Tests;

internal static class StorageMigrationTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await CheckAsync(runner, "New and portable installs put Games next to their program folder", async (scope, config) =>
        {
            var launcher = Path.Combine(scope, "Launcher");
            var selected = StorageRootMigration.Prepare(config);
            TestRunner.Assert(selected.Store.DataDirectory == Path.Combine(launcher, "Games") && selected.MigrationError is null,
                "The install's default was not Games beside current");
            var testConfig = new StorageRootConfig(Path.Combine(launcher, "app"), scope);
            var packageData = Path.Combine(scope, "LocalState");
            var packaged = new StorageRootConfig(Path.Combine(scope, "WindowsApps", "Sakana"), scope, packageData);
            TestRunner.Assert(testConfig.DefaultDataDirectory == selected.Store.DataDirectory &&
                packaged.DefaultDataDirectory == Path.Combine(packageData, "Games"), "Test/managed package directory resolution is incorrect");
            await selected.Store.InitializeAsync();
            TestRunner.Assert(File.Exists(Path.Combine(launcher, "Games", "Sakana.db")) && !Directory.Exists(Path.Combine(scope, "Sakana")),
                "A fresh launch unexpectedly used the legacy path");
        });

        await CheckAsync(runner, "Sakana upgrade preserves WAL data, saves, cached game files, and preferences", async (scope, config) =>
        {
            var source = Path.Combine(scope, "Sakana");
            var sourceStore = new SqliteLauncherStore(source);
            await sourceStore.InitializeAsync();
            // Keep the WAL open so the copied snapshot has to include committed data in it.
            using var openDatabase = OpenDatabase(Path.Combine(source, "Sakana.db"));
            var id = Guid.NewGuid();
            var java = Path.Combine(source, "runtimes", "java", "bin", "java.exe");
            var otherJava = Path.Combine(scope, "ExternalJdk", "bin", "java.exe");
            var profile = new InstanceProfile(id, "中文存档", "1.21.4", InstanceProfileState.Installed, DateTimeOffset.UtcNow,
                ModrinthPackPath: Path.Combine(source, "imports", "old.mrpack"), JavaExecutablePath: java)
            {
                CurseForgePackPath = "imports/unchanged.zip"
            };
            TestRunner.Assert(await sourceStore.TryCreateProfileAsync(profile), "Cannot seed the old profile");
            await sourceStore.UpdateSettingsAsync(s => s with
            {
                Theme = ThemePreference.Light,
                GlobalLaunchSettings = s.GlobalLaunchSettings with { JavaExecutablePath = otherJava }
            });
            TestRunner.Assert(File.Exists(Path.Combine(source, "Sakana.db-wal")), "The upgrade test did not produce WAL data");
            UiPreferencesStore.Save(source, new UiPreferences(AppLanguageId: "zh-TW"));
            string[] sampleFiles =
            [
                "instances/中文存档/game/saves/世界/level.dat", "instances/中文存档/game/mods/example.jar",
                "shared/assets/example", "shared/libraries/example.jar", "runtimes/java/bin/java.exe", "downloads/cache",
                "skins/example.png", "backups/example.zip", "imports/old.mrpack", "credentials/proxy.bin"
            ];
            foreach (var file in sampleFiles) WriteFile(source, file, file);
            WriteFile(source, "install-locks/old.lock", string.Empty);
            Directory.CreateDirectory(config.DefaultDataDirectory);

            var migrated = StorageRootMigration.Prepare(config);
            TestRunner.Assert(migrated.MigrationError is null && migrated.Store.DataDirectory == config.DefaultDataDirectory,
                $"Failed to migrate old Sakana data: {migrated.MigrationError}");
            foreach (var name in sampleFiles)
            {
                TestRunner.Assert(File.ReadAllText(Path.Combine(config.DefaultDataDirectory, name)) == name &&
                    File.ReadAllText(Path.Combine(source, name)) == name, $"Missing or modified file after migration: {name}");
            }
            TestRunner.Assert(!File.Exists(Path.Combine(config.DefaultDataDirectory, "Sakana.db-wal")) &&
                !File.Exists(Path.Combine(config.DefaultDataDirectory, "install-locks", "old.lock")), "Transient database/installation locks were copied");
            TestRunner.Assert(UiPreferencesStore.Load(config.DefaultDataDirectory).AppLanguageId == "zh-TW", "UI preferences were lost");
            var migratedProfile = await migrated.Store.GetProfileAsync(id);
            var migratedSettings = await migrated.Store.GetSettingsAsync();
            TestRunner.Assert(migratedProfile is { ModrinthPackPath: "imports/old.mrpack", CurseForgePackPath: "imports/unchanged.zip" } &&
                migratedProfile.JavaExecutablePath == Path.Combine(config.DefaultDataDirectory, "runtimes", "java", "bin", "java.exe") &&
                (await sourceStore.GetProfileAsync(id))?.JavaExecutablePath == java,
                "The snapshot did not relocate its managed paths or modified the original DB");
            TestRunner.Assert(migratedSettings.Theme == ThemePreference.Light && migratedSettings.GlobalLaunchSettings.JavaExecutablePath == otherJava,
                "The snapshot lost a committed setting or changed a path outside the old data directory");

            await migrated.Store.UpdateSettingsAsync(s => s with { Theme = ThemePreference.Dark });
            var reopened = StorageRootMigration.Prepare(config);
            TestRunner.Assert((await reopened.Store.GetSettingsAsync()).Theme == ThemePreference.Dark, "Second launch overwrote newer Games data");
        });

        await CheckAsync(runner, "Aurora upgrade converts the database name and upgrades its copied schema", async (scope, config) =>
        {
            var source = Path.Combine(scope, "Aurora");
            Directory.CreateDirectory(source);
            var id = Guid.NewGuid();
            using (var database = OpenDatabase(Path.Combine(source, "Aurora.db")))
            {
                using var command = database.CreateCommand();
                command.CommandText = """
                    CREATE TABLE AppSettings (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
                    CREATE TABLE InstanceProfiles (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                        VersionId TEXT NOT NULL, State TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, LastError TEXT NULL);
                    INSERT INTO InstanceProfiles VALUES ($id, 'Aurora world', '1.20.1', 'Failed', $date, NULL);
                    PRAGMA user_version = 2;
                    """;
                command.Parameters.AddWithValue("$id", id.ToString());
                command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
                command.ExecuteNonQuery();
            }
            WriteFile(source, "instances/Aurora world/game/saves/world/level.dat", "old world");
            var migrated = StorageRootMigration.Prepare(config);
            TestRunner.Assert(migrated.MigrationError is null && migrated.Store.DataDirectory == config.DefaultDataDirectory &&
                File.Exists(Path.Combine(config.DefaultDataDirectory, "Sakana.db")), "The Aurora upgrade did not produce Games/Sakana.db");
            TestRunner.Assert((await migrated.Store.GetProfileAsync(id))?.Name == "Aurora world" &&
                File.Exists(Path.Combine(config.DefaultDataDirectory, "instances", "Aurora world", "game", "saves", "world", "level.dat")),
                "The older Aurora schema or world did not survive migration");
            using var original = OpenDatabase(Path.Combine(source, "Aurora.db"));
            using var version = original.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            TestRunner.Assert(Convert.ToInt32(version.ExecuteScalar()) == 2, "Migration modified the original Aurora schema");
        });

        await CheckAsync(runner, "Legacy custom storage takes precedence and resetting selects Games", async (scope, config) =>
        {
            var legacy = Path.Combine(scope, "Sakana");
            await new SqliteLauncherStore(legacy).InitializeAsync();
            var custom = Path.Combine(scope, "Existing custom folder");
            config.SetCustomDataDirectory(custom);
            var selected = StorageRootMigration.Prepare(config);
            TestRunner.Assert(selected.Store.UsesCustomDataDirectory && selected.Store.DataDirectory == custom && !Directory.Exists(config.DefaultDataDirectory),
                "Automatic migration ignored a valid custom directory");
            config.SetCustomDataDirectory(null);
            var reset = StorageRootMigration.Prepare(config);
            TestRunner.Assert(reset.MigrationError is null && reset.Store.DataDirectory == config.DefaultDataDirectory && Directory.Exists(custom),
                "Reset did not select Games or removed the custom folder");
        });

        await CheckAsync(runner, "An occupied Games folder and a busy world leave the legacy store usable", async (scope, config) =>
        {
            var legacy = Path.Combine(scope, "Sakana");
            await new SqliteLauncherStore(legacy).InitializeAsync();
            WriteFile(config.DefaultDataDirectory, "existing.txt", "keep me");
            var conflict = StorageRootMigration.Prepare(config);
            TestRunner.Assert(conflict.Store.DataDirectory == legacy && conflict.MigrationError is IOException &&
                File.ReadAllText(Path.Combine(config.DefaultDataDirectory, "existing.txt")) == "keep me" &&
                !File.Exists(Path.Combine(config.DefaultDataDirectory, "Sakana.db")), "The upgrade overwrote a non-empty Games folder");
            File.Delete(Path.Combine(config.DefaultDataDirectory, "existing.txt"));
            var lockFile = WriteFile(legacy, "instances/world/game/saves/world/session.lock", "busy");
            using (var busy = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var locked = StorageRootMigration.Prepare(config);
                TestRunner.Assert(locked.Store.DataDirectory == legacy && locked.MigrationError is IOException &&
                    !File.Exists(Path.Combine(config.DefaultDataDirectory, "Sakana.db")), "The upgrade published a partial or active world");
            }
            var retried = StorageRootMigration.Prepare(config);
            TestRunner.Assert(retried.MigrationError is null && retried.Store.DataDirectory == config.DefaultDataDirectory, "Upgrade did not retry after fixing a conflict");
        });

        await CheckAsync(runner, "Concurrent startups recover interrupted staging and publish a single Games copy", async (scope, config) =>
        {
            var legacy = Path.Combine(scope, "Sakana");
            await new SqliteLauncherStore(legacy).InitializeAsync();
            WriteFile(legacy, "instances/world/game/saves/world/level.dat", "complete save");
            var stage = Path.Combine(scope, "Launcher", ".sakana-games-migration");
            WriteFile(stage, ".sakana-staging", string.Empty);
            WriteFile(stage, "data/instances/world/game/saves/world/level.dat", "partial save");
            using var start = new ManualResetEventSlim();
            Task<StorageSelection> Run() => Task.Run(() =>
            {
                start.Wait();
                return StorageRootMigration.Prepare(config);
            });
            var first = Run();
            var second = Run();
            start.Set();
            var results = await Task.WhenAll(first, second);
            TestRunner.Assert(results.All(result => result.MigrationError is null && result.Store.DataDirectory == config.DefaultDataDirectory) &&
                File.ReadAllText(Path.Combine(config.DefaultDataDirectory, "instances", "world", "game", "saves", "world", "level.dat")) == "complete save" &&
                !Directory.Exists(stage), "Concurrent launch used old data or published an interrupted copy");
        });
    }

    private static Task CheckAsync(TestRunner runner, string name, Func<string, StorageRootConfig, Task> check) =>
        runner.CheckAsync(name, async () =>
        {
            var scope = Directory.CreateTempSubdirectory("SakanaUpgrade_");
            var root = scope.FullName;
            try
            {
                await check(root, new StorageRootConfig(Path.Combine(root, "Launcher", "current"), localAppData: root));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                scope.Delete(recursive: true);
            }
        });

    private static SqliteConnection OpenDatabase(string path)
    {
        var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        database.Open();
        return database;
    }

    private static string WriteFile(string root, string path, string content)
    {
        var target = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, content);
        return target;
    }
}

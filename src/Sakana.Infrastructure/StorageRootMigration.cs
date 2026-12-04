using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Sakana.Infrastructure;

public sealed record StorageSelection(
    SqliteLauncherStore Store,
    Exception? MigrationError = null,
    Exception? CustomStorageUnavailableError = null);

public static class StorageRootMigration
{
    private const string AuroraDatabaseName = "Aurora.db";
    private const string StagingDirectoryName = ".sakana-games-migration";
    private const string StagingMarkerName = ".sakana-staging";
    private const string DatabaseName = SqliteLauncherStore.DatabaseFileName;

    // Called on a worker thread. Keep the mutex on that thread until the target has been selected.
    public static StorageSelection Prepare(
        StorageRootConfig config,
        bool useDefaultDataDirectory = false,
        CancellationToken cancellationToken = default)
    {
        if (!useDefaultDataDirectory)
        {
            if (config.TryResolveConfiguredDataDirectory(out var customRoot, out var customUnavailableError) &&
                customRoot is not null)
            {
                var database = PathsEqual(customRoot, config.LegacyAuroraDataDirectory) &&
                    File.Exists(Path.Combine(customRoot, AuroraDatabaseName)) && !File.Exists(Path.Combine(customRoot, DatabaseName))
                    ? AuroraDatabaseName : DatabaseName;
                return new(new SqliteLauncherStore(customRoot, database, usesCustomDataDirectory: true));
            }

            if (customUnavailableError is not null)
            {
                // The user explicitly chose a custom storage root that is currently offline or invalid
                // (e.g. an unplugged external drive). Fall back cleanly to DefaultDataDirectory without
                // silently triggering legacy %LOCALAPPDATA% auto-migration (which would cause split-brain data).
                return new(new SqliteLauncherStore(config.DefaultDataDirectory), CustomStorageUnavailableError: customUnavailableError);
            }
        }
        else
        {
            // Explicit fallback from an unreadable custom directory must also avoid legacy auto-migration.
            return new(new SqliteLauncherStore(config.DefaultDataDirectory));
        }

        var target = config.DefaultDataDirectory;
        var lockKey = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        using var mutex = new Mutex(false, "Sakana.GamesMigration." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockKey))));
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mutex.WaitOne(200)) break;
            }
        }
        catch (AbandonedMutexException)
        {
            // A terminated launcher left the lock and may have left an incomplete staging copy.
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Exception? targetError = null;
            try
            {
                RequireRegularPath(target, directory: true);
                if (RequireRegularPath(Path.Combine(target, DatabaseName), directory: false))
                {
                    return new(new SqliteLauncherStore(target));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                targetError = exception;
            }

            (string Root, string Database)? legacy;
            try
            {
                legacy = FindLegacyRoot(config);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (targetError is not null) throw targetError;
                return new(new SqliteLauncherStore(target), exception);
            }

            if (legacy is null)
            {
                if (targetError is not null) throw targetError;
                return new(new SqliteLauncherStore(target));
            }

            try
            {
                if (targetError is not null) throw targetError;
                Migrate(legacy.Value.Root, legacy.Value.Database, target, cancellationToken);
                return new(new SqliteLauncherStore(target));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
            {
                return new(new SqliteLauncherStore(legacy.Value.Root, legacy.Value.Database), exception);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static (string Root, string Database)? FindLegacyRoot(StorageRootConfig config)
    {
        var sakana = config.LegacySakanaDataDirectory;
        var aurora = config.LegacyAuroraDataDirectory;
        if (File.Exists(Path.Combine(sakana, DatabaseName))) return (sakana, DatabaseName);
        if (File.Exists(Path.Combine(aurora, AuroraDatabaseName))) return (aurora, AuroraDatabaseName);
        if (HasLegacyFiles(sakana)) return (sakana, DatabaseName);
        if (HasLegacyFiles(aurora)) return (aurora, AuroraDatabaseName);
        return null;
    }

    private static bool HasLegacyFiles(string path) => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path)
        .Any(item => !SkipRootEntry(Path.GetFileName(item)));

    private static void Migrate(string source, string sourceDatabaseName, string target, CancellationToken cancellationToken)
    {
        RequireRegularPath(source, directory: true);
        if (IsAtOrBelow(source, target) || IsAtOrBelow(target, source))
        {
            throw new IOException("The original data folder overlaps the new Games folder.");
        }

        var launcherDirectory = Path.GetDirectoryName(target)!;
        RequireRegularPath(launcherDirectory, directory: true);
        var stage = Path.GetFullPath(Path.Combine(launcherDirectory, StagingDirectoryName));
        if (IsAtOrBelow(source, stage) || IsAtOrBelow(stage, source))
        {
            throw new IOException("The original data folder overlaps the migration staging folder.");
        }

        EnsureEmptyTarget(target);
        Directory.CreateDirectory(launcherDirectory);
        DeleteStagingDirectory(launcherDirectory, stage);
        Directory.CreateDirectory(stage);
        var stagedData = Path.Combine(stage, "data");
        try
        {
            // The marker lets the next startup distinguish our interrupted copy from an unrelated folder.
            using (File.Create(Path.Combine(stage, StagingMarkerName))) { }
            Directory.CreateDirectory(stagedData);
            using var activityLocks = LockActiveData(source);
            CopyFiles(source, stagedData, atRoot: true, cancellationToken);

            var sourceDatabase = Path.Combine(source, sourceDatabaseName);
            var stagedDatabase = Path.Combine(stagedData, DatabaseName);
            if (RequireRegularPath(sourceDatabase, directory: false))
            {
                foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                {
                    RequireRegularPath(sourceDatabase + suffix, directory: false);
                }

                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = sourceDatabase,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 5
                }.ToString());
                connection.Open();
                // Include committed WAL data without modifying or upgrading the old database.
                SqliteLauncherStore.WriteDatabaseSnapshotAsync(connection, stagedDatabase, cancellationToken).GetAwaiter().GetResult();
                SqliteLauncherStore.RelocateMigratedPaths(stagedDatabase, source, stagedData, target);
            }
            else
            {
                // A legacy folder can have imported saves/preferences even before its first DB write.
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = stagedDatabase,
                    Pooling = false
                }.ToString());
                connection.Open();
                WindowsSecureVault.TryRestrictPathToCurrentUser(stagedDatabase);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (EnsureEmptyTarget(target)) Directory.Delete(target);
            // The staging data is on the same volume and becomes visible in a single rename.
            Directory.Move(stagedData, target);
        }
        finally
        {
            try { DeleteStagingDirectory(launcherDirectory, stage); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool EnsureEmptyTarget(string target)
    {
        if (!RequireRegularPath(target, directory: true)) return false;
        if (Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new IOException("The Games folder already contains files.");
        }

        return true;
    }

    private static void CopyFiles(string source, string target, bool atRoot, CancellationToken token)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if ((atRoot && SkipRootEntry(name)) || IsWorldSessionLock(source, name)) continue;

            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"Migration cannot copy a redirected file or directory: {entry}");
            }

            var destination = Path.Combine(target, name);
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                Directory.CreateDirectory(destination);
                if (atRoot && (name.Equals("credentials", StringComparison.OrdinalIgnoreCase) || name.Equals("logs", StringComparison.OrdinalIgnoreCase)))
                {
                    WindowsSecureVault.TryRestrictPathToCurrentUser(destination);
                }

                CopyFiles(entry, destination, atRoot: false, token);
            }
            else
            {
                // Sharing read access only rejects files already being written. It also avoids
                // inheriting the source's ACL or read-only bit on the temporary copy.
                using (var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyToAsync(output, token).GetAwaiter().GetResult();
                }

                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(entry));
            }
        }
    }

    private static IDisposable LockActiveData(string source)
    {
        var locks = new ActivityLocks();
        try
        {
            var installLocks = Path.Combine(source, "install-locks");
            if (RequireRegularPath(installLocks, directory: true))
            {
                foreach (var file in Directory.EnumerateFiles(installLocks, "*.lock"))
                {
                    locks.Acquire(file);
                }
            }

            var instances = Path.Combine(source, "instances");
            if (RequireRegularPath(instances, directory: true))
            {
                foreach (var instance in Directory.EnumerateDirectories(instances))
                {
                    var game = Path.Combine(instance, "game");
                    var saves = Path.Combine(game, "saves");
                    if (!RequireRegularPath(instance, directory: true) || !RequireRegularPath(game, directory: true) ||
                        !RequireRegularPath(saves, directory: true)) continue;
                    foreach (var world in Directory.EnumerateDirectories(saves))
                    {
                        if (RequireRegularPath(world, directory: true)) locks.Acquire(Path.Combine(world, "session.lock"));
                    }
                }
            }

            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    private static bool IsWorldSessionLock(string directory, string name) =>
        name.Equals("session.lock", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "saves", StringComparison.OrdinalIgnoreCase);

    private sealed class ActivityLocks : IDisposable
    {
        private readonly List<FileStream> _files = [];

        public void Acquire(string path)
        {
            if (RequireRegularPath(path, directory: false))
            {
                _files.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None));
            }
        }

        public void Dispose()
        {
            foreach (var file in _files) file.Dispose();
        }
    }

    private static bool SkipRootEntry(string name) =>
        name.Equals(StorageRootConfig.BootstrapFileName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("install-locks", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".sakana-migration-", StringComparison.OrdinalIgnoreCase) ||
        IsDatabaseFile(name, DatabaseName) || IsDatabaseFile(name, AuroraDatabaseName);

    private static bool IsDatabaseFile(string name, string databaseName) =>
        name.Equals(databaseName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(databaseName + "-wal", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(databaseName + "-shm", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(databaseName + "-journal", StringComparison.OrdinalIgnoreCase);

    private static void DeleteStagingDirectory(string launcherDirectory, string stage)
    {
        if (!PathsEqual(Path.GetDirectoryName(Path.GetFullPath(stage))!, launcherDirectory) ||
            !Path.GetFileName(stage).Equals(StagingDirectoryName, StringComparison.Ordinal))
        {
            throw new IOException("Invalid migration staging directory.");
        }

        if (!RequireRegularPath(stage, directory: true)) return;
        var isStagingFolder = RequireRegularPath(Path.Combine(stage, StagingMarkerName), directory: false);
        if (isStagingFolder || !Directory.EnumerateFileSystemEntries(stage).Any())
        {
            Directory.Delete(stage, recursive: isStagingFolder);
            return;
        }

        throw new IOException("The migration staging folder is already in use.");
    }

    private static bool RequireRegularPath(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            {
                throw new IOException($"Migration cannot use this file or directory: {path}");
            }

            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool IsAtOrBelow(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

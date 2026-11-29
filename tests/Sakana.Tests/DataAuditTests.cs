using Microsoft.Data.Sqlite;
using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;

namespace Sakana.Tests;

internal static class DataAuditTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Logs redact quoted CLI tokens, Java proxy passwords, OAuth codes and JSON secrets", () =>
        {
            const string input = """user activity --accessToken "cli value" -Dhttp.proxyPassword="proxy value" https://example.com/?code=authcode {"refreshToken":"escaped\"value"} eyJhbGciOiJkaXIifQ..YQ.Yg.Yw""";
            var result = SensitiveDataRedactor.Redact(input);
            TestRunner.Assert(result.StartsWith("user activity", StringComparison.Ordinal) &&
                !new[] { "cli value", "proxy value", "authcode", "escaped", "eyJ" }.Any(result.Contains),
                "A sensitive value survived redaction");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("ZIP metadata is bounded by bytes actually read", () =>
        {
            using var valid = new MemoryStream([1, 2, 3]);
            using var metadata = ArchiveMetadataReader.Read(valid, 3);
            TestRunner.Assert(metadata.ToArray().SequenceEqual(new byte[] { 1, 2, 3 }), "Valid metadata was rejected");
            using var oversized = new MemoryStream([1, 2, 3, 4]);
            var rejected = false;
            try { using var _ = ArchiveMetadataReader.Read(oversized, 3); }
            catch (InvalidDataException) { rejected = true; }
            TestRunner.Assert(rejected, "Oversized metadata was accepted");
            return Task.CompletedTask;
        });

        var temporary = Directory.CreateTempSubdirectory("SakanaAudit_");
        var oldLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", temporary.FullName);
        try
        {
            await runner.CheckAsync("Invalid or unavailable configured roots preserve the bootstrap and fall back", async () =>
            {
                var bootstrap = StorageRootConfig.GetBootstrapConfigPath();
                Directory.CreateDirectory(Path.GetDirectoryName(bootstrap)!);
                var invalidLocations = new List<string> { "relative-path", Path.GetPathRoot(temporary.FullName)! };
                if (OperatingSystem.IsWindows())
                {
                    invalidLocations.Add(@"\\example.invalid\share\Sakana");
                    invalidLocations.Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                    var unavailableDrive = Enumerable.Range('D', 'Z' - 'D' + 1)
                        .Select(letter => $"{(char)letter}:\\")
                        .FirstOrDefault(root => !Directory.Exists(root));
                    if (unavailableDrive is not null)
                    {
                        invalidLocations.Add(Path.Combine(unavailableDrive, "Sakana"));
                    }
                }

                foreach (var location in invalidLocations)
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new { CustomDataDirectory = location });
                    await File.WriteAllTextAsync(bootstrap, payload);
                    TestRunner.Assert(StorageRootConfig.TryGetConfiguredDataDirectory() is null &&
                        new SqliteLauncherStore().DataDirectory == StorageRootConfig.GetDefaultDataDirectory() &&
                        await File.ReadAllTextAsync(bootstrap) == payload, "Invalid storage configuration did not fall back");
                }

                StorageRootConfig.SetCustomDataDirectory(null);
            });

            await runner.CheckAsync("WAL snapshot is independent and keeps current settings and redacted instance state", async () =>
            {
                var store = new SqliteLauncherStore();
                await store.InitializeAsync();
                TestRunner.Assert((await store.GetSettingsAsync()).Theme == ThemePreference.System,
                    "New data directories should follow the Windows theme by default");
                await Task.WhenAll(
                    Task.Run(() => store.UpdateSettingsAsync(s => s with { Theme = ThemePreference.Light })),
                    Task.Run(() => store.UpdateSettingsAsync(s => s with { MaxConcurrentDownloads = 11 })));
                var profile = new InstanceProfile(Guid.NewGuid(), "Audit test instance", "1.21.4",
                    InstanceProfileState.Failed, DateTimeOffset.UtcNow);
                TestRunner.Assert(await store.TryCreateProfileAsync(profile), "Test profile was not saved");
                await store.SetProfileStateAsync(profile.Id, InstanceProfileState.Failed, "--accessToken \"test token\"");

                var source = Path.Combine(store.DataDirectory, "Sakana.db");
                var target = Path.Combine(temporary.FullName, "backup.sqlite");
                await using var connection = new SqliteConnection($"Data Source={source};Pooling=False");
                await connection.OpenAsync();
                await using var corruptEnum = connection.CreateCommand();
                corruptEnum.CommandText = "UPDATE InstanceProfiles SET State = 'UnknownState', LoaderType = 'UnknownLoader';";
                await corruptEnum.ExecuteNonQueryAsync();
                await store.BackupDatabaseToAsync(target);
                TestRunner.Assert(!File.Exists(target + "-wal") && !File.Exists(target + "-shm"),
                    "Snapshot should not depend on source sidecars");
                await using var backup = new SqliteConnection($"Data Source={target};Mode=ReadOnly;Pooling=False");
                await backup.OpenAsync();
                await using var command = backup.CreateCommand();
                command.CommandText = "SELECT LastError FROM InstanceProfiles;";
                var lastError = (string?)await command.ExecuteScalarAsync();
                TestRunner.Assert(lastError == "--accessToken [redacted]", "LastError was copied without redaction");
                var settings = await store.GetSettingsAsync();
                TestRunner.Assert(settings.Theme == ThemePreference.Light && settings.MaxConcurrentDownloads == 11,
                    "A concurrent settings update was lost");
                var restored = (await store.ListProfilesAsync()).Single();
                TestRunner.Assert(restored.State == InstanceProfileState.Failed, "Unknown profile state made the instance unreadable");
            });

            await runner.CheckAsync("Vault rejects out-of-bounds encrypted files and keeps one key across writers", async () =>
            {
                if (!OperatingSystem.IsWindows()) return;

                var key = $"SakanaLauncher:AuditTests:{Guid.NewGuid():N}";
                var vaultPath = Path.Combine(temporary.FullName, "vault");
                try
                {
                    var first = new WindowsSecureVault(vaultPath, "first", "Sakana test", key);
                    var second = new WindowsSecureVault(vaultPath, "second", "Sakana test", key);
                    await Task.WhenAll(Task.Run(() => first.WriteAsync("first")), Task.Run(() => second.WriteAsync("second")));
                    TestRunner.Assert(await first.ReadAsync() == "first" && await second.ReadAsync() == "second",
                        "Concurrent initialization did not share one persistent vault key");

                    using (var oversized = File.Create(first.FilePath)) { oversized.SetLength(4 * 1024 * 1024 + 1); }
                    var rejected = false;
                    try { await first.ReadAsync(); }
                    catch (InvalidDataException) { rejected = true; }
                    TestRunner.Assert(rejected, "Vault read accepted an oversized encrypted file");
                }
                finally
                {
                    WindowsSecureVault.TryDeleteCredentialManagerKey(key);
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", oldLocalAppData);
            SqliteConnection.ClearAllPools();
            temporary.Delete(recursive: true);
        }
    }
}

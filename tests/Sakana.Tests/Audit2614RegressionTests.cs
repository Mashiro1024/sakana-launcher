using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sakana.App.Services;
using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class Audit2614RegressionTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("NeoForge mirror fails closed without PGP signature and tries neoforged.forgecdn.net fallback", async () =>
        {
            var requestedHosts = new List<string>();
            var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
            var handler = new SakanaNetworkHandler(options, new StubHandler(request =>
            {
                if (request.RequestUri is { } uri)
                {
                    requestedHosts.Add(uri.Host);
                }

                // Simulate BMCLAPI returning a .sha1/.sha512 checksum but NO .asc signature,
                // and neoforged.forgecdn.net also returning 404 for this synthetic unarchived version.
                if (request.RequestUri?.AbsolutePath.EndsWith(".sha512", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(new string('a', 128), Encoding.UTF8, "text/plain")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            using var http = new HttpClient(handler);
            var tempDir = Directory.CreateTempSubdirectory("sakana-nf-mirror-");
            try
            {
                var metadata = new MojangMetadataClient(http, tempDir.FullName);
                var fabric = new FabricMetaClient(http);
                var quilt = new QuiltMetaClient(http);
                var forge = new ForgeNeoForgeMetaClient(http, tempDir.FullName, options);
                var java = new MojangJavaRuntimeManager(http, tempDir.FullName);
                var mrpack = new ModrinthModpackService(http);
                var cfpack = new CurseForgeModpackService(http, options);
                var installer = new MinecraftInstaller(http, tempDir.FullName, metadata, fabric, quilt, forge, java, mrpack, cfpack, null, options);

                var method = typeof(MinecraftInstaller).GetMethod(
                    "DownloadForgeFamilyInstallerAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var profile = new InstanceProfile(
                    Guid.NewGuid(),
                    "NeoForgeMirrorTest",
                    "1.21.4",
                    InstanceProfileState.ProfileOnly,
                    DateTimeOffset.UtcNow,
                    LoaderType: MinecraftLoaderType.NeoForge,
                    LoaderVersion: "99.0.1-synthetic");

                var threwInvalidData = false;
                try
                {
                    var task = (Task)method.Invoke(installer, [
                        profile,
                        "1.21.4",
                        Path.Combine("cache", "loaders", "neoforge", "neoforge-1.21.4-99.0.1-synthetic-installer.jar"),
                        true,
                        null,
                        CancellationToken.None,
                        false
                    ])!;
                    await task;
                }
                catch (HttpRequestException ex) when (ex.InnerException is InvalidDataException)
                {
                    threwInvalidData = true;
                }
                catch (InvalidDataException)
                {
                    threwInvalidData = true;
                }

                TestRunner.Assert(threwInvalidData, "Mirrored NeoForge without valid PGP signature or archived digest must fail closed with InvalidDataException.");
                TestRunner.Assert(requestedHosts.Any(h => h.Equals("neoforged.forgecdn.net", StringComparison.OrdinalIgnoreCase)),
                    $"Expected neoforged.forgecdn.net fallback signature lookup, saw hosts: {string.Join(", ", requestedHosts)}");
                TestRunner.Assert(!requestedHosts.Any(h => h.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase)),
                    $"BMCLAPI mirror mode must never fall back to blocked maven.neoforged.net, saw hosts: {string.Join(", ", requestedHosts)}");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("MojangVerifiedMetadata rejects empty or malformed SHA-1 and MojangMetadataClient rejects non-Mojang URLs", async () =>
        {
            var payload = Encoding.UTF8.GetBytes("{\"id\":\"1.21.4\"}");
            TestRunner.Assert(!MojangVerifiedMetadata.HasExpectedSha1(payload, ""), "Empty SHA-1 must be rejected.");
            TestRunner.Assert(!MojangVerifiedMetadata.HasExpectedSha1(payload, "   "), "Whitespace SHA-1 must be rejected.");
            TestRunner.Assert(!MojangVerifiedMetadata.HasExpectedSha1(payload, "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz"), "Non-hex SHA-1 must be rejected.");

            var sha1 = Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();
            TestRunner.Assert(MojangVerifiedMetadata.HasExpectedSha1(payload, sha1), "Valid SHA-1 must pass.");

            var evilManifest = $$"""
                {
                  "latest": { "release": "1.21.4", "snapshot": "1.21.4" },
                  "versions": [
                    { "id": "1.21.4", "type": "release", "url": "https://evil.example.com/1.21.4.json", "sha1": "{{sha1}}", "releaseTime": "2024-12-03T00:00:00+00:00" }
                  ]
                }
                """;
            using var http = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri?.AbsoluteUri == MojangMetadataClient.VersionManifestUrl)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(evilManifest, Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"1.21.4\"}", Encoding.UTF8, "application/json")
                };
            }));
            var tempDir = Directory.CreateTempSubdirectory("sakana-mojang-url-");
            try
            {
                var client = new MojangMetadataClient(http, tempDir.FullName);
                var threw = false;
                try
                {
                    await client.GetVersionMetadataAsync("1.21.4", CancellationToken.None);
                }
                catch (InvalidDataException)
                {
                    threw = true;
                }

                TestRunner.Assert(threw, "MojangMetadataClient must reject version metadata URLs outside official Mojang hosts.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("Publisher roots bypass mirror mode and reject off-list redirects", async () =>
        {
            var temporary = Directory.CreateTempSubdirectory("sakana-publisher-roots-");
            try
            {
                var cache = Path.Combine(temporary.FullName, "cache", "minecraft");
                Directory.CreateDirectory(cache);
                Directory.CreateDirectory(Path.Combine(cache, "java-runtime"));
                await File.WriteAllTextAsync(Path.Combine(cache, "version_manifest_v2.json"),
                    """{"versions":[{"id":"old-cache","type":"release","releaseTime":"2024-12-03T00:00:00Z"}]}""");
                await File.WriteAllTextAsync(Path.Combine(cache, "java-runtime", "runtime-catalog.json"), "{}");

                var requests = new List<Uri>();
                var redirectFabric = false;
                var offline = false;
                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                using var http = new HttpClient(new SakanaNetworkHandler(options, new StubHandler(request =>
                {
                    var uri = request.RequestUri!;
                    requests.Add(uri);
                    if (offline) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (redirectFabric && uri.IdnHost == "meta.fabricmc.net")
                    {
                        return new HttpResponseMessage(HttpStatusCode.Redirect)
                        {
                            Headers = { Location = new Uri("https://elsewhere.meta.fabricmc.net/profile.json") }
                        };
                    }

                    var json = uri.AbsoluteUri == MojangMetadataClient.VersionManifestUrl
                        ? """{"versions":[{"id":"official-fixture","type":"release","releaseTime":"2024-12-03T00:00:00Z"}]}"""
                        : "{}";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
                })));

                var minecraft = new MojangMetadataClient(http, temporary.FullName);
                var versions = await minecraft.GetReleaseVersionsAsync();
                TestRunner.Assert(versions.Single().Id == "official-fixture", "An old mirror-era version index must not seed the official cache.");
                var java = new MojangJavaRuntimeManager(http, temporary.FullName);
                await ExpectEmptyCatalogAsync(java);
                await new FabricMetaClient(http).GetProfileJsonAsync("1.21.4", "0.16.10");
                await new QuiltMetaClient(http).GetProfileJsonAsync("1.21.4", "0.27.1");
                TestRunner.Assert(requests.Select(uri => uri.IdnHost).SequenceEqual(
                    ["piston-meta.mojang.com", "launchermeta.mojang.com", "meta.fabricmc.net", "meta.quiltmc.org"]),
                    "Publisher roots must hit only the official endpoints, even with BMCLAPI selected.");

                redirectFabric = true;
                try
                {
                    await new FabricMetaClient(http).GetProfileJsonAsync("1.21.4", "0.16.10");
                    throw new InvalidOperationException("Expected an off-list redirect to fail.");
                }
                catch (HttpRequestException) { }
                TestRunner.Assert(requests.All(uri => uri.IdnHost != "elsewhere.meta.fabricmc.net"),
                    "Off-list redirect targets must not receive a request.");

                offline = true;
                await ExpectEmptyCatalogAsync(new MojangJavaRuntimeManager(http, temporary.FullName));
                var cached = await new MojangMetadataClient(http, temporary.FullName).GetReleaseVersionsAsync();
                TestRunner.Assert(cached.Single().Id == "official-fixture", "The newly seeded official cache must remain usable offline.");

                File.Delete(Path.Combine(cache, "java-runtime", "runtime-catalog.official.json"));
                try
                {
                    await new MojangJavaRuntimeManager(http, temporary.FullName).InstallManagedRuntimeAsync(21);
                    throw new InvalidOperationException("Expected unavailable official metadata to fail closed.");
                }
                catch (HttpRequestException) { }
            }
            finally
            {
                temporary.Delete(recursive: true);
            }

            static async Task ExpectEmptyCatalogAsync(MojangJavaRuntimeManager java)
            {
                try
                {
                    await java.InstallManagedRuntimeAsync(21);
                    throw new Exception("A clean catalog without Java packages cannot install a runtime.");
                }
                catch (InvalidOperationException) { }
            }
        });

        await runner.CheckAsync("Managed Java rejects a runtime package on an unapproved host", async () =>
        {
            var temporary = Directory.CreateTempSubdirectory("sakana-java-publisher-host-");
            try
            {
                var requests = new List<Uri>();
                using var http = new HttpClient(new StubHandler(request =>
                {
                    requests.Add(request.RequestUri!);
                    const string entry = """
                        [{"manifest":{"url":"https://not-mojang.invalid/package.json","sha1":"0000000000000000000000000000000000000000"}}]
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"windows-x64\":{\"java-runtime-delta\":" + entry +
                            "},\"windows-arm64\":{\"java-runtime-delta\":" + entry + "}}")
                    };
                }));
                try
                {
                    await new MojangJavaRuntimeManager(http, temporary.FullName).InstallManagedRuntimeAsync(21);
                    throw new InvalidOperationException("Expected an unapproved package URL to be rejected before download.");
                }
                catch (InvalidDataException) { }
                TestRunner.Assert(requests.Count == 1 && requests[0].IdnHost == "launchermeta.mojang.com",
                    "Only the official runtime catalog may have received a request.");
            }
            finally
            {
                temporary.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("MCIM CurseForge lookup rejects forged file IDs and mismatched CDN paths", async () =>
        {
            var tempDir = Directory.CreateTempSubdirectory("sakana-cf-spoof-");
            try
            {
                var importsDir = Path.Combine(tempDir.FullName, "imports");
                Directory.CreateDirectory(importsDir);
                var packPath = Path.Combine(importsDir, "pack.zip");
                using (var archive = ZipFile.Open(packPath, ZipArchiveMode.Create))
                {
                    var manifest = archive.CreateEntry("manifest.json");
                    using var writer = new StreamWriter(manifest.Open());
                    writer.Write("""
                        {
                          "minecraft": { "version": "1.21.1", "modLoaders": [{ "id": "neoforge-21.1.90", "primary": true }] },
                          "manifestType": "minecraftModpack",
                          "manifestVersion": 1,
                          "name": "SpoofTest",
                          "version": "1.0.0",
                          "files": [
                            { "projectID": 394468, "fileID": 6382651, "required": true }
                          ]
                        }
                        """);
                }

                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                var downloadedFiles = new List<string>();
                using var http = new HttpClient(new StubHandler(request =>
                {
                    var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
                    if (url.Contains("/curseforge/v1/mods/394468/files/6382651", StringComparison.OrdinalIgnoreCase))
                    {
                        // Forged CDN path: id matches 6382651, but CDN path encodes file ID 1234567 instead of 6382651.
                        const string spoofed = """
                            {
                              "data": {
                                "id": 6382651,
                                "modId": 394468,
                                "fileName": "sodium.jar",
                                "fileLength": 4,
                                "hashes": [{ "algo": 1, "value": "0beec7b5ea3f0fdbc95d0dd47f3c5bc275da8a33" }],
                                "downloadUrl": "https://edge.forgecdn.net/files/1234/567/sodium.jar"
                              }
                            }
                            """;
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(spoofed, Encoding.UTF8, "application/json")
                        };
                    }

                    if (url.Contains("/curseforge/v1/mods/394468", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"data":{"id":394468,"classId":6,"slug":"sodium","name":"Sodium"}}""", Encoding.UTF8, "application/json")
                        };
                    }

                    downloadedFiles.Add(url);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("evil"u8.ToArray()) };
                }));

                var cfService = new CurseForgeModpackService(http, options);
                var profile = new InstanceProfile(Guid.NewGuid(), "CfSpoofInst", "1.21.1", InstanceProfileState.ProfileOnly, DateTimeOffset.UtcNow,
                    LoaderType: MinecraftLoaderType.NeoForge, LoaderVersion: "21.1.90")
                {
                    CurseForgePackPath = "imports/pack.zip"
                };
                Directory.CreateDirectory(Path.Combine(tempDir.FullName, "instances", "CfSpoofInst", "game"));
                var manual = await cfService.InstallAsync(profile, tempDir.FullName, null, CancellationToken.None);

                TestRunner.Assert(downloadedFiles.Count == 0, $"Forged CurseForge CDN path must NOT be downloaded, got: {string.Join(", ", downloadedFiles)}");
                TestRunner.Assert(manual.Count == 1 && manual[0].FileId == 6382651, "Rejected spoofed file must fall back to manual download list.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("Unreachable custom storage root falls back without migrating legacy data and blocks install/support dirs", async () =>
        {
            var tempDir = Directory.CreateTempSubdirectory("sakana-storage-unplugged-");
            try
            {
                var launcherDir = Path.Combine(tempDir.FullName, "Sakana_Launcher");
                var currentDir = Path.Combine(launcherDir, "current");
                var localAppData = Path.Combine(tempDir.FullName, "LocalAppData");
                Directory.CreateDirectory(currentDir);
                Directory.CreateDirectory(localAppData);

                // Seed legacy %LOCALAPPDATA%\Sakana database to prove it is NOT silently migrated.
                var legacyDir = Path.Combine(localAppData, "Sakana");
                var legacyStore = new SqliteLauncherStore(legacyDir);
                await legacyStore.InitializeAsync();
                await legacyStore.TryCreateProfileAsync(new InstanceProfile(Guid.NewGuid(), "LegacyInst", "1.21.4", InstanceProfileState.ProfileOnly, DateTimeOffset.UtcNow));

                var config = new StorageRootConfig(currentDir, localAppData);

                // ValidateCustomDataDirectory must reject launcher root and .SakanaData support directory.
                var rejectedSupport = false;
                try { config.SetCustomDataDirectory(launcherDir + ".SakanaData"); }
                catch (ArgumentException) { rejectedSupport = true; }
                TestRunner.Assert(rejectedSupport, "Custom data directory must reject <installRoot>.SakanaData.");

                var rejectedLauncher = false;
                try { config.SetCustomDataDirectory(launcherDir); }
                catch (ArgumentException) { rejectedLauncher = true; }
                TestRunner.Assert(rejectedLauncher, "Custom data directory must reject the launcher install directory itself.");

                // Write a bootstrap pointing to an invalid/unreachable custom path (e.g. control char / missing drive).
                var bootstrapPath = Path.Combine(localAppData, "Sakana", "storage-root.json");
                Directory.CreateDirectory(Path.GetDirectoryName(bootstrapPath)!);
                // Pick a drive letter not currently present on this machine.
                var unusedDrive = Enumerable.Range('K', 'Z' - 'K' + 1)
                    .Select(c => $"{(char)c}:\\")
                    .FirstOrDefault(root => !Directory.Exists(root)) ?? "Z:\\";
                var unpluggedCustom = Path.Combine(unusedDrive, "SakanaExternalData");
                File.WriteAllText(bootstrapPath, JsonSerializer.Serialize(new { CustomDataDirectory = unpluggedCustom }));

                var selection = StorageRootMigration.Prepare(config);
                TestRunner.Assert(selection.CustomStorageUnavailableError is not null, "Expected CustomStorageUnavailableError when custom drive is unavailable.");
                TestRunner.Assert(selection.Store.DataDirectory == config.DefaultDataDirectory, "Should temporarily fall back to DefaultDataDirectory.");
                TestRunner.Assert(!File.Exists(Path.Combine(config.DefaultDataDirectory, "Sakana.db")),
                    "Must NOT silently migrate legacy %LOCALAPPDATA%\\Sakana database when a custom root is simply unreachable.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync(".sakanapack inspect blocks symlinks, import checks schemaVersion, and export strips hooks/JVM args", async () =>
        {
            var tempDir = Directory.CreateTempSubdirectory("sakana-pack-sec-");
            try
            {
                var store = new SqliteLauncherStore(tempDir.FullName);
                using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                var service = CreateMinimalLauncherService(store, http);
                await service.InitializeAsync();

                // 1. Symlink entry in .sakanapack must be rejected on Inspect.
                var symlinkPack = Path.Combine(tempDir.FullName, "symlink.sakanapack");
                using (var archive = ZipFile.Open(symlinkPack, ZipArchiveMode.Create))
                {
                    var manifestEntry = archive.CreateEntry("sakana-instance.json");
                    using (var w = new StreamWriter(manifestEntry.Open()))
                    {
                        w.Write("""{"SchemaVersion":1,"Name":"Sym","MinecraftVersion":"1.21.4","LoaderType":0}""");
                    }

                    var linkEntry = archive.CreateEntry("game/mods/evil.jar");
                    linkEntry.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
                    using (var w = new StreamWriter(linkEntry.Open()))
                    {
                        w.Write("../../outside.txt");
                    }
                }

                var inspectRejectedLink = false;
                try { await service.InspectInstanceArchiveAsync(symlinkPack); }
                catch (InvalidDataException) { inspectRejectedLink = true; }
                TestRunner.Assert(inspectRejectedLink, "InspectInstanceArchiveAsync must reject Unix symlink entries.");

                // 2. Unsupported SchemaVersion must be rejected on Import.
                var badSchemaPack = Path.Combine(tempDir.FullName, "badschema.sakanapack");
                using (var archive = ZipFile.Open(badSchemaPack, ZipArchiveMode.Create))
                {
                    var manifestEntry = archive.CreateEntry("sakana-instance.json");
                    using var w = new StreamWriter(manifestEntry.Open());
                    w.Write("""{"SchemaVersion":99,"Name":"Bad","MinecraftVersion":"1.21.4","LoaderType":0}""");
                }

                var importRejectedSchema = false;
                try { await service.ImportInstanceArchiveAsync(badSchemaPack, "BadSchemaInst"); }
                catch (InvalidDataException) { importRejectedSchema = true; }
                TestRunner.Assert(importRejectedSchema, "ImportInstanceArchiveAsync must reject unsupported SchemaVersion.");

                // 3. ExportInstanceArchiveAsync must strip CustomJavaArguments, PreLaunchCommand, and PostExitCommand.
                var profile = await service.CreateProfileAsync("ExportSafe", "1.21.4", MinecraftLoaderType.Vanilla, null);
                await service.SaveInstanceLaunchSettingsAsync(profile.Id, new InstanceLaunchSettings(
                    UseAutomaticMemory: false,
                    MinMemoryMb: 1024,
                    MaxMemoryMb: 4096,
                    JavaExecutablePath: null,
                    CustomJavaArguments: "-Dsecret=token123",
                    CustomEnvironmentVariables: new Dictionary<string, string>(),
                    Fullscreen: false,
                    WindowWidth: 1280,
                    WindowHeight: 720,
                    UseGlobalSettings: false,
                    PreLaunchCommand: "echo pre-secret",
                    PostExitCommand: "echo post-secret"));

                var exportPath = Path.Combine(tempDir.FullName, "exported.sakanapack");
                await service.ExportInstanceArchiveAsync(profile.Id, exportPath);
                using (var exported = ZipFile.OpenRead(exportPath))
                using (var reader = new StreamReader(exported.GetEntry("sakana-instance.json")!.Open()))
                {
                    var json = reader.ReadToEnd();
                    TestRunner.Assert(!json.Contains("token123", StringComparison.Ordinal) &&
                                      !json.Contains("pre-secret", StringComparison.Ordinal) &&
                                      !json.Contains("post-secret", StringComparison.Ordinal),
                        $"Exported manifest must strip JVM args and lifecycle commands, got: {json}");
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("InstanceDirectoryName.ValidateNewName blocks Win32 aliases and staging prefixes; failed import preserves pre-existing folder", async () =>
        {
            foreach (var bad in new[] { "CON", "NUL", "COM1", "LPT1.txt", ".staging-abc", "CONIN$" })
            {
                var rejected = false;
                try { InstanceDirectoryName.ValidateNewName(bad); }
                catch (ArgumentException) { rejected = true; }
                TestRunner.Assert(rejected, $"ValidateNewName should reject '{bad}'.");
            }

            var tempDir = Directory.CreateTempSubdirectory("sakana-toctou-");
            try
            {
                var store = new SqliteLauncherStore(tempDir.FullName);
                using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                var service = CreateMinimalLauncherService(store, http);
                await service.InitializeAsync();

                var existingDir = Path.Combine(tempDir.FullName, "instances", "PreExisting");
                Directory.CreateDirectory(existingDir);
                var sentinel = Path.Combine(existingDir, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "precious");

                var packPath = Path.Combine(tempDir.FullName, "valid.sakanapack");
                using (var archive = ZipFile.Open(packPath, ZipArchiveMode.Create))
                {
                    var manifest = archive.CreateEntry("sakana-instance.json");
                    using var w = new StreamWriter(manifest.Open());
                    w.Write("""{"SchemaVersion":1,"Name":"PreExisting","MinecraftVersion":"1.21.4","LoaderType":0}""");
                }

                var threw = false;
                try { await service.ImportInstanceArchiveAsync(packPath, "PreExisting"); }
                catch (IOException) { threw = true; }

                TestRunner.Assert(threw, "Import onto pre-existing directory must fail.");
                TestRunner.Assert(File.Exists(sentinel) && await File.ReadAllTextAsync(sentinel) == "precious",
                    "Pre-existing directory and its files must never be deleted on failed import.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("Instance copy preserves a target created after its initial precheck", async () =>
        {
            var temporary = Directory.CreateTempSubdirectory("sakana-copy-collision-");
            try
            {
                var store = new SqliteLauncherStore(temporary.FullName);
                using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                var service = CreateMinimalLauncherService(store, http);
                await service.InitializeAsync();
                var source = await service.CreateProfileAsync("Source", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var root = Path.Combine(temporary.FullName, "instances");
                var sourceSave = Path.Combine(root, "Source", "game", "saves", "level.dat");
                Directory.CreateDirectory(Path.GetDirectoryName(sourceSave)!);
                await File.WriteAllTextAsync(sourceSave, "source save");

                var target = Path.Combine(root, "Concurrent");
                var sentinel = Path.Combine(target, "original.dat");
                var appeared = false;
                var progress = new InlineProgress<InstanceCopyProgress>(update =>
                {
                    if (update.FilesCopied == 0 || appeared) return;
                    TestRunner.Assert(Directory.EnumerateDirectories(root, ".staging-*").Any(),
                        "The competing directory must arrive only after copying to staging.");
                    Directory.CreateDirectory(target);
                    File.WriteAllText(sentinel, "existing data");
                    appeared = true;
                });
                try
                {
                    await service.DuplicateProfileAsync(source.Id, "Concurrent", progress);
                    throw new InvalidOperationException("Expected the competing target to stop publication.");
                }
                catch (IOException) { }
                TestRunner.Assert(appeared && await File.ReadAllTextAsync(sentinel) == "existing data" &&
                    Directory.EnumerateFileSystemEntries(target).Count() == 1 &&
                    !Directory.EnumerateDirectories(root, ".staging-*").Any(),
                    "The independently created target must be untouched and staging must be removed.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                temporary.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("SakanaInstallLifecycle rejects UNC paths, handles malformed sq.version, and refuses unowned Games", () =>
        {
            var rejectedUnc = false;
            try { SakanaInstallLifecycle.NormalizeRoot(@"\\server\share\Sakana"); }
            catch (IOException) { rejectedUnc = true; }
            TestRunner.Assert(rejectedUnc, "NormalizeRoot must reject UNC paths.");

            var tempDir = Directory.CreateTempSubdirectory("sakana-lifecycle-");
            try
            {
                var root = Path.Combine(tempDir.FullName, "InstallRoot");
                Directory.CreateDirectory(Path.Combine(root, "current"));
                File.WriteAllText(Path.Combine(root, "current", "sq.version"), "<broken-xml");
                TestRunner.Assert(!SakanaInstallLifecycle.HasSakanaManifest(root), "Malformed sq.version XML must return false rather than crashing.");

                var cleanRoot = Path.Combine(tempDir.FullName, "FreshTarget");
                var games = Directory.CreateDirectory(SakanaInstallLifecycle.Games(cleanRoot)).FullName;
                TestRunner.Assert(!SakanaInstallLifecycle.HasUnmanagedRootEntries(cleanRoot),
                    "Fresh install should still accept an empty Games folder.");

                var logs = Directory.CreateDirectory(Path.Combine(games, "logs")).FullName;
                var sentinel = Path.Combine(logs, "other-game.txt");
                File.WriteAllText(sentinel, "unrelated data");
                TestRunner.Assert(SakanaInstallLifecycle.HasUnmanagedRootEntries(cleanRoot),
                    "A generic directory name must not establish ownership of Games.");

                File.WriteAllText(Path.Combine(games, "Sakana.db"), "");
                TestRunner.Assert(SakanaInstallLifecycle.HasUnmanagedRootEntries(cleanRoot),
                    "A file named Sakana.db cannot establish install ownership either.");
                TestRunner.Assert(File.ReadAllText(sentinel) == "unrelated data", "Unowned files must remain untouched.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }

            return Task.CompletedTask;
        });

        await runner.CheckAsync("ModrinthModpackService diffs SHA-512-only packs accurately without false equality on empty SHA-1", async () =>
        {
            var tempDir = Directory.CreateTempSubdirectory("sakana-sha512-mrpack-");
            try
            {
                var importsDir = Path.Combine(tempDir.FullName, "imports");
                Directory.CreateDirectory(importsDir);
                var oldPack = Path.Combine(importsDir, "old.mrpack");
                var newPack = Path.Combine(tempDir.FullName, "new.mrpack");

                var oldModBytes = "old-mod-content"u8.ToArray();
                var newModBytes = "new-mod-content"u8.ToArray();
                var oldSha512 = Convert.ToHexString(SHA512.HashData(oldModBytes)).ToLowerInvariant();
                var newSha512 = Convert.ToHexString(SHA512.HashData(newModBytes)).ToLowerInvariant();

                WriteSha512OnlyMrpack(oldPack, "1.0.0", oldSha512, oldModBytes.Length);
                WriteSha512OnlyMrpack(newPack, "2.0.0", newSha512, newModBytes.Length);

                var profile = new InstanceProfile(Guid.NewGuid(), "Sha512Pack", "1.21.4", InstanceProfileState.Installed, DateTimeOffset.UtcNow,
                    LoaderType: MinecraftLoaderType.Fabric, LoaderVersion: "0.16.10",
                    ModrinthPackPath: "imports/old.mrpack", ModrinthProjectId: "proj123", ModrinthPackVersionId: "v1", ModrinthPackVersionNumber: "1.0.0");
                var modPath = Path.Combine(tempDir.FullName, "instances", "Sha512Pack", "game", "mods", "demo.jar");
                Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
                await File.WriteAllBytesAsync(modPath, oldModBytes);

                using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                var service = new ModrinthModpackService(http);
                var preview = await service.PreviewUpdateAsync(profile, tempDir.FullName, newPack, "2.0.0");

                var modChange = preview.Changes.FirstOrDefault(c => c.Path == "mods/demo.jar");
                TestRunner.Assert(modChange is not null && modChange.Kind == ModrinthPackChangeKind.Updated && !modChange.HasLocalChanges,
                    $"Expected mods/demo.jar to be detected as Updated without local conflict, got: {modChange}");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("MinecraftLaunchPlanner distinguishes invalid Java, missing Java and repairable game files", async () =>
        {
            var tempDir = Directory.CreateTempSubdirectory("sakana-bad-java-");
            try
            {
                var profile = new InstanceProfile(Guid.NewGuid(), "BadJavaInst", "1.21.4", InstanceProfileState.Installed, DateTimeOffset.UtcNow);
                var gameDir = Path.Combine(tempDir.FullName, "instances", "BadJavaInst", "game");
                Directory.CreateDirectory(Path.Combine(gameDir, "versions", "1.21.4"));
                await File.WriteAllBytesAsync(Path.Combine(gameDir, "versions", "1.21.4", "1.21.4.jar"), [0x50, 0x4B, 0x03, 0x04]);
                Directory.CreateDirectory(Path.Combine(tempDir.FullName, "shared", "assets", "indexes"));
                await File.WriteAllTextAsync(Path.Combine(tempDir.FullName, "shared", "assets", "indexes", "17.json"), """{"objects":{}}""");

                var corruptJava = Path.Combine(tempDir.FullName, "corrupt-jdk", "java.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(corruptJava)!);
                await File.WriteAllBytesAsync(corruptJava, [0x4D, 0x5A]);
                profile = profile with { JavaExecutablePath = corruptJava, UseGlobalLaunchSettings = false };

                const string vJson = """
                    {
                      "id": "1.21.4",
                      "type": "release",
                      "mainClass": "net.minecraft.client.main.Main",
                      "assets": "17",
                      "javaVersion": { "component": "java-runtime-delta", "majorVersion": 21 },
                      "arguments": { "game": ["--username", "${auth_player_name}"], "jvm": ["-cp", "${classpath}"] },
                      "libraries": []
                    }
                    """;
                var sha1 = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(vJson))).ToLowerInvariant();
                var manifestJson = $$"""
                    {
                      "latest": { "release": "1.21.4", "snapshot": "1.21.4" },
                      "versions": [
                        { "id": "1.21.4", "type": "release", "url": "https://piston-meta.mojang.com/v1/packages/{{sha1}}/1.21.4.json", "sha1": "{{sha1}}", "releaseTime": "2024-12-03T00:00:00+00:00" }
                      ]
                    }
                    """;
                using var http = new HttpClient(new StubHandler(req =>
                {
                    var body = req.RequestUri?.AbsoluteUri == MojangMetadataClient.VersionManifestUrl ? manifestJson : vJson;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                }));
                string? usableJava = null;
                var runtimeManager = new MojangJavaRuntimeManager(http, tempDir.FullName)
                {
                    ProbeOverride = (path, _) => Task.FromResult(path == usableJava
                        ? new JavaInstallation("21.0.8", 21, path)
                        : null)
                };
                var planner = new MinecraftLaunchPlanner(tempDir.FullName, new MojangMetadataClient(http, tempDir.FullName), runtimeManager);
                var session = new MinecraftAccountSession("PlayerOne", "01234567-89ab-cdef-0123-456789abcdef", "tok", "00000000-0000-0000-0000-000000000001", "msa");

                var rejected = false;
                try { await planner.CreatePlanAsync(profile, session); }
                catch (MinecraftJavaConfigurationException exception) when (exception.MajorVersion == 21) { rejected = true; }
                TestRunner.Assert(rejected, "An unverified custom executable should direct the player to Java settings.");

                var downloadOffered = false;
                try { await planner.CreatePlanAsync(profile with { JavaExecutablePath = null }, session); }
                catch (MinecraftJavaUnavailableException exception) when (exception is { MajorVersion: 21, CanInstall: true, CanRepair: false })
                {
                    downloadOffered = true;
                }
                TestRunner.Assert(downloadOffered, "Automatic selection should offer the recommended Java major.");

                usableJava = corruptJava;
                File.Delete(Path.Combine(gameDir, "versions", "1.21.4", "1.21.4.jar"));
                var repairOffered = false;
                try { await planner.CreatePlanAsync(profile, session); }
                catch (MinecraftGameFilesMissingException) { repairOffered = true; }
                TestRunner.Assert(repairOffered, "A missing Minecraft client must offer repair with working Java.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                tempDir.Delete(recursive: true);
            }
        });

        await runner.CheckAsync("SensitiveDataRedactor redacts Basic credentials and password-only proxy URIs", () =>
        {
            var redactedBasic = SensitiveDataRedactor.Redact("Authorization: Basic dXNlcjpzZWNyZXQ=");
            TestRunner.Assert(redactedBasic == "Authorization: Basic [redacted]", $"Unexpected Basic redaction: {redactedBasic}");

            var redactedProxy = SensitiveDataRedactor.Redact("Failed to reach http://:secretpass@proxy.internal:8080/test");
            TestRunner.Assert(!redactedProxy.Contains("secretpass", StringComparison.Ordinal) && redactedProxy.Contains("http://[redacted]@proxy.internal:8080/test", StringComparison.Ordinal),
                $"Unexpected password-only proxy redaction: {redactedProxy}");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("AppLocalizationTables has zero Russian regressions in uk-UA and includes all newly added UI strings", () =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in AppLocalizationTables.AllEntries)
            {
                TestRunner.Assert(seen.Add(entry.ZhCn), $"Duplicate localization key detected: {entry.ZhCn}");
            }

            string[] requiredKeys =
            [
                "暂无目标实例",
                "请先在「实例库」创建一个实例，再回到这里安装模组或资源包。",
                "无法读取截图",
                "还没有实例",
                "创建 Minecraft 实例后，游戏截图会按实例整理在这里。",
                "暂无实例。",
                "正在读取截图…",
                "Sakana 正在扫描截图文件。",
                "共 {0} 张截图（点击可查看大图、重命名或设为实例图标）",
                "自定义数据目录不可用",
                "已配置的自定义数据目录当前无法访问（例如外置磁盘未连接）。本次已临时使用默认目录，原配置已保留：\n{0}",
                "更新失败",
                "当前有游戏、下载或实例操作正在运行，请等待完成后再应用更新。"
            ];
            foreach (var key in requiredKeys)
            {
                TestRunner.Assert(seen.Contains(key), $"Missing required localization key: {key}");
            }

            string[] forbiddenRussianInUk =
            [
                "Сначала", "инстанс", "загрузчик", "Подобрано", "Цель ", "Целевой", "Фильтр", "Окно лаунчера", "Нет активных загрузок", "Подключение…"
            ];
            foreach (var entry in AppLocalizationTables.AllEntries)
            {
                foreach (var russian in forbiddenRussianInUk)
                {
                    TestRunner.Assert(!entry.Uk.Contains(russian, StringComparison.Ordinal),
                        $"Russian text '{russian}' found in Ukrainian column for '{entry.ZhCn}': '{entry.Uk}'");
                }
            }

            return Task.CompletedTask;
        });
    }

    private static void WriteSha512OnlyMrpack(string path, string versionId, string sha512, long fileSize)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("modrinth.index.json");
        using var writer = new StreamWriter(entry.Open());
        writer.Write($$"""
            {
              "formatVersion": 1,
              "game": "minecraft",
              "versionId": "{{versionId}}",
              "name": "Sha512Pack",
              "dependencies": { "minecraft": "1.21.4", "fabric-loader": "0.16.10" },
              "files": [
                {
                  "path": "mods/demo.jar",
                  "hashes": { "sha512": "{{sha512}}" },
                  "env": { "client": "required", "server": "required" },
                  "downloads": ["https://cdn.modrinth.com/data/demo/versions/{{versionId}}/demo.jar"],
                  "fileSize": {{fileSize}}
                }
              ]
            }
            """);
    }

    private static LauncherService CreateMinimalLauncherService(SqliteLauncherStore store, HttpClient http)
    {
        var metadata = new MojangMetadataClient(http, store.DataDirectory);
        var fabric = new FabricMetaClient(http);
        var quilt = new QuiltMetaClient(http);
        var forge = new ForgeNeoForgeMetaClient(http, store.DataDirectory);
        var java = new MojangJavaRuntimeManager(http, store.DataDirectory);
        var mrpack = new ModrinthModpackService(http);
        var cfpack = new CurseForgeModpackService(http);
        var localMod = new LocalFabricModService(store.DataDirectory);
        var localPack = new LocalMinecraftPackService(store.DataDirectory);
        var worlds = new LocalMinecraftWorldService(store.DataDirectory);
        var servers = new LocalMinecraftServerService(store.DataDirectory);
        var serverStatus = new MinecraftServerStatusService();
        var modCatalog = new ModrinthModCatalog(http, store.DataDirectory, localMod, localPack);
        var installer = new MinecraftInstaller(http, store.DataDirectory, metadata, fabric, quilt, forge, java, mrpack, cfpack);
        var planner = new MinecraftLaunchPlanner(store.DataDirectory, metadata, java);
        return new LauncherService(
            store, metadata, fabric, quilt, forge, mrpack, cfpack, modCatalog,
            localMod, localPack, worlds, servers, serverStatus, java, installer,
            planner, new MinecraftProcessRunner(), new JsonFileSakanaLogger(store.DataDirectory));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}

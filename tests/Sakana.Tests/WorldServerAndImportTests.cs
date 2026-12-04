using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class WorldServerAndImportTests
{
    public static async Task RunAllAsync(TestRunner runner)
    {
        await runner.CheckAsync("Modpack name suggestions preserve readable titles and are safe Windows folder names", () =>
        {
            var cases = new (string? Title, string Expected)[]
            {
                ("  生存: 海底/群岛...  ", "生存： 海底／群岛"),
                ("<Pack> \"A\"\\B | C?*", "＜Pack＞ ＂A＂＼B ｜ C？＊"),
                ("Pack\nEdition", "Pack Edition"),
                ("旧版本：原名 🐟", "旧版本：原名 🐟"),
                ("CON.zip", "_CON.zip"),
                ("com¹ .zip", "_com¹ .zip"),
                ("LPT9", "_LPT9"),
                ("CONOUT$", "_CONOUT$"),
                (".deleting", "_.deleting"),
                ("..", "Minecraft"),
                ("  \0 ", "Minecraft"),
                (null, "Minecraft"),
                (new string('A', 63) + "🐟?", new string('A', 63)),
                ("CON." + new string('A', 58) + "🐟", "_CON." + new string('A', 58))
            };

            foreach (var (title, expected) in cases)
            {
                var suggested = InstanceDirectoryName.SuggestForModpack(title);
                TestRunner.Assert(suggested == expected, $"Expected '{expected}' but received '{suggested}'");
                TestRunner.Assert(InstanceDirectoryName.GetNewNameValidationError(suggested) is null,
                    "A suggestion must pass new instance name validation");
                TestRunner.Assert(Path.GetFileName(suggested) == suggested, "A suggestion must be a single path component");
            }

            foreach (var invalidName in new[] { "Pack: Edition", "COM¹", "LPT².zip", "AUX .zip", "CONIN$" })
            {
                TestRunner.Assert(InstanceDirectoryName.GetNewNameValidationError(invalidName) is not null,
                    $"A manually entered invalid name '{invalidName}' must report a validation error");
            }

            TestRunner.Assert(InstanceDirectoryName.ForName("COM¹", Guid.NewGuid()) == "COM¹",
                "Existing instances must keep resolving to their saved directory name");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("CurseForge manual file lookup opens the exact file on the official website", async () =>
        {
            using var http = new HttpClient(new StaticJsonHandler(HttpStatusCode.OK,
                """{"id":394468,"urls":{"curseforge":"https://www.curseforge.com/minecraft/mc-mods/sodium"}}"""));
            var resolver = new CurseForgeFilePageResolver(http);
            var filePage = await resolver.ResolveAsync(394468, 6382651);
            TestRunner.Assert(filePage?.AbsoluteUri == "https://www.curseforge.com/minecraft/mc-mods/sodium/files/6382651",
                "The numeric file ID must resolve to Sodium's official file page");
            TestRunner.Assert(await resolver.ResolveAsync(394469, 6382651) is null,
                "The response must identify the requested project");

            using var unrelated = new HttpClient(new StaticJsonHandler(HttpStatusCode.OK,
                """{"id":394468,"urls":{"curseforge":"https://www.curseforge.com.example.org/minecraft/mc-mods/sodium"}}"""));
            TestRunner.Assert(await new CurseForgeFilePageResolver(unrelated).ResolveAsync(394468, 6382651) is null,
                "Lookup metadata must never open an untrusted website");

            using var unavailable = new HttpClient(new StaticJsonHandler(HttpStatusCode.NotFound, "{}"));
            TestRunner.Assert(await new CurseForgeFilePageResolver(unavailable).ResolveAsync(394468, 6382651) is null,
                "Missing metadata must not produce a guessed browser link");
        });

        // 1. DownloadTelemetryTracker live speed & active connection accounting
        await runner.CheckAsync("DownloadTelemetryTracker live speed & active connection accounting", () =>
        {
            var tracker = new DownloadTelemetryTracker();
            TestRunner.Assert(tracker.ActiveConnections == 0, "Should start with 0 connections");
            using (var c1 = tracker.TrackConnection())
            using (var c2 = tracker.TrackConnection())
            {
                TestRunner.Assert(tracker.ActiveConnections == 2, "Expected 2 active connections");
                tracker.RecordBytes(512 * 1024);
                tracker.RecordBytes(512 * 1024);
                var snap = tracker.GetSnapshot(16);
                TestRunner.Assert(snap.ActiveConnections == 2 && snap.MaxConcurrency == 16 && snap.TotalBytesTransferred == 1024 * 1024 && snap.BytesPerSecond > 100_000, "Telemetry snapshot mismatch");
            }

            TestRunner.Assert(tracker.ActiveConnections == 0, "Connections should return to 0 after dispose");
            return Task.CompletedTask;
        });

        // 2. ModrinthModCatalog.GetProjectDetailsAsync parsing
        await runner.CheckAsync("ModrinthModCatalog.GetProjectDetailsAsync parsing", async () =>
        {
            var mockJson = """
            {
              "id": "AANobbMI", "slug": "sodium", "project_type": "mod", "title": "Sodium",
              "description": "Fast renderer", "body": "# Overview\nFast engine.",
              "downloads": 98765432, "followers": 123456, "icon_url": "https://cdn.modrinth.com/icon.png",
              "source_url": "https://github.com/CaffeineMC/sodium", "client_side": "required", "server_side": "unsupported",
              "categories": ["optimization"], "game_versions": ["1.21.4"], "loaders": ["fabric", "neoforge"],
              "license": {"id": "LGPL-3.0-only"},
              "gallery": [
                {"url": "https://cdn.modrinth.com/g2.png", "featured": false, "title": "Second", "ordering": 2},
                {"url": "https://cdn.modrinth.com/g1.png", "featured": true, "title": "Hero", "ordering": 1}
              ]
            }
            """;
            var tmpDir = Path.Combine(Path.GetTempPath(), $"sakana-mr-{Guid.NewGuid():N}");
            try
            {
                using var client = new HttpClient(new StaticJsonHandler(HttpStatusCode.OK, mockJson));
                var catalog = new ModrinthModCatalog(client, tmpDir, new LocalFabricModService(tmpDir), new LocalMinecraftPackService(tmpDir));
                var detail = await catalog.GetProjectDetailsAsync("AANobbMI");
                TestRunner.Assert(detail.Slug == "sodium" && detail.LicenseId == "LGPL-3.0-only", "Basic detail fields mismatch");
                TestRunner.Assert(detail.Gallery.Count == 2 && detail.Gallery[0].Featured && detail.Gallery[0].Title == "Hero", "Featured gallery ordering mismatch");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        // 3. GitHubReleaseUpdateChecker semver & 200/404 handling
        await runner.CheckAsync("GitHubReleaseUpdateChecker semver comparison & 200/404 handling", async () =>
        {
            TestRunner.Assert(GitHubReleaseUpdateChecker.IsNewerVersion(new Version(0, 1, 0), "v0.2.0"), "0.2.0 should be newer");
            TestRunner.Assert(GitHubReleaseUpdateChecker.IsNewerVersion(new Version(0, 1, 0), "v0.1.1-beta.1"), "0.1.1-beta.1 should be newer");
            TestRunner.Assert(!GitHubReleaseUpdateChecker.IsNewerVersion(new Version(0, 1, 0), "v0.1.0"), "Same version should not be newer");
            TestRunner.Assert(!GitHubReleaseUpdateChecker.IsNewerVersion(new Version(1, 0, 0), "v0.9.9"), "Older version should not be newer");
            TestRunner.Assert(GitHubReleaseUpdateChecker.IsNewerVersion(new Version(26, 1, 1), "v26.1.2"), "CalVer patch 26.1.2 should be newer than 26.1.1");
            TestRunner.Assert(GitHubReleaseUpdateChecker.IsNewerVersion(new Version(26, 1, 2), "26.2.0"), "CalVer next cycle 26.2.0 should be newer than 26.1.2");
            TestRunner.Assert(GitHubReleaseUpdateChecker.IsNewerVersion(new Version(26, 2, 0), "v27.1.0"), "CalVer next year 27.1.0 should be newer than 26.2.0");
            TestRunner.Assert(!GitHubReleaseUpdateChecker.IsNewerVersion(new Version(26, 1, 1), "26.1.1"), "Same CalVer 26.1.1 should not be newer");

            using var okClient = new HttpClient(new StaticJsonHandler(HttpStatusCode.OK, """{"tag_name":"v0.3.0","name":"Sakana 0.3.0","body":"Notes","html_url":"https://github.com/Mashiro1024/sakana-launcher/releases/tag/v0.3.0"}"""));
            var okRes = await GitHubReleaseUpdateChecker.CheckLatestReleaseAsync(okClient, "Mashiro1024", "sakana-launcher", new Version(0, 1, 0));
            TestRunner.Assert(okRes.HasRelease && okRes.IsUpdateAvailable && okRes.LatestVersion == "v0.3.0", "200 update check mismatch");

            using var nfClient = new HttpClient(new StaticJsonHandler(HttpStatusCode.NotFound, "{}"));
            var nfRes = await GitHubReleaseUpdateChecker.CheckLatestReleaseAsync(nfClient, "Mashiro1024", "sakana-launcher", new Version(0, 1, 0));
            TestRunner.Assert(!nfRes.HasRelease && !nfRes.IsUpdateAvailable, "404 should gracefully report no release");
        });

        // 4-11. World NBT, backups, duplicate, rename, restore, delete, server discovery & MOTD
        var wsRoot = Path.Combine(Path.GetTempPath(), $"sakana-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(wsRoot);
        try
        {
            const string instanceDirName = "TestInstance";
            var gameDir = Path.Combine(wsRoot, "instances", instanceDirName, "game");
            var savesDir = Path.Combine(gameDir, "saves");
            var worldDir = Path.Combine(savesDir, "MyWorld");
            Directory.CreateDirectory(Path.Combine(worldDir, "region"));

            WriteLevelDat(Path.Combine(worldDir, "level.dat"), "Sakana Survival", 0, 2, 0, 1, "1.21.4", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 123456789012345L);
            await File.WriteAllBytesAsync(Path.Combine(worldDir, "region", "r.0.0.mca"), new byte[4096]);
            await File.WriteAllBytesAsync(Path.Combine(worldDir, "icon.png"), [137, 80, 78, 71, 13, 10, 26, 10]);
            await File.WriteAllBytesAsync(Path.Combine(worldDir, "session.lock"), [0, 0, 0, 0, 0, 0, 0, 1]);

            WriteServersDat(Path.Combine(gameDir, "servers.dat"),
            [
                ("Sakana SMP", "play.example.net:25565", "data:image/png;base64,iVBORw0KGgo=", (byte)0),
                ("Hidden Server", "hidden.example.net", null, (byte)1),
                ("Duplicate SMP", "play.example.net:25565", null, (byte)0),
                ("Invalid Addr", "not a valid host!!", null, (byte)0),
                ("Local Dev", "127.0.0.1:25577", null, (byte)0)
            ]);

            var worldService = new LocalMinecraftWorldService(wsRoot);
            var serverService = new LocalMinecraftServerService(wsRoot);

            await runner.CheckAsync("ListWorldDetailsAsync parses NBT level.dat + icon + size", async () =>
            {
                var details = await worldService.ListWorldDetailsAsync(instanceDirName);
                TestRunner.Assert(details.Count == 1, "Expected 1 world");
                var w = details[0];
                TestRunner.Assert(w.DisplayName == "Sakana Survival" && w.GameModeLabel == "生存" && w.DifficultyLabel == "普通" &&
                    w.CommandsAllowed && w.MinecraftVersion == "1.21.4" && w.Seed == 123456789012345L && w.SizeBytes >= 4096, "World NBT metadata mismatch");
            });

            MinecraftWorldBackupInfo? snap1 = null;
            await runner.CheckAsync("CreateManagedBackupAsync & ListManagedBackupsAsync", async () =>
            {
                snap1 = await worldService.CreateManagedBackupAsync(instanceDirName, "MyWorld");
                var backups = await worldService.ListManagedBackupsAsync(instanceDirName, "MyWorld");
                TestRunner.Assert(File.Exists(snap1.ArchivePath) && backups.Count == 1, "Managed backup failed");
            });

            await runner.CheckAsync("DuplicateWorldAsync isolates world & skips session.lock", async () =>
            {
                var dupName = await worldService.DuplicateWorldAsync(instanceDirName, "MyWorld", "MyWorldCopy");
                TestRunner.Assert(dupName == "MyWorldCopy" && !File.Exists(Path.Combine(savesDir, "MyWorldCopy", "session.lock")), "Duplicate failed");
            });

            await runner.CheckAsync("RenameWorldAsync handles case-only NTFS renames", async () =>
            {
                var renamed = await worldService.RenameWorldAsync(instanceDirName, "MyWorldCopy", "myworldcopy");
                var exact = Path.GetFileName(Directory.EnumerateDirectories(savesDir, "myworldcopy").Single());
                TestRunner.Assert(renamed == "myworldcopy" && exact == "myworldcopy", "Case-only rename failed");
            });

            await runner.CheckAsync("RestoreManagedBackupAsync atomically restores & creates safety snapshot", async () =>
            {
                var marker = Path.Combine(worldDir, "marker.txt");
                await File.WriteAllTextAsync(marker, "modified");
                File.SetAttributes(marker, FileAttributes.ReadOnly);
                await worldService.RestoreManagedBackupAsync(instanceDirName, snap1!.FileName, "MyWorld", backupCurrentFirst: true);
                TestRunner.Assert(!File.Exists(marker), "Read-only marker file not removed on restore");
                TestRunner.Assert((await worldService.ListManagedBackupsAsync(instanceDirName, "MyWorld")).Count == 2, "Safety snapshot missing");
            });

            await runner.CheckAsync("DeleteWorldAsync & DeleteManagedBackupAsync", async () =>
            {
                await worldService.DeleteWorldAsync(instanceDirName, "myworldcopy");
                await worldService.DeleteManagedBackupAsync(instanceDirName, snap1!.FileName);
                TestRunner.Assert(!Directory.Exists(Path.Combine(savesDir, "myworldcopy")), "World not deleted");
                TestRunner.Assert((await worldService.ListManagedBackupsAsync(instanceDirName, "MyWorld")).Count == 1, "Backup not deleted");
            });

            await runner.CheckAsync("DiscoverGameServersAsync & ImportServersAsync deduplication", async () =>
            {
                var discovered = await serverService.DiscoverGameServersAsync(instanceDirName);
                TestRunner.Assert(discovered.Count == 2 && discovered.All(s => !s.AlreadyBookmarked), "Server discovery mismatch");
                var count = await serverService.ImportServersAsync(instanceDirName, discovered.Select(s => (s.Name, s.Address)).ToArray());
                TestRunner.Assert(count == 2 && (await serverService.ImportServersAsync(instanceDirName, discovered.Select(s => (s.Name, s.Address)).ToArray())) == 0, "Server import deduplication mismatch");
            });

            await runner.CheckAsync("StripFormattingCodes cleans § legacy and hex MOTD codes", () =>
            {
                var stripMethod = typeof(MinecraftServerStatusService).GetMethod("StripFormattingCodes", BindingFlags.NonPublic | BindingFlags.Static)!;
                var cleaned = (string?)stripMethod.Invoke(null, ["§a§lSakana §r§7Craft §x§F§F§0§0§A§AHub §#112233Net #123"]);
                TestRunner.Assert(cleaned == "Sakana Craft Hub Net #123", $"MOTD strip mismatch: '{cleaned}'");
                return Task.CompletedTask;
            });
        }
        finally
        {
            try { Directory.Delete(wsRoot, recursive: true); } catch { }
        }

        // 12-13. External Importers: Prism/MultiMC + .minecraft/PCL2
        var impRoot = Path.Combine(Path.GetTempPath(), $"sakana-imp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(impRoot);
        var prevLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", impRoot);
        try
        {
            var store = new SqliteLauncherStore(Path.Combine(impRoot, "Games"));
            await store.InitializeAsync();
            var conc = new DownloadConcurrencyOptions(8);
            using var dummyHttp = new HttpClient(new StaticJsonHandler(HttpStatusCode.NotFound, "{}"));
            var localMods = new LocalFabricModService(store.DataDirectory);
            var localPacks = new LocalMinecraftPackService(store.DataDirectory);
            var launcher = new LauncherService(
                store,
                new MojangMetadataClient(dummyHttp, store.DataDirectory),
                new FabricMetaClient(dummyHttp),
                new QuiltMetaClient(dummyHttp),
                new ForgeNeoForgeMetaClient(dummyHttp),
                new ModrinthModpackService(dummyHttp, conc),
                new CurseForgeModpackService(),
                new ModrinthModCatalog(dummyHttp, store.DataDirectory, localMods, localPacks, conc),
                localMods,
                localPacks,
                new LocalMinecraftWorldService(store.DataDirectory),
                new LocalMinecraftServerService(store.DataDirectory),
                new MinecraftServerStatusService(),
                new MojangJavaRuntimeManager(dummyHttp, store.DataDirectory, conc),
                new MinecraftInstaller(dummyHttp, store.DataDirectory, new MojangMetadataClient(dummyHttp, store.DataDirectory), new FabricMetaClient(dummyHttp), new QuiltMetaClient(dummyHttp), new ForgeNeoForgeMetaClient(dummyHttp), new MojangJavaRuntimeManager(dummyHttp, store.DataDirectory, conc), new ModrinthModpackService(dummyHttp, conc), new CurseForgeModpackService(), conc),
                new MinecraftLaunchPlanner(store.DataDirectory, new MojangMetadataClient(dummyHttp, store.DataDirectory), new MojangJavaRuntimeManager(dummyHttp, store.DataDirectory, conc)),
                new MinecraftProcessRunner(),
                new JsonFileSakanaLogger(store.DataDirectory),
                conc,
                new NetworkRuntimeOptions());

            await runner.CheckAsync("Prism / MultiMC inspect, import, notes persistence & ZipSlip safety", async () =>
            {
                var prismZip = Path.Combine(impRoot, "MyPrismPack.zip");
                TestRunner.CreateZip(prismZip, new()
                {
                    ["MyPack/mmc-pack.json"] = """{"formatVersion":1,"components":[{"uid":"net.minecraft","version":"1.21.4"},{"uid":"net.fabricmc.fabric-loader","version":"0.16.10"}]}""",
                    ["MyPack/instance.cfg"] = "name=Prism Survival\nnotes=Seed: 12345\\nServer: mc.example.com\nMinMemAlloc=1024\nMaxMemAlloc=6144\nJvmArgs=-XX:+UseG1GC\n",
                    ["MyPack/.minecraft/mods/demo.jar"] = "jar",
                    ["MyPack/.minecraft/libraries/example.txt"] = "runtime file from archive",
                    ["MyPack/.minecraft/saves/World1/level.dat"] = "nbt",
                    ["MyPack/.minecraft/saves/World1/session.lock"] = "lock"
                });

                var desc = await launcher.InspectPrismArchiveAsync(prismZip);
                TestRunner.Assert(desc.Name == "Prism Survival" && desc.LoaderType == MinecraftLoaderType.Fabric && desc.MaxMemoryMb == 6144, "Prism inspect mismatch");

                var imported = await launcher.ImportPrismArchiveAsync(prismZip, "Imported Prism");
                TestRunner.Assert(string.IsNullOrEmpty(imported.CustomJavaArguments) && imported.MaxMemoryMb == 6144,
                    "Prism imports must strip JVM args while retaining memory settings");
                var importedGameDir = Path.Combine(store.DataDirectory, "instances", "Imported Prism", "game");
                TestRunner.Assert(File.Exists(Path.Combine(importedGameDir, "mods", "demo.jar")) &&
                    File.Exists(Path.Combine(importedGameDir, "saves", "World1", "level.dat")) &&
                    !File.Exists(Path.Combine(importedGameDir, "saves", "World1", "session.lock")) &&
                    !Directory.Exists(Path.Combine(importedGameDir, "libraries")), "Prism import files mismatch");

                var notes = await launcher.ReadInstanceNotesAsync(imported.Id);
                TestRunner.Assert(notes.Contains("Seed: 12345"), "Notes not imported");
                await launcher.SaveInstanceNotesAsync(imported.Id, "Updated note");
                TestRunner.Assert(await launcher.ReadInstanceNotesAsync(imported.Id) == "Updated note", "Notes save failed");

                var evilZip = Path.Combine(impRoot, "evil.zip");
                TestRunner.CreateZip(evilZip, new() { ["mmc-pack.json"] = """{"components":[{"uid":"net.minecraft","version":"1.21.4"}]}""", ["../escape.txt"] = "boom" });
                var threw = false;
                try { await launcher.InspectPrismArchiveAsync(evilZip); }
                catch (InvalidDataException) { threw = true; }
                TestRunner.Assert(threw, "ZipSlip must be rejected");

                using (var zip = System.IO.Compression.ZipFile.Open(prismZip, System.IO.Compression.ZipArchiveMode.Update))
                {
                    zip.CreateEntry("MyPack/.minecraft/docs/shortcut").ExternalAttributes = unchecked((int)0xA1FF0000);
                }

                var rejectedLink = false;
                try { await launcher.ImportPrismArchiveAsync(prismZip, "Prism archive with link"); }
                catch (InvalidDataException) { rejectedLink = true; }
                TestRunner.Assert(rejectedLink, "A Prism archive must reject entries marked as symbolic links");
            });

            await runner.CheckAsync(".minecraft / PCL2 version scanning (isolated + shared) & safe import", async () =>
            {
                var extRoot = Path.Combine(impRoot, "external-pcl2", ".minecraft");
                var isoVerDir = Path.Combine(extRoot, "versions", "1.21.1-NeoForge");
                Directory.CreateDirectory(Path.Combine(isoVerDir, "mods"));
                Directory.CreateDirectory(Path.Combine(isoVerDir, "saves", "Skyblock"));
                File.WriteAllText(Path.Combine(isoVerDir, "1.21.1-NeoForge.json"), """{"id":"1.21.1-NeoForge","inheritsFrom":"1.21.1","libraries":[{"name":"net.neoforged:neoforge:21.1.72"}]}""");
                File.WriteAllText(Path.Combine(isoVerDir, "mods", "create.jar"), "mod");
                File.WriteAllText(Path.Combine(isoVerDir, "saves", "Skyblock", "level.dat"), "world");
                File.WriteAllText(Path.Combine(isoVerDir, "saves", "Skyblock", "session.lock"), "lock");
                File.WriteAllText(Path.Combine(isoVerDir, "options.txt"), "fov:90");

                var vanillaVerDir = Path.Combine(extRoot, "versions", "1.20.4");
                Directory.CreateDirectory(vanillaVerDir);
                File.WriteAllText(Path.Combine(vanillaVerDir, "1.20.4.json"), """{"id":"1.20.4","libraries":[]}""");
                Directory.CreateDirectory(Path.Combine(extRoot, "saves", "RootWorld"));
                File.WriteAllText(Path.Combine(extRoot, "saves", "RootWorld", "level.dat"), "root");

                var candidates = await launcher.ScanExternalMinecraftDirectoryAsync(Path.Combine(impRoot, "external-pcl2"));
                TestRunner.Assert(candidates.Count == 2, "Expected 2 scanned versions");
                var neo = candidates.Single(c => c.VersionName == "1.21.1-NeoForge");
                var van = candidates.Single(c => c.VersionName == "1.20.4");
                TestRunner.Assert(neo.IsVersionIsolated && neo.LoaderType == MinecraftLoaderType.NeoForge && neo.ModCount == 1 && neo.WorldCount == 1, "Isolated scan mismatch");
                TestRunner.Assert(!van.IsVersionIsolated && van.LoaderType == MinecraftLoaderType.Vanilla && van.WorldCount == 1, "Shared scan mismatch");

                await launcher.ImportExternalMinecraftVersionAsync(neo, "Imported PCL2 Neo");
                var destGame = Path.Combine(store.DataDirectory, "instances", "Imported PCL2 Neo", "game");
                TestRunner.Assert(File.Exists(Path.Combine(destGame, "mods", "create.jar")) &&
                    File.Exists(Path.Combine(destGame, "saves", "Skyblock", "level.dat")) &&
                    !File.Exists(Path.Combine(destGame, "saves", "Skyblock", "session.lock")) &&
                    File.Exists(Path.Combine(destGame, "options.txt")), "External import files mismatch");
            });

            // 14. Auto-detect all 5 local archive formats + Unknown
            await runner.CheckAsync("DetectLocalArchiveFormatAsync identifies all 5 formats & rejects non-MC ZIP", async () =>
            {
                var sakanaZip = Path.Combine(impRoot, "backup.zip");
                TestRunner.CreateZip(sakanaZip, new() { ["sakana-instance.json"] = """{"formatVersion":1,"name":"Test"}""" });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(sakanaZip) == LocalArchiveFormat.SakanaBackup, "SakanaBackup detection failed");

                var mrpackZip = Path.Combine(impRoot, "modrinth-pack.zip");
                TestRunner.CreateZip(mrpackZip, new() { ["modrinth.index.json"] = """{"formatVersion":1,"game":"minecraft","name":"Pack","files":[],"dependencies":{"minecraft":"1.21.4"}}""" });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(mrpackZip) == LocalArchiveFormat.ModrinthMrpack, "ModrinthMrpack detection failed");

                var cfZip = Path.Combine(impRoot, "cf-pack.zip");
                TestRunner.CreateZip(cfZip, new()
                {
                    ["manifest.json"] = """{"manifestType":"minecraftModpack","manifestVersion":1,"name":"CFPack","version":"1.0","author":"","overrides":"custom-overrides","minecraft":{"version":"1.20.1","modLoaders":[{"id":"fabric-0.16.10","primary":true}]},"files":[{"projectID":306612,"fileID":5000001,"required":true}]}""",
                    ["custom-overrides/config/demo.toml"] = "enabled = true"
                });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(cfZip) == LocalArchiveFormat.CurseForgeZip, "CurseForgeZip detection failed");

                var prismZip2 = Path.Combine(impRoot, "prism-detect.zip");
                TestRunner.CreateZip(prismZip2, new() { ["Pack/mmc-pack.json"] = """{"components":[]}""" });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(prismZip2) == LocalArchiveFormat.PrismMultiMcZip, "PrismMultiMcZip detection failed");

                var genericZip = Path.Combine(impRoot, "generic-detect.zip");
                TestRunner.CreateZip(genericZip, new() { ["MyModpack/mods/demo.jar"] = "jar", ["MyModpack/config/a.cfg"] = "x=1" });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(genericZip) == LocalArchiveFormat.GenericModpackZip, "GenericModpackZip detection failed");

                var randomZip = Path.Combine(impRoot, "random-web-app.zip");
                TestRunner.CreateZip(randomZip, new() { ["webapp/config/tsconfig.json"] = "{}", ["webapp/README.md"] = "hi" });
                TestRunner.Assert(await launcher.DetectLocalArchiveFormatAsync(randomZip) == LocalArchiveFormat.Unknown, "Non-Minecraft ZIP must return Unknown");
            });

            // 15. Pure-local CurseForge manifest.json parsing & custom overrides extraction (zero API)
            await runner.CheckAsync("Pure-local CurseForgeModpackService parses manifest, custom overrides & manual list without API", async () =>
            {
                var cfPackZip = Path.Combine(impRoot, "cf-local-only.zip");
                TestRunner.CreateZip(cfPackZip, new()
                {
                    ["manifest.json"] = """{"manifestType":"minecraftModpack","manifestVersion":1,"name":"Local CF Pack","version":"2.0","author":"","overrides":"pack-overrides","minecraft":{"version":"1.20.1","modLoaders":[{"id":"forge-47.3.0","primary":true}]},"files":[{"projectID":123456,"fileID":654321,"required":true},{"projectID":222222,"fileID":333333,"required":false}]}""",
                    ["pack-overrides/config/test.toml"] = "key = 'value'",
                    ["pack-overrides/options.txt"] = "fov:80"
                });

                var cfService = new CurseForgeModpackService();
                var desc = await cfService.InspectAsync(cfPackZip);
                TestRunner.Assert(desc.Name == "Local CF Pack" && desc.Author == "未知作者" && desc.MinecraftVersion == "1.20.1" &&
                    desc.LoaderType == MinecraftLoaderType.Forge && desc.LoaderVersion == "47.3.0" &&
                    desc.Files.Count == 2 && desc.OverrideFiles == 2, "CurseForge pure-local inspect mismatch");

                var imported = await launcher.ImportCurseForgePackAsync(cfPackZip, "LocalCFInstance", []);
                var manualDownloads = await cfService.InstallAsync(imported, store.DataDirectory);
                TestRunner.Assert(manualDownloads.Count == 1 && manualDownloads[0].ProjectId == 123456 && manualDownloads[0].FileId == 654321,
                    "Expected only required mod in manual completion list when optional unchecked");

                var gameDir = Path.Combine(store.DataDirectory, "instances", "LocalCFInstance", "game");
                TestRunner.Assert(File.Exists(Path.Combine(gameDir, "config", "test.toml")) &&
                    File.Exists(Path.Combine(gameDir, "options.txt")), "Custom CurseForge overrides were not extracted");
            });

            // 16. Generic modpack ZIP structure detection, mod JAR metadata inference, safe extraction & ZipSlip rejection
            await runner.CheckAsync("Generic modpack ZIP infers MC version/loader from nested mod JARs & safely imports", async () =>
            {
                // Build a real nested Fabric mod JAR inside a generic wrapper/.minecraft modpack ZIP
                byte[] fabricModJarBytes;
                using (var jarMs = new MemoryStream())
                {
                    using (var jarZip = new ZipArchive(jarMs, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var metaEntry = jarZip.CreateEntry("fabric.mod.json");
                        using var writer = new StreamWriter(metaEntry.Open(), Encoding.UTF8);
                        writer.Write("""{"schemaVersion":1,"id":"fabric-api","version":"0.92.2","depends":{"minecraft":"~1.20.1","fabricloader":">=0.15.0"}}""");
                    }

                    fabricModJarBytes = jarMs.ToArray();
                }

                var fabricGenericZip = Path.Combine(impRoot, "MyAwesomePack.zip");
                using (var fs = File.Create(fabricGenericZip))
                using (var outerZip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    var modEntry = outerZip.CreateEntry("Wrapper/.minecraft/mods/fabric-api-0.92.2.jar");
                    using (var s = modEntry.Open()) s.Write(fabricModJarBytes);

                    static void WriteText(ZipArchive z, string path, string text)
                    {
                        var e = z.CreateEntry(path);
                        using var w = new StreamWriter(e.Open(), Encoding.UTF8);
                        w.Write(text);
                    }

                    WriteText(outerZip, "Wrapper/.minecraft/config/sodium-options.json", """{"quality":"fancy"}""");
                    WriteText(outerZip, "Wrapper/.minecraft/saves/Survival/level.dat", "nbt");
                    WriteText(outerZip, "Wrapper/.minecraft/saves/Survival/session.lock", "lock");
                    WriteText(outerZip, "Wrapper/.minecraft/versions/1.20.1/1.20.1.jar", "engine");
                    WriteText(outerZip, "Wrapper/.minecraft/options.txt", "lang:zh_cn");
                }

                var inspected = await launcher.InspectGenericModpackArchiveAsync(fabricGenericZip);
                TestRunner.Assert(inspected.DetectedMinecraftVersion == "1.20.1" &&
                    inspected.DetectedLoaderType == MinecraftLoaderType.Fabric &&
                    inspected.ModJarCount == 1 && inspected.HasMods && inspected.HasConfig && inspected.HasWorlds,
                    $"Generic Fabric pack inference mismatch: MC={inspected.DetectedMinecraftVersion}, Loader={inspected.DetectedLoaderType}");

                var importedGeneric = await launcher.ImportGenericModpackArchiveAsync(
                    fabricGenericZip,
                    "Imported Generic Fabric",
                    "1.20.1",
                    MinecraftLoaderType.Fabric,
                    "0.16.10");
                var genGameDir = Path.Combine(store.DataDirectory, "instances", "Imported Generic Fabric", "game");
                TestRunner.Assert(importedGeneric.LoaderType == MinecraftLoaderType.Fabric &&
                    File.Exists(Path.Combine(genGameDir, "mods", "fabric-api-0.92.2.jar")) &&
                    File.Exists(Path.Combine(genGameDir, "config", "sodium-options.json")) &&
                    File.Exists(Path.Combine(genGameDir, "saves", "Survival", "level.dat")) &&
                    File.Exists(Path.Combine(genGameDir, "options.txt")) &&
                    !File.Exists(Path.Combine(genGameDir, "saves", "Survival", "session.lock")) &&
                    !Directory.Exists(Path.Combine(genGameDir, "versions")),
                    "Generic pack extraction or exclusion rules failed");

                // Also verify NeoForge neoforge.mods.toml range [1.21.1,1.21.2) infers 1.21.1 (NOT exclusive upper bound 1.21.2)
                byte[] neoModJarBytes;
                using (var jarMs = new MemoryStream())
                {
                    using (var jarZip = new ZipArchive(jarMs, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var metaEntry = jarZip.CreateEntry("META-INF/neoforge.mods.toml");
                        using var writer = new StreamWriter(metaEntry.Open(), Encoding.UTF8);
                        writer.Write("""
                            modLoader="javafml"
                            [[mods]]
                            modId="demo"
                            [[dependencies.demo]]
                            modId="minecraft"
                            versionRange="[1.21.1,1.21.2)"
                            """);
                    }

                    neoModJarBytes = jarMs.ToArray();
                }

                var neoGenericZip = Path.Combine(impRoot, "NeoPack.zip");
                using (var fs = File.Create(neoGenericZip))
                using (var outerZip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    var modEntry = outerZip.CreateEntry("mods/demo-mod.jar");
                    using var s = modEntry.Open();
                    s.Write(neoModJarBytes);
                }

                var neoInspected = await launcher.InspectGenericModpackArchiveAsync(neoGenericZip);
                TestRunner.Assert(neoInspected.DetectedMinecraftVersion == "1.21.1" &&
                    neoInspected.DetectedLoaderType == MinecraftLoaderType.NeoForge,
                    $"Generic NeoForge pack inference mismatch: MC={neoInspected.DetectedMinecraftVersion}, Loader={neoInspected.DetectedLoaderType}");

                // ZipSlip rejection on generic pack
                var evilGeneric = Path.Combine(impRoot, "evil-generic.zip");
                TestRunner.CreateZip(evilGeneric, new() { ["mods/a.jar"] = "jar", ["../escape.txt"] = "boom" });
                var threw = false;
                try { await launcher.InspectGenericModpackArchiveAsync(evilGeneric); }
                catch (InvalidDataException) { threw = true; }
                TestRunner.Assert(threw, "Generic modpack ZipSlip must be rejected");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", prevLocalAppData);
            try { Directory.Delete(impRoot, recursive: true); } catch { }
        }
    }

    private static void WriteLevelDat(string path, string levelName, int gameType, byte difficulty, byte hardcore, byte allowCommands, string versionName, long lastPlayedMs, long seed)
    {
        using var payload = new MemoryStream();
        WriteTagHeader(payload, 10, "");
        WriteTagHeader(payload, 10, "Data");
        WriteStringTag(payload, "LevelName", levelName);
        WriteIntTag(payload, "GameType", gameType);
        WriteByteTag(payload, "Difficulty", difficulty);
        WriteByteTag(payload, "hardcore", hardcore);
        WriteByteTag(payload, "allowCommands", allowCommands);
        WriteLongTag(payload, "LastPlayed", lastPlayedMs);
        WriteTagHeader(payload, 10, "Version");
        WriteStringTag(payload, "Name", versionName);
        payload.WriteByte(0);
        WriteTagHeader(payload, 10, "WorldGenSettings");
        WriteLongTag(payload, "seed", seed);
        payload.WriteByte(0);
        payload.WriteByte(0);
        payload.WriteByte(0);

        using var fs = File.Create(path);
        using var gzip = new GZipStream(fs, CompressionLevel.Fastest);
        payload.Position = 0;
        payload.CopyTo(gzip);
    }

    private static void WriteServersDat(string path, (string Name, string Ip, string? Icon, byte Hidden)[] entries)
    {
        using var payload = new MemoryStream();
        WriteTagHeader(payload, 10, "");
        WriteTagHeader(payload, 9, "servers");
        payload.WriteByte(10);
        WriteInt32BE(payload, entries.Length);
        foreach (var (name, ip, icon, hidden) in entries)
        {
            WriteStringTag(payload, "name", name);
            WriteStringTag(payload, "ip", ip);
            if (icon is not null) WriteStringTag(payload, "icon", icon);
            WriteByteTag(payload, "hidden", hidden);
            payload.WriteByte(0);
        }
        payload.WriteByte(0);
        File.WriteAllBytes(path, payload.ToArray());
    }

    private static void WriteTagHeader(Stream s, byte tagType, string name)
    {
        s.WriteByte(tagType);
        WriteUInt16BE(s, (ushort)Encoding.UTF8.GetByteCount(name));
        s.Write(Encoding.UTF8.GetBytes(name));
    }

    private static void WriteStringTag(Stream s, string name, string value)
    {
        WriteTagHeader(s, 8, name);
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteUInt16BE(s, (ushort)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteByteTag(Stream s, string name, byte value)
    {
        WriteTagHeader(s, 1, name);
        s.WriteByte(value);
    }

    private static void WriteIntTag(Stream s, string name, int value)
    {
        WriteTagHeader(s, 3, name);
        WriteInt32BE(s, value);
    }

    private static void WriteLongTag(Stream s, string name, long value)
    {
        WriteTagHeader(s, 4, name);
        var buf = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt16BE(Stream s, ushort val)
    {
        var buf = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, val);
        s.Write(buf);
    }

    private static void WriteInt32BE(Stream s, int val)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, val);
        s.Write(buf);
    }
}

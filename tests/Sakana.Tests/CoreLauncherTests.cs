using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Sakana.Application;
using Sakana.App.Services;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class CoreLauncherTests
{
    private delegate string WindowsConsoleDecoder(ReadOnlySpan<byte> bytes, uint codePage);

    public static async Task RunAllAsync(TestRunner runner)
    {
        await runner.CheckAsync("Game log summary localizes counters and exit state while preserving the instance name", () =>
        {
            const string instanceName = "竹林群岛 · 上次正常退出";
            var english = MinecraftLogFormatter.FormatStatus(instanceName, 608, 9, 1, false, 0, "en-US");
            TestRunner.Assert(english == $"{instanceName} · Log lines: 608 · Warnings: 9 · Errors: 1 · Last exited cleanly",
                $"Unexpected English log summary: {english}");

            var running = MinecraftLogFormatter.FormatStatus(instanceName, 1234, 0, 0, true, 7, "en-US");
            TestRunner.Assert(running == $"{instanceName} · Log lines: {1234:N0} · Running",
                $"Running log summary should omit zero counters and past exit status: {running}");

            var failed = MinecraftLogFormatter.FormatStatus(instanceName, 0, 0, 1, false, 7, "uk-UA");
            TestRunner.Assert(failed == $"{instanceName} · Рядків журналу: 0 · Помилок: 1 · Останній код виходу: 7",
                $"Unexpected Ukrainian log summary: {failed}");
            return Task.CompletedTask;
        });

        // 1. Log4j2 XML parsing & crash diagnosis
        await runner.CheckAsync("Log4j2 multi-line XML parsing & crash diagnosis", () =>
        {
            var instanceId = Guid.NewGuid();
            var ts = DateTimeOffset.UtcNow;
            var rawEntries = new List<MinecraftGameProcessOutput>
            {
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "<log4j:Event logger=\"net.minecraft.client.Minecraft\" timestamp=\"1795536294851\" level=\"INFO\" thread=\"Render thread\">")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "  <log4j:Message><![CDATA[Setting user: Aria_del_Sonetto]]></log4j:Message>")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "</log4j:Event>")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "<log4j:Event logger=\"oshi.driver.windows.perfmon.PerfmonDisabled\" timestamp=\"1795536291757\" level=\"WARN\" thread=\"main\">")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "  <log4j:Message><![CDATA[Invalid registry value type]]></log4j:Message>")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "</log4j:Event>")),
                new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "[12:00:01] [main/ERROR]: java.lang.OutOfMemoryError: Java heap space"))
            };

            var formatted = MinecraftLogFormatter.FormatEntries(rawEntries, "我的世界", rawMode: false);
            TestRunner.Assert(formatted.Count == 3, $"Expected 3 collapsed events, got {formatted.Count}");
            TestRunner.Assert(!formatted[0].FormattedText.Contains("<log4j:"), "Formatted line still contains raw XML tags");
            TestRunner.Assert(formatted[0].FormattedText.Contains("[Render thread/INFO]") && formatted[0].FormattedText.Contains("Setting user: Aria_del_Sonetto"), $"Unexpected line 0: {formatted[0].FormattedText}");
            TestRunner.Assert(formatted[1].Level == MinecraftLogLevel.Warn, "Expected WARN level on line 1");
            TestRunner.Assert(formatted[2].Level == MinecraftLogLevel.Error, "Expected ERROR level on line 2");

            var rawFormatted = MinecraftLogFormatter.FormatEntries(rawEntries, "我的世界", rawMode: true);
            TestRunner.Assert(rawFormatted.Count == 7, $"Expected 7 raw lines, got {rawFormatted.Count}");

            var oomDiag = MinecraftLogFormatter.Diagnose(formatted, -1);
            TestRunner.Assert(oomDiag is not null && oomDiag.Title.Contains("内存不足"), $"Expected OOM diagnosis, got {oomDiag?.Title}");
            var englishOom = MinecraftLogFormatter.Diagnose(formatted, -1, "en-US");
            TestRunner.Assert(englishOom?.Title == "Insufficient memory (OutOfMemoryError)" &&
                englishOom.Summary.Contains("Java heap", StringComparison.Ordinal) &&
                englishOom.EvidenceLine == oomDiag?.EvidenceLine, "Crash diagnosis should localize the message and preserve evidence");

            var nativeOom = MinecraftLogFormatter.Diagnose(MinecraftLogFormatter.FormatEntries(
                [new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardError,
                    "Native memory allocation (malloc) failed to allocate 1024 bytes"))], "Test"), 1, "en-US");
            TestRunner.Assert(nativeOom?.Title == "Java could not obtain system memory" &&
                nativeOom.SuggestedAction.Contains("lower it", StringComparison.Ordinal), "Native allocation failure should not recommend a larger heap");
            var nonHeapOom = MinecraftLogFormatter.Diagnose(MinecraftLogFormatter.FormatEntries(
                [new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardError,
                    "java.lang.OutOfMemoryError: Metaspace"))], "Test"), 1, "en-US");
            TestRunner.Assert(nonHeapOom?.SuggestedAction == "Check the memory error in the log before changing the Java heap limit.",
                "Metaspace failures should not be diagnosed as Java heap exhaustion");
            var normalMetaspace = MinecraftLogFormatter.Diagnose(MinecraftLogFormatter.FormatEntries(
                [new(instanceId, "1.21.4", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardOutput,
                    "[12:00:05] [main/INFO]: Metaspace: 28M used"))], "Test"), 0);
            TestRunner.Assert(normalMetaspace is null, "A normal Metaspace statistic must not be diagnosed as a crash");

            var javaVerDiag = MinecraftLogFormatter.Diagnose(
                MinecraftLogFormatter.FormatEntries([new(instanceId, "1.21", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardError,
                    "java.lang.UnsupportedClassVersionError: net/minecraft/client/main/Main has been compiled by a more recent version of the Java Runtime (class file version 65.0)"))], "Test"),
                1);
            TestRunner.Assert(javaVerDiag is not null && javaVerDiag.Summary.Contains("Java 21"), $"Expected Java 21 hint, got {javaVerDiag?.Summary}");

            var modDepDiag = MinecraftLogFormatter.Diagnose(
                MinecraftLogFormatter.FormatEntries([new(instanceId, "1.21", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardError,
                    "net.fabricmc.loader.impl.FormattedException: ModResolutionException: Incompatible mod set"))], "Test"),
                1);
            TestRunner.Assert(modDepDiag is not null && modDepDiag.Title.Contains("模组依赖"), $"Expected Mod dependency diagnosis, got {modDepDiag?.Title}");

            var mixinDiag = MinecraftLogFormatter.Diagnose(
                MinecraftLogFormatter.FormatEntries([new(instanceId, "1.21", new MinecraftProcessOutput(ts, MinecraftOutputStream.StandardError,
                    "org.spongepowered.asm.mixin.transformer.throwables.MixinTransformerError: Critical injection failure"))], "Test"),
                1);
            TestRunner.Assert(mixinDiag is not null && mixinDiag.Title.Contains("Mixin"), $"Expected Mixin diagnosis, got {mixinDiag?.Title}");
            return Task.CompletedTask;
        });

        // 2. BMCLAPI mirror rewriting and dynamic proxy
        await runner.CheckAsync("BMCLAPI mirror rewriting and dynamic proxy", () =>
        {
            var manifest = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"));
            TestRunner.Assert(manifest?.AbsoluteUri == "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json", $"Unexpected manifest mirror: {manifest}");

            var asset = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri("https://resources.download.minecraft.net/ab/abcdef1234"));
            TestRunner.Assert(asset?.AbsoluteUri == "https://bmclapi2.bangbang93.com/assets/ab/abcdef1234", $"Unexpected asset mirror: {asset}");

            var lib = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri("https://libraries.minecraft.net/com/mojang/authlib/1.0/authlib-1.0.jar"));
            TestRunner.Assert(lib?.AbsoluteUri == "https://bmclapi2.bangbang93.com/maven/com/mojang/authlib/1.0/authlib-1.0.jar", $"Unexpected lib mirror: {lib}");

            var neoforge = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri("https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1/neoforge-21.1.jar"));
            TestRunner.Assert(neoforge?.AbsoluteUri == "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/21.1/neoforge-21.1.jar", $"Unexpected neoforge mirror: {neoforge}");

            var authUrl = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri("https://api.minecraftservices.com/minecraft/profile"));
            TestRunner.Assert(authUrl is null, "Auth URL must NEVER be rewritten to mirror!");

            var netOptions = new NetworkRuntimeOptions { ProxyAddress = "http://127.0.0.1:7890" };
            var proxy = new SakanaDynamicWebProxy(netOptions);
            TestRunner.Assert(proxy.GetProxy(new Uri("https://example.com"))?.AbsoluteUri == "http://127.0.0.1:7890/", "Proxy URI mismatch");
            TestRunner.Assert(proxy.IsBypassed(new Uri("http://localhost:8080")), "Loopback should be bypassed");
            return Task.CompletedTask;
        });

        // 3. JVM performance presets catalog integrity
        await runner.CheckAsync("JvmPresetCatalog presets and Java version metadata", () =>
        {
            TestRunner.Assert(JvmPresetCatalog.All.Count >= 4, "Expected at least 4 JVM presets");
            var def = JvmPresetCatalog.FindById("default");
            var aikar = JvmPresetCatalog.FindById("aikar");
            var zgc = JvmPresetCatalog.FindById("gen-zgc");
            var lowMem = JvmPresetCatalog.FindById("low-mem");
            TestRunner.Assert(def is not null && def.Arguments == string.Empty, "Default preset should be empty");
            TestRunner.Assert(aikar is not null && aikar.Arguments.Contains("-XX:+UseG1GC"), "Aikar preset should include G1GC");
            TestRunner.Assert(zgc is not null && zgc.MinimumJavaMajorVersion == 21 && zgc.Arguments.Contains("-XX:+ZGenerational"), "Gen ZGC preset should require Java 21+");
            TestRunner.Assert(lowMem is not null && lowMem.Arguments.Contains("-XX:+UseStringDeduplication"), "Low-mem preset should include string deduplication");
            TestRunner.Assert(JavaRuntimeInspector.GetTotalPhysicalMemoryMb() >= 1024, "System RAM detection should return >= 1024 MB");
            return Task.CompletedTask;
        });

        // 4. 3D skin/cape/elytra renderer & Slim back UV accuracy (51/43/59)
        await runner.CheckAsync("3D skin/cape/elytra renderer & Slim back UV accuracy (51/43/59)", () =>
        {
            var skinPixels = new byte[64 * 64 * 4];
            void SetPx(int x, int y, byte r, byte g, byte b, byte a = 255)
            {
                var i = (y * 64 + x) * 4;
                skinPixels[i] = b; skinPixels[i + 1] = g; skinPixels[i + 2] = r; skinPixels[i + 3] = a;
            }
            for (var y = 8; y < 16; y++) for (var x = 8; x < 16; x++) SetPx(x, y, 220, 40, 40);
            for (var y = 20; y < 32; y++) for (var x = 20; x < 28; x++) SetPx(x, y, 40, 80, 220);
            SetPx(51, 20, 0, 255, 0);
            SetPx(52, 20, 128, 0, 128);
            SetPx(43, 52, 255, 255, 0);
            SetPx(44, 52, 0, 128, 128);

            var skinTex = new MinecraftSkin3DRenderer.TextureBuffer(skinPixels, 64, 64);

            var slimThumb = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(skinTex, isSlim: true, showOuterLayer: false, scale: 1);
            var slimRArmIdx = (8 * 36 + 32) * 4;
            TestRunner.Assert(slimThumb[slimRArmIdx] == 0 && slimThumb[slimRArmIdx + 1] == 255 && slimThumb[slimRArmIdx + 2] == 0,
                "Slim Right Arm back did not sample (51,20)");
            var slimLArmIdx = (8 * 36 + 21) * 4;
            TestRunner.Assert(slimThumb[slimLArmIdx] == 0 && slimThumb[slimLArmIdx + 1] == 255 && slimThumb[slimLArmIdx + 2] == 255,
                "Slim Left Arm back did not sample (43,52)");

            var classicThumb = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(skinTex, isSlim: false, showOuterLayer: false, scale: 1);
            TestRunner.Assert(classicThumb[slimRArmIdx] == 128 && classicThumb[slimRArmIdx + 1] == 0 && classicThumb[slimRArmIdx + 2] == 128,
                "Classic Right Arm back did not sample (52,20)");

            var legacySkin = new MinecraftSkin3DRenderer.TextureBuffer(skinPixels[..(64 * 32 * 4)], 64, 32);
            var legacyClassic = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(legacySkin, isSlim: false, showOuterLayer: true, scale: 1);
            var legacySlim = MinecraftSkin3DRenderer.RenderFrontBackThumbnail(legacySkin, isSlim: true, showOuterLayer: true, scale: 1);
            TestRunner.Assert(legacyClassic.SequenceEqual(legacySlim), "Legacy skin did not use classic arm UVs");
            TestRunner.Assert(!new MinecraftSkin3DRenderer.TextureBuffer([], int.MaxValue, int.MaxValue).IsValid,
                "Texture dimensions overflowed validation");

            var capePixels = new byte[64 * 32 * 4];
            for (var y = 1; y < 17; y++)
                for (var x = 1; x < 11; x++)
                {
                    var i = (y * 64 + x) * 4;
                    capePixels[i] = 30; capePixels[i + 1] = 200; capePixels[i + 2] = 40; capePixels[i + 3] = 255;
                }
            var capeTex = new MinecraftSkin3DRenderer.TextureBuffer(capePixels, 64, 32);

            var front3D = MinecraftSkin3DRenderer.Render3D(skinTex, capeTex, 160, 160, new MinecraftSkin3DRenderer.RenderOptions(YawDegrees: 0, PitchDegrees: 0, IsSlim: true));
            var hasRed = Enumerable.Range(0, front3D.Length / 4).Any(p => front3D[p * 4 + 2] > 160 && front3D[p * 4 + 1] < 80);
            TestRunner.Assert(hasRed, "3D front view missing expected red head pixels");

            var backCape3D = MinecraftSkin3DRenderer.Render3D(skinTex, capeTex, 160, 160, new MinecraftSkin3DRenderer.RenderOptions(YawDegrees: 180, PitchDegrees: 0, IsSlim: true, WalkingPose: true));
            var hasGreen = Enumerable.Range(0, backCape3D.Length / 4).Any(p => backCape3D[p * 4 + 1] > 140 && backCape3D[p * 4 + 2] < 80);
            TestRunner.Assert(hasGreen, "3D back view missing expected green cape pixels");

            var flatCape = MinecraftSkin3DRenderer.RenderCapeFlatPreview(capeTex, scale: 4);
            TestRunner.Assert(flatCape.Length == 40 * 64 * 4 && flatCape[0] == 30 && flatCape[1] == 200 && flatCape[2] == 40,
                "Flat cape nearest-neighbor preview mismatch");
            capePixels[(64 + 1) * 4 + 3] = 128;
            var translucentCape = MinecraftSkin3DRenderer.RenderCapeFlatPreview(capeTex, scale: 1);
            TestRunner.Assert(translucentCape.AsSpan(0, 4).SequenceEqual(new byte[] { 15, 100, 20, 128 }),
                "Translucent cape preview does not use premultiplied BGRA");
            return Task.CompletedTask;
        });

        // 5. 2D Real Player Head Avatar Renderer (face + hat overlay & legacy solid-hat guard)
        await runner.CheckAsync("2D player head avatar compositing & legacy flat-hat protection", () =>
        {
            var modernSkin = new byte[64 * 64 * 4];
            void Paint(byte[] buf, int w, int x, int y, byte r, byte g, byte b, byte a = 255)
            {
                var i = (y * w + x) * 4;
                buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = a;
            }

            // Face (8..15, 8..15) = warm beige; Hat top row (40..47, 8) = bright blue
            for (var y = 8; y < 16; y++)
                for (var x = 8; x < 16; x++)
                    Paint(modernSkin, 64, x, y, 240, 200, 160, 255);
            for (var x = 40; x < 48; x++)
                Paint(modernSkin, 64, x, 8, 20, 80, 250, 255);

            var avatar = MinecraftSkin3DRenderer.RenderAvatarHeadBgra(new MinecraftSkin3DRenderer.TextureBuffer(modernSkin, 64, 64), 32);
            TestRunner.Assert(avatar.Length == 32 * 32 * 4, "Avatar size mismatch");
            // Top-left (hat row) should be blue; bottom-right (bare face) should be warm beige
            TestRunner.Assert(avatar[0] == 250 && avatar[1] == 80 && avatar[2] == 20 && avatar[3] == 255, "Hat overlay pixel not composited at top");
            var bottomIdx = (31 * 32 + 31) * 4;
            TestRunner.Assert(avatar[bottomIdx] == 160 && avatar[bottomIdx + 1] == 200 && avatar[bottomIdx + 2] == 240, "Base face pixel mismatch at bottom");

            // Legacy 64x32 skin with solid opaque black hat region should ignore flat hat fill and preserve face!
            var legacySkin = new byte[64 * 32 * 4];
            for (var y = 8; y < 16; y++)
            {
                for (var x = 8; x < 16; x++) Paint(legacySkin, 64, x, y, 200, 100, 50, 255);
                for (var x = 40; x < 48; x++) Paint(legacySkin, 64, x, y, 0, 0, 0, 255);
            }
            var legacyAvatar = MinecraftSkin3DRenderer.RenderAvatarHeadBgra(new MinecraftSkin3DRenderer.TextureBuffer(legacySkin, 64, 32), 16);
            TestRunner.Assert(legacyAvatar[0] == 50 && legacyAvatar[1] == 100 && legacyAvatar[2] == 200,
                "Solid flat opaque legacy hat fill must be ignored so face remains visible");
            return Task.CompletedTask;
        });

        // Isolated temp environment for SQLite + LauncherService integration tests
        var tempRoot = Path.Combine(Path.GetTempPath(), $"SakanaTestsCore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var prevLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", tempRoot);

        try
        {
            var storageConfig = new StorageRootConfig(Path.Combine(tempRoot, "Launcher", "app"), localAppData: tempRoot);
            var store = new SqliteLauncherStore(storageConfig.DefaultDataDirectory);
            var networkOptions = new NetworkRuntimeOptions();
            using var httpClient = SakanaNetworkHandler.CreateHttpClient(networkOptions);
            var logger = new JsonFileSakanaLogger(store.DataDirectory);
            var concurrency = new DownloadConcurrencyOptions();
            var metadata = new MojangMetadataClient(httpClient, store.DataDirectory);
            var fabric = new FabricMetaClient(httpClient);
            var quilt = new QuiltMetaClient(httpClient);
            var forge = new ForgeNeoForgeMetaClient(httpClient);
            var java = new MojangJavaRuntimeManager(httpClient, store.DataDirectory, concurrency);
            var mrPack = new ModrinthModpackService(httpClient, concurrency);
            var cfPack = new CurseForgeModpackService();
            var localMods = new LocalFabricModService(store.DataDirectory);
            var localPacks = new LocalMinecraftPackService(store.DataDirectory);
            var localWorlds = new LocalMinecraftWorldService(store.DataDirectory);
            var localServers = new LocalMinecraftServerService(store.DataDirectory);
            var serverStatus = new MinecraftServerStatusService();
            var mrCatalog = new ModrinthModCatalog(httpClient, store.DataDirectory, localMods, localPacks, concurrency);
            var installer = new MinecraftInstaller(httpClient, store.DataDirectory, metadata, fabric, quilt, forge, java, mrPack, cfPack, concurrency);
            var planner = new MinecraftLaunchPlanner(store.DataDirectory, metadata, java);

            var launcher = new LauncherService(
                store, metadata, fabric, quilt, forge, mrPack, cfPack, mrCatalog,
                localMods, localPacks, localWorlds, localServers, serverStatus, java,
                installer, planner, new MinecraftProcessRunner(), logger, concurrency, networkOptions);

            await launcher.InitializeAsync();

            await runner.CheckAsync("Automatic memory is the unsaved default, adapts to mod count and available RAM, and respects manual preference", async () =>
            {
                TestRunner.Assert((await store.GetSettingsAsync()).GlobalLaunchSettings.UseAutomaticMemory, "Fresh settings did not enable automatic memory");
                int Heap(long availableMb, bool modded, int mods, bool is32Bit = false) =>
                    LaunchMemoryAdvisor.Estimate(new SystemMemorySnapshot(64 * 1024, availableMb), modded, mods, is32BitJava: is32Bit).RecommendedMaxMemoryMb;
                TestRunner.Assert(Heap(24 * 1024, false, 0) == 4096 && Heap(24 * 1024, true, 10) == 6144,
                    "Vanilla and light packs did not get their target heaps");
                TestRunner.Assert(Heap(16 * 1024, true, 200) == 10240 && Heap(8 * 1024, true, 200) == 6144,
                    "Medium packs did not scale down with available memory");
                TestRunner.Assert(Heap(24 * 1024, true, 350) == 12288 && Heap(32 * 1024, true, 530) == 16384,
                    "Large packs did not receive their intended heap tiers");
                TestRunner.Assert(Heap(24 * 1024, true, 530, is32Bit: true) == 1024 && Heap(1536, true, 200) == 1024,
                    "Low available memory or a 32-bit JVM exceeded the intended fallback heap");
                await launcher.SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings.Default with { UseAutomaticMemory = false, MaxMemoryMb = 8192 });
                var persisted = (await new SqliteLauncherStore(store.DataDirectory).GetSettingsAsync()).GlobalLaunchSettings;
                TestRunner.Assert(!persisted.UseAutomaticMemory && persisted.MaxMemoryMb == 8192, "A saved manual memory setting was changed");
                await launcher.SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings.Default);
            });

            await runner.CheckAsync("Memory preflight uses a shared heap budget and distinguishes zero from an unavailable reading", () =>
            {
                var snapshot = new SystemMemorySnapshot(8192, 6144);
                var safeManual = LaunchMemoryAdvisor.Estimate(snapshot, false, 0, 4352);
                TestRunner.Assert(!safeManual.NeedsConfirmation && safeManual.PlannedMaxMemoryMb == 4352,
                    "An intentional manual heap above the vanilla target but within the shared budget should be kept without warning.");
                var aboveBudget = LaunchMemoryAdvisor.Estimate(snapshot, false, 0, 8192);
                TestRunner.Assert(aboveBudget.AvailableHeapBudgetMb == 4608 && aboveBudget.RecommendedMaxMemoryMb == 4096 &&
                    aboveBudget.NeedsConfirmation && aboveBudget.CanUseRecommendation,
                    "Manual over-budget warning should offer the same recommendation shown in the estimate.");
                var zero = LaunchMemoryAdvisor.Estimate(new SystemMemorySnapshot(8192, 0), false, 0);
                TestRunner.Assert(zero.IsLowOnMemory && zero.NeedsConfirmation && !zero.CanUseRecommendation,
                    "Real zero available memory must prompt rather than fall back as an unknown sample.");
                var unknown = LaunchMemoryAdvisor.Estimate(default, false, 0);
                TestRunner.Assert(!unknown.NeedsConfirmation && unknown.SystemMemory.AvailableMb is null && unknown.RecommendedMaxMemoryMb == 3072,
                    "An unavailable sample is not evidence of memory pressure.");
                return Task.CompletedTask;
            });

            if (OperatingSystem.IsWindows())
            {
                await runner.CheckAsync("Closing the Windows loader installer job stops its child process", async () =>
                {
                    var jobType = typeof(MinecraftInstaller).Assembly.GetType("Sakana.Minecraft.WindowsInstallerJob", throwOnError: true)!;
                    using var job = (Microsoft.Win32.SafeHandles.SafeFileHandle)jobType.GetMethod("Create")!.Invoke(null, null)!;
                    using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" }
                    }) ?? throw new InvalidOperationException("Could not start the test child process");
                    try
                    {
                        TestRunner.Assert(jobType.GetMethod("AssignProcessToJobObject")!.Invoke(null, [job, child.SafeHandle]) is true,
                            "Could not attach the installer test process to its job");
                        job.Dispose();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        if (!child.HasExited) child.Kill(entireProcessTree: true);
                    }
                });
            }

            LauncherService OpenLauncher(SqliteLauncherStore database, IMinecraftInstaller testInstaller) => new(
                database, metadata, fabric, quilt, forge, mrPack, cfPack, mrCatalog,
                localMods, localPacks, localWorlds, localServers, serverStatus, java,
                testInstaller, planner, new MinecraftProcessRunner(), logger, concurrency, networkOptions);

            await runner.CheckAsync("An interrupted 84-file Modrinth install resumes after reopening without downloading completed files", async () =>
            {
                const int fileCount = 84;
                const int completedBeforeInterruption = 42;
                byte[] payload = [21, 48, 72, 15];
                using var cut = new CancellationTokenSource();
                var transport = new InstallResumeTransport(payload, cut, completedBeforeInterruption);
                using var http = new HttpClient(transport);
                var packService = new ModrinthModpackService(http, new DownloadConcurrencyOptions { MaxConcurrentDownloads = 1 });
                var testInstaller = new TestInstallation(async (profile, token, _) =>
                {
                    await packService.InstallAsync(profile, store.DataDirectory, cancellationToken: token);
                    return [];
                });
                var profile = new InstanceProfile(Guid.NewGuid(), "Resume 84 mods", "1.21.4", InstanceProfileState.ProfileOnly,
                    DateTimeOffset.UtcNow, ModrinthPackPath: "imports/resume.mrpack");
                TestRunner.Assert(await store.TryCreateProfileAsync(profile), "Fixture profile already exists");
                var sha1 = Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();
                var sha512 = Convert.ToHexString(SHA512.HashData(payload)).ToLowerInvariant();
                var manifest = new
                {
                    formatVersion = 1, game = "minecraft", name = "Resume pack", versionId = "1",
                    dependencies = new Dictionary<string, string> { ["minecraft"] = profile.VersionId },
                    files = Enumerable.Range(1, fileCount).Select(index => new
                    {
                        path = $"mods/mod-{index}.jar", hashes = new { sha1, sha512 }, fileSize = payload.Length,
                        downloads = new[] { $"https://cdn.modrinth.com/data/fixture/versions/v1/mod-{index}.jar" }
                    })
                };
                var importsDirectory = Path.Combine(store.DataDirectory, "imports");
                Directory.CreateDirectory(importsDirectory);
                TestRunner.CreateZip(Path.Combine(importsDirectory, "resume.mrpack"), new()
                {
                    ["modrinth.index.json"] = System.Text.Json.JsonSerializer.Serialize(manifest)
                });

                var interrupted = OpenLauncher(store, testInstaller);
                try
                {
                    await interrupted.InstallProfileAsync(profile.Id, cut.Token);
                    throw new InvalidOperationException("Expected the first installation to be interrupted");
                }
                catch (OperationCanceledException) when (cut.IsCancellationRequested) { }

                var modsDir = Path.Combine(store.DataDirectory, "instances", profile.Name, "game", "mods");
                var completed = Directory.EnumerateFiles(modsDir, "*.jar").Select(Path.GetFileName).ToHashSet();
                TestRunner.Assert(completed.Count == completedBeforeInterruption, $"Expected {completedBeforeInterruption} verified files, got {completed.Count}");
                transport.Resume();
                var reopened = OpenLauncher(new SqliteLauncherStore(store.DataDirectory), testInstaller);
                await reopened.InitializeAsync();
                reopened.ClearCompletedDownloadTasks();
                TestRunner.Assert(reopened.GetDownloadTasks().Single(t => t.ProfileId == profile.Id).State == LauncherDownloadTaskState.Resumable,
                    "Restart did not restore the resumable task");
                await reopened.InstallProfileAsync(profile.Id);
                TestRunner.Assert(transport.Requests.Count == fileCount - completedBeforeInterruption && !transport.Requests.Any(completed.Contains),
                    "Resumed download requested a file that was already verified or skipped a missing file");
                TestRunner.Assert(Directory.EnumerateFiles(modsDir, "*.jar").Count() == fileCount &&
                    (await store.GetProfileAsync(profile.Id))?.State == InstanceProfileState.Installed, "Instance did not finish installation");
                TestRunner.Assert((await store.GetInstallationRecoveryAsync(profile.Id)).Checkpoint is null, "Completed installation retained its checkpoint");
            });

            await runner.CheckAsync("Interrupted repair retains its kind, skips installations with an active lease, and honors explicit cancel", async () =>
            {
                var profile = await launcher.CreateProfileAsync("Recover repair", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var checkpoint = new InstanceInstallCheckpoint(Guid.NewGuid(), true, DateTimeOffset.UtcNow);
                await store.SaveInstallationRecoveryAsync(profile.Id, InstanceProfileState.Installing, null, new(checkpoint, null));
                var restartedStore = new SqliteLauncherStore(store.DataDirectory);
                using (InstanceInstallationLease.TryAcquire(store.DataDirectory, profile.Id) ?? throw new InvalidOperationException("Cannot acquire test lease"))
                {
                    await restartedStore.RecoverInterruptedInstallationsAsync();
                    TestRunner.Assert((await store.GetProfileAsync(profile.Id))?.State == InstanceProfileState.Installing,
                        "A concurrent launcher recovered an installation that was still running");
                }

                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var restarted = OpenLauncher(restartedStore, new TestInstallation(async (_, token, forceRevalidation) =>
                {
                    started.SetResult(forceRevalidation);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return [];
                }));
                await restarted.InitializeAsync();
                var recovery = restarted.GetDownloadTasks().Single(task => task.ProfileId == profile.Id);
                TestRunner.Assert(recovery is { Kind: LauncherDownloadTaskKind.InstanceRepair, State: LauncherDownloadTaskState.Resumable } &&
                    (await store.GetProfileAsync(profile.Id))?.State == InstanceProfileState.Installed, "Restart did not restore repair and installed state");
                var repair = restarted.RepairProfileAsync(profile.Id);
                TestRunner.Assert(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)), "Continuing a repair dropped forced revalidation");
                restarted.CancelDownloadTask(restarted.GetDownloadTasks().Single(task => task.ProfileId == profile.Id).TaskId);
                try { await repair; }
                catch (OperationCanceledException) { }
                TestRunner.Assert(restarted.GetDownloadTasks().Single(task => task.ProfileId == profile.Id).State == LauncherDownloadTaskState.Cancelled &&
                    (await store.GetInstallationRecoveryAsync(profile.Id)).Checkpoint is null, "Explicit cancel left behind a resume checkpoint");
            });

            await runner.CheckAsync("CurseForge manual files survive restart, record matching imports, and remain cleared after repair", async () =>
            {
                CurseForgeManualDownload[] required = [new(394468, 6382651), new(511319, 6091021)];
                var testInstaller = new TestInstallation((_, _, _) => Task.FromResult<IReadOnlyList<CurseForgeManualDownload>>(required));
                var profile = await launcher.CreateProfileAsync("Recover CurseForge", "1.20.1", MinecraftLoaderType.Forge, "47.3.22");
                await OpenLauncher(store, testInstaller).InstallProfileAsync(profile.Id);
                var restarted = OpenLauncher(new SqliteLauncherStore(store.DataDirectory), testInstaller);
                await restarted.InitializeAsync();
                restarted.ClearCompletedDownloadTasks();
                TestRunner.Assert(restarted.GetDownloadTasks().Single(t => t.ProfileId == profile.Id).PendingManualDownloadCount == required.Length,
                    "Restart lost the manual checklist");

                var first = Path.Combine(tempRoot, "resume-first.jar");
                var last = Path.Combine(tempRoot, "resume-last.jar");
                TestRunner.CreateZip(first, new() { ["META-INF/mods.toml"] = "first" });
                TestRunner.CreateZip(last, new() { ["META-INF/mods.toml"] = "last" });
                await localMods.ImportAsync(profile.Name, [first]); // Simulate exiting after copying, before recording the item.
                await restarted.ImportCurseForgeManualDownloadAsync(profile.Id, required[0], first);
                var afterPartial = OpenLauncher(new SqliteLauncherStore(store.DataDirectory), testInstaller);
                await afterPartial.InitializeAsync();
                TestRunner.Assert((await afterPartial.GetPendingCurseForgeDownloadsAsync(profile.Id)).SequenceEqual([required[1]]),
                    "The checklist failed to resume after importing one file");
                await afterPartial.ImportCurseForgeManualDownloadAsync(profile.Id, required[1], last);
                TestRunner.Assert(afterPartial.GetDownloadTasks().Single(t => t.ProfileId == profile.Id).State == LauncherDownloadTaskState.Completed,
                    "The task should complete after the last JAR is imported");
                TestRunner.Assert((await afterPartial.RepairProfileAsync(profile.Id)).Count == 0, "Repair asked for already imported JARs again");
            });

            // 6. SQLite v15 + Network Settings + Lifecycle Hooks + MinimizeToTray persistence
            await runner.CheckAsync("SQLite v15 migration, network settings, hooks & MinimizeToTray persistence", async () =>
            {
                await launcher.SaveNetworkSettingsAsync(DownloadSourcePreference.BmclApi, "socks5://127.0.0.1:1080");
                await launcher.SaveAfterLaunchBehaviorAsync(AfterLaunchBehavior.MinimizeToTray);
                TestRunner.Assert(networkOptions.DownloadSource == DownloadSourcePreference.BmclApi, "Runtime download source not updated");
                TestRunner.Assert(networkOptions.ProxyAddress == "socks5://127.0.0.1:1080", "Runtime proxy not updated");

                var globalLaunch = GlobalLaunchSettings.Default with
                {
                    PreLaunchCommand = "echo pre-$INST_NAME",
                    PostExitCommand = "echo post-$INST_VER"
                };
                await launcher.SaveGlobalLaunchSettingsAsync(globalLaunch);

                var loadedSettings = await launcher.GetSettingsAsync();
                TestRunner.Assert(loadedSettings.DownloadSource == DownloadSourcePreference.BmclApi, "Persisted download source mismatch");
                TestRunner.Assert(loadedSettings.ProxyAddress == "socks5://127.0.0.1:1080", "Persisted proxy mismatch");
                TestRunner.Assert(loadedSettings.AfterLaunchBehavior == AfterLaunchBehavior.MinimizeToTray, "MinimizeToTray did not persist");
                TestRunner.Assert(loadedSettings.GlobalLaunchSettings.PreLaunchCommand == "echo pre-$INST_NAME", "Global PreLaunchCommand mismatch");
                TestRunner.Assert(loadedSettings.GlobalLaunchSettings.PostExitCommand == "echo post-$INST_VER", "Global PostExitCommand mismatch");

                var profile = await launcher.CreateProfileAsync("SourcePack", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var updated = await launcher.SaveInstanceLaunchSettingsAsync(profile.Id, new InstanceLaunchSettings(
                    UseAutomaticMemory: false,
                    MinMemoryMb: 1024,
                    MaxMemoryMb: 4096,
                    JavaExecutablePath: null,
                    CustomJavaArguments: "-XX:+UseG1GC",
                    CustomEnvironmentVariables: new Dictionary<string, string>(),
                    Fullscreen: true,
                    WindowWidth: 1920,
                    WindowHeight: 1080,
                    UseGlobalSettings: false,
                    MinecraftAccountUuid: null,
                    PreLaunchCommand: "echo inst-pre",
                    PostExitCommand: "echo inst-post"));
                TestRunner.Assert(updated.PreLaunchCommand == "echo inst-pre" && updated.PostExitCommand == "echo inst-post", "Instance hooks not saved");
            });

            // 7. Java source classification & managed runtime uninstall safety
            await runner.CheckAsync("JavaRuntimeInspector classification & managed runtime uninstall safety", async () =>
            {
                var managedExe = Path.Combine(launcher.DataDirectory, "runtimes", "java-runtime-delta", "windows-x64", "java-runtime-delta", "bin", "java.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(managedExe)!);
                await File.WriteAllTextAsync(managedExe, "fake-java");

                var managedInfo = JavaRuntimeInspector.ClassifySource(managedExe, launcher.DataDirectory);
                TestRunner.Assert(managedInfo.IsManagedBySakana && managedInfo.Label == "Sakana 托管", $"Unexpected managed classification: {managedInfo}");
                TestRunner.Assert(JavaRuntimeInspector.ClassifySource(@"C:\Program Files\Android\Android Studio\jbr\bin\java.exe", launcher.DataDirectory).Label == "IDE 内置 JBR", "JBR classification mismatch");
                TestRunner.Assert(JavaRuntimeInspector.NormalizeExecutablePath("  \"C:\\Program Files\\Java\\bin\\javaw.exe\"  ") ==
                    @"C:\Program Files\Java\bin\java.exe", "Quoted javaw.exe paths should use the matching java.exe.");

                var matchesJava = typeof(MojangJavaRuntimeManager).GetMethod(
                    "IsCompatiblePreferredJava", BindingFlags.Static | BindingFlags.NonPublic)!;
                TestRunner.Assert((bool)matchesJava.Invoke(null, [21, 17, false])! &&
                    !(bool)matchesJava.Invoke(null, [8, 17, false])! &&
                    !(bool)matchesJava.Invoke(null, [21, 17, true])!,
                    "Explicit Java versions may exceed the minimum while global settings still prefer an exact match.");
                TestRunner.Assert(JavaRuntimeInspector.ClassifySource(@"C:\Users\Demo\AppData\Roaming\.minecraft\runtime\java-runtime-delta\bin\java.exe", launcher.DataDirectory).Label == "官方启动器", "Official launcher classification mismatch");

                var deleted = await launcher.UninstallManagedJavaRuntimeAsync(managedExe);
                TestRunner.Assert(deleted && !File.Exists(managedExe), "Managed Java runtime should be uninstalled");

                // External JDK outside DataDirectory/runtimes MUST be refused!
                var externalExe = Path.Combine(tempRoot, "SystemJdk", "bin", "java.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(externalExe)!);
                await File.WriteAllTextAsync(externalExe, "system-jdk");
                var refused = false;
                try { await launcher.UninstallManagedJavaRuntimeAsync(externalExe); }
                catch (InvalidOperationException) { refused = true; }
                TestRunner.Assert(refused && File.Exists(externalExe), "External JDK MUST NEVER be deleted!");
            });

            // 8. Selective instance cloning
            await runner.CheckAsync("Selective instance cloning respects InstanceCopyOptions", async () =>
            {
                var profiles = await launcher.ListProfilesAsync();
                var source = profiles.First(p => p.Name == "SourcePack");
                var sourceGameDir = Path.Combine(launcher.DataDirectory, "instances", "SourcePack", "game");
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "mods"));
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "config"));
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "resourcepacks"));
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "shaderpacks"));
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "saves", "WorldA"));
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "screenshots"));

                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "mods", "demo.jar"), "mod-bytes");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "config", "demo.toml"), "cfg=1");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "resourcepacks", "pack.zip"), "rp");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "shaderpacks", "shader.zip"), "sp");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "saves", "WorldA", "level.dat"), "world");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "saves", "WorldA", "session.lock"), "lock");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "screenshots", "shot1.png"), "png");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "servers.dat"), "srv");
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "options.txt"), "fov:0.5");

                var presetDirectory = Directory.CreateDirectory(Path.Combine(sourceGameDir, "..", ".sakana"));
                await File.WriteAllTextAsync(Path.Combine(presetDirectory.FullName, "appearance-presets.json"), "{}");
                var clonedProfile = await launcher.DuplicateProfileAsync(
                    source.Id,
                    "SelectiveClone",
                    options: new InstanceCopyOptions(
                        IncludeModsAndConfigs: true,
                        IncludeResourceAndShaderPacks: false,
                        IncludeWorlds: false,
                        IncludeScreenshots: false,
                        IncludeServerBookmarks: false));

                TestRunner.Assert(clonedProfile.CustomJavaArguments == "-XX:+UseG1GC" && clonedProfile.Fullscreen && clonedProfile.WindowWidth == 1920 && clonedProfile.WindowHeight == 1080,
                    "Clone must preserve all launch settings columns in SQLite");
                var cloneGameDir = Path.Combine(launcher.DataDirectory, "instances", "SelectiveClone", "game");
                TestRunner.Assert(File.Exists(Path.Combine(cloneGameDir, "mods", "demo.jar")), "mods should be copied");
                TestRunner.Assert(File.Exists(Path.Combine(cloneGameDir, "config", "demo.toml")), "config should be copied");
                TestRunner.Assert(!File.Exists(Path.Combine(cloneGameDir, "resourcepacks", "pack.zip")), "resourcepacks should be skipped");
                TestRunner.Assert(!File.Exists(Path.Combine(cloneGameDir, "..", ".sakana", "appearance-presets.json")), "Presets should follow the content pack copy option");
                TestRunner.Assert(!Directory.Exists(Path.Combine(cloneGameDir, "saves")), "saves should be skipped");

                var clonedWithPacks = await launcher.DuplicateProfileAsync(
                    source.Id,
                    "SelectiveCloneWithPacks",
                    options: new InstanceCopyOptions(
                        IncludeModsAndConfigs: false,
                        IncludeResourceAndShaderPacks: true,
                        IncludeWorlds: false,
                        IncludeScreenshots: false,
                        IncludeServerBookmarks: false));
                var cloneWithPacksGameDir = Path.Combine(launcher.DataDirectory, "instances", clonedWithPacks.Name, "game");
                TestRunner.Assert(File.Exists(Path.Combine(cloneWithPacksGameDir, "resourcepacks", "pack.zip")) &&
                                  File.Exists(Path.Combine(cloneWithPacksGameDir, "..", ".sakana", "appearance-presets.json")),
                    "Appearance presets and their resource/shader pack files should be copied together when the option is enabled.");
            });

            // 9. Portable instance export/inspect/import (.sakanapack)
            await runner.CheckAsync("Portable instance export, inspect, and import (.sakanapack)", async () =>
            {
                var profiles = await launcher.ListProfilesAsync();
                var source = profiles.First(p => p.Name == "SourcePack");
                var sourceGameDir = Path.Combine(launcher.DataDirectory, "instances", "SourcePack", "game");
                Directory.CreateDirectory(Path.Combine(sourceGameDir, "versions", "1.21.4"));
                await File.WriteAllTextAsync(Path.Combine(sourceGameDir, "versions", "1.21.4", "1.21.4.jar"), "mojang-jar-should-exclude");

                var archivePath = Path.Combine(tempRoot, "SourcePack.sakanapack");
                var exportResult = await launcher.ExportInstanceArchiveAsync(source.Id, archivePath);
                TestRunner.Assert(File.Exists(archivePath) && exportResult.FilesIncluded >= 7, "Export failed");

                using (var zip = ZipFile.OpenRead(archivePath))
                {
                    TestRunner.Assert(zip.GetEntry("sakana-instance.json") is not null, "Manifest missing");
                    TestRunner.Assert(zip.Entries.All(e => !e.FullName.StartsWith("game/versions/", StringComparison.OrdinalIgnoreCase)), "versions/ must be excluded");
                    TestRunner.Assert(zip.Entries.All(e => !e.FullName.EndsWith("session.lock", StringComparison.OrdinalIgnoreCase)), "session.lock must be excluded");
                }

                var description = await launcher.InspectInstanceArchiveAsync(archivePath);
                TestRunner.Assert(description.MinecraftVersion == "1.21.4" && description.IncludesMods && description.IncludesWorlds, "Inspect mismatch");

                using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Update))
                using (var writer = new StreamWriter(zip.CreateEntry("game/natives/example.txt").Open()))
                {
                    writer.Write("runtime file from archive");
                }

                var imported = await launcher.ImportInstanceArchiveAsync(archivePath, "RestoredPack");
                TestRunner.Assert(string.IsNullOrEmpty(imported.PreLaunchCommand) && string.IsNullOrEmpty(imported.PostExitCommand),
                    "Untrusted shell hook commands must be stripped on portable archive import");
                TestRunner.Assert(string.IsNullOrEmpty(imported.CustomJavaArguments) && imported.Fullscreen && imported.WindowWidth == 1920,
                    "Portable imports must strip JVM args while retaining safe launch settings");
                var restoredGameDir = Path.Combine(launcher.DataDirectory, "instances", "RestoredPack", "game");
                TestRunner.Assert(File.Exists(Path.Combine(restoredGameDir, "saves", "WorldA", "level.dat")), "World not restored");
                TestRunner.Assert(!Directory.Exists(Path.Combine(restoredGameDir, "natives")), "Runtime files must be excluded");
            });

            await runner.CheckAsync("Lifecycle hook keeps literal exclamation marks and inherits configured environment", async () =>
            {
                var profile = (await launcher.ListProfilesAsync()).First(p => p.Name == "RestoredPack");
                var plan = new MinecraftLaunchPlan(profile.Id, profile.VersionId, "java", launcher.DataDirectory, [],
                    new Dictionary<string, string> { ["SAKANA_TEST_ENV"] = "inherited" });
                var lines = new List<string>();
                void OnOutput(MinecraftGameProcessOutput entry) => lines.Add(entry.Output.Text);
                launcher.GameOutputReceived += OnOutput;
                try
                {
                    var hook = typeof(LauncherService).GetMethod("RunLifecycleHookCommandAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    await (Task)hook.Invoke(launcher, [profile, plan, "echo $INST_NAME !literal! %SAKANA_TEST_ENV%", true, CancellationToken.None])!;
                }
                finally
                {
                    launcher.GameOutputReceived -= OnOutput;
                }

                TestRunner.Assert(lines.Any(line => line.EndsWith("RestoredPack !literal! inherited", StringComparison.Ordinal)),
                    "Hook output lost the literal exclamation marks or custom environment.");
            });

            // 10. Local storage summary and safe cleanup
            await runner.CheckAsync("Local storage summary and safe cleanup", async () =>
            {
                var dlFile = Path.Combine(launcher.DataDirectory, "downloads", "temp.mrpack");
                Directory.CreateDirectory(Path.GetDirectoryName(dlFile)!);
                await File.WriteAllBytesAsync(dlFile, new byte[4096]);

                var orphanPart = Path.Combine(launcher.DataDirectory, "shared", "libraries", "broken.jar.part");
                Directory.CreateDirectory(Path.GetDirectoryName(orphanPart)!);
                await File.WriteAllBytesAsync(orphanPart, new byte[2048]);

                var oldLog = Path.Combine(launcher.DataDirectory, "logs", "old.jsonl");
                var freshLog = Path.Combine(launcher.DataDirectory, "logs", "today.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(oldLog)!);
                await File.WriteAllTextAsync(oldLog, "old-log-entry");
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-14));
                await File.WriteAllTextAsync(freshLog, "fresh-log-entry");

                var summary = await launcher.GetLocalStorageSummaryAsync();
                TestRunner.Assert(summary.OrphanPartFileCount == 1 && summary.OldLogFileCount == 1 && summary.DownloadCacheFileCount == 1, "Summary counts mismatch");

                var cleanup = await launcher.CleanupLocalDataAsync(clearDownloadCache: true, clearOrphanPartFiles: true, clearOldLogs: true);
                TestRunner.Assert(cleanup.DeletedFiles == 3 && File.Exists(freshLog), "Cleanup mismatch");
            });

            // 11. Mod JAR metadata + rich dependencies parsing (Fabric/Forge/NeoForge/Quilt/legacy)
            await runner.CheckAsync("Fabric/Forge/NeoForge/Quilt/legacy mod JAR metadata & dependency parsing", async () =>
            {
                var profile = await launcher.CreateProfileAsync("ModParserTest", "1.21.1", MinecraftLoaderType.Vanilla, null);
                profile = await launcher.UpdateProfileVersionAndLoaderAsync(profile.Id, "1.21.1", MinecraftLoaderType.NeoForge, "21.1.72");
                await store.SetProfileStateAsync(profile.Id, InstanceProfileState.Installed, null);
                var modsDir = Path.Combine(launcher.DataDirectory, "instances", "ModParserTest", "game", "mods");
                Directory.CreateDirectory(modsDir);

                TestRunner.CreateZip(Path.Combine(modsDir, "sodium-fabric.jar"), new()
                {
                    ["fabric.mod.json"] = """
                    {
                      "id": "sodium", "version": "0.6.0", "name": "Sodium",
                      "description": "Fast renderer.",
                      "authors": ["jellysquid3", {"name": "IMS212"}],
                      "contact": {"homepage": "https://modrinth.com/mod/sodium"},
                      "depends": {"minecraft": ">=1.21", "java": ">=21", "fabricloader": ">=0.16", "fabric-api": "*", "cloth-config": "*"}
                    }
                    """
                });
                TestRunner.CreateZip(Path.Combine(modsDir, "create-neoforge.jar"), new()
                {
                    ["META-INF/neoforge.mods.toml"] = """
                    [[mods]]
                    modId="create"
                    version="${file.jarVersion}"
                    displayName="Create"
                    authors="simibubi"
                    displayURL="https://example.com/create"
                    description="Aesthetic tech"
                    [[dependencies.create]]
                    modId="neoforge"
                    type="required"
                    [[dependencies.create]]
                    modId="flywheel"
                    type="required"
                    [[dependencies.create]]
                    modId="jei"
                    type="optional"
                    """,
                    ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nImplementation-Version: 6.0.2\r\n"
                });
                TestRunner.CreateZip(Path.Combine(modsDir, "jei-forge.jar"), new()
                {
                    ["META-INF/mods.toml"] = "[[mods]]\nmodId = 'jei'\nversion = \"15.2.0.27\"\ndisplayName = 'Just Enough Items'\n"
                });
                TestRunner.CreateZip(Path.Combine(modsDir, "qsl-quilt.jar"), new()
                {
                    ["quilt.mod.json"] = """{"quilt_loader":{"id":"qsl","version":"9.1.0","metadata":{"name":"Quilt Standard Libraries","contributors":{"Alice":"Author"}},"depends":["quilt_loader",{"id":"qapi","optional":false},{"id":"opt","optional":true}]}}"""
                });
                TestRunner.CreateZip(Path.Combine(modsDir, "legacy-mod.jar"), new()
                {
                    ["mcmod.info"] = """[{"modid":"ic2","name":"IndustrialCraft 2","version":"2.8.222"}]"""
                });

                var parsed = await launcher.ListLocalModsAsync(profile.Id);
                TestRunner.Assert(parsed.Count == 5, $"Expected 5 parsed mods, got {parsed.Count}");

                var sodium = parsed.Single(m => m.ModId == "sodium");
                TestRunner.Assert(sodium.Authors == "jellysquid3, IMS212" && sodium.RequiredDependencies?.Contains("fabric-api") == true && !sodium.RequiredDependencies.Contains("minecraft"), "Fabric rich parse failed");

                var create = parsed.Single(m => m.ModId == "create");
                TestRunner.Assert(create.Version == "6.0.2" && create.Authors == "simibubi" && create.RequiredDependencies?.Contains("flywheel") == true && !create.RequiredDependencies.Contains("jei"), "NeoForge rich parse failed");

                var qsl = parsed.Single(m => m.ModId == "qsl");
                TestRunner.Assert(qsl.Authors == "Alice" && qsl.RequiredDependencies?.Contains("qapi") == true && !qsl.RequiredDependencies.Contains("opt"), "Quilt rich parse failed");

                TestRunner.Assert(parsed.Single(m => m.ModId == "jei").Version == "15.2.0.27", "Forge parse failed");
                TestRunner.Assert(parsed.Single(m => m.ModId == "ic2").DisplayName == "IndustrialCraft 2", "Legacy mcmod.info parse failed");
            });

            // 12. Playtime aggregation & in-place version change
            await runner.CheckAsync("Playtime aggregation and in-place version/loader switching", async () =>
            {
                var profiles = await launcher.ListProfilesAsync();
                var target = profiles.First(p => p.Name == "SourcePack");
                var start1 = DateTimeOffset.UtcNow.AddHours(-3);
                var start2 = DateTimeOffset.UtcNow.AddHours(-1);
                await store.AddLaunchHistoryAsync(new MinecraftLaunchHistoryEntry(Guid.NewGuid(), target.Id, "1.21.4", start1, start1.AddMinutes(45), 0));
                await store.AddLaunchHistoryAsync(new MinecraftLaunchHistoryEntry(Guid.NewGuid(), target.Id, "1.21.4", start2, start2.AddMinutes(30), 0));

                var stats = await launcher.GetInstancePlaytimeStatsAsync();
                TestRunner.Assert(stats.TryGetValue(target.Id, out var s) && s.LaunchCount == 2 && Math.Abs(s.TotalPlaytime.TotalMinutes - 75) < 0.1, "Playtime stats mismatch");

                var changed = await launcher.UpdateProfileVersionAndLoaderAsync(target.Id, "25w15a", MinecraftLoaderType.Fabric, "0.16.10");
                TestRunner.Assert(changed.VersionId == "25w15a" && changed.LoaderType == MinecraftLoaderType.Fabric && changed.State == InstanceProfileState.ProfileOnly, "In-place version change failed");
            });

            // 13. Crash report listing, reading & path traversal guard
            await runner.CheckAsync("Crash report listing, reading, and path traversal safety", async () =>
            {
                var profiles = await launcher.ListProfilesAsync();
                var target = profiles.First(p => p.Name == "SourcePack");
                var crashDir = Path.Combine(launcher.DataDirectory, "instances", "SourcePack", "game", "crash-reports");
                Directory.CreateDirectory(crashDir);
                await File.WriteAllTextAsync(Path.Combine(crashDir, "crash-2026-11-27_12.00.00-client.txt"), "---- Minecraft Crash Report ----\r\n");

                var list = await launcher.ListInstanceCrashReportsAsync(target.Id);
                TestRunner.Assert(list.Count == 1, "Crash report not listed");
                TestRunner.Assert((await launcher.ReadInstanceCrashReportAsync(target.Id, list[0].FileName)).Contains("Minecraft Crash Report"), "Crash report read failed");

                var traversalRejected = false;
                try { await launcher.ReadInstanceCrashReportAsync(target.Id, "..\\..\\Sakana.db"); }
                catch (ArgumentException) { traversalRejected = true; }
                TestRunner.Assert(traversalRejected, "Path traversal MUST be rejected");
            });

            // 14. Local skin wardrobe service
            await runner.CheckAsync("LocalSkinWardrobeService save, dimension validation, model persistence, and delete", async () =>
            {
                var wardrobe = new LocalSkinWardrobeService(launcher.DataDirectory);
                static byte[] MakePngHeader(int width, int height)
                {
                    var bytes = new byte[32];
                    byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
                    Array.Copy(sig, bytes, 8);
                    BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
                    BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
                    return bytes;
                }

                var saved = await wardrobe.SaveSkinAsync("AriaSkin", MakePngHeader(64, 64), isSlim: true);
                TestRunner.Assert(saved.IsSlim && File.Exists(saved.FilePath), "Wardrobe save failed");
                await wardrobe.UpdateSkinModelAsync(saved.FilePath, isSlim: false);
                TestRunner.Assert(!(await wardrobe.ListSkinsAsync())[0].IsSlim, "UpdateSkinModelAsync failed");

                var rejected = false;
                try { await wardrobe.SaveSkinAsync("Bad", MakePngHeader(128, 128), false); }
                catch (InvalidDataException) { rejected = true; }
                TestRunner.Assert(rejected, "Invalid 128x128 skin should be rejected");

                await wardrobe.DeleteSkinAsync(saved.FilePath);
                TestRunner.Assert((await wardrobe.ListSkinsAsync()).Count == 0, "Wardrobe delete failed");
            });

            // 15. Mojang metadata snapshot & historical version filtering
            await runner.CheckAsync("MojangMetadataClient snapshot and historical version filtering", async () =>
            {
                const string manifestJson = """
                {
                  "latest": { "release": "1.21.4", "snapshot": "25w15a" },
                  "versions": [
                    { "id": "25w15a", "type": "snapshot", "url": "https://piston-meta.mojang.com/1.json", "releaseTime": "2025-04-08T12:00:00Z" },
                    { "id": "1.21.4", "type": "release", "url": "https://piston-meta.mojang.com/2.json", "releaseTime": "2024-12-03T12:00:00Z" },
                    { "id": "b1.7.3", "type": "old_beta", "url": "https://piston-meta.mojang.com/3.json", "releaseTime": "2011-07-08T12:00:00Z" },
                    { "id": "a1.2.6", "type": "old_alpha", "url": "https://piston-meta.mojang.com/4.json", "releaseTime": "2010-12-03T12:00:00Z" }
                  ]
                }
                """;
                using var mockHttp = new HttpClient(new StaticJsonHandler(HttpStatusCode.OK, manifestJson));
                var mockMeta = new MojangMetadataClient(mockHttp, launcher.DataDirectory);

                TestRunner.Assert((await mockMeta.GetVersionsAsync(false, false)).Count == 1, "Expected 1 release");
                TestRunner.Assert((await mockMeta.GetVersionsAsync(true, false)).Count == 2, "Expected 2 with snapshots");
                TestRunner.Assert((await mockMeta.GetVersionsAsync(true, true)).Count == 4, "Expected 4 with historical");
            });

            // 16. Multi-threaded HTTP Range chunked download
            await runner.CheckAsync("Multi-threaded HTTP Range chunked download", async () =>
            {
                var payload = new byte[5 * 1024 * 1024];
                new Random(42).NextBytes(payload);
                var sha1 = Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();

                var rangeHandler = new SyntheticRangeHandler(payload);
                using var rangeClient = new HttpClient(rangeHandler);
                var conc = new DownloadConcurrencyOptions { MaxConcurrentDownloads = 16 };

                var downloaderType = typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.ParallelArtifactDownloader")!;
                var artifactType = typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.InstallArtifact")!;
                var downloader = Activator.CreateInstance(downloaderType, rangeClient, conc)!;
                var artifact = Activator.CreateInstance(artifactType,
                    "big-test.jar", "https://libraries.minecraft.net/big-test.jar", sha1, (long)payload.Length, null, null, null, null, false)!;
                var array = Array.CreateInstance(artifactType, 1);
                array.SetValue(artifact, 0);

                var dlRoot = Path.Combine(tempRoot, "SegmentedDlTest");
                await (Task)downloaderType.GetMethod("DownloadAllAsync")!.Invoke(downloader, [Guid.NewGuid(), dlRoot, array, null, CancellationToken.None, false, InstallationDownloadKind.GameFiles])!;

                var assembled = await File.ReadAllBytesAsync(Path.Combine(dlRoot, "big-test.jar"));
                TestRunner.Assert(assembled.AsSpan().SequenceEqual(payload) && rangeHandler.RangeRequestCount >= 5, "Segmented download verification failed");
                TestRunner.Assert(conc.GetTelemetrySnapshot().TotalBytesTransferred >= payload.Length, "Telemetry did not record segmented bytes");

                var mismatchedRangeHandler = new SyntheticRangeHandler(payload, reportMismatchedLength: true);
                using var mismatchedRangeClient = new HttpClient(mismatchedRangeHandler);
                var fallbackDownloader = Activator.CreateInstance(downloaderType, mismatchedRangeClient, conc)!;
                var fallbackRoot = Path.Combine(tempRoot, "SegmentedDlFallback");
                await (Task)downloaderType.GetMethod("DownloadAllAsync")!.Invoke(
                    fallbackDownloader, [Guid.NewGuid(), fallbackRoot, array, null, CancellationToken.None, false, InstallationDownloadKind.GameFiles])!;
                var fallbackBytes = await File.ReadAllBytesAsync(Path.Combine(fallbackRoot, "big-test.jar"));
                TestRunner.Assert(fallbackBytes.AsSpan().SequenceEqual(payload) && mismatchedRangeHandler.RangeRequestCount == 1,
                    "A mismatched Content-Range probe must fall back to a full download.");
            });

            // 17. StorageRootConfig & instance.json sidecar
            await runner.CheckAsync("StorageRootConfig persistence & instance.json sidecar file", async () =>
            {
                var sidecarPath = Path.Combine(launcher.DataDirectory, "instances", "SourcePack", "instance.json");
                TestRunner.Assert(File.Exists(sidecarPath) && (await File.ReadAllTextAsync(sidecarPath)).Contains("\"gameDirectory\": \"game\""), "Sidecar missing");

                var customDir = Path.Combine(tempRoot, "CustomSakanaRoot");
                storageConfig.SetCustomDataDirectory(customDir);
                TestRunner.Assert(string.Equals(storageConfig.TryGetConfiguredDataDirectory(), Path.GetFullPath(customDir), StringComparison.OrdinalIgnoreCase), "Custom root did not persist");
                storageConfig.SetCustomDataDirectory(null);
                TestRunner.Assert(storageConfig.TryGetConfiguredDataDirectory() is null, "Reset root failed");
            });

            // 18. JVM normalization (low-mem experimental flag, ZGC Java-version guards, GC/heap deduplication)
            await runner.CheckAsync("JvmPresetCatalog.NormalizeJvmArguments handles ZGC, low-mem & GC dedup", () =>
            {
                var lowMem = JvmPresetCatalog.FindById("low-mem")!;
                TestRunner.Assert(lowMem.Arguments.Contains("-XX:+UnlockExperimentalVMOptions", StringComparison.Ordinal),
                    "low-mem preset must enable UnlockExperimentalVMOptions before G1NewSizePercent");

                var zgcArgs = JvmPresetCatalog.FindById("gen-zgc")!.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var normJava25 = JvmPresetCatalog.NormalizeJvmArguments(zgcArgs, 25);
                TestRunner.Assert(normJava25.Contains("-XX:+UseZGC") && !normJava25.Contains("-XX:+ZGenerational"),
                    "Java 25 must drop obsolete -XX:+ZGenerational");
                var normJava21 = JvmPresetCatalog.NormalizeJvmArguments(zgcArgs, 21);
                TestRunner.Assert(normJava21.Contains("-XX:+UseZGC") && normJava21.Contains("-XX:+ZGenerational"),
                    "Java 21 must retain -XX:+ZGenerational");
                var normJava8 = JvmPresetCatalog.NormalizeJvmArguments(zgcArgs, 8);
                TestRunner.Assert(!normJava8.Contains("-XX:+UseZGC") && !normJava8.Contains("-XX:+ZGenerational"),
                    "Java 8 must strip ZGC flags");

                var dedup = JvmPresetCatalog.NormalizeJvmArguments(
                    ["-Xms512m", "-Xmx2G", "-XX:MaxHeapSize=4G", "-XX:+UseG1GC", "-XX:+UseZGC", "-Dfml.test=1"], 21);
                TestRunner.Assert(!dedup.Any(a => a.StartsWith("-Xm") || a.StartsWith("-XX:MaxHeapSize=")), "Heap flags must be stripped");
                TestRunner.Assert(!dedup.Contains("-XX:+UseG1GC") && dedup.Contains("-XX:+UseZGC") && dedup.Contains("-Dfml.test=1"),
                    "Conflicting GC selectors must keep only the last one");
                return Task.CompletedTask;
            });

            // 19. NeoForge Maven version prefix mapping
            await runner.CheckAsync("ForgeNeoForgeMetaClient.GetNeoForgePrefix maps 1.20/1.21/26.x versions accurately", () =>
            {
                TestRunner.Assert(ForgeNeoForgeMetaClient.GetNeoForgePrefix("1.21.1") == "21.1.", "1.21.1 prefix mismatch");
                TestRunner.Assert(ForgeNeoForgeMetaClient.GetNeoForgePrefix("1.21") == "21.0.", "1.21 2-part prefix mismatch");
                TestRunner.Assert(ForgeNeoForgeMetaClient.GetNeoForgePrefix("1.20.4") == "20.4.", "1.20.4 prefix mismatch");
                TestRunner.Assert(ForgeNeoForgeMetaClient.GetNeoForgePrefix("1.20.1") == "1.20.1-", "1.20.1 legacy prefix mismatch");
                TestRunner.Assert(ForgeNeoForgeMetaClient.GetNeoForgePrefix("26.1") == "26.1.0.", "26.1 year-based prefix mismatch");
                return Task.CompletedTask;
            });

            // 20. Windows backslash preservation in SplitCommandLine & exact os.arch rule matching
            await runner.CheckAsync("SplitCommandLine preserves Windows paths & RuleMatchesWindows avoids x86 on x64", () =>
            {
                var args = MinecraftLaunchPlanner.SplitCommandLine(@"-javaagent:C:\Users\Mashi\authlib-injector.jar=https://example.com -Ddir=""C:\My Folder\\"" -Dquote=""a\""b""");
                TestRunner.Assert(args.Count == 3, $"Expected 3 args, got {args.Count}");
                TestRunner.Assert(args[0] == @"-javaagent:C:\Users\Mashi\authlib-injector.jar=https://example.com", $"Backslashes corrupted: {args[0]}");
                TestRunner.Assert(args[1] == @"-Ddir=C:\My Folder\", $"Quoted trailing backslash mismatch: {args[1]}");
                TestRunner.Assert(args[2] == @"-Dquote=a""b", $"Escaped quote mismatch: {args[2]}");

                TestRunner.Assert(!MinecraftInstaller.MatchesArchitecture("x86", System.Runtime.InteropServices.Architecture.X64),
                    "x86 rule must NEVER match 64-bit Windows (X64)");
                TestRunner.Assert(MinecraftInstaller.MatchesArchitecture("x86_64", System.Runtime.InteropServices.Architecture.X64),
                    "x86_64 rule must match X64");
                TestRunner.Assert(MinecraftInstaller.MatchesArchitecture("arm64", System.Runtime.InteropServices.Architecture.Arm64),
                    "arm64 rule must match Arm64");
                return Task.CompletedTask;
            });

            // 21. Multi-line CustomJavaArguments validation
            await runner.CheckAsync("Multi-line CustomJavaArguments pass validation while rejecting NUL controls", async () =>
            {
                var profiles = await launcher.ListProfilesAsync();
                var target = profiles.First(p => p.Name == "SourcePack");
                var multiLineSaved = await launcher.SaveInstanceLaunchSettingsAsync(target.Id, new InstanceLaunchSettings(
                    UseAutomaticMemory: false,
                    MinMemoryMb: 1024,
                    MaxMemoryMb: 4096,
                    JavaExecutablePath: null,
                    CustomJavaArguments: "-XX:+UseG1GC\r\n-XX:MaxGCPauseMillis=100\t-Dfile.encoding=UTF-8",
                    CustomEnvironmentVariables: new Dictionary<string, string>(),
                    Fullscreen: false,
                    WindowWidth: 1280,
                    WindowHeight: 720,
                    UseGlobalSettings: false));
                TestRunner.Assert(multiLineSaved.CustomJavaArguments.Contains("-XX:MaxGCPauseMillis=100"), "Multi-line JVM args did not save");

                var rejectedControl = false;
                try
                {
                    await launcher.SaveInstanceLaunchSettingsAsync(target.Id, new InstanceLaunchSettings(
                        UseAutomaticMemory: true, 512, 4096, null, "-XX:+UseG1GC\0bad", new Dictionary<string, string>(), false, 854, 480, false));
                }
                catch (ArgumentException) { rejectedControl = true; }
                TestRunner.Assert(rejectedControl, "Control characters like NUL must still be rejected");
            });

            // 22. SQLite WAL checkpoint & instance rename/delete world backup lifecycle
            await runner.CheckAsync("SQLite WAL checkpoint & rename/delete preserve/clean managed world backups", async () =>
            {
                await launcher.CheckpointDatabaseAsync();

                var bpProfile = await launcher.CreateProfileAsync("BackupLifecycleA", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var oldBackupDir = Path.Combine(launcher.DataDirectory, "backups", "worlds", "BackupLifecycleA");
                Directory.CreateDirectory(oldBackupDir);
                await File.WriteAllTextAsync(Path.Combine(oldBackupDir, "snap.zip"), "zip-data");

                var renamed = await launcher.RenameProfileAsync(bpProfile.Id, "BackupLifecycleB");
                var newBackupDir = Path.Combine(launcher.DataDirectory, "backups", "worlds", "BackupLifecycleB");
                TestRunner.Assert(!Directory.Exists(oldBackupDir) && File.Exists(Path.Combine(newBackupDir, "snap.zip")),
                    "Renaming profile must move its managed world backups folder");
                TestRunner.Assert(File.Exists(Path.Combine(launcher.DataDirectory, "instances", "BackupLifecycleB", "instance.json")),
                    "Renaming profile must refresh instance.json sidecar");

                await launcher.DeleteProfileAsync(renamed.Id);
                TestRunner.Assert(!Directory.Exists(newBackupDir), "Deleting profile must clean up its managed world backups folder");
            });

            // 23. Buffered game log writer (rapid burst persistence, flush-on-read, safe clear/handle release)
            await runner.CheckAsync("Buffered game log writer flushes on read & releases handle on clear", async () =>
            {
                var logProfile = await launcher.CreateProfileAsync("BufferedLogTest", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var persistMethod = typeof(LauncherService).GetMethod("PersistGameOutputAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new Exception("PersistGameOutputAsync not found");
                for (var i = 0; i < 120; i++)
                {
                    var entry = new MinecraftGameProcessOutput(
                        logProfile.Id,
                        logProfile.VersionId,
                        new MinecraftProcessOutput(DateTimeOffset.UtcNow, MinecraftOutputStream.StandardOutput, $"[INFO] burst-line-{i}"));
                    await (Task)persistMethod.Invoke(launcher, [entry])!;
                }

                var readBack = await launcher.ReadInstanceGameOutputLogAsync(logProfile.Id, 500);
                TestRunner.Assert(readBack.Count == 120 && readBack[^1].Output.Text == "[INFO] burst-line-119",
                    $"Expected 120 buffered log lines flushed on read, got {readBack.Count}");

                await launcher.ClearInstanceGameOutputLogAsync(logProfile.Id);
                var afterClear = await launcher.ReadInstanceGameOutputLogAsync(logProfile.Id, 500);
                TestRunner.Assert(afterClear.Count == 0, "Log file should be cleanly deleted after closing buffered writer");
                await launcher.DeleteProfileAsync(logProfile.Id);
            });

            // 24. BMCLAPI mirror circuit breaker & authenticated proxy parsing
            await runner.CheckAsync("BMCLAPI mirror circuit breaker trips after 4 failures & proxy parses credentials", async () =>
            {
                var cbOpts = new NetworkRuntimeOptions
                {
                    DownloadSource = DownloadSourcePreference.BmclApi,
                    ProxyAddress = "http://alice:s3cr%40t@127.0.0.1:7890"
                };
                var proxy = new SakanaDynamicWebProxy(cbOpts);
                var cred = proxy.Credentials?.GetCredential(new Uri("https://example.com"), "Basic");
                TestRunner.Assert(cred is not null && cred.UserName == "alice" && cred.Password == "s3cr@t",
                    "SakanaDynamicWebProxy must parse URL-encoded proxy credentials");

                TestRunner.Assert(!cbOpts.IsMirrorCircuitOpen, "Circuit should start closed");
                for (var i = 0; i < NetworkRuntimeOptions.MirrorCircuitFailureThreshold - 1; i++)
                {
                    TestRunner.Assert(!cbOpts.RecordMirrorFailure(), $"Circuit tripped too early at failure {i + 1}");
                }

                TestRunner.Assert(cbOpts.RecordMirrorFailure(TimeSpan.FromMinutes(1)) && cbOpts.IsMirrorCircuitOpen,
                    "Circuit must trip open on threshold failure");

                // Verify SakanaNetworkHandler bypasses BMCLAPI completely while circuit is open
                var observedHosts = new List<string>();
                using var handler = new SakanaNetworkHandler(cbOpts, new HostRecordingHandler(observedHosts));
                using var client = new HttpClient(handler);
                using var resp = await client.GetAsync("https://libraries.minecraft.net/test.jar");
                TestRunner.Assert(resp.IsSuccessStatusCode && observedHosts.Count == 1 && observedHosts[0] == "libraries.minecraft.net",
                    $"Open circuit must route directly to official host, saw: {string.Join(',', observedHosts)}");

                cbOpts.RecordMirrorSuccess();
                TestRunner.Assert(!cbOpts.IsMirrorCircuitOpen && cbOpts.ConsecutiveMirrorFailures == 0,
                    "RecordMirrorSuccess must reset circuit breaker");
            });

            // 25. Non-deadlocking TryAcquire leases & shared ParallelArtifactDownloader pool
            await runner.CheckAsync("DownloadConcurrencyOptions.TryAcquire bounds segmented leases & shares downloader pool", () =>
            {
                var poolOpts = new DownloadConcurrencyOptions(maxConcurrentDownloads: 3);
                var leases = new List<IDisposable>();
                try
                {
                    for (var i = 0; i < 3; i++)
                    {
                        TestRunner.Assert(poolOpts.TryAcquire(out var lease) && lease is not null, $"Expected slot {i + 1}");
                        leases.Add(lease!);
                    }

                    TestRunner.Assert(!poolOpts.TryAcquire(out var overflow) && overflow is null,
                        "TryAcquire must return false without blocking when limit is reached");
                    leases[0].Dispose();
                    leases.RemoveAt(0);
                    TestRunner.Assert(poolOpts.TryAcquire(out var reclaimed) && reclaimed is not null,
                        "TryAcquire must succeed after a lease is disposed");
                    leases.Add(reclaimed!);
                }
                finally
                {
                    foreach (var l in leases) l.Dispose();
                }

                var downloaderType = typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.ParallelArtifactDownloader")!;
                var getShared = downloaderType.GetMethod("GetOrCreateShared", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
                using var hc = new HttpClient();
                var d1 = getShared.Invoke(null, [hc, poolOpts]);
                var d2 = getShared.Invoke(null, [hc, poolOpts]);
                TestRunner.Assert(ReferenceEquals(d1, d2), "Services sharing DownloadConcurrencyOptions + HttpClient must share one downloader scheduler");
                return Task.CompletedTask;
            });

            // 26. Modern Forge 1.20.1 & NeoForge 1.21.1 artifact validation (no versions/<id>/<id>.jar)
            await runner.CheckAsync("Modern Forge 1.20.1 & NeoForge 1.21.1 installer artifact detection without version client jar", async () =>
            {
                var hasArtifactsMethod = typeof(MinecraftInstaller).GetMethod(
                    "HasInstalledForgeFamilyArtifacts",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new Exception("HasInstalledForgeFamilyArtifacts not found");
                var metaType = typeof(MinecraftInstaller).Assembly.GetType("Sakana.Minecraft.MojangVersionMetadata")!;

                var forgeDataDir = Path.Combine(tempRoot, "ModernForgeTest");
                var forgeGameDir = Path.Combine(forgeDataDir, "instances", "ForgeInst", "game");
                Directory.CreateDirectory(Path.Combine(forgeGameDir, "versions", "1.20.1-forge-47.4.29"));

                var forgeMeta = System.Text.Json.JsonSerializer.Deserialize(
                    """{"id":"1.20.1-forge-47.4.29","inheritsFrom":"1.20.1","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[]}""",
                    metaType,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

                // Empty install must return false
                var emptyOk = (bool)hasArtifactsMethod.Invoke(null, [forgeDataDir, forgeGameDir, forgeMeta, MinecraftLoaderType.Forge, "1.20.1", "47.4.29"])!;
                TestRunner.Assert(!emptyOk, "Empty Forge directory must fail artifact check");

                // Modern Forge processor output in game/libraries/net/minecraftforge/forge/1.20.1-47.4.29/
                var forgeClientJar = Path.Combine(forgeGameDir, "libraries", "net", "minecraftforge", "forge", "1.20.1-47.4.29", "forge-1.20.1-47.4.29-client.jar");
                Directory.CreateDirectory(Path.GetDirectoryName(forgeClientJar)!);
                await File.WriteAllBytesAsync(forgeClientJar, [0x50, 0x4B, 0x03, 0x04]);

                var forgeOk = (bool)hasArtifactsMethod.Invoke(null, [forgeDataDir, forgeGameDir, forgeMeta, MinecraftLoaderType.Forge, "1.20.1", "47.4.29"])!;
                TestRunner.Assert(forgeOk, "Modern Forge 1.20.1 patched client jar in libraries/ must pass artifact check");

                // Modern NeoForge 1.21.1 processor output in game/libraries/net/neoforged/neoforge/21.1.268/
                var neoGameDir = Path.Combine(forgeDataDir, "instances", "NeoInst", "game");
                var neoMeta = System.Text.Json.JsonSerializer.Deserialize(
                    """{"id":"neoforge-21.1.268","inheritsFrom":"1.21.1","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[]}""",
                    metaType,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                var neoClientJar = Path.Combine(neoGameDir, "libraries", "net", "neoforged", "neoforge", "21.1.268", "neoforge-21.1.268-client.jar");
                Directory.CreateDirectory(Path.GetDirectoryName(neoClientJar)!);
                await File.WriteAllBytesAsync(neoClientJar, [0x50, 0x4B, 0x03, 0x04]);

                var neoOk = (bool)hasArtifactsMethod.Invoke(null, [forgeDataDir, neoGameDir, neoMeta, MinecraftLoaderType.NeoForge, "1.21.1", "21.1.268"])!;
                TestRunner.Assert(neoOk, "Modern NeoForge 1.21.1 patched client jar in libraries/ must pass artifact check");
            });

            // 27. BootstrapLauncher -DignoreList appends inherited vanilla client jar filename
            await runner.CheckAsync("MinecraftLaunchPlanner appends inherited vanilla client jar to BootstrapLauncher ignoreList", () =>
            {
                var ensureIgnore = typeof(MinecraftLaunchPlanner).GetMethod(
                    "EnsureClientJarIgnoredForBootstrapLauncher",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new Exception("EnsureClientJarIgnoredForBootstrapLauncher not found");

                var jvmArgs = new List<string>
                {
                    "-Djava.net.preferIPv6Addresses=system",
                    "-DignoreList=client-extra,neoforge-21.1.268.jar"
                };
                ensureIgnore.Invoke(null, [jvmArgs, @"C:\game\versions\1.21.1\1.21.1.jar"]);
                TestRunner.Assert(jvmArgs[1] == "-DignoreList=client-extra,neoforge-21.1.268.jar,1.21.1.jar",
                    $"Expected 1.21.1.jar appended to ignoreList, got: {jvmArgs[1]}");

                // Calling again must not duplicate 1.21.1.jar
                ensureIgnore.Invoke(null, [jvmArgs, @"C:\game\versions\1.21.1\1.21.1.jar"]);
                TestRunner.Assert(jvmArgs[1] == "-DignoreList=client-extra,neoforge-21.1.268.jar,1.21.1.jar",
                    $"ignoreList must not duplicate 1.21.1.jar, got: {jvmArgs[1]}");
                return Task.CompletedTask;
            });

            // 28. SakanaNetworkHandler HTTP 404 on BMCLAPI falls back to official without tripping circuit breaker
            await runner.CheckAsync("SakanaNetworkHandler 404 on BMCLAPI falls back to official without tripping circuit breaker", async () =>
            {
                var opts = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                var hosts = new List<string>();
                using var handler = new SakanaNetworkHandler(opts, new Mirror404FallbackHandler(hosts));
                using var client = new HttpClient(handler);

                for (var i = 0; i < 6; i++)
                {
                    using var resp = await client.GetAsync("https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.268/neoforge-21.1.268-installer.jar.sha1");
                    TestRunner.Assert(resp.IsSuccessStatusCode, $"Expected fallback 200 on iteration {i}");
                }

                TestRunner.Assert(!opts.IsMirrorCircuitOpen && opts.ConsecutiveMirrorFailures == 0,
                    $"HTTP 404 on BMCLAPI must NOT trip circuit breaker (failures={opts.ConsecutiveMirrorFailures}, open={opts.IsMirrorCircuitOpen})");
                TestRunner.Assert(hosts.Contains("bmclapi2.bangbang93.com") && hosts.Contains("maven.neoforged.net"),
                    $"Expected BMCLAPI try + official fallback, got: {string.Join(',', hosts)}");
            });

            await runner.CheckAsync("Auto routing returns the original upstream error after mirror fallback", async () =>
            {
                var options = new NetworkRuntimeOptions
                {
                    DownloadSource = DownloadSourcePreference.Auto
                };
                var hosts = new List<string>();
                using var http = new HttpClient(new SakanaNetworkHandler(
                    options, new Mirror404FallbackHandler(hosts, HttpStatusCode.ServiceUnavailable)));
                using var response = await http.GetAsync("https://libraries.minecraft.net/test.jar");
                TestRunner.Assert(response.StatusCode == HttpStatusCode.ServiceUnavailable &&
                    hosts.SequenceEqual(["libraries.minecraft.net", "bmclapi2.bangbang93.com"]),
                    "Auto mode should send the official and mirror requests once each.");
            });

            await runner.CheckAsync("Mirror health includes verified response bodies and unhashed artifacts use upstream", async () =>
            {
                byte[] payload = [2, 3, 4];
                var hash = Convert.ToHexString(SHA1.HashData(payload));
                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                var transport = new MirrorArtifactResponseHandler(payload);
                using var http = new HttpClient(new SakanaNetworkHandler(options, transport));
                var downloaderType = typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.ParallelArtifactDownloader")!;
                var artifactType = typeof(SakanaNetworkHandler).Assembly.GetType("Sakana.Minecraft.InstallArtifact")!;
                var downloader = Activator.CreateInstance(downloaderType, http, null)!;
                var root = Path.Combine(tempRoot, "MirrorHealth");
                for (var i = 0; i <= NetworkRuntimeOptions.MirrorCircuitFailureThreshold; i++)
                {
                    var artifacts = Array.CreateInstance(artifactType, 1);
                    var filename = $"artifact-{i}.jar";
                    artifacts.SetValue(Activator.CreateInstance(artifactType,
                        filename, $"https://libraries.minecraft.net/{filename}", i == 0 ? null : hash, null, null, null, null, null, false), 0);
                    await (Task)downloaderType.GetMethod("DownloadAllAsync")!.Invoke(
                        downloader, [Guid.NewGuid(), root, artifacts, null, CancellationToken.None, false, InstallationDownloadKind.GameFiles])!;
                    TestRunner.Assert((await File.ReadAllBytesAsync(Path.Combine(root, filename))).SequenceEqual(payload),
                        "Only the verified bytes or official unmirrored bytes may be stored.");
                }

                TestRunner.Assert(transport.Hosts[0] == "libraries.minecraft.net", "The unhashed artifact must bypass the mirror.");
                TestRunner.Assert(options.IsMirrorCircuitOpen, "Repeated invalid mirror bodies must trip the circuit.");
            });

            await runner.CheckAsync("Forge family installer requires an official checksum regardless of download source", async () =>
            {
                const string installerUrl = "https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.251/neoforge-21.1.251-installer.jar";
                var officialSha512Url = installerUrl + ".sha512";
                var officialSha1Url = installerUrl + ".sha1";
                var sha512 = new string('a', 128);
                var sha1 = new string('b', 40);
                var fetch = typeof(MinecraftInstaller).GetMethod("FetchInstallerChecksumsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var requestedUrls = new List<string>();

                async Task<(string? Sha1, string? Sha512)> FetchAsync(
                    DownloadSourcePreference source, IReadOnlyDictionary<string, string> responses)
                {
                    requestedUrls.Clear();
                    var options = new NetworkRuntimeOptions
                    {
                        DownloadSource = source
                    };
                    using var client = new HttpClient(new SakanaNetworkHandler(options, new StaticJsonRouteHandler(responses, requestedUrls)));
                    var installer = new MinecraftInstaller(client, tempRoot, null!, null!, null!, null!, null!, null!, null!,
                        networkRuntimeOptions: options);
                    return await (Task<(string?, string?)>)fetch.Invoke(installer, [installerUrl, CancellationToken.None])!;
                }

                foreach (var source in Enum.GetValues<DownloadSourcePreference>())
                {
                    var preferred = await FetchAsync(source, new Dictionary<string, string>
                    {
                        [officialSha512Url] = sha512.ToUpperInvariant() + "  neoforge-21.1.251-installer.jar\n",
                        [officialSha1Url] = sha1
                    });
                    TestRunner.Assert(preferred == (null, sha512) && requestedUrls.SequenceEqual([officialSha512Url]),
                        $"{source} must use the official SHA-512 where available.");
                }

                var fallback = await FetchAsync(DownloadSourcePreference.BmclApi, new Dictionary<string, string>
                {
                    [officialSha512Url] = "<html>invalid checksum</html>",
                    [officialSha1Url] = sha1
                });
                TestRunner.Assert(fallback == (sha1, null) && requestedUrls.SequenceEqual([officialSha512Url, officialSha1Url]),
                    "An invalid SHA-512 response must fall back to official SHA-1.");

                var mirrorSha1Url = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri(officialSha1Url))!.AbsoluteUri;
                try
                {
                    await FetchAsync(DownloadSourcePreference.BmclApi, new Dictionary<string, string> { [mirrorSha1Url] = sha1 });
                    throw new Exception("A mirror cannot supply the trusted installer checksum.");
                }
                catch (HttpRequestException exception)
                {
                    TestRunner.Assert(requestedUrls.SequenceEqual([officialSha512Url, officialSha1Url]) &&
                        exception.Message.Contains("maven.neoforged.net", StringComparison.Ordinal),
                        "The install must stop and name the upstream host when neither official checksum is available.");
                }
            });

            await runner.CheckAsync("Fabric loader downloads can use mirrors only with verified official checksums", async () =>
            {
                const string repository = "https://maven.fabricmc.net";
                const string loaderPath = "/net/fabricmc/fabric-loader/0.16.14/fabric-loader-0.16.14.jar";
                const string intermediaryPath = "/net/fabricmc/intermediary/1.21.1/intermediary-1.21.1.jar";
                const string absentPath = "/net/fabricmc/intermediary/1.21.2/intermediary-1.21.2.jar";
                const string pinnedPath = "/net/fabricmc/fabric-loader/0.16.13/fabric-loader-0.16.13.jar";
                const string thirdPartyPath = "/org/ow2/asm/asm/9.8/asm-9.8.jar";
                var sha512 = new string('a', 128);
                var sha1 = new string('b', 40);
                var routes = new Dictionary<string, string>
                {
                    [repository + loaderPath + ".sha512"] = sha512.ToUpperInvariant(),
                    [repository + intermediaryPath + ".sha512"] = "<html>not a checksum</html>",
                    [repository + intermediaryPath + ".sha1"] = sha1,
                    ["https://bmclapi2.bangbang93.com/maven" + absentPath + ".sha1"] = sha1
                };
                var expectedRequests = new[]
                {
                    repository + loaderPath + ".sha512",
                    repository + intermediaryPath + ".sha512",
                    repository + intermediaryPath + ".sha1",
                    repository + absentPath + ".sha512",
                    repository + absentPath + ".sha1"
                };

                var artifactType = typeof(MinecraftInstaller).Assembly.GetType("Sakana.Minecraft.InstallArtifact")!;
                var listType = typeof(List<>).MakeGenericType(artifactType);
                var enrich = typeof(MinecraftInstaller).GetMethod(
                    "AddFabricLibraryChecksumsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var sha1Property = artifactType.GetProperty("Sha1")!;
                var sha512Property = artifactType.GetProperty("Sha512")!;

                object CreateArtifact(string url, string? existingSha1 = null) => Activator.CreateInstance(
                    artifactType, Path.GetFileName(new Uri(url).AbsolutePath), url, existingSha1,
                    null, null, null, null, null, false)!;

                (string? Sha1, string? Sha512) Checksums(object? artifact) =>
                    ((string?)sha1Property.GetValue(artifact), (string?)sha512Property.GetValue(artifact));

                foreach (var source in Enum.GetValues<DownloadSourcePreference>())
                {
                    var requestedUrls = new List<string>();
                    var options = new NetworkRuntimeOptions { DownloadSource = source };
                    using var http = new HttpClient(new SakanaNetworkHandler(
                        options, new StaticJsonRouteHandler(routes, requestedUrls)));
                    var installer = new MinecraftInstaller(http, tempRoot, null!, null!, null!, null!, null!, null!, null!,
                        networkRuntimeOptions: options);
                    var artifacts = (System.Collections.IList)Activator.CreateInstance(listType)!;
                    artifacts.Add(CreateArtifact(repository + loaderPath));
                    artifacts.Add(CreateArtifact(repository + intermediaryPath));
                    artifacts.Add(CreateArtifact(repository + absentPath));
                    artifacts.Add(CreateArtifact(repository + pinnedPath, sha1));
                    artifacts.Add(CreateArtifact(repository + thirdPartyPath));
                    artifacts.Add(CreateArtifact("https://maven.example.com" + loaderPath));

                    await (Task)enrich.Invoke(installer, [artifacts, CancellationToken.None])!;

                    if (source == DownloadSourcePreference.Official)
                    {
                        TestRunner.Assert(requestedUrls.Count == 0 &&
                            Checksums(artifacts[0]) == (null, null) && Checksums(artifacts[1]) == (null, null),
                            "Official source should keep its direct download path without extra checksum requests.");
                    }
                    else
                    {
                        TestRunner.Assert(requestedUrls.Order().SequenceEqual(expectedRequests.Order()),
                            $"{source} must get checksums only from official Fabric Maven for eligible, unhashed Fabric artifacts.");
                        TestRunner.Assert(Checksums(artifacts[0]) == (null, sha512) &&
                            Checksums(artifacts[1]) == (sha1, null),
                            $"{source} must prefer official SHA-512 and use official SHA-1 as fallback.");
                    }

                    TestRunner.Assert(Checksums(artifacts[2]) == (null, null) &&
                        Checksums(artifacts[3]) == (sha1, null) &&
                        Checksums(artifacts[4]) == (null, null) && Checksums(artifacts[5]) == (null, null),
                        "Missing official checksums retain direct download, and other or already pinned files stay unchanged.");
                }
            });

            // 29. ForgeNeoForgeMetaClient BMCLAPI per-version fast JSON + persistent disk cache
            await runner.CheckAsync("ForgeNeoForgeMetaClient BMCLAPI fast JSON endpoint & persistent disk cache", async () =>
            {
                var cacheDir = Path.Combine(tempRoot, "MetaCacheTest");
                var opts = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                var requestUrls = new List<string>();
                using var bmclHttp = new HttpClient(new BmclLoaderJsonHandler(requestUrls));
                var client1 = new ForgeNeoForgeMetaClient(bmclHttp, cacheDir, opts);

                var neoVersions = await client1.GetVersionsAsync(MinecraftLoaderType.NeoForge, "1.21.1");
                TestRunner.Assert(neoVersions.Count == 2 && neoVersions[0].Version == "21.1.268" && neoVersions[0].IsStable,
                    $"Unexpected NeoForge versions from BMCLAPI JSON: {string.Join(',', neoVersions.Select(v => v.Version))}");
                TestRunner.Assert(requestUrls.Any(u => u.Contains("bmclapi2.bangbang93.com/neoforge/list/1.21.1")),
                    $"Expected fast BMCLAPI NeoForge JSON URL, saw: {string.Join(',', requestUrls)}");

                // A fresh ForgeNeoForgeMetaClient pointing to the same dataDirectory must serve from disk with ZERO HTTP calls
                var secondUrls = new List<string>();
                using var offlineHttp = new HttpClient(new BmclLoaderJsonHandler(secondUrls));
                var client2 = new ForgeNeoForgeMetaClient(offlineHttp, cacheDir, opts);
                var cachedVersions = await client2.GetVersionsAsync(MinecraftLoaderType.NeoForge, "1.21.1");
                TestRunner.Assert(cachedVersions.Count == 2 && cachedVersions[0].Version == "21.1.268" && secondUrls.Count == 0,
                    $"Expected 0 HTTP calls when warm disk cache exists, got {secondUrls.Count}");
            });

            // 30. DownloadTelemetryTracker burst smoothing (no 0.5s 2x-4x spike)
            await runner.CheckAsync("DownloadTelemetryTracker smooths instantaneous bursts over >= 1.0s denominator", () =>
            {
                var tracker = new DownloadTelemetryTracker();
                using var scope = tracker.TrackConnection();
                const long tenMb = 10L * 1024 * 1024;
                tracker.RecordBytes(tenMb);
                var speed = tracker.GetCurrentBytesPerSecond();
                TestRunner.Assert(speed > 0 && speed <= tenMb * 1.05,
                    $"10 MB burst in 1 tick should be smoothed over >=1.0s (<=10.5 MB/s), got {speed / (1024d * 1024d):0.00} MB/s");
                return Task.CompletedTask;
            });

            // 31. ModrinthModpackService accepts ForgeCDN + prioritizes Modrinth + client-overrides precedence
            await runner.CheckAsync("ModrinthModpackService accepts ForgeCDN mirrors & enforces client-overrides precedence", async () =>
            {
                var packZip = Path.Combine(tempRoot, "mixed-hosts-pack.zip");
                var dummySha1 = new string('a', 40);
                var dummySha512 = new string('b', 128);
                var indexJson = $$"""
                {
                  "game": "minecraft",
                  "formatVersion": 1,
                  "versionId": "1.6.8",
                  "name": "WonderShopTest",
                  "dependencies": { "minecraft": "1.21.1", "neoforge": "21.1.251" },
                  "files": [
                    {
                      "path": "mods/architectury.jar",
                      "hashes": { "sha1": "{{dummySha1}}", "sha512": "{{dummySha512}}" },
                      "downloads": [
                        "https://mediafilez.forgecdn.net/files/1/2/architectury.jar",
                        "https://cdn.modrinth.com/data/lhGA9TYQ/versions/1/architectury.jar"
                      ],
                      "fileSize": 100
                    },
                    {
                      "path": "mods/forgecdn-only.jar",
                      "hashes": { "sha1": "{{dummySha1}}", "sha512": "{{dummySha512}}" },
                      "downloads": [
                        "https://mediafilez.forgecdn.net/files/3/4/forgecdn-only.jar",
                        "https://edge.forgecdn.net/files/3/4/forgecdn-only.jar"
                      ],
                      "fileSize": 200
                    }
                  ]
                }
                """;
                using (var fs = File.Create(packZip))
                using (var z = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
                {
                    void AddText(string name, string text)
                    {
                        var e = z.CreateEntry(name);
                        using var sw = new StreamWriter(e.Open(), System.Text.Encoding.UTF8);
                        sw.Write(text);
                    }
                    AddText("modrinth.index.json", indexJson);
                    AddText("overrides/config/test.txt", "shared-value");
                    AddText("client-overrides/config/test.txt", "client-wins");
                }

                using var dummyHttp = new HttpClient();
                var mpSvc = new ModrinthModpackService(dummyHttp);
                var desc = await mpSvc.InspectAsync(packZip);
                TestRunner.Assert(desc.Name == "WonderShopTest" && desc.LoaderType == MinecraftLoaderType.NeoForge && desc.RequiredClientFiles == 2,
                    $"Mixed Modrinth+ForgeCDN mrpack inspect failed: {desc.Name}/{desc.LoaderType}/{desc.RequiredClientFiles}");

                // Verify client-overrides deduplication wins over overrides
                var enumMethod = typeof(ModrinthModpackService).GetMethod("EnumerateOverrideEntries", BindingFlags.Static | BindingFlags.NonPublic)!;
                using var readZip = System.IO.Compression.ZipFile.OpenRead(packZip);
                var entries = (System.Collections.IList)enumMethod.Invoke(null, [readZip])!;
                TestRunner.Assert(entries.Count == 1, $"Expected deduplicated override count=1, got {entries.Count}");
                var winningEntry = (System.IO.Compression.ZipArchiveEntry)entries[0]!.GetType().GetField("Item1")!.GetValue(entries[0])!;
                using var sr = new StreamReader(winningEntry.Open());
                TestRunner.Assert(sr.ReadToEnd() == "client-wins", "client-overrides MUST take precedence over overrides");
            });

            // 32. LocalFabricModService loader-aware metadata, multiline TOML, side=SERVER & Jar-in-Jar provides
            await runner.CheckAsync("LocalFabricModService loader-aware priority, multiline TOML, SERVER skip & Jar-in-Jar", async () =>
            {
                var instName = "LoaderAwareModTest";
                var modsDir = Path.Combine(tempRoot, "ModServiceRoot", "instances", instName, "game", "mods");
                Directory.CreateDirectory(modsDir);

                // Multi-loader JAR containing BOTH fabric.mod.json (depends on fabric-api) and neoforge.mods.toml (multiline description + SERVER dep + required dep)
                var multiJar = Path.Combine(modsDir, "multi-loader.jar");
                using (var fs = File.Create(multiJar))
                using (var z = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("fabric.mod.json").Open()))
                        sw.Write("""{"id":"multi","name":"Multi","version":"1.0","provides":["multi_alias"],"depends":{"fabric-api":"*"}}""");
                    using (var sw = new StreamWriter(z.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                        sw.Write("""
                            [[mods]]
                            modId="multi"
                            displayName="MultiNeo"
                            version="1.0"
                            description='''
                            Line 1
                            modId="fake_inside_description"
                            '''
                            [[dependencies.multi]]
                            modId="server_only_dep"
                            type="required"
                            side="SERVER"
                            [[dependencies.multi]]
                            modId="architectury"
                            type="required"
                            side="BOTH"
                            """);

                    // Nested Jar-in-Jar bundled library
                    using var innerMs = new MemoryStream();
                    using (var innerZip = new System.IO.Compression.ZipArchive(innerMs, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                    using (var sw = new StreamWriter(innerZip.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                        sw.Write("[[mods]]\nmodId=\"bundled_lib\"\ndisplayName=\"Bundled\"\nversion=\"1.0\"\n");
                    var jEntry = z.CreateEntry("META-INF/jars/bundled-1.0.jar");
                    using (var jStream = jEntry.Open())
                        jStream.Write(innerMs.ToArray());
                }

                var svc = new LocalFabricModService(Path.Combine(tempRoot, "ModServiceRoot"));
                var neoMods = await svc.ListAsync(instName, MinecraftLoaderType.NeoForge);
                TestRunner.Assert(neoMods.Count == 1 && neoMods[0].DisplayName == "MultiNeo", "NeoForge instance must prefer neoforge.mods.toml");
                TestRunner.Assert(neoMods[0].RequiredDependencies is { Count: 1 } neoDeps && neoDeps[0] == "architectury",
                    $"Expected only 'architectury' dep (skipping SERVER & fabric-api), got: {string.Join(',', neoMods[0].RequiredDependencies ?? [])}");
                TestRunner.Assert(neoMods[0].ProvidedModIds?.Contains("bundled_lib") == true,
                    $"Expected bundled_lib in ProvidedModIds, got: {string.Join(',', neoMods[0].ProvidedModIds ?? [])}");

                var fabMods = await svc.ListAsync(instName, MinecraftLoaderType.Fabric);
                TestRunner.Assert(fabMods[0].ProvidedModIds?.Contains("multi_alias") == true, "Fabric provides[] must populate ProvidedModIds");
            });

            // 33 & 34. Direction 2: Local JAR Modrinth batch SHA-512 identification + one-click missing dependency install & re-enable
            await runner.CheckAsync("ModrinthModCatalog batch SHA-512 tracking & one-click dependency install/re-enable", async () =>
            {
                var d2Root = Path.Combine(tempRoot, "Direction2Test");
                var d2Profile = new InstanceProfile(
                    Guid.NewGuid(),
                    "D2Pack",
                    "1.21.1",
                    InstanceProfileState.Installed,
                    DateTimeOffset.UtcNow,
                    LoaderType: MinecraftLoaderType.NeoForge,
                    LoaderVersion: "21.1.251");
                var modsDir = Path.Combine(d2Root, "instances", InstanceDirectoryName.ForProfile(d2Profile), "game", "mods");
                Directory.CreateDirectory(modsDir);

                // Untracked local mod JAR + disabled cloth-config JAR
                var localModBytes = new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                await File.WriteAllBytesAsync(Path.Combine(modsDir, "local-pack-mod.jar"), localModBytes);
                var localSha512 = Convert.ToHexString(SHA512.HashData(localModBytes)).ToLowerInvariant();

                // Disabled local dependency JAR
                var disabledClothPath = Path.Combine(modsDir, "cloth-config.jar.disabled");
                using (var fs = File.Create(disabledClothPath))
                using (var z = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
                using (var sw = new StreamWriter(z.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                    sw.Write("[[mods]]\nmodId=\"cloth-config\"\ndisplayName=\"Cloth Config\"\nversion=\"15.0\"\n");

                // Downloadable Architectury dependency JAR bytes
                byte[] depJarBytes;
                using (var ms = new MemoryStream())
                {
                    using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                    using (var sw = new StreamWriter(z.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                        sw.Write("[[mods]]\nmodId=\"architectury\"\ndisplayName=\"Architectury\"\nversion=\"13.0.11\"\n");
                    depJarBytes = ms.ToArray();
                }

                var depSha1 = Convert.ToHexString(SHA1.HashData(depJarBytes)).ToLowerInvariant();
                var depSha512 = Convert.ToHexString(SHA512.HashData(depJarBytes)).ToLowerInvariant();

                using var mockHttp = new HttpClient(new ModrinthDirection2MockHandler(localSha512, "architectury-13.0.11-neoforge.jar", depJarBytes, depSha1, depSha512));
                var localModSvc = new LocalFabricModService(d2Root);
                var localPackSvc = new LocalMinecraftPackService(d2Root);
                var catalog = new ModrinthModCatalog(mockHttp, d2Root, localModSvc, localPackSvc);

                // Test 33: Batch SHA-512 identification
                var idRes = await catalog.IdentifyLocalModsAsync(d2Profile);
                TestRunner.Assert(idRes.NewlyIdentifiedCount == 1 && idRes.IdentifiedFileNames.Contains("local-pack-mod.jar"),
                    $"Expected 1 newly identified local mod, got {idRes.NewlyIdentifiedCount}");
                var tracked = await catalog.GetTrackedInstalledModsAsync(d2Profile);
                TestRunner.Assert(tracked.Any(t => t.FileName == "local-pack-mod.jar" && t.ProjectId == "projLocal1"),
                    "Identified local mod must persist to modrinth-mods.json");

                // Test 34: One-click dependency resolution (re-enable cloth-config, install architectury, report private_unknown unresolved)
                var depRes = await catalog.ResolveAndInstallMissingDependenciesAsync(d2Profile, ["cloth-config", "architectury", "private_unknown_mod_xyz"]);
                TestRunner.Assert(depRes.EnabledFileNames.Contains("cloth-config.jar"), "Disabled local dependency must be re-enabled");
                TestRunner.Assert(depRes.InstalledFileNames.Contains("architectury-13.0.11-neoforge.jar"), "Missing Modrinth dependency must be installed");
                TestRunner.Assert(depRes.Unresolved.Any(u => u.ModId == "private_unknown_mod_xyz"), "Unknown private dependency must be reported unresolved");
                TestRunner.Assert(File.Exists(Path.Combine(modsDir, "cloth-config.jar")) &&
                                  File.Exists(Path.Combine(modsDir, "architectury-13.0.11-neoforge.jar")),
                    "Resolved dependency files must exist enabled on disk");
            });

            // 35. OAuth callback URL cleanup script + Xbox XSTS XErr translation
            await runner.CheckAsync("OAuth callback HTML cleans query string via replaceState & translates XSTS XErr", () =>
            {
                var buildHtml = typeof(MicrosoftMinecraftAccountService).GetMethod("BuildCallbackHtml", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
                var html = (string)buildHtml.Invoke(null, ["登录授权已完成", "已安全接收", false, true])!;
                TestRunner.Assert(html.Contains("history.replaceState(null,'','/auth-complete')", StringComparison.Ordinal),
                    "OAuth callback HTML must clean ?code=&state= from address bar via history.replaceState");
                const string footerNote = "热知识，启动器作者非常爱自己的老婆。";
                var errorHtml = (string)buildHtml.Invoke(null, ["登录未完成", "请重试", true, false])!;
                var cancelledHtml = (string)buildHtml.Invoke(null, ["登录已取消", "可以关闭此标签页", false, false])!;
                TestRunner.Assert(html.Contains(footerNote, StringComparison.Ordinal) &&
                                  !errorHtml.Contains(footerNote, StringComparison.Ordinal) &&
                                  !cancelledHtml.Contains(footerNote, StringComparison.Ordinal),
                    "The author’s footer note should appear only on the successful callback page");

                var translateXsts = typeof(MicrosoftMinecraftAccountService).GetMethod("TryTranslateXstsError", BindingFlags.Static | BindingFlags.NonPublic)!;
                var noXbox = (string?)translateXsts.Invoke(null, ["""{"XErr":2148916233,"Message":""}"""]);
                var childAcc = (string?)translateXsts.Invoke(null, ["""{"XErr":2148916238,"Message":""}"""]);
                TestRunner.Assert(!string.IsNullOrWhiteSpace(noXbox) && noXbox.Contains("Xbox"), "XErr 2148916233 should translate to Xbox profile hint");
                TestRunner.Assert(!string.IsNullOrWhiteSpace(childAcc) && childAcc.Contains("家庭组"), "XErr 2148916238 should translate to family group hint");
                return Task.CompletedTask;
            });

            // 36. Terminal download task cannot be reverted back to Running by late async progress callbacks
            await runner.CheckAsync("LauncherService.UpsertDownloadTask prevents late Running updates from reverting Completed tasks", () =>
            {
                var upsert = typeof(LauncherService).GetMethod("UpsertDownloadTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var taskId = Guid.NewGuid();
                var now = DateTimeOffset.UtcNow;
                upsert.Invoke(launcher, [new LauncherDownloadTask(taskId, null, LauncherDownloadTaskKind.InstanceInstall, "T", "Sub", LauncherDownloadTaskState.Running, 50, "正在下载", null, null, now, CanCancel: true)]);
                upsert.Invoke(launcher, [new LauncherDownloadTask(taskId, null, LauncherDownloadTaskKind.InstanceInstall, "T", "Sub", LauncherDownloadTaskState.Completed, 100, "安装完成", null, null, now, now)]);
                // Simulate late Progress<T> callback trying to overwrite Completed -> Running
                upsert.Invoke(launcher, [new LauncherDownloadTask(taskId, null, LauncherDownloadTaskKind.InstanceInstall, "T", "Sub", LauncherDownloadTaskState.Running, 100, "安装完成", null, null, now, CanCancel: true)]);

                var stored = launcher.GetDownloadTasks().Single(t => t.TaskId == taskId);
                TestRunner.Assert(stored.State == LauncherDownloadTaskState.Completed && !stored.CanCancel,
                    $"Completed task must NEVER revert to Running (got State={stored.State}, CanCancel={stored.CanCancel})");
                return Task.CompletedTask;
            });

            // 37. LocalMinecraftPackService: >10k zip entries, lenient object/extra text components, wrapped shaderpack, and folder pack lifecycle
            await runner.CheckAsync("LocalMinecraftPackService supports >10k HD packs, object/extra descriptions, wrapped shaderpacks, and folder packs", async () =>
            {
                var packRoot = Path.Combine(tempRoot, "PackRefactorTest");
                var packSvc = new LocalMinecraftPackService(packRoot);
                var stagingDir = Path.Combine(packRoot, "staging");
                Directory.CreateDirectory(stagingDir);

                var hdResourceZip = Path.Combine(stagingDir, "HD-128x.zip");
                using (var fs = File.Create(hdResourceZip))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(zip.CreateEntry("PACK.MCMETA").Open()))
                    {
                        sw.Write("""
                            {
                              // comment with trailing comma + object text component + § codes
                              "pack": {
                                "pack_format": 34,
                                "description": { "text": "§aUltra ", "extra": [ { "text": "§lHD Pack" } ], },
                              },
                            }
                            """);
                    }

                    for (var i = 0; i < 10_500; i++)
                    {
                        zip.CreateEntry($"assets/minecraft/textures/block/tex_{i}.png");
                    }
                }

                var wrappedShaderZip = Path.Combine(stagingDir, "ComplementaryWrapped.zip");
                using (var fs = File.Create(wrappedShaderZip))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using var sw = new StreamWriter(zip.CreateEntry(@"ComplementaryReimagined_r5.3\shaders\gbuffers_terrain.vsh").Open());
                    sw.Write("// shader");
                }

                var rpRes = await packSvc.ImportAsync("PackInst", MinecraftLocalPackKind.ResourcePack, [hdResourceZip], null);
                TestRunner.Assert(rpRes.ImportedCount == 1, "HD >10k resource pack should import cleanly");
                var spRes = await packSvc.ImportAsync("PackInst", MinecraftLocalPackKind.ShaderPack, [wrappedShaderZip], null);
                TestRunner.Assert(spRes.ImportedCount == 1, "Single-folder wrapped backslash shaderpack should import cleanly");

                // Unpacked folder resource pack
                var folderPackDir = Path.Combine(packRoot, "instances", "PackInst", "game", "resourcepacks", "UnpackedFolderPack");
                Directory.CreateDirectory(folderPackDir);
                await File.WriteAllTextAsync(Path.Combine(folderPackDir, "pack.mcmeta"), """{"pack":{"pack_format":15,"description":"§bFolder Resource"}}""");

                var listedRp = await packSvc.ListAsync("PackInst", MinecraftLocalPackKind.ResourcePack, null);
                var hdItem = listedRp.Single(p => p.FileName == "HD-128x.zip");
                TestRunner.Assert(hdItem.Details == "Ultra HD Pack · 资源格式 34", $"Unexpected HD pack details: '{hdItem.Details}'");
                var folderItem = listedRp.Single(p => p.FileName == "UnpackedFolderPack");
                TestRunner.Assert(folderItem.IsEnabled && folderItem.Details == "Folder Resource · 资源格式 15 · 文件夹",
                    $"Unexpected folder pack details: '{folderItem.Details}'");

                await packSvc.SetEnabledAsync("PackInst", MinecraftLocalPackKind.ResourcePack, "UnpackedFolderPack", false, null);
                TestRunner.Assert((await packSvc.ListAsync("PackInst", MinecraftLocalPackKind.ResourcePack, null))
                    .Single(p => p.FileName == "UnpackedFolderPack").IsEnabled == false, "Folder pack must toggle to disabled");
                await packSvc.SetEnabledAsync("PackInst", MinecraftLocalPackKind.ResourcePack, "UnpackedFolderPack", true, null);
                await packSvc.RemoveAsync("PackInst", MinecraftLocalPackKind.ResourcePack, "UnpackedFolderPack", null);
                TestRunner.Assert((await packSvc.ListAsync("PackInst", MinecraftLocalPackKind.ResourcePack, null))
                    .All(p => p.FileName != "UnpackedFolderPack"), "Folder pack must be removed cleanly");
            });

            // 38. MinecraftLaunchPlanner legacy pre-1.7.2 ${auth_session} placeholder fallback
            await runner.CheckAsync("MinecraftLaunchPlanner populates legacy ${auth_session} placeholder when LegacySessionId is omitted", async () =>
            {
                var legRoot = Path.Combine(tempRoot, "Legacy164Test");
                var legProfile = new InstanceProfile(Guid.NewGuid(), "Legacy164", "1.6.4", InstanceProfileState.Installed, DateTimeOffset.UtcNow);
                var instGameDir = Path.Combine(legRoot, "instances", InstanceDirectoryName.ForProfile(legProfile), "game");
                Directory.CreateDirectory(Path.Combine(instGameDir, "versions", "1.6.4"));
                await File.WriteAllBytesAsync(Path.Combine(instGameDir, "versions", "1.6.4", "1.6.4.jar"), [0x50, 0x4B, 0x03, 0x04]);
                Directory.CreateDirectory(Path.Combine(legRoot, "shared", "assets", "indexes"));
                await File.WriteAllTextAsync(Path.Combine(legRoot, "shared", "assets", "indexes", "legacy.json"), """{"objects":{}}""");

                var fakeJava = Path.Combine(legRoot, "fake-java", "java.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(fakeJava)!);
                await File.WriteAllBytesAsync(fakeJava, [0x4D, 0x5A]);
                legProfile = legProfile with { JavaExecutablePath = fakeJava, UseGlobalLaunchSettings = false };

                const string v164Json = """
                    {
                      "id": "1.6.4",
                      "type": "release",
                      "mainClass": "net.minecraft.launchwrapper.Launch",
                      "minecraftArguments": "${auth_player_name} ${auth_session} --gameDir ${game_directory} --assetsDir ${game_assets}",
                      "assets": "legacy",
                      "libraries": []
                    }
                    """;
                var v164Bytes = System.Text.Encoding.UTF8.GetBytes(v164Json);
                var v164Sha1 = Convert.ToHexString(SHA1.HashData(v164Bytes)).ToLowerInvariant();
                var manifestJson = $$"""
                    {
                      "latest": { "release": "1.6.4", "snapshot": "1.6.4" },
                      "versions": [
                        { "id": "1.6.4", "type": "release", "url": "https://piston-meta.mojang.com/v1/packages/{{v164Sha1}}/1.6.4.json", "sha1": "{{v164Sha1}}", "releaseTime": "2013-09-19T15:52:37+00:00" }
                      ]
                    }
                    """;

                using var metaHttp = new HttpClient(new StaticJsonRouteHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [MojangMetadataClient.VersionManifestUrl] = manifestJson,
                    [$"https://piston-meta.mojang.com/v1/packages/{v164Sha1}/1.6.4.json"] = v164Json
                }));
                var metaClient = new MojangMetadataClient(metaHttp, legRoot);
                var javaMgr = new MojangJavaRuntimeManager(metaHttp, legRoot)
                {
                    ProbeOverride = (path, _) => Task.FromResult<JavaInstallation?>(new JavaInstallation("1.8.0_412", 8, path))
                };
                var planner = new MinecraftLaunchPlanner(legRoot, metaClient, javaMgr);

                var session = new MinecraftAccountSession("PlayerOne", "01234567-89ab-cdef-0123-456789abcdef", "secret-jwt-token", "00000000-0000-0000-0000-000000000001", "msa");
                var plan = await planner.CreatePlanAsync(legProfile, session);
                TestRunner.Assert(plan.Arguments.Contains("token:secret-jwt-token:0123456789abcdef0123456789abcdef"),
                    $"Expected synthesized legacy auth_session token, got args: {string.Join(' ', plan.Arguments)}");
                TestRunner.Assert(plan.SensitiveValues.Contains("secret-jwt-token"), "AccessToken must remain registered for redaction");
            });

            await runner.CheckAsync("Bound browser sign-in rejects a different player before saving and preserves the default account", async () =>
            {
                const string clientId = "11111111-2222-3333-4444-555555555555";
                const string aliceUuid = "aaaaaaaa111122223333444444444444";
                const string bobUuid = "bbbbbbbb111122223333444444444444";
                var store = new InMemoryTestCredentialStore(string.Empty);
                var mock = new MultiAccountAuthMockHandler(aliceUuid, bobUuid);
                using var auth = new HttpClient(mock);
                using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
                var service = new MicrosoftMinecraftAccountService(auth, store);
                var changes = 0;
                service.AccountsChanged += _ => changes++;

                async Task<MinecraftAccountSession> SignInAsync(string code, string? expected = null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    Task? callback = null;
                    try
                    {
                        return await service.SignInWithBrowserPkceAsync(clientId, uri =>
                        {
                            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                            var redirect = new UriBuilder(query["redirect_uri"]!)
                            {
                                Query = $"code={code}&state={Uri.EscapeDataString(query["state"]!)}"
                            };
                            callback = browser.GetStringAsync(redirect.Uri, timeout.Token);
                        }, timeout.Token, expected);
                    }
                    finally
                    {
                        if (callback is not null) await callback;
                    }
                }

                await SignInAsync("rt-alice", aliceUuid);
                TestRunner.Assert((await service.GetAccountsAsync(clientId)).Single() is { IsActive: true, PlayerName: "Alice" },
                    "Recovering the first saved account should make it usable as the default.");
                var saved = await store.ReadAsync();
                var writesBefore = store.WriteCount;
                var changesBefore = changes;
                var rejected = false;
                try { await SignInAsync("rt-bob", aliceUuid); }
                catch (MinecraftAccountMismatchException) { rejected = true; }
                TestRunner.Assert(rejected && await store.ReadAsync() == saved && store.WriteCount == writesBefore && changes == changesBefore,
                    "A mismatched player must not modify credentials or publish an account change.");

                var boundUuid = Guid.Parse(bobUuid).ToString("D").ToUpperInvariant();
                var bob = await SignInAsync("rt-bob", boundUuid);
                var accounts = await service.GetAccountsAsync(clientId);
                var requests = mock.TokenRefreshCalls;
                TestRunner.Assert(accounts.Count == 2 && accounts.Single(account => account.IsActive).PlayerUuid == aliceUuid &&
                    (await service.GetCurrentSessionAsync(clientId))?.PlayerName == "Alice" &&
                    await service.GetSessionForAccountAsync(clientId, boundUuid) == bob && mock.TokenRefreshCalls == requests,
                    "A bound recovery should cache Bob for the instance while Alice stays active.");

                await SignInAsync("rt-bob");
                TestRunner.Assert((await service.GetAccountsAsync(clientId)).Single(account => account.IsActive).PlayerUuid == bobUuid,
                    "A regular sign-in from the accounts page should still select the signed-in player.");
            });

            // 39. MicrosoftMinecraftAccountService multi-account session cache retains per-UUID sessions across active switches
            await runner.CheckAsync("MicrosoftMinecraftAccountService caches multiple account sessions concurrently across active switches", async () =>
            {
                const string clientId = "11111111-2222-3333-4444-555555555555";
                const string aliceUuid = "aaaaaaaa111122223333444444444444";
                const string bobUuid = "bbbbbbbb111122223333444444444444";
                var memCredStore = new InMemoryTestCredentialStore($$"""
                    {
                      "accounts": [
                        { "ClientId": "{{clientId}}", "RefreshToken": "rt-alice", "PlayerUuid": "{{aliceUuid}}", "PlayerName": "Alice" },
                        { "ClientId": "{{clientId}}", "RefreshToken": "rt-bob", "PlayerUuid": "{{bobUuid}}", "PlayerName": "Bob" }
                      ],
                      "activePlayerUuid": "{{aliceUuid}}"
                    }
                    """);
                var multiMock = new MultiAccountAuthMockHandler(aliceUuid, bobUuid);
                using var authHttp = new HttpClient(multiMock);
                var accountSvc = new MicrosoftMinecraftAccountService(authHttp, memCredStore);
                var accountChanges = new List<IReadOnlyList<MinecraftAccountInfo>>();
                accountSvc.AccountsChanged += accounts => accountChanges.Add(accounts);

                var sAlice1 = await accountSvc.GetSessionForAccountAsync(clientId, aliceUuid);
                TestRunner.Assert(sAlice1?.PlayerName == "Alice" && multiMock.TokenRefreshCalls == 1, $"Expected 1 refresh for Alice, got {multiMock.TokenRefreshCalls}");

                await accountSvc.SetActiveAccountAsync(bobUuid);
                var sBob1 = await accountSvc.GetCurrentSessionAsync(clientId);
                TestRunner.Assert(sBob1?.PlayerName == "Bob" && multiMock.TokenRefreshCalls == 2, $"Expected 2nd refresh for Bob, got {multiMock.TokenRefreshCalls}");

                // Switching back or querying either account must hit the multi-account cache without extra OAuth network refreshes!
                var sAliceCached = await accountSvc.GetSessionForAccountAsync(clientId, aliceUuid);
                var sBobCached = await accountSvc.GetSessionForAccountAsync(clientId, bobUuid);
                TestRunner.Assert(sAliceCached?.PlayerName == "Alice" && sBobCached?.PlayerName == "Bob" && multiMock.TokenRefreshCalls == 2,
                    $"Expected 0 extra OAuth refreshes when alternating cached accounts, got total={multiMock.TokenRefreshCalls}");

                TestRunner.Assert(accountChanges.Count == 1 && accountChanges[0].Single(account => account.IsActive).PlayerUuid == bobUuid,
                    "Publish the new active account once, with no notification for token-only refreshes.");

                await accountSvc.SignOutAsync();
                TestRunner.Assert(accountChanges.Count == 2 && accountChanges[1].Single() is { IsActive: true } remaining &&
                    remaining.PlayerUuid == aliceUuid, "Signing out of the active account publishes the remaining account.");

                await accountSvc.SignOutAsync();
                TestRunner.Assert(accountChanges.Count == 3 && accountChanges[2].Count == 0,
                    "Clearing the last saved account publishes an empty account list.");

                var requestedSignIn = false;
                try { await accountSvc.GetSessionForAccountAsync(clientId, bobUuid); }
                catch (MinecraftAccountRequiredException exception) when (exception.PlayerUuid == bobUuid)
                {
                    requestedSignIn = true;
                }
                TestRunner.Assert(requestedSignIn, "A removed account still bound to an instance should request sign-in for that account.");
            });

            // 40. MinecraftProcessRunner mixed UTF-8 + Windows GBK/CP936 console output decoder
            await runner.CheckAsync("Minecraft console decoding handles UTF-8, Windows GBK and Western ANSI output", () =>
            {
                var utf8Bytes = System.Text.Encoding.UTF8.GetBytes("ModLauncher: 我的世界1");
                TestRunner.Assert(MinecraftProcessRunner.DecodeConsoleLineBytes(utf8Bytes) == "ModLauncher: 我的世界1",
                    "Valid UTF-8 Chinese line must decode verbatim");

                // GBK bytes for "ServerLevel[新的世界]" and "OpenAL Soft on 扬声器"
                byte[] gbkWorld = [.. System.Text.Encoding.ASCII.GetBytes("ServerLevel["), 0xD0, 0xC2, 0xB5, 0xC4, 0xCA, 0xC0, 0xBD, 0xE7, (byte)']'];
                var decodedWorld = MinecraftProcessRunner.DecodeConsoleLineBytes(gbkWorld);
                TestRunner.Assert(decodedWorld == "ServerLevel[新的世界]",
                    $"GBK world name should decode cleanly without mojibake, got: '{decodedWorld}'");

                byte[] gbkSpeaker = [.. System.Text.Encoding.ASCII.GetBytes("OpenAL Soft on "), 0xD1, 0xEF, 0xC9, 0xF9, 0xC6, 0xF7];
                var decodedSpeaker = MinecraftProcessRunner.DecodeConsoleLineBytes(gbkSpeaker);
                TestRunner.Assert(decodedSpeaker == "OpenAL Soft on 扬声器",
                    $"Native OpenAL GBK device name should decode cleanly, got: '{decodedSpeaker}'");

                var decodeWindows = typeof(MinecraftProcessRunner)
                    .GetMethod("DecodeWindowsConsoleLine", BindingFlags.Static | BindingFlags.NonPublic)!
                    .CreateDelegate<WindowsConsoleDecoder>();
                TestRunner.Assert(decodeWindows(gbkWorld, 1252) == "ServerLevel[新的世界]" &&
                                  decodeWindows(gbkSpeaker, 1252) == "OpenAL Soft on 扬声器",
                    "GBK log lines should stay readable on Western Windows");
                byte[] western = [(byte)'C', (byte)'a', (byte)'f', 0xe9, (byte)' ', (byte)'d', 0xe9, (byte)'j', 0xe0, (byte)' ', (byte)'v', (byte)'u'];
                TestRunner.Assert(decodeWindows(western, 1252) == "Café déjà vu", "Western ANSI accents should stay readable");
                TestRunner.Assert(decodeWindows([0x93, 0xfa, 0x96, 0x7b], 932) == "日本", "The native Japanese code page should be preserved");
                return Task.CompletedTask;
            });

            // 41. MinecraftLaunchPlanner UTF-8 console flags & Log4j file:/// URI formatting
            await runner.CheckAsync("MinecraftLaunchPlanner injects UTF-8 console encoding flags and file:/// Log4j URI", async () =>
            {
                var utfRoot = Path.Combine(tempRoot, "Utf8JvmArgsTest");
                var utfProfile = new InstanceProfile(Guid.NewGuid(), "Utf8Inst", "1.21.1", InstanceProfileState.Installed, DateTimeOffset.UtcNow);
                var utfGameDir = Path.Combine(utfRoot, "instances", InstanceDirectoryName.ForProfile(utfProfile), "game");
                Directory.CreateDirectory(Path.Combine(utfGameDir, "versions", "1.21.1"));
                await File.WriteAllBytesAsync(Path.Combine(utfGameDir, "versions", "1.21.1", "1.21.1.jar"), [0x50, 0x4B, 0x03, 0x04]);
                Directory.CreateDirectory(Path.Combine(utfRoot, "shared", "assets", "indexes"));
                await File.WriteAllTextAsync(Path.Combine(utfRoot, "shared", "assets", "indexes", "17.json"), """{"objects":{}}""");
                Directory.CreateDirectory(Path.Combine(utfRoot, "shared", "assets", "log_configs"));
                await File.WriteAllTextAsync(Path.Combine(utfRoot, "shared", "assets", "log_configs", "client-1.12.xml"), "<Configuration/>");
                var fakeJava = Path.Combine(utfRoot, "java21", "java.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(fakeJava)!);
                await File.WriteAllBytesAsync(fakeJava, [0x4D, 0x5A]);
                utfProfile = utfProfile with { JavaExecutablePath = fakeJava, UseGlobalLaunchSettings = false };

                const string v121Json = """
                    {
                      "id": "1.21.1",
                      "type": "release",
                      "mainClass": "net.minecraft.client.main.Main",
                      "assets": "17",
                      "logging": { "client": { "argument": "-Dlog4j.configurationFile=${path}", "file": { "id": "client-1.12.xml", "sha1": "0000000000000000000000000000000000000000", "size": 16, "url": "https://piston-data.mojang.com/client-1.12.xml" }, "type": "log4j2-xml" } },
                      "arguments": { "game": ["--username", "${auth_player_name}"], "jvm": ["-cp", "${classpath}"] },
                      "libraries": []
                    }
                    """;
                var v121Sha1 = Convert.ToHexString(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(v121Json))).ToLowerInvariant();
                var manifestJson = $$"""
                    {
                      "latest": { "release": "1.21.1", "snapshot": "1.21.1" },
                      "versions": [
                        { "id": "1.21.1", "type": "release", "url": "https://piston-meta.mojang.com/v1/packages/{{v121Sha1}}/1.21.1.json", "sha1": "{{v121Sha1}}", "releaseTime": "2024-08-08T00:00:00+00:00" }
                      ]
                    }
                    """;
                using var metaHttp = new HttpClient(new StaticJsonRouteHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [MojangMetadataClient.VersionManifestUrl] = manifestJson,
                    [$"https://piston-meta.mojang.com/v1/packages/{v121Sha1}/1.21.1.json"] = v121Json
                }));
                var utfJavaMgr = new MojangJavaRuntimeManager(metaHttp, utfRoot)
                {
                    ProbeOverride = (path, _) => Task.FromResult<JavaInstallation?>(new JavaInstallation("21.0.4", 21, path))
                };
                var planner = new MinecraftLaunchPlanner(utfRoot, new MojangMetadataClient(metaHttp, utfRoot), utfJavaMgr)
                {
                    ReadMemory = () => new SystemMemorySnapshot(8192, 6144)
                };
                var session = new MinecraftAccountSession("PlayerOne", "01234567-89ab-cdef-0123-456789abcdef", "tok", "00000000-0000-0000-0000-000000000001", "msa");
                var plan = await planner.CreatePlanAsync(utfProfile, session);

                TestRunner.Assert(plan.Arguments.Contains("-Dfile.encoding=UTF-8") &&
                                  plan.Arguments.Contains("-Dsun.stdout.encoding=UTF-8") &&
                                  plan.Arguments.Contains("-Dstdout.encoding=UTF-8"),
                    "Launch plan must inject UTF-8 console encoding flags");
                var logArg = plan.Arguments.FirstOrDefault(a => a.StartsWith("-Dlog4j.configurationFile=", StringComparison.Ordinal));
                TestRunner.Assert(logArg is not null && logArg.StartsWith("-Dlog4j.configurationFile=file:///", StringComparison.Ordinal),
                    $"Log4j config argument must use valid file:/// URI to avoid Log4j2 StatusConsoleListener URI parse warnings, got: '{logArg}'");

                var manual = utfProfile with { UseAutomaticMemory = false, MinMemoryMb = 2048, MaxMemoryMb = 8192 };
                LaunchMemoryAdvice? shownAdvice = null;
                var oneTime = await planner.CreatePlanAsync(manual, session, confirmMemory: (advice, _) =>
                {
                    shownAdvice = advice;
                    return Task.FromResult(LaunchMemoryDecision.UseRecommendation);
                });
                TestRunner.Assert(shownAdvice?.RecommendedMaxMemoryMb == 4096 &&
                    oneTime.Arguments.Count(a => a.StartsWith("-Xmx", StringComparison.Ordinal)) == 1 &&
                    oneTime.Arguments.Contains("-Xmx4096m") && oneTime.Arguments.Contains("-Xms512m"),
                    "The launch must use the exact heap shown in the warning for the one-time choice.");
                var saved = await planner.CreatePlanAsync(manual, session,
                    confirmMemory: (_, _) => Task.FromResult(LaunchMemoryDecision.UseConfigured));
                TestRunner.Assert(saved.Arguments.Contains("-Xmx8192m") && saved.Arguments.Contains("-Xms2048m"),
                    "Keeping the configured settings after a one-time launch must use the original heap arguments.");
                try
                {
                    await planner.CreatePlanAsync(manual, session,
                        confirmMemory: (_, _) => Task.FromResult(LaunchMemoryDecision.Cancel));
                    throw new InvalidOperationException("Cancel must not return a launch plan.");
                }
                catch (LaunchMemoryDeclinedException) { }
            });

            // 42. LocalMinecraftPackService strips FreshAnimations black squares (■/█), PUA glyphs & § hex codes
            await runner.CheckAsync("LocalMinecraftPackService strips decorative black squares, PUA glyphs, and § codes from pack descriptions", () =>
            {
                var stripMethod = typeof(LocalMinecraftPackService).GetMethod("StripMinecraftFormatting", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
                var freshInput = "§a■ 1.1 : Player Add-on§8\n■ By FreshLX";
                var cleanedFresh = (string)stripMethod.Invoke(null, [freshInput])!;
                TestRunner.Assert(cleanedFresh == "1.1 : Player Add-on · By FreshLX",
                    $"Expected clean FreshAnimations description without black squares or § codes, got: '{cleanedFresh}'");

                var puaInput = "§x§f§f§0§0§0§0\uE001█\U000F0001 Custom Icon Pack\r\n§7Line Two";
                var cleanedPua = (string)stripMethod.Invoke(null, [puaInput])!;
                TestRunner.Assert(cleanedPua == "Custom Icon Pack · Line Two",
                    $"Expected PUA/block/hex codes stripped cleanly, got: '{cleanedPua}'");
                return Task.CompletedTask;
            });

            await runner.CheckAsync("Interface sounds are off for new and legacy settings and remember the user's choice", () =>
            {
                var prefDir = Path.Combine(tempRoot, "ui-prefs-sounds");
                TestRunner.Assert(!UiPreferencesStore.Load(prefDir).InteractionSoundsEnabled,
                    "A new install should start with interface sounds off");

                Directory.CreateDirectory(prefDir);
                File.WriteAllText(Path.Combine(prefDir, "ui-preferences.json"), """{"AppLanguageId":"zh-TW","WindowWidth":1280}""");
                var legacyPrefs = UiPreferencesStore.Load(prefDir);
                TestRunner.Assert(!legacyPrefs.InteractionSoundsEnabled && legacyPrefs.AppLanguageId == "zh-TW" && legacyPrefs.WindowWidth == 1280,
                    "Loading older preferences must keep them and leave interface sounds off");

                UiPreferencesStore.Save(prefDir, legacyPrefs with { InteractionSoundsEnabled = true });
                var enabledPrefs = UiPreferencesStore.Load(prefDir);
                TestRunner.Assert(enabledPrefs.InteractionSoundsEnabled && enabledPrefs.AppLanguageId == "zh-TW" && enabledPrefs.WindowWidth == 1280,
                    "Enabling sounds must persist without changing other preferences");

                UiPreferencesStore.Save(prefDir, enabledPrefs with { InteractionSoundsEnabled = false });
                TestRunner.Assert(!UiPreferencesStore.Load(prefDir).InteractionSoundsEnabled,
                    "Disabling sounds must also persist");
                return Task.CompletedTask;
            });

            // 43. Bundled SIL OFL 1.1 multi-language fonts (Noto CJK only for East Asian) & UiPreferencesStore AppFontId round-trip
            await runner.CheckAsync("Bundled SIL OFL 1.1 Noto CJK fonts exist and UiPreferencesStore persists AppFontId", () =>
            {
                var prefDir = Path.Combine(tempRoot, "ui-prefs-font");
                var defaultPrefs = UiPreferencesStore.Load(prefDir);
                TestRunner.Assert(defaultPrefs.AppFontId == "system", $"Default AppFontId should be 'system', got '{defaultPrefs.AppFontId}'");

                UiPreferencesStore.Save(prefDir, defaultPrefs with { AppFontId = "noto-sans-cjk", WindowWidth = 1280 });
                var reloaded = UiPreferencesStore.Load(prefDir);
                TestRunner.Assert(reloaded.AppFontId == "noto-sans-cjk" && reloaded.WindowWidth == 1280,
                    $"UiPreferencesStore round-trip mismatch: {reloaded}");

                // Locate repo root from test binary directory to verify bundled TTF assets & license notice.
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Sakana.App", "Assets", "Fonts")))
                {
                    dir = dir.Parent;
                }

                TestRunner.Assert(dir is not null, "Could not locate src/Sakana.App/Assets/Fonts from test runtime directory");
                var fontsDir = Path.Combine(dir!.FullName, "src", "Sakana.App", "Assets", "Fonts");
                string[] expectedFonts =
                [
                    "NotoSansCJKsc-Regular.otf",
                    "NotoSerifCJKsc-Regular.otf",
                    "NotoSans-VF.ttf",
                    "NotoSerif-VF.ttf",
                    "Inter-VF.ttf",
                    "IBMPlexSans-VF.ttf"
                ];

                long totalFontBytes = 0;
                Span<byte> header = stackalloc byte[4];
                foreach (var fontFile in expectedFonts)
                {
                    var fullPath = Path.Combine(fontsDir, fontFile);
                    TestRunner.Assert(File.Exists(fullPath), $"Missing bundled font file: {fontFile}");
                    var info = new FileInfo(fullPath);
                    totalFontBytes += info.Length;
                    TestRunner.Assert(info.Length > 100_000, $"Bundled font file '{fontFile}' unexpectedly small ({info.Length} bytes)");
                    using var stream = File.OpenRead(fullPath);
                    TestRunner.Assert(stream.Read(header) == 4, $"Could not read SFNT header of {fontFile}");
                    var validSfnt = (header[0] == 0x00 && header[1] == 0x01 && header[2] == 0x00 && header[3] == 0x00) ||
                                    (header[0] == (byte)'O' && header[1] == (byte)'T' && header[2] == (byte)'T' && header[3] == (byte)'O');
                    TestRunner.Assert(validSfnt, $"Bundled font '{fontFile}' does not have a valid TTF/OTF header");
                }

                TestRunner.Assert(totalFontBytes < 50L * 1024 * 1024,
                    $"Bundled fonts should stay under 50 MB after OTF optimization, got {totalFontBytes / 1048576d:0.2} MB");

                var allFontFiles = Directory.GetFiles(fontsDir, "*.*")
                    .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                TestRunner.Assert(!allFontFiles.Any(f =>
                    f.Contains("LXGW", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains("WenKai", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains("Sarasa", StringComparison.OrdinalIgnoreCase)),
                    "Excluded CJK fonts (LXGW WenKai / Sarasa Gothic) must not be bundled");

                var licensesPath = Path.Combine(fontsDir, "LICENSES.txt");
                TestRunner.Assert(File.Exists(licensesPath) && File.ReadAllText(licensesPath).Contains("SIL Open Font License 1.1", StringComparison.Ordinal),
                    "LICENSES.txt must exist and document SIL Open Font License 1.1");

                return Task.CompletedTask;
            });

            // 44. Follow System + 6-language UI localization catalog integrity & exact required labels
            await runner.CheckAsync("AppLocalizationCatalog supports Follow System + all 6 languages with complete tables", () =>
            {
                var options = AppLocalizationCatalog.Options;
                TestRunner.Assert(options.Count == 7, $"Expected 7 language options (system + 6), got {options.Count}");
                TestRunner.Assert(options[0].Id == "system" && options[0].NativeName == "跟随系统语言",
                    $"System language option mismatch: '{options[0].Id}' / '{options[0].NativeName}'");
                TestRunner.Assert(options[1].Id == "zh-CN" && options[1].NativeName == "简体中文（中国大陆）",
                    $"Exact zh-CN label mismatch: '{options[1].NativeName}'");
                TestRunner.Assert(options[2].Id == "zh-TW" && options[2].NativeName == "繁體中文（中國台灣）",
                    $"Exact zh-TW label mismatch: '{options[2].NativeName}'");
                TestRunner.Assert(options[3].Id == "en-US" && options[3].NativeName == "English", "en-US mismatch");
                TestRunner.Assert(options[4].Id == "ja-JP" && options[4].NativeName == "日本語", "ja-JP mismatch");
                TestRunner.Assert(options[5].Id == "ko-KR" && options[5].NativeName == "한국어", "ko-KR mismatch");
                TestRunner.Assert(options[6].Id == "uk-UA" && options[6].NativeName == "Українська", "uk-UA mismatch");

                // Follow System locale mapping verification
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("zh-CN")) == "zh-CN", "zh-CN system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("zh-TW")) == "zh-TW", "zh-TW system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("zh-HK")) == "zh-TW", "zh-HK system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("ja-JP")) == "ja-JP", "ja-JP system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("ko-KR")) == "ko-KR", "ko-KR system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("uk-UA")) == "uk-UA", "uk-UA system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("en-US")) == "en-US", "en-US system resolve");
                TestRunner.Assert(AppLocalizationCatalog.ResolveEffectiveLanguageId("system", new System.Globalization.CultureInfo("de-DE")) == "en-US", "fallback system resolve");

                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in AppLocalizationTables.AllEntries)
                {
                    TestRunner.Assert(seenKeys.Add(entry.ZhCn), $"Duplicate localization key: '{entry.ZhCn}'");
                    TestRunner.Assert(!string.IsNullOrWhiteSpace(entry.ZhTw) &&
                                      !string.IsNullOrWhiteSpace(entry.En) &&
                                      !string.IsNullOrWhiteSpace(entry.Ja) &&
                                      !string.IsNullOrWhiteSpace(entry.Ko) &&
                                      !string.IsNullOrWhiteSpace(entry.Uk),
                        $"Empty translation for key '{entry.ZhCn}'");
                    if (entry.ZhCn.Contains("{0}", StringComparison.Ordinal) || entry.ZhCn.Contains("{0:", StringComparison.Ordinal))
                    {
                        var arity = System.Text.CompositeFormat.Parse(entry.ZhCn).MinimumArgumentCount;
                        var values = Enumerable.Range(0, arity).Select(index => $"__ARG{index}__").Cast<object>().ToArray();
                        foreach (var translation in new[] { entry.ZhTw, entry.En, entry.Ja, entry.Ko, entry.Uk })
                        {
                            var formatted = string.Format(translation, values);
                            TestRunner.Assert(values.All(value => formatted.Contains((string)value, StringComparison.Ordinal)),
                                $"Missing format argument in translation for '{entry.ZhCn}'");
                        }
                    }
                }

                // Verify every dynamic pattern observed in UI translates cleanly to English with zero CJK leftovers
                string[] dynamicSamples =
                [
                    "已安装模组（246 启用 / 共 246 个）",
                    "当前：使用系统设置 · 支持系统设置 / 无 / SOCKS5 / HTTP 与加密认证",
                    "累计游玩 12 分钟",
                    "共启动 4 次 · 4 个实例",
                    "2 原版 · 1 Forge · 1 NeoForge",
                    "下载源：官方优先，镜像备用",
                    "本地数据占用 3.98 GB",
                    "4 个实例",
                    "共 0 套皮肤",
                    "Aria_del_Sonetto · Microsoft 已就绪",
                    "Aria_del_Sonetto（当前账号在线皮肤）",
                    "网络设置",
                    "本机物理内存：约 31.1 GB",
                    "Java 8 未装",
                    "缺少前置：fabric-api",
                    "可更新至 2.1.0",
                    "64 个文件",
                    "instances · 3,439 个文件",
                    "共找到 19,336 个兼容项目",
                    "第 1 / 1612 页",
                    "by robotkoer · 19.7M 下载",
                    "共找到 6 个 Java 安装；支持设为全局默认、打开目录或卸载 Sakana 托管运行时。",
                    "总计占用 3.90 GB · 残留临时文件 0 个（0 B） · 可清理旧日志 0 个（0 B）",
                    "清理临时下载缓存（12 个文件，4.2 MB）",
                    "共 5 张截图（点击可查看大图、重命名或设为实例图标）",
                    "打开实例详情",
                    "暂无直达世界或置顶服务器",
                    "管理世界与服务器 →",
                    "游戏实例与存档",
                    "Sakana 托管",
                    "添加账户（PKCE）",
                    "当前使用"
                ];
                foreach (var sample in dynamicSamples)
                {
                    var en = AppLocalizationCatalog.Translate(sample, "en-US");
                    TestRunner.Assert(!en.Any(c => c is >= '\u4E00' and <= '\u9FFF'),
                        $"English dynamic translation still contains Chinese for '{sample}' -> '{en}'");
                    var uk = AppLocalizationCatalog.Translate(sample, "uk-UA");
                    TestRunner.Assert(!uk.Any(c => c is >= '\u4E00' and <= '\u9FFF'),
                        $"Ukrainian dynamic translation still contains Chinese for '{sample}' -> '{uk}'");
                }

                TestRunner.Assert(AppLocalizationCatalog.Translate("已安装模组（246 启用 / 共 246 个）", "zh-TW") == "已安裝模組（246 啟用 / 共 246 個）",
                    "Traditional Chinese dynamic mods header mismatch");

                // Unmapped zh-TW fallback converts terms cleanly
                const string placeholder = "8 个文件";
                foreach (var language in new[] { "en-US", "ko-KR", "uk-UA" })
                {
                    var oldTranslation = AppLocalizationCatalog.Translate(placeholder, language);
                    var newTranslation = AppLocalizationCatalog.Translate("32 个文件", language);
                    TestRunner.Assert(AppLocalizationCatalog.ResolveSourceText(newTranslation, placeholder, oldTranslation) is null,
                        $"A run-time value must not be replaced by the {language} placeholder");
                    TestRunner.Assert(AppLocalizationCatalog.ResolveSourceText(oldTranslation, placeholder, oldTranslation) == placeholder,
                        $"An unchanged translation should keep its source in {language}");
                    TestRunner.Assert(AppLocalizationCatalog.ResolveSourceText("32 个文件", placeholder, oldTranslation) == "32 个文件",
                        $"A new source must replace the placeholder in {language}");

                    var eta = AppLocalizationCatalog.Format("预计剩余 {0}", language,
                        AppLocalizationCatalog.Format("{0} 分 {1} 秒", language, 2, 3));
                    var update = AppLocalizationCatalog.Format("当前版本 {0}，最新正式版 {1} 已发布。", language, "26.1.1", "26.1.2");
                    TestRunner.Assert(eta.Contains('2') && eta.Contains('3') && !eta.Any(c => c is >= '\u4E00' and <= '\u9FFF'),
                        $"Download ETA was not localized in {language}: {eta}");
                    TestRunner.Assert(update.Contains("26.1.1") && update.Contains("26.1.2") && !update.Any(c => c is >= '\u4E00' and <= '\u9FFF'),
                        $"Update status was not localized in {language}: {update}");
                }

                TestRunner.Assert(AppLocalizationCatalog.ConvertSimplifiedToTraditionalTaiwan("语言 · 简体中文（中国大陆） · 设置")
                    == "語言 · 简体中文（中国大陆） · 設定", "The native language name should be preserved in Taiwan Traditional");
                var fallbackTw = AppLocalizationCatalog.Translate("请检查本地文件夹的内存设置", "zh-TW");
                TestRunner.Assert(fallbackTw.Contains("資料夾") && fallbackTw.Contains("記憶體") && fallbackTw.Contains("設定"),
                    $"Taiwan Traditional fallback mismatch: '{fallbackTw}'");

                // UiPreferencesStore default is "system" and explicit round-trip persists cleanly
                var emptyPrefDir = Path.Combine(tempRoot, "ui-prefs-default");
                TestRunner.Assert(UiPreferencesStore.Load(emptyPrefDir).AppLanguageId == "system",
                    "Default AppLanguageId should follow system language");
                var langPrefDir = Path.Combine(tempRoot, "ui-prefs-lang");
                UiPreferencesStore.Save(langPrefDir, new UiPreferences(AppLanguageId: "uk-UA", AppFontId: "inter-noto"));
                var loadedLang = UiPreferencesStore.Load(langPrefDir);
                TestRunner.Assert(loadedLang.AppLanguageId == "uk-UA" && loadedLang.AppFontId == "inter-noto",
                    $"UiPreferencesStore language round-trip failed: {loadedLang}");
                return Task.CompletedTask;
            });

            // 46. 3D Elytra renderer displays both splayed wings cleanly from front and back without clipping
            await runner.CheckAsync("MinecraftSkin3DRenderer renders both splayed elytra wings cleanly from front and back", () =>
            {
                var skinPixels = new byte[64 * 64 * 4];
                for (var i = 0; i < skinPixels.Length; i += 4)
                {
                    skinPixels[i] = 200; skinPixels[i + 1] = 200; skinPixels[i + 2] = 200; skinPixels[i + 3] = 255;
                }

                var capePixels = new byte[64 * 32 * 4];
                for (var y = 2; y < 22; y++)
                {
                    for (var x = 22; x < 46; x++)
                    {
                        var idx = (y * 64 + x) * 4;
                        capePixels[idx] = 20; capePixels[idx + 1] = 230; capePixels[idx + 2] = 30; capePixels[idx + 3] = 255;
                    }
                }

                var skin = new MinecraftSkin3DRenderer.TextureBuffer(skinPixels, 64, 64);
                var cape = new MinecraftSkin3DRenderer.TextureBuffer(capePixels, 64, 32);

                // Front view (yaw=0): BOTH left half and right half outside torso must show green splayed wings
                var frontImg = MinecraftSkin3DRenderer.Render3D(skin, cape, 306, 314,
                    new MinecraftSkin3DRenderer.RenderOptions(YawDegrees: 0f, PitchDegrees: 8f, PreviewElytra: true));
                int leftGreen = 0, rightGreen = 0;
                for (var y = 0; y < 314; y++)
                {
                    for (var x = 0; x < 306; x++)
                    {
                        var p = (y * 306 + x) * 4;
                        if (frontImg[p + 1] > 170 && frontImg[p + 2] < 80)
                        {
                            if (x < 153) leftGreen++; else rightGreen++;
                        }
                    }
                }

                TestRunner.Assert(leftGreen > 300 && rightGreen > 300,
                    $"Expected symmetric splayed elytra wings visible from front (leftGreen={leftGreen}, rightGreen={rightGreen})");

                // Procedural elytra (no cape) must also render visibly from front (yaw=0)
                var procImg = MinecraftSkin3DRenderer.Render3D(skin, null, 306, 314,
                    new MinecraftSkin3DRenderer.RenderOptions(YawDegrees: 0f, PitchDegrees: 8f, PreviewElytra: true));
                var noElytraImg = MinecraftSkin3DRenderer.Render3D(skin, null, 306, 314,
                    new MinecraftSkin3DRenderer.RenderOptions(YawDegrees: 0f, PitchDegrees: 8f, PreviewElytra: false));
                int diffLeft = 0, diffRight = 0;
                for (var y = 80; y < 290; y++)
                {
                    for (var x = 0; x < 306; x++)
                    {
                        var p = (y * 306 + x) * 4;
                        if (Math.Abs(procImg[p] - noElytraImg[p]) > 10 || Math.Abs(procImg[p + 1] - noElytraImg[p + 1]) > 10)
                        {
                            if (x < 130) diffLeft++; else if (x > 176) diffRight++;
                        }
                    }
                }

                TestRunner.Assert(diffLeft > 150 && diffRight > 150,
                    $"Expected procedural elytra wings visible symmetrically from front (diffLeft={diffLeft}, diffRight={diffRight})");
                return Task.CompletedTask;
            });

            // 45. LocalFabricModService background cache + Jar-in-Jar primary metadata fallback (e.g. Kotlin for Forge)
            await runner.CheckAsync("LocalFabricModService caches metadata across toggles and resolves Jar-in-Jar fat wrappers", async () =>
            {
                var modsRoot = Path.Combine(tempRoot, "mod-cache-test");
                var instName = "cache-inst";
                var modsDir = Path.Combine(modsRoot, "instances", instName, "game", "mods");
                Directory.CreateDirectory(modsDir);

                // Create a Jar-in-Jar fat wrapper with no top-level mods.toml (like kotlinforforge-all.jar)
                var wrapperJarPath = Path.Combine(modsDir, "[前置]kotlinforforge-4.11.0-all.jar");
                using (var outer = ZipFile.Open(wrapperJarPath, ZipArchiveMode.Create))
                {
                    using (var mf = new StreamWriter(outer.CreateEntry("META-INF/MANIFEST.MF").Open()))
                    {
                        mf.WriteLine("Manifest-Version: 1.0");
                        mf.WriteLine("Implementation-Version: 4.11.0");
                    }

                    using var innerMs = new MemoryStream();
                    using (var innerZip = new ZipArchive(innerMs, ZipArchiveMode.Create, leaveOpen: true))
                    using (var toml = new StreamWriter(innerZip.CreateEntry("META-INF/mods.toml").Open()))
                    {
                        toml.WriteLine("[[mods]]");
                        toml.WriteLine("modId=\"kotlinforforge\"");
                        toml.WriteLine("displayName=\"Kotlin for Forge\"");
                        toml.WriteLine("version=\"${file.jarVersion}\"");
                    }

                    var nestedEntry = outer.CreateEntry("META-INF/jarjar/kffmod-4.11.0.jar");
                    using var ns = nestedEntry.Open();
                    innerMs.Position = 0;
                    innerMs.CopyTo(ns);
                }

                var svc = new LocalFabricModService(modsRoot);
                var first = await svc.ListAsync(instName, MinecraftLoaderType.Forge);
                TestRunner.Assert(first.Count == 1 && first[0].ModId == "kotlinforforge" && first[0].DisplayName == "Kotlin for Forge" && first[0].Version == "4.11.0",
                    $"Expected Jar-in-Jar wrapper fallback metadata, got: Id={first[0].ModId}, Name={first[0].DisplayName}, Ver={first[0].Version}");

                await svc.SetEnabledAsync(instName, first[0].FileName, false);
                var second = await svc.ListAsync(instName, MinecraftLoaderType.Forge);
                TestRunner.Assert(second.Count == 1 && !second[0].IsEnabled && second[0].ModId == "kotlinforforge",
                    "Cached mod entry must reflect disabled state accurately after toggle");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", prevLocalAppData);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class TestInstallation(Func<InstanceProfile, CancellationToken, bool, Task<IReadOnlyList<CurseForgeManualDownload>>> install) : IMinecraftInstaller
    {
        public Task<IReadOnlyList<CurseForgeManualDownload>> InstallAsync(InstanceProfile profile, IProgress<InstallationProgress>? progress = null,
            CancellationToken cancellationToken = default, bool forceRevalidation = false) => install(profile, cancellationToken, forceRevalidation);
    }

    private sealed class InstallResumeTransport(byte[] payload, CancellationTokenSource cut, int successfulRequests) : HttpMessageHandler
    {
        private bool _interruptedPass = true;
        public List<string> Requests { get; } = [];

        public void Resume()
        {
            _interruptedPass = false;
            Requests.Clear();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(Path.GetFileName(request.RequestUri!.AbsolutePath));
            if (_interruptedPass && Requests.Count > successfulRequests)
            {
                cut.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload), RequestMessage = request });
        }
    }

    private sealed class StaticJsonRouteHandler(IReadOnlyDictionary<string, string> routes, List<string>? requestedUrls = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (requestedUrls is not null)
            {
                lock (requestedUrls)
                {
                    requestedUrls.Add(url);
                }
            }

            if (routes.TryGetValue(url, out var json))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class InMemoryTestCredentialStore(string initialValue) : IMicrosoftCredentialStore
    {
        private string? _value = initialValue;
        public int WriteCount { get; private set; }
        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_value);
        public Task WriteAsync(string value, CancellationToken cancellationToken = default) { _value = value; WriteCount++; return Task.CompletedTask; }
        public Task ClearAsync(CancellationToken cancellationToken = default) { _value = null; return Task.CompletedTask; }
    }

    private sealed class MultiAccountAuthMockHandler(string aliceUuid, string bobUuid) : HttpMessageHandler
    {
        public int TokenRefreshCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
            {
                TokenRefreshCalls++;
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                var who = form.Contains("rt-alice", StringComparison.Ordinal) ? "alice" : "bob";
                return JsonOk($$"""{"access_token":"ms-{{who}}","refresh_token":"rt-{{who}}","expires_in":3600}""");
            }

            if (url.Contains("user.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var who = body.Contains("ms-alice", StringComparison.Ordinal) ? "alice" : "bob";
                return JsonOk($$$"""{"Token":"xbl-{{{who}}}","DisplayClaims":{"xui":[{"uhs":"uhs-{{{who}}}"}]}}""");
            }

            if (url.Contains("xsts.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var who = body.Contains("xbl-alice", StringComparison.Ordinal) ? "alice" : "bob";
                return JsonOk($$$"""{"Token":"xsts-{{{who}}}","DisplayClaims":{"xui":[{"uhs":"uhs-{{{who}}}","xid":"xid-{{{who}}}"}]}}""");
            }

            if (url.Contains("/authentication/login_with_xbox", StringComparison.OrdinalIgnoreCase))
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var who = body.Contains("xsts-alice", StringComparison.Ordinal) ? "alice" : "bob";
                return JsonOk($$"""{"access_token":"mc-{{who}}","expires_in":3600}""");
            }

            if (url.Contains("/entitlements/mcstore", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk("""{"items":[{"name":"game_minecraft"}]}""");
            }

            if (url.Contains("/minecraft/profile", StringComparison.OrdinalIgnoreCase))
            {
                var auth = request.Headers.Authorization?.Parameter ?? string.Empty;
                var isAlice = auth.Contains("mc-alice", StringComparison.Ordinal);
                var id = isAlice ? aliceUuid : bobUuid;
                var name = isAlice ? "Alice" : "Bob";
                return JsonOk($$"""{"id":"{{id}}","name":"{{name}}","skins":[],"capes":[]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }
}

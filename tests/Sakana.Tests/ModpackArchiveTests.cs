using Sakana.Application;
using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class ModpackArchiveTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Modpack size budget accepts multi-GiB ZIPs and entries, and enforces the total", () =>
        {
            const long gib = 1L << 30;
            ModpackArchiveLimits.ValidateArchiveSize(5 * gib);
            ModpackArchiveLimits.ValidateArchiveSize(ModpackArchiveLimits.MaximumArchiveBytes);
            AssertInvalidData(() => ModpackArchiveLimits.ValidateArchiveSize(ModpackArchiveLimits.MaximumArchiveBytes + 1));

            var total = ModpackArchiveLimits.AddExpandedBytes(0, 4 * gib + 1);
            total = ModpackArchiveLimits.AddExpandedBytes(total, 3 * gib);
            TestRunner.Assert(total == 7 * gib + 1, "Entry sizes and totals must use 64-bit arithmetic.");
            var full = ModpackArchiveLimits.AddExpandedBytes(total, ModpackArchiveLimits.MaximumExpandedBytes - total);
            TestRunner.Assert(full == ModpackArchiveLimits.MaximumExpandedBytes, "Entries may fill the full expansion budget.");
            AssertInvalidData(() => ModpackArchiveLimits.AddExpandedBytes(full, 1));
            AssertInvalidData(() => ModpackArchiveLimits.AddExpandedBytes(total, long.MaxValue));
            AssertInvalidData(() => ModpackArchiveLimits.AddExpandedBytes(total, -1));
            return Task.CompletedTask;
        });

        foreach (var isCurseForge in new[] { false, true })
        {
            var format = isCurseForge ? "CurseForge" : "Modrinth";
            await runner.CheckAsync($"{format} override extraction can cancel and retry without leaving partial files", async () =>
            {
                var root = Directory.CreateTempSubdirectory("Sakana-OverrideTest-").FullName;
                try
                {
                    var archiveName = isCurseForge ? "test.zip" : "test.mrpack";
                    var entries = new Dictionary<string, string>
                    {
                        ["overrides/config/first.txt"] = "first file",
                        ["overrides/resourcepacks/second.zip"] = "second file"
                    };
                    if (isCurseForge)
                    {
                        entries["manifest.json"] = """{"manifestType":"minecraftModpack","manifestVersion":1,"name":"Test","minecraft":{"version":"1.21.1","modLoaders":[]},"files":[]}""";
                    }
                    else
                    {
                        entries["modrinth.index.json"] = """{"formatVersion":1,"game":"minecraft","name":"Test","versionId":"test","dependencies":{"minecraft":"1.21.1"},"files":[]}""";
                    }

                    TestRunner.CreateZip(Path.Combine(root, archiveName), entries);
                    var profile = new InstanceProfile(Guid.NewGuid(), "OverrideTest", "1.21.1", InstanceProfileState.ProfileOnly, DateTimeOffset.UtcNow,
                        ModrinthPackPath: isCurseForge ? null : archiveName, CurseForgePackPath: isCurseForge ? archiveName : null);
                    using var httpClient = new HttpClient(new StaticJsonHandler(System.Net.HttpStatusCode.NotFound, "{}"));
                    var modrinth = new ModrinthModpackService(httpClient);
                    var curseForge = new CurseForgeModpackService();
                    Task InstallAsync(IProgress<InstallationProgress>? progress, CancellationToken token) => isCurseForge
                        ? curseForge.InstallAsync(profile, root, progress, token)
                        : modrinth.InstallAsync(profile, root, progress, token);

                    using var cts = new CancellationTokenSource();
                    var cancelled = false;
                    try { await InstallAsync(new CancelOnFirstProgress(cts), cts.Token); }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { cancelled = true; }
                    TestRunner.Assert(cancelled, "Extraction should observe cancellation between entries.");
                    var game = Path.Combine(root, "instances", profile.Name, "game");
                    var first = Path.Combine(game, "config", "first.txt");
                    var second = Path.Combine(game, "resourcepacks", "second.zip");
                    TestRunner.Assert(!File.Exists(second), "A pending override should not be published after cancellation.");
                    TestRunner.Assert(!Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any(), "Do not leave partial files behind.");
                    TestRunner.Assert(!isCurseForge || !Directory.EnumerateDirectories(Path.Combine(root, "downloads"), "curseforge-stage-*").Any(),
                        "CurseForge should remove cancelled staging directories.");

                    Directory.CreateDirectory(Path.GetDirectoryName(first)!);
                    await File.WriteAllTextAsync(first, "keep existing config");
                    await InstallAsync(null, CancellationToken.None);
                    TestRunner.Assert(await File.ReadAllTextAsync(first) == "keep existing config", "Retry must preserve an existing override destination.");
                    TestRunner.Assert(await File.ReadAllTextAsync(second) == "second file", "Retry should finish extracting the remaining content.");
                }
                finally
                {
                    Directory.Delete(root, recursive: true);
                }
            });
        }
    }

    private static void AssertInvalidData(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected invalid archive data to be rejected.");
    }

    private sealed class CancelOnFirstProgress(CancellationTokenSource cancellation) : IProgress<InstallationProgress>
    {
        public void Report(InstallationProgress value) => cancellation.Cancel();
    }
}

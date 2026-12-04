using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class JavaRuntimeTests
{
    public static int ReportFixtureVersion()
    {
        Console.Error.WriteLine("openjdk version \"21.0.1\"");
        return File.Exists(Path.GetFullPath("../lib/jvm.cfg", AppContext.BaseDirectory)) ? 0 : 1;
    }

    public static Task RunAsync(TestRunner runner) =>
        runner.CheckAsync("Interrupted managed Java is hidden and a pinned managed path repairs in place", async () =>
        {
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var root = Path.Combine(temp, $"SakanaJava_QA_{Guid.NewGuid():N}");
            const string component = "java-runtime-delta";
            var runtimeRoot = Path.Combine(root, "runtimes", component, "windows-x64", component);
            var bin = Path.Combine(runtimeRoot, "bin");
            var exe = Path.Combine(bin, "java.exe");
            var config = Path.Combine(runtimeRoot, "lib", "jvm.cfg");
            var pending = Path.Combine(runtimeRoot, ".sakana-java-installing");
            const string exeUrl = "https://piston-data.mojang.com/java.exe";
            const string configUrl = "https://piston-data.mojang.com/jvm.cfg";
            var appHost = Path.Combine(AppContext.BaseDirectory, "Sakana.Tests.exe");
            var exeBytes = await File.ReadAllBytesAsync(appHost);
            var configBytes = "-server KNOWN"u8.ToArray();
            var package = JsonSerializer.SerializeToUtf8Bytes(new
            {
                files = new Dictionary<string, object>
                {
                    ["bin/java.exe"] = CreateFileEntry(exeUrl, exeBytes),
                    ["lib/jvm.cfg"] = CreateFileEntry(configUrl, configBytes)
                }
            });
            var packageHash = Sha1(package);
            var packageUrl = $"https://piston-meta.mojang.com/v1/packages/{packageHash}/runtime.json";
            var catalog = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["windows-x64"] = new Dictionary<string, object>
                {
                    [component] = new[] { new { manifest = new { url = packageUrl, sha1 = packageHash } } }
                }
            });
            using var interrupt = new CancellationTokenSource();
            using var http = new HttpClient(new RuntimeFixture(catalog, configUrl, interrupt, new Dictionary<string, byte[]>
            {
                [packageUrl] = package,
                [exeUrl] = exeBytes,
                [configUrl] = configBytes
            }));
            var options = new DownloadConcurrencyOptions(1);
            var manager = new MojangJavaRuntimeManager(http, root, options);
            try
            {
                Directory.CreateDirectory(bin);
                foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
                {
                    File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
                }
                foreach (var name in new[] { "Sakana.Tests.deps.json", "Sakana.Tests.runtimeconfig.json" })
                {
                    File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(bin, name));
                }
                File.Copy(appHost, exe);

                var detected = await manager.DetectInstalledJavaAsync();
                TestRunner.Assert(detected.All(java => java.ExecutablePath != exe), "A legacy runtime with a failing java -version must be ignored even when it prints a version.");

                try
                {
                    await manager.InstallManagedRuntimeAsync(21, cancellationToken: interrupt.Token);
                    throw new InvalidOperationException("Expected the runtime download to be interrupted.");
                }
                catch (OperationCanceledException) when (interrupt.IsCancellationRequested) { }
                TestRunner.Assert(File.Exists(exe) && !File.Exists(config) && File.Exists(pending), "The interrupted runtime must retain its pending marker.");

                // A partially installed JVM can still start if only optional files are missing.
                Directory.CreateDirectory(Path.GetDirectoryName(config)!);
                await File.WriteAllBytesAsync(config, configBytes);
                var restarted = new MojangJavaRuntimeManager(http, root, options);
                var afterRestart = await restarted.DetectInstalledJavaAsync();
                TestRunner.Assert(afterRestart.All(java => java.ExecutablePath != exe), "The pending marker must hide the runtime after a restart even when the executable works.");
                File.Delete(config);

                var ensure = typeof(MojangJavaRuntimeManager).GetMethod("EnsureRuntimeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var requirementType = ensure.GetParameters()[1].ParameterType;
                var requirement = Activator.CreateInstance(requirementType)!;
                requirementType.GetProperty("MajorVersion")!.SetValue(requirement, 21);
                requirementType.GetProperty("Component")!.SetValue(requirement, component);
                var repaired = await (Task<string>)ensure.Invoke(restarted,
                    [Guid.NewGuid(), requirement, null, CancellationToken.None, true, exe, false, false])!;
                TestRunner.Assert(repaired == exe && File.Exists(config) && !File.Exists(pending), "Repair must restore the explicitly selected runtime at its original path and clear the marker.");
                var afterRepair = await restarted.DetectInstalledJavaAsync();
                TestRunner.Assert(afterRepair.Any(java => java.ExecutablePath == exe && java.MajorVersion == 21), "The completed runtime must be detectable.");
            }
            finally
            {
                if (Directory.Exists(root) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)), temp, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });

    private static object CreateFileEntry(string url, byte[] data) =>
        new { type = "file", downloads = new { raw = new { url, sha1 = Sha1(data), size = data.Length } } };

    private static string Sha1(byte[] data) => Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    private sealed class RuntimeFixture(byte[] catalog, string configUrl, CancellationTokenSource interrupt,
        IReadOnlyDictionary<string, byte[]> artifacts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == configUrl && !interrupt.IsCancellationRequested)
            {
                interrupt.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var content = url.EndsWith("/all.json", StringComparison.Ordinal) ? catalog : artifacts[url];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(content)
            });
        }
    }
}

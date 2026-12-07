using System.Text.Json;
using System.Globalization;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using Microsoft.Win32;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed class MojangJavaRuntimeManager : IJavaRuntimeCatalog
{
    private const string RuntimeCatalogUrl =
        "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";

    internal const string IncompleteRuntimeMessage = "Java 运行时缺失或不完整，请校验与修复此实例后再启动。";
    private const string PendingInstallFileName = ".sakana-java-installing";
    private static readonly IReadOnlyDictionary<int, string> ManagedRuntimeComponents = new Dictionary<int, string>
    {
        [8] = "jre-legacy",
        [16] = "java-runtime-alpha",
        [17] = "java-runtime-gamma",
        [21] = "java-runtime-delta",
        [25] = "java-runtime-epsilon"
    };
    private static readonly TimeSpan DetectionCacheTtl = TimeSpan.FromSeconds(20);
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 64 };

    private readonly HttpClient _httpClient;
    private readonly string _dataDirectory;
    private readonly string _cacheDirectory;
    private readonly ParallelArtifactDownloader _downloader;
    private volatile DetectionCacheEntry? _detectionCache;

    internal Func<string, CancellationToken, Task<JavaInstallation?>>? ProbeOverride { get; init; }

    private sealed record DetectionCacheEntry(IReadOnlyList<JavaInstallation> Installations, DateTimeOffset CapturedAtUtc);

    public MojangJavaRuntimeManager(HttpClient httpClient, string dataDirectory, DownloadConcurrencyOptions? downloadConcurrencyOptions = null)
        : this(httpClient, dataDirectory, ParallelArtifactDownloader.GetOrCreateShared(httpClient, downloadConcurrencyOptions))
    {
    }

    internal MojangJavaRuntimeManager(HttpClient httpClient, string dataDirectory, ParallelArtifactDownloader downloader)
    {
        _httpClient = httpClient;
        _dataDirectory = dataDirectory;
        _cacheDirectory = Path.Combine(dataDirectory, "cache", "minecraft", "java-runtime");
        _downloader = downloader;
    }

    internal async Task<JavaInstallation?> FindCompatibleInstalledJavaAsync(MojangJavaVersion? javaVersion, CancellationToken cancellationToken)
    {
        var requiredMajor = javaVersion?.MajorVersion ?? 8;
        foreach (var installation in await GetCachedOrDetectInstalledJavaAsync(cancellationToken))
        {
            if (installation.MajorVersion != requiredMajor) continue;
            if (!IsManagedRuntime(installation.ExecutablePath)) return installation;

            // A previously detected executable can outlive a failed repair or lose its support files.
            var managed = await ProbeJavaExecutableAsync(installation.ExecutablePath, cancellationToken);
            if (managed?.MajorVersion == requiredMajor) return managed;
        }

        return await FindReadyManagedRuntimeAsync(ResolveRequirement(javaVersion), cancellationToken);
    }

    private async Task<JavaInstallation?> FindReadyManagedRuntimeAsync(JavaRuntimeRequirement requirement, CancellationToken cancellationToken)
    {
        var component = requirement.Component;
        var platform = GetWindowsPlatform();
        var native = await ProbeJavaExecutableAsync(GetManagedExecutablePath(component, platform), cancellationToken);
        if (native?.MajorVersion == requirement.MajorVersion) return native;
        if (!CanEmulateLegacyRuntime(platform, requirement.MajorVersion)) return null;

        var emulated = await ProbeJavaExecutableAsync(GetManagedExecutablePath(component, "windows-x64"), cancellationToken);
        return emulated?.MajorVersion == requirement.MajorVersion ? emulated : null;
    }

    private string GetManagedExecutablePath(string component, string platform) =>
        Path.GetFullPath(Path.Combine("runtimes", component, platform, component, "bin", "java.exe"), _dataDirectory);

    private (JavaRuntimeRequirement Requirement, string Platform)? GetManagedRepairTarget(
        string executablePath, JavaRuntimeRequirement gameRequirement)
    {
        if (!IsManagedRuntime(executablePath)) return null;

        var componentFolder = GetRuntimeDirectory(executablePath);
        var componentName = Path.GetFileName(componentFolder);
        var platformName = Path.GetFileName(Path.GetDirectoryName(componentFolder));
        var requirement = string.Equals(componentName, gameRequirement.Component, StringComparison.OrdinalIgnoreCase)
            ? gameRequirement
            : null;
        if (requirement is null)
        {
            foreach (var (major, component) in ManagedRuntimeComponents)
            {
                if (string.Equals(component, componentName, StringComparison.OrdinalIgnoreCase))
                {
                    requirement = new JavaRuntimeRequirement(major, component);
                    break;
                }
            }
        }

        if (requirement is null) return null;

        var nativePlatform = GetWindowsPlatform();
        var platform = string.Equals(platformName, nativePlatform, StringComparison.OrdinalIgnoreCase)
            ? nativePlatform
            : "windows-x64";
        if ((platform != nativePlatform && !CanEmulateLegacyRuntime(nativePlatform, requirement.MajorVersion)) ||
            !string.Equals(executablePath, GetManagedExecutablePath(requirement.Component, platform), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return (requirement, platform);
    }

    private static bool CanEmulateLegacyRuntime(string platform, int majorVersion) =>
        platform == "windows-arm64" && majorVersion is 8 or 16 && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    internal static bool OffersManagedRuntime(int majorVersion) => ManagedRuntimeComponents.ContainsKey(majorVersion);

    internal bool CanRepairManagedRuntime(string executablePath, MojangJavaVersion? javaVersion) =>
        GetManagedRepairTarget(executablePath, ResolveRequirement(javaVersion)) is not null;

    internal static MojangJavaVersion? SelectRequiredJavaVersion(MojangJavaVersion? vanilla, MojangJavaVersion? loader) =>
        (loader?.MajorVersion ?? 0) > (vanilla?.MajorVersion ?? 8) ? loader : vanilla;

    internal static bool IsCompatiblePreferredJava(int installedMajor, int requiredMajor, bool useGlobalSettings) =>
        useGlobalSettings ? installedMajor == requiredMajor : installedMajor >= requiredMajor;

    public async Task<IReadOnlyList<JavaInstallation>> DetectInstalledJavaAsync(CancellationToken cancellationToken = default)
    {
        // Registry and directory discovery can touch several large installation roots. Keep
        // that synchronous work off the UI thread, especially when the user has many JDKs.
        var candidates = await Task.Run(() => GetJavaCandidates(cancellationToken), cancellationToken);
        using var concurrencyLimit = new SemaphoreSlim(8, 8);
        var installations = new ConcurrentBag<JavaInstallation>();
        var checks = candidates.Select(async executablePath =>
        {
            await concurrencyLimit.WaitAsync(cancellationToken);
            try
            {
                var installation = await ProbeJavaExecutableAsync(executablePath, cancellationToken);
                if (installation is not null)
                {
                    installations.Add(installation);
                }
            }
            finally
            {
                concurrencyLimit.Release();
            }
        });
        await Task.WhenAll(checks);

        var result = installations
            .DistinctBy(item => item.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => item.MajorVersion)
            .ThenBy(item => GetJavaSourcePriority(item.ExecutablePath, _dataDirectory))
            .ThenBy(item => item.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _detectionCache = new DetectionCacheEntry(result, DateTimeOffset.UtcNow);
        return result;
    }

    private async ValueTask<IReadOnlyList<JavaInstallation>> GetCachedOrDetectInstalledJavaAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _detectionCache;
        if (snapshot is not null &&
            DateTimeOffset.UtcNow - snapshot.CapturedAtUtc < DetectionCacheTtl &&
            snapshot.Installations.All(item => File.Exists(item.ExecutablePath) && !IsManagedRuntimePending(item.ExecutablePath)))
        {
            return snapshot.Installations;
        }

        return await DetectInstalledJavaAsync(cancellationToken);
    }

    internal async Task<JavaInstallation?> ProbeJavaExecutableAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsManagedRuntimePending(executablePath)) return null;

        var installation = ProbeOverride is not null
            ? await ProbeOverride(executablePath, cancellationToken)
            : await ReadJavaInstallationAsync(executablePath, cancellationToken);
        return installation is not null && !IsManagedRuntimePending(executablePath) ? installation : null;
    }

    internal bool IsManagedRuntime(string executablePath) =>
        JavaRuntimeInspector.ClassifySource(executablePath, _dataDirectory).IsManagedBySakana;

    private bool IsManagedRuntimePending(string executablePath) =>
        IsManagedRuntime(executablePath) && File.Exists(Path.Combine(GetRuntimeDirectory(executablePath), PendingInstallFileName));

    private static string GetRuntimeDirectory(string executablePath) =>
        Path.GetDirectoryName(Path.GetDirectoryName(executablePath)) ?? Path.GetDirectoryName(executablePath)!;

    internal static int GetJavaSourcePriority(string executablePath, string dataDirectory)
    {
        var source = JavaRuntimeInspector.ClassifySource(executablePath, dataDirectory);
        if (source.IsManagedBySakana)
        {
            return 0;
        }

        var normalized = executablePath.Replace('/', '\\');
        if (normalized.Contains(@"\Program Files (x86)\", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        return source.Label switch
        {
            "官方启动器" => 1,
            "Microsoft JDK" or "Eclipse Temurin" or "Azul Zulu" or "Amazon Corretto" => 2,
            "IDE 内置 JBR" => 4,
            _ => 3
        };
    }

    public async Task<JavaInstallation> InstallManagedRuntimeAsync(
        int majorVersion,
        IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!ManagedRuntimeComponents.TryGetValue(majorVersion, out var component))
        {
            throw new ArgumentOutOfRangeException(nameof(majorVersion), "Sakana currently offers Mojang managed Java 8, 16, 17, 21, and 25 runtimes.");
        }
        var javaVersion = new MojangJavaVersion { MajorVersion = majorVersion, Component = component };
        var executablePath = await EnsureRuntimeAsync(
            Guid.Empty,
            javaVersion,
            progress,
            cancellationToken,
            preferManagedRuntime: true);
        return await ProbeJavaExecutableAsync(executablePath, cancellationToken)
            ?? throw new InvalidDataException($"The downloaded Java {majorVersion} runtime could not be started.");
    }

    public Task<bool> UninstallManagedRuntimeAsync(
        string executablePath,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
            var fullExe = Path.GetFullPath(executablePath.Trim());
            var managedRoot = Path.GetFullPath(Path.Combine(_dataDirectory, "runtimes"));
            var rootPrefix = managedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? managedRoot
                : managedRoot + Path.DirectorySeparatorChar;
            if (!fullExe.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("只能卸载由 Sakana 托管下载的 Java 运行时，不会修改系统或第三方 JDK。");
            }

            var relative = fullExe[rootPrefix.Length..];
            var firstSep = relative.IndexOf(Path.DirectorySeparatorChar);
            if (firstSep <= 0)
            {
                throw new InvalidDataException("无效的托管 Java 运行时路径。");
            }

            var component = relative[..firstSep];
            var componentFolder = Path.GetFullPath(Path.Combine(managedRoot, component));
            if (!componentFolder.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(componentFolder))
            {
                return false;
            }

            using var lease = await AcquireRuntimeInstallLockAsync(managedRoot, component, cancellationToken);
            if (!Directory.Exists(componentFolder)) return false;

            if ((File.GetAttributes(componentFolder) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("拒绝删除符号链接目录。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Delete(componentFolder, recursive: true);
            _detectionCache = null;
            return true;
        }, cancellationToken);

    internal async Task<string> EnsureRuntimeAsync(
        Guid instanceId,
        MojangJavaVersion? javaVersion,
        IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken,
        bool forceRevalidation = false,
        string? preferredJavaExecutablePath = null,
        bool preferManagedRuntime = false,
        bool allowFallbackOnVersionMismatch = false)
    {
        var plan = await PlanRuntimeAsync(javaVersion, cancellationToken, forceRevalidation, preferredJavaExecutablePath,
            preferManagedRuntime, allowFallbackOnVersionMismatch);
        return await InstallRuntimeAsync(instanceId, plan, progress, cancellationToken, forceRevalidation);
    }

    internal sealed record RuntimePlan(string ExecutablePath, int MajorVersion, IReadOnlyList<InstallArtifact> Files,
        IReadOnlyList<string> Directories)
    {
        public static RuntimePlan ForInstalled(JavaInstallation installation) =>
            new(installation.ExecutablePath, installation.MajorVersion, [], []);
    }

    internal async Task<RuntimePlan> PlanRuntimeAsync(
        MojangJavaVersion? javaVersion,
        CancellationToken cancellationToken,
        bool forceRevalidation,
        string? preferredJavaExecutablePath,
        bool preferManagedRuntime = false,
        bool allowFallbackOnVersionMismatch = false)
    {
        var requirement = ResolveRequirement(javaVersion);
        if (!string.IsNullOrWhiteSpace(preferredJavaExecutablePath))
        {
            var preferredFullPath = JavaRuntimeInspector.NormalizeExecutablePath(preferredJavaExecutablePath);
            var preferred = await ProbeJavaExecutableAsync(preferredFullPath, cancellationToken);
            if ((preferred is null || forceRevalidation) &&
                GetManagedRepairTarget(preferredFullPath, requirement) is { } target &&
                IsCompatiblePreferredJava(target.Requirement.MajorVersion, requirement.MajorVersion, allowFallbackOnVersionMismatch))
            {
                return await PlanManagedRuntimeAsync(target.Requirement, target.Platform, cancellationToken);
            }

            if (preferred is not null && IsCompatiblePreferredJava(preferred.MajorVersion, requirement.MajorVersion, allowFallbackOnVersionMismatch))
            {
                return RuntimePlan.ForInstalled(preferred);
            }

            if (!allowFallbackOnVersionMismatch)
            {
                throw new InvalidOperationException($"The selected Java executable must be Java {requirement.MajorVersion} or newer. Choose a compatible Java version or use automatic selection.");
            }
        }

        var installed = preferManagedRuntime
            ? await FindReadyManagedRuntimeAsync(requirement, cancellationToken)
            : await FindCompatibleInstalledJavaAsync(javaVersion, cancellationToken);
        if (installed is not null)
        {
            if (forceRevalidation && GetManagedRepairTarget(installed.ExecutablePath, requirement) is { } target)
            {
                return await PlanManagedRuntimeAsync(target.Requirement, target.Platform, cancellationToken);
            }

            return RuntimePlan.ForInstalled(installed);
        }

        return await PlanManagedRuntimeAsync(requirement, GetWindowsPlatform(), cancellationToken, allowPlatformFallback: true);
    }

    private async Task<RuntimePlan> PlanManagedRuntimeAsync(
        JavaRuntimeRequirement requirement, string platform, CancellationToken cancellationToken,
        bool allowPlatformFallback = false)
    {
        var component = requirement.Component;
        var catalogBytes = await GetRuntimeCatalogAsync(cancellationToken);
        var runtimeEntry = SelectRuntimeEntry(catalogBytes, platform, component);
        if (runtimeEntry is null && allowPlatformFallback && CanEmulateLegacyRuntime(platform, requirement.MajorVersion))
        {
            platform = "windows-x64";
            runtimeEntry = SelectRuntimeEntry(catalogBytes, platform, component);
        }

        if (runtimeEntry is null)
        {
            throw new InvalidOperationException($"Mojang does not currently publish the Java runtime component {component} for {platform}.");
        }

        var manifestBytes = await GetVerifiedPackageManifestAsync(runtimeEntry.ManifestUrl, runtimeEntry.ManifestSha1, cancellationToken);

        var runtimeRelativeRoot = Path.Combine("runtimes", component, platform, component);
        var artifacts = new List<InstallArtifact>();
        var directories = new List<string>();
        var includesJava = false;

        using (var document = JsonDocument.Parse(manifestBytes, JsonOptions))
        {
            if (!document.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The Mojang Java runtime manifest does not contain a files object.");
            }

            foreach (var fileEntry in files.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativeFilePath = ValidateRelativePath(fileEntry.Name);
                if (!fileEntry.Value.TryGetProperty("type", out var typeElement))
                {
                    throw new InvalidDataException($"The Java runtime manifest omitted the file type for {relativeFilePath}.");
                }

                var type = typeElement.GetString();
                if (string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase))
                {
                    directories.Add(Path.Combine(runtimeRelativeRoot, relativeFilePath));
                    continue;
                }

                if (!string.Equals(type, "file", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException($"The Windows Java runtime contains an unsupported '{type}' entry: {relativeFilePath}.");
                }

                if (!fileEntry.Value.TryGetProperty("downloads", out var downloads) ||
                    !downloads.TryGetProperty("raw", out var rawDownload))
                {
                    throw new InvalidDataException($"The Java runtime manifest omitted the download information for {relativeFilePath}.");
                }

                var url = GetRequiredString(rawDownload, "url", relativeFilePath);
                var sha1 = GetRequiredString(rawDownload, "sha1", relativeFilePath);
                if (!PublisherMetadata.IsApprovedUrl(url, PublisherMetadata.MojangFileHosts) ||
                    !MojangVerifiedMetadata.IsValidSha1(sha1))
                {
                    throw new InvalidDataException($"The Mojang runtime file has an unapproved URL or invalid SHA-1: {relativeFilePath}.");
                }
                var size = rawDownload.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : throw new InvalidDataException($"The Java runtime manifest omitted the file size for {relativeFilePath}.");

                if (Path.GetFileName(relativeFilePath).Equals("java.exe", StringComparison.OrdinalIgnoreCase))
                {
                    includesJava = true;
                }

                artifacts.Add(new InstallArtifact(
                    Path.Combine(runtimeRelativeRoot, relativeFilePath),
                    url,
                    sha1,
                    size));
            }
        }

        if (!includesJava || artifacts.Count == 0)
        {
            throw new InvalidDataException($"The Mojang runtime component {component} does not include a Windows Java executable.");
        }

        var javaPath = Path.GetFullPath(Path.Combine(runtimeRelativeRoot, "bin", "java.exe"), _dataDirectory);
        return new RuntimePlan(javaPath, requirement.MajorVersion, artifacts, directories);
    }

    internal async Task<string> InstallRuntimeAsync(
        Guid instanceId, RuntimePlan plan, IProgress<InstallationProgress>? progress,
        CancellationToken cancellationToken, bool forceRevalidation)
    {
        if (plan.Files.Count == 0)
        {
            if (IsManagedRuntime(plan.ExecutablePath) &&
                (await ProbeJavaExecutableAsync(plan.ExecutablePath, cancellationToken))?.MajorVersion != plan.MajorVersion)
            {
                throw new FileNotFoundException(IncompleteRuntimeMessage, plan.ExecutablePath);
            }

            return plan.ExecutablePath;
        }

        var dataRoot = Path.GetFullPath(_dataDirectory);
        var managedRoot = Path.Combine(dataRoot, "runtimes");
        var runtimeDirectory = GetRuntimeDirectory(plan.ExecutablePath);
        EnsureInsideRoot(runtimeDirectory, managedRoot);
        Directory.CreateDirectory(managedRoot);
        using var lease = await AcquireRuntimeInstallLockAsync(managedRoot, Path.GetFileName(runtimeDirectory), cancellationToken);
        Directory.CreateDirectory(runtimeDirectory);
        var pendingFile = Path.Combine(runtimeDirectory, PendingInstallFileName);
        // Only mark the runtime pending when it is not already healthy on disk, so cancelling a
        // revalidation/repair does not brick a working shared Java runtime for other instances.
        var alreadyHealthy = forceRevalidation && !File.Exists(pendingFile) &&
            (await ReadJavaInstallationAsync(plan.ExecutablePath, cancellationToken))?.MajorVersion == plan.MajorVersion;
        if (!alreadyHealthy)
        {
            using (new FileStream(pendingFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read)) { }
            _detectionCache = null;
        }

        foreach (var relativeDirectory in plan.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var safeDirectory = Path.GetFullPath(relativeDirectory, dataRoot);
            EnsureInsideRoot(safeDirectory, dataRoot);
            Directory.CreateDirectory(safeDirectory);
        }

        await _downloader.DownloadAllAsync(
            instanceId, _dataDirectory, plan.Files, progress, cancellationToken, forceRevalidation,
            InstallationDownloadKind.JavaRuntime);

        var installed = await ReadJavaInstallationAsync(plan.ExecutablePath, cancellationToken);
        if (installed?.MajorVersion != plan.MajorVersion)
        {
            throw new InvalidDataException($"The downloaded Java {plan.MajorVersion} runtime could not be started.");
        }

        if (File.Exists(pendingFile))
        {
            File.Delete(pendingFile);
        }

        _detectionCache = null;
        return installed.ExecutablePath;
    }

    private static async Task<FileStream> AcquireRuntimeInstallLockAsync(
        string managedRoot, string component, CancellationToken cancellationToken)
    {
        // Keep the lock outside the component so the same lock also guards removal.
        var path = Path.Combine(managedRoot, $".sakana-java-{component}.lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            {
                await Task.Delay(150, cancellationToken);
            }
        }
    }

    private IReadOnlyList<string> GetJavaCandidates(CancellationToken cancellationToken)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var fullPath = Path.GetFullPath(path.Trim().Trim('"'));
                if (File.Exists(fullPath)) candidates.Add(fullPath);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException) { }
        }

        void AddJavaHome(string? javaHome)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(javaHome)) return;
            try
            {
                var trimmed = javaHome.Trim().Trim('"');
                if (Path.GetFileName(trimmed).Equals("java.exe", StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate(trimmed);
                    return;
                }

                AddCandidate(Path.Combine(trimmed, "bin", "java.exe"));
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException) { }
        }

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        AddJavaHome(javaHome);

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddCandidate(Path.Combine(directory.Trim().Trim('"'), "java.exe"));
        }

        // Read persisted machine and user values too: the running launcher process can
        // have an older environment block than the Java installations the user just added.
        if (OperatingSystem.IsWindows())
        {
            foreach (var (hive, subKeyPath) in new[]
                     {
                         (RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
                         (RegistryHive.CurrentUser, @"Environment")
                     })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var environmentKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64).OpenSubKey(subKeyPath);
                    if (environmentKey is null) continue;

                    if (environmentKey.GetValue("JAVA_HOME", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string registeredJavaHome)
                    {
                        AddJavaHome(Environment.ExpandEnvironmentVariables(registeredJavaHome));
                    }

                    if (environmentKey.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string registeredPath)
                    {
                        foreach (var directory in Environment.ExpandEnvironmentVariables(registeredPath)
                                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            AddCandidate(Path.Combine(directory.Trim().Trim('"'), "java.exe"));
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
                {
                    // Java discovery should continue when a registry hive is inaccessible.
                }
            }
        }

        var registryLocations = new[]
        {
            @"SOFTWARE\JavaSoft\JDK",
            @"SOFTWARE\JavaSoft\Java Development Kit",
            @"SOFTWARE\JavaSoft\JRE",
            @"SOFTWARE\JavaSoft\Java Runtime Environment",
            @"SOFTWARE\Eclipse Adoptium\JDK",
            @"SOFTWARE\Microsoft\JDK",
            @"SOFTWARE\Amazon Corretto",
            @"SOFTWARE\Azul Systems\Zulu",
            @"SOFTWARE\BellSoft\Liberica",
            @"SOFTWARE\IBM\Semeru"
        };
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    foreach (var location in registryLocations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var key = baseKey.OpenSubKey(location);
                            if (key is not null) ScanRegistryKey(key, depth: 3);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var roots = new (string Path, int Depth)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 2),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 2),
            (Path.Combine(localAppData, "Programs"), 2),
            (Path.Combine(localAppData, "Microsoft", "WinGet", "Packages"), 3),
            (Path.Combine(programData, "chocolatey", "lib"), 3),
            (Path.Combine(userProfile, ".jdks"), 2),
            (Path.Combine(userProfile, ".jabba", "jdk"), 2),
            (Path.Combine(userProfile, ".gradle", "jdks"), 3),
            (Path.Combine(userProfile, "scoop", "apps"), 2),
            (Path.Combine(localAppData, "JetBrains", "Toolbox", "apps"), 4),
            (Path.Combine(roamingAppData, ".minecraft", "runtime"), 2),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Android", "Android Studio", "jbr"), 0)
        };
        foreach (var (root, depth) in roots
                     .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                     .Where(item => Directory.Exists(item.Path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanDirectory(root, remainingDepth: depth);
        }

        // The vanilla launcher's runtime layout nests the executable several folders
        // below .minecraft\runtime, so the shallow normal-install scan above misses it.
        var vanillaRuntimeRoot = Path.Combine(roamingAppData, ".minecraft", "runtime");
        ScanExecutableTree(vanillaRuntimeRoot);

        var managedRuntimeRoot = Path.Combine(_dataDirectory, "runtimes");
        ScanExecutableTree(managedRuntimeRoot);

        return candidates.ToArray();

        void ScanDirectory(string directory, int remainingDepth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddJavaHome(directory);
            if (remainingDepth <= 0) return;
            try
            {
                foreach (var childDirectory in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsReparsePoint(childDirectory)) continue;
                    ScanDirectory(childDirectory, remainingDepth - 1);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        void ScanExecutableTree(string root)
        {
            if (!Directory.Exists(root)) return;
            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(root);
            while (pendingDirectories.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (var executable in Directory.EnumerateFiles(directory, "java.exe", SearchOption.TopDirectoryOnly))
                    {
                        AddCandidate(executable);
                    }

                    foreach (var childDirectory in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!IsReparsePoint(childDirectory))
                        {
                            pendingDirectories.Push(childDirectory);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }

        static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return true;
            }
        }

        void ScanRegistryKey(RegistryKey key, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var valueName in new[] { "JavaHome", "JavaPath", "InstallPath", "InstallationPath", "Path" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key.GetValue(valueName) is string value) AddJavaHome(value);
            }

            if (depth <= 0) return;
            try
            {
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var child = key.OpenSubKey(subKeyName);
                    if (child is not null) ScanRegistryKey(child, depth - 1);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static async Task<JavaInstallation?> ReadJavaInstallationAsync(string executablePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(executablePath)) return null;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            }
        };
        process.StartInfo.ArgumentList.Add("-version");
        try
        {
            if (!process.Start()) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var standardError = ReadBoundedTextAsync(process.StandardError, 64 * 1024, timeout.Token);
            var standardOutput = ReadBoundedTextAsync(process.StandardOutput, 64 * 1024, timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                var output = $"{await standardError}\n{await standardOutput}";
                if (process.ExitCode != 0) return null;
                // On 64-bit Windows, filter out explicit 32-bit JVMs (Minecraft 1.17+ LWJGL natives are 64-bit only
                // and 32-bit JVMs crash when allocating >1.5 GB heap).
                if (Environment.Is64BitOperatingSystem &&
                    (output.Contains("32-Bit", StringComparison.OrdinalIgnoreCase) ||
                     (output.Contains("Client VM", StringComparison.OrdinalIgnoreCase) && !output.Contains("64-Bit", StringComparison.OrdinalIgnoreCase))))
                {
                    return null;
                }

                var match = Regex.Match(output, "(?:version \\\"(?<version>[^\\\"]+)\\\"|openjdk (?<version>\\d+(?:\\.\\d+)*(?:[-+][0-9A-Za-z._-]+)?))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success) return null;
                var version = match.Groups["version"].Value;
                var majorRaw = version.StartsWith("1.", StringComparison.Ordinal) ? version[2..] : version;
                var majorMatch = Regex.Match(majorRaw, @"^\d+", RegexOptions.CultureInvariant);
                if (!majorMatch.Success || !int.TryParse(majorMatch.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return null;
                return new JavaInstallation(version, major, Path.GetFullPath(executablePath));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> ReadBoundedTextAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var sb = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (sb.Length < maxChars)
            {
                sb.Append(buffer, 0, Math.Min(read, maxChars - sb.Length));
            }
        }

        return sb.ToString();
    }

    private async Task<byte[]> GetRuntimeCatalogAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_cacheDirectory);
        // Earlier releases allowed mirrors to seed runtime-catalog.json. Never reuse that cache as a trust root.
        var cachePath = Path.Combine(_cacheDirectory, "runtime-catalog.official.json");
        try
        {
            var bytes = await PublisherMetadata.GetBytesAsync(
                _httpClient, RuntimeCatalogUrl, PublisherMetadata.MojangHosts, cancellationToken);
            using var document = JsonDocument.Parse(bytes, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The Mojang Java runtime catalog has an invalid root object.");
            }

            await WriteAtomicallyAsync(cachePath, bytes, cancellationToken);
            return bytes;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            (exception is HttpRequestException or IOException or InvalidDataException or JsonException))
        {
            if (!File.Exists(cachePath))
            {
                throw;
            }

            var cachedBytes = await File.ReadAllBytesAsync(cachePath, cancellationToken);
            using var document = JsonDocument.Parse(cachedBytes, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The cached Mojang Java runtime catalog is invalid.");
            }

            return cachedBytes;
        }
    }

    private async Task<byte[]> GetVerifiedPackageManifestAsync(string url, string expectedSha1, CancellationToken cancellationToken)
    {
        if (!PublisherMetadata.IsApprovedUrl(url, PublisherMetadata.MojangHosts) ||
            !MojangVerifiedMetadata.IsValidSha1(expectedSha1))
        {
            throw new InvalidDataException("The Mojang Java runtime manifest URL or SHA-1 is invalid.");
        }
        var packageCacheDirectory = Path.Combine(_cacheDirectory, "packages");
        Directory.CreateDirectory(packageCacheDirectory);
        var cachePath = Path.Combine(packageCacheDirectory, $"{expectedSha1.ToLowerInvariant()}.json");

        if (File.Exists(cachePath))
        {
            var cachedBytes = await File.ReadAllBytesAsync(cachePath, cancellationToken);
            if (MojangVerifiedMetadata.HasExpectedSha1(cachedBytes, expectedSha1))
            {
                return cachedBytes;
            }

            File.Delete(cachePath);
        }

        var bytes = await MojangVerifiedMetadata.GetBytesAsync(
            _httpClient, url, expectedSha1, "The Mojang Java runtime manifest failed its SHA-1 verification.", cancellationToken);

        await WriteAtomicallyAsync(cachePath, bytes, cancellationToken);
        return bytes;
    }

    private static RuntimeEntry? SelectRuntimeEntry(byte[] catalogBytes, string platform, string component)
    {
        using var document = JsonDocument.Parse(catalogBytes, JsonOptions);
        if (!document.RootElement.TryGetProperty(platform, out var platformCatalog) ||
            !platformCatalog.TryGetProperty(component, out var componentVersions) ||
            componentVersions.ValueKind != JsonValueKind.Array || componentVersions.GetArrayLength() == 0)
        {
            return null;
        }

        var selectedEntry = componentVersions.EnumerateArray()
            .Select(entry => new
            {
                Entry = entry,
                Released = TryGetRuntimeReleaseTime(entry)
            })
            .OrderByDescending(item => item.Released)
            .First().Entry;

        if (!selectedEntry.TryGetProperty("manifest", out var manifest))
        {
            throw new InvalidDataException($"The Mojang Java runtime catalog did not provide a manifest for {component}.");
        }

        return new RuntimeEntry(
            GetRequiredString(manifest, "url", component),
            GetRequiredString(manifest, "sha1", component));
    }

    private static DateTimeOffset TryGetRuntimeReleaseTime(JsonElement entry)
    {
        if (entry.TryGetProperty("version", out var version) &&
            version.TryGetProperty("released", out var released) &&
            DateTimeOffset.TryParse(released.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.MinValue;
    }

    private static JavaRuntimeRequirement ResolveRequirement(MojangJavaVersion? javaVersion)
    {
        if (javaVersion is null)
        {
            return new JavaRuntimeRequirement(8, "jre-legacy");
        }

        var component = javaVersion.Component;
        if (string.IsNullOrWhiteSpace(component) && !ManagedRuntimeComponents.TryGetValue(javaVersion.MajorVersion, out component))
        {
            throw new NotSupportedException($"Minecraft metadata does not name a Java runtime for Java {javaVersion.MajorVersion}.");
        }

        if (javaVersion.MajorVersion <= 0)
        {
            throw new InvalidDataException("Minecraft metadata contains an invalid Java major version.");
        }

        return new JavaRuntimeRequirement(javaVersion.MajorVersion, ValidateSegment(component, "Java runtime component"));
    }

    private static string GetWindowsPlatform() => System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.Arm64 => "windows-arm64",
        System.Runtime.InteropServices.Architecture.X86 => "windows-x86",
        _ => "windows-x64"
    };

    private static string ValidateSegment(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Any(character =>
                !char.IsLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new InvalidDataException($"The Mojang manifest contains an invalid {label}.");
        }

        return value;
    }

    private static string ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            throw new InvalidDataException("The Mojang Java runtime manifest contains an invalid relative path.");
        }

        var normalized = path.Replace('\\', '/');
        if (normalized.Split('/').Any(segment => segment is ".." or "." or ""))
        {
            throw new InvalidDataException("The Mojang Java runtime manifest contains a path traversal entry.");
        }

        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string GetRequiredString(JsonElement element, string propertyName, string itemDescription)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidDataException($"The Mojang Java runtime metadata omitted {propertyName} for {itemDescription}.");
        }

        return property.GetString()!;
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void EnsureInsideRoot(string path, string root)
    {
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Mojang Java runtime manifest attempted to create a folder outside the Sakana data directory.");
        }
    }

    private sealed record JavaRuntimeRequirement(int MajorVersion, string Component);
    private sealed record RuntimeEntry(string ManifestUrl, string ManifestSha1);
}

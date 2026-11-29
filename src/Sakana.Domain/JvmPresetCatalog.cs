namespace Sakana.Domain;

public sealed record JvmPerformancePreset(
    string Id,
    string Name,
    string ShortTag,
    string Description,
    string Arguments,
    int MinimumJavaMajorVersion = 8);

public static class JvmPresetCatalog
{
    public static IReadOnlyList<JvmPerformancePreset> All { get; } =
    [
        new(
            "default",
            "标准默认",
            "推荐日常",
            "清空自定义 JVM 参数，完全使用 Minecraft 官方默认配置。",
            string.Empty,
            8),
        new(
            "aikar",
            "Aikar's G1GC",
            "大型整合包",
            "经典的 G1GC 停顿时间调优参数，适合 4–12 GB 内存的模组与整合包（Java 11+ 通用）。",
            "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200 -XX:+UnlockExperimentalVMOptions -XX:+DisableExplicitGC -XX:+AlwaysPreTouch -XX:G1NewSizePercent=30 -XX:G1MaxNewSizePercent=40 -XX:G1HeapRegionSize=8M -XX:G1ReservePercent=20 -XX:G1HeapWastePercent=5 -XX:G1MixedGCCountTarget=4 -XX:InitiatingHeapOccupancyPercent=15 -XX:G1MixedGCLiveThresholdPercent=90 -XX:G1RSetUpdatingPauseTimePercent=5 -XX:SurvivorRatio=32 -XX:+PerfDisableSharedMem -XX:MaxTenuringThreshold=1",
            11),
        new(
            "gen-zgc",
            "分代 ZGC",
            "Java 21+ 低延迟",
            "利用 Java 21+ 分代 ZGC 显著减少垃圾回收造成的瞬间掉帧（需要 Java 21 或 Java 25）。",
            "-XX:+UseZGC -XX:+ZGenerational -XX:+UnlockExperimentalVMOptions -XX:+AlwaysPreTouch -XX:+DisableExplicitGC",
            21),
        new(
            "low-mem",
            "轻量低内存",
            "≤ 4 GB 适用",
            "针对 2–4 GB 内存环境优化字符串去重与更短的 GC 停顿，降低内存占用。",
            "-XX:+UseG1GC -XX:+UnlockExperimentalVMOptions -XX:MaxGCPauseMillis=120 -XX:G1NewSizePercent=20 -XX:G1ReservePercent=15 -XX:+UseStringDeduplication",
            8)
    ];

    public static JvmPerformancePreset? FindById(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] MutuallyExclusiveGcFlags =
    [
        "-XX:+UseG1GC",
        "-XX:+UseZGC",
        "-XX:+UseShenandoahGC",
        "-XX:+UseParallelGC",
        "-XX:+UseParallelOldGC",
        "-XX:+UseSerialGC",
        "-XX:+UseConcMarkSweepGC"
    ];

    /// <summary>
    /// Normalizes JVM arguments for the target Java major version:
    /// strips heap size flags (managed separately), drops obsolete or unsupported ZGC flags,
    /// and deduplicates mutually exclusive garbage collector selectors (keeping the last one).
    /// </summary>
    public static List<string> NormalizeJvmArguments(IEnumerable<string> arguments, int targetJavaMajorVersion)
    {
        var filtered = new List<string>();
        foreach (var raw in arguments)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (raw.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("-XX:InitialHeapSize=", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("-XX:MaxHeapSize=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // -XX:+ZGenerational is obsolete in JDK 24+ (generational ZGC is default/only)
            // and does not exist before JDK 21.
            if (string.Equals(raw, "-XX:+ZGenerational", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "-XX:-ZGenerational", StringComparison.OrdinalIgnoreCase))
            {
                if (targetJavaMajorVersion is < 21 or >= 24)
                {
                    continue;
                }
            }

            // ZGC on Windows requires Java 15+ (and our gen-zgc preset targets Java 21+).
            if (string.Equals(raw, "-XX:+UseZGC", StringComparison.OrdinalIgnoreCase) && targetJavaMajorVersion < 15)
            {
                continue;
            }

            filtered.Add(raw);
        }

        // Keep only the last mutually exclusive GC selector so custom/preset flags override defaults cleanly.
        var lastGcIndex = -1;
        for (var i = 0; i < filtered.Count; i++)
        {
            if (IsMutuallyExclusiveGcFlag(filtered[i]))
            {
                lastGcIndex = i;
            }
        }

        if (lastGcIndex >= 0)
        {
            var deduplicated = new List<string>(filtered.Count);
            for (var i = 0; i < filtered.Count; i++)
            {
                if (IsMutuallyExclusiveGcFlag(filtered[i]) && i != lastGcIndex)
                {
                    continue;
                }

                deduplicated.Add(filtered[i]);
            }

            return deduplicated;
        }

        return filtered;
    }

    private static bool IsMutuallyExclusiveGcFlag(string argument) =>
        MutuallyExclusiveGcFlags.Any(flag => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));
}

public static class JavaRuntimeInspector
{
    public sealed record JavaSourceInfo(string Label, bool IsManagedBySakana);

    public static string NormalizeExecutablePath(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath.Trim().Trim('"'));
        return Path.GetFileName(fullPath).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetDirectoryName(fullPath)!, "java.exe")
            : fullPath;
    }

    public static JavaSourceInfo ClassifySource(string executablePath, string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new("本机 JDK", false);
        }

        var fullPath = NormalizeExecutablePath(executablePath);
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            var managedRoot = Path.GetFullPath(Path.Combine(dataDirectory, "runtimes"));
            var prefix = managedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? managedRoot
                : managedRoot + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return new("Sakana 托管", true);
            }
        }

        var normalized = fullPath.Replace('/', '\\');
        if (normalized.Contains(@"\.minecraft\runtime\", StringComparison.OrdinalIgnoreCase))
        {
            return new("官方启动器", false);
        }

        if (normalized.Contains("Android Studio", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("JetBrains", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\jbr\", StringComparison.OrdinalIgnoreCase))
        {
            return new("IDE 内置 JBR", false);
        }

        if (normalized.Contains(@"\Microsoft\jdk", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return new("Microsoft JDK", false);
        }

        if (normalized.Contains("Adoptium", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Temurin", StringComparison.OrdinalIgnoreCase))
        {
            return new("Eclipse Temurin", false);
        }

        if (normalized.Contains("Zulu", StringComparison.OrdinalIgnoreCase))
        {
            return new("Azul Zulu", false);
        }

        if (normalized.Contains("Corretto", StringComparison.OrdinalIgnoreCase))
        {
            return new("Amazon Corretto", false);
        }

        return new("本机 JDK / JRE", false);
    }

    public static int GetTotalPhysicalMemoryMb()
    {
        try
        {
            var totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (totalBytes > 0)
            {
                return (int)Math.Clamp(totalBytes / (1024L * 1024L), 1024, 1_048_576);
            }
        }
        catch
        {
        }

        return 8192;
    }
}

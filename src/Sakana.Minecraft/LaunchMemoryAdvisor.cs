using System.Runtime.InteropServices;
using Sakana.Domain;

namespace Sakana.Minecraft;

public static class LaunchMemoryAdvisor
{
    public static SystemMemorySnapshot ReadSystemMemory()
    {
        if (!OperatingSystem.IsWindows()) return default;

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysicalBytes == 0) return default;

        const ulong bytesPerMb = 1024 * 1024;
        return new SystemMemorySnapshot(
            (long)(status.TotalPhysicalBytes / bytesPerMb),
            (long)(Math.Min(status.AvailablePhysicalBytes, status.TotalPhysicalBytes) / bytesPerMb));
    }

    public static LaunchMemoryAdvice Estimate(SystemMemorySnapshot memory, MinecraftLoaderType loaderType,
        string? gameDirectory = null, int? configuredMaxMemoryMb = null, bool is32BitJava = false)
    {
        var modded = loaderType != MinecraftLoaderType.Vanilla;
        var enabledMods = 0;
        if (modded && gameDirectory is not null)
        {
            try
            {
                var modsDirectory = Path.Combine(gameDirectory, "mods");
                if (Directory.Exists(modsDirectory))
                {
                    enabledMods = Directory.EnumerateFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly)
                        .Where(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).Take(500).Count();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Unavailable mods fall back to the loader baseline without blocking launch.
            }
        }

        return Estimate(memory, modded, enabledMods, configuredMaxMemoryMb, is32BitJava);
    }

    internal static LaunchMemoryAdvice Estimate(SystemMemorySnapshot memory, bool modded, int enabledMods,
        int? configuredMaxMemoryMb = null, bool is32BitJava = false)
    {
        const int gib = 1024;
        const int stepMb = 256;
        var targetMb = is32BitJava ? gib : (modded ? enabledMods switch
        {
            >= 500 => 16,
            >= 300 => 12,
            >= 150 => 10,
            >= 64 => 8,
            _ => 6
        } : 4) * gib;

        // A missing reading uses a conservative estimate. A real zero is low memory, not a failed reading.
        var availableMb = Math.Max(0, memory.AvailableMb ?? 4 * gib);
        var reserveMb = Math.Min(availableMb / 2, Math.Clamp(availableMb / 4, gib, 4 * gib));
        var usableMb = (availableMb - reserveMb) / stepMb * stepMb;
        var recommended = (int)Math.Clamp(usableMb, LaunchMemoryAdvice.MinimumAutomaticHeapMb, targetMb);
        return new LaunchMemoryAdvice(memory, usableMb, recommended, configuredMaxMemoryMb);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysicalBytes;
        public ulong AvailablePhysicalBytes;
        public ulong TotalPageFileBytes;
        public ulong AvailablePageFileBytes;
        public ulong TotalVirtualBytes;
        public ulong AvailableVirtualBytes;
        public ulong AvailableExtendedVirtualBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

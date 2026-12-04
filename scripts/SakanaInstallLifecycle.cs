using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

// Also compiled into Setup and the Windows uninstaller using the inbox .NET Framework.
internal static class SakanaInstallLifecycle
{
    public const string AppId = "Sakana_Launcher";
    public const string UninstallExeName = "SakanaUninstall.exe";
    public const string DeferFirstRunEnvironmentVariable = "SAKANA_SETUP_DEFER_FIRST_RUN";
    private static readonly string[] ManagedRootEntries = { "current", "packages", "Update.exe", "Sakana Launcher.exe", "Games", ".dead", ".sakana-games-migration" };
    private const string RetainedGamesReceipt = ".sakana-retained-install-root";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppId;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static string NormalizeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new IOException("Select a launcher folder below the root of a drive.");

        var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (root.Length < 4 || !IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            string.IsNullOrEmpty(Path.GetDirectoryName(root)))
            throw new IOException("Select a local drive folder below the root of a drive.");

        // Velopack's delayed Windows cleanup passes its install path through cmd.exe.
        if (root.IndexOfAny(new[] { '%', '!' }) >= 0)
            throw new IOException("The installer cannot safely use a path containing % or !: " + root);

        EnsureNoReparsePointAncestors(root);
        return root;
    }

    private static bool IsAsciiLetter(char c)
    {
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    }

    private static void EnsureNoReparsePointAncestors(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) break;
            var attributes = ReadAttributes(current);
            if (attributes.HasValue && (attributes.Value & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                throw new IOException("The installer cannot use a path containing a symbolic link or junction: " + current);
            current = parent;
        }
    }

    public static string Games(string root) { return Path.Combine(root, "Games"); }
    public static string SupportDirectory(string root) { return root + ".SakanaData"; }
    public static string RetainedGames(string root) { return Path.Combine(SupportDirectory(root), "Games"); }

    public static bool PlainDirectoryExists(string path)
    {
        var attributes = ReadAttributes(path);
        if (!attributes.HasValue) return false;
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Expected a regular directory: " + path);
        return true;
    }

    public static bool PlainFileExists(string path)
    {
        var attributes = ReadAttributes(path);
        if (!attributes.HasValue) return false;
        if ((attributes.Value & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
            throw new IOException("Expected a regular file, not a symbolic link: " + path);
        return (attributes.Value & FileAttributes.Directory) == 0;
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static FileStream AcquireLock(string root)
    {
        var support = EnsureSupportDirectory(root);
        var path = Path.Combine(support, "install.lock");
        if ((ReadAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
            throw new IOException("The installation lock is a reparse point: " + path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static void TryCleanupEmptySupportDirectory(string root)
    {
        try
        {
            var support = SupportDirectory(root);
            if (!PlainDirectoryExists(support)) return;
            var lockPath = Path.Combine(support, "install.lock");
            if (PlainFileExists(lockPath))
            {
                try { File.Delete(lockPath); }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(support))
            {
                if (!string.IsNullOrEmpty(entry)) return;
            }

            Directory.Delete(support);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string EnsureSupportDirectory(string root)
    {
        var support = SupportDirectory(root);
        if (!PlainDirectoryExists(support)) Directory.CreateDirectory(support);
        return support;
    }

    public static bool IsSakanaInstall(string root)
    {
        return HasSakanaManifest(root) && PlainFileExists(Path.Combine(root, "Update.exe")) &&
            !PlainFileExists(Path.Combine(root, ".portable"));
    }

    public static bool HasSakanaManifest(string root)
    {
        if (!PlainDirectoryExists(root)) return false;
        var current = Path.Combine(root, "current");
        if (!PlainDirectoryExists(current)) return false;
        var manifestPath = Path.Combine(current, "sq.version");
        if (!PlainFileExists(manifestPath)) return false;
        try
        {
            var manifest = XDocument.Load(manifestPath).Root;
            var id = manifest == null ? null : manifest.Element(manifest.Name.Namespace + "metadata");
            var packageId = id == null ? null : id.Element(id.Name.Namespace + "id");
            return packageId != null && string.Equals(packageId.Value, AppId, StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    public static bool HasActiveAndRetainedGames(string root)
    {
        var active = PlainDirectoryExists(Games(root));
        var retained = HasManagedRetainedGames(root);
        return active && retained;
    }

    public static bool HasUnmanagedRootEntries(string root)
    {
        if (!PlainDirectoryExists(root)) return false;
        var isExistingInstall = IsSakanaInstall(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(path);
            if (string.Equals(name, "Games", StringComparison.OrdinalIgnoreCase))
            {
                if (!PlainDirectoryExists(path)) return true;
                if (isExistingInstall) continue;
                // A fresh install must not take ownership of existing data based on filenames.
                // Data kept by our uninstaller is stored beside the install, not in this folder.
                if (Directory.EnumerateFileSystemEntries(path).Any()) return true;
                continue;
            }

            if (!isExistingInstall || Array.FindIndex(ManagedRootEntries,
                known => string.Equals(known, name, StringComparison.OrdinalIgnoreCase)) < 0) return true;
        }
        return false;
    }

    public static void RequireNoRunningProcessesUnderRoot(string root)
    {
        var prefix = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
        var currentPid = Process.GetCurrentProcess().Id;
        var isChinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == currentPid) continue;
                string executable;
                if (!TryGetProcessImagePath(process.Id, out executable)) continue;
                if (executable.StartsWith(@"\\?\", StringComparison.Ordinal))
                    executable = executable.Substring(4);
                if (executable.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(isChinese
                        ? "请先关闭 Sakana Launcher 和正在运行的 Minecraft，再继续。"
                        : "Close Sakana Launcher and any running Minecraft game before continuing.");
                }
            }
        }
    }

    private static bool TryGetProcessImagePath(int processId, out string executablePath)
    {
        executablePath = string.Empty;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            var capacity = 1024;
            var buffer = new StringBuilder(capacity);
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref capacity) || capacity <= 0)
                return false;
            executablePath = buffer.ToString(0, capacity);
            return executablePath.Length > 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static void RetainGames(string root)
    {
        var active = Games(root);
        if (!PlainDirectoryExists(active)) return;
        EnsureSupportDirectory(root);
        var retained = RetainedGames(root);
        if (PlainDirectoryExists(retained)) throw DataConflict(root);
        // Place the receipt inside Games so the directory and its provenance move together.
        var receipt = Path.Combine(active, RetainedGamesReceipt);
        if (!ReceiptMatchesRoot(active, root))
        {
            using (var file = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                writer.Write(root);
        }
        Directory.Move(active, retained);
    }

    public static void RestoreGames(string root)
    {
        if (!HasManagedRetainedGames(root)) return;
        var active = Games(root);
        if (PlainDirectoryExists(active)) throw DataConflict(root);
        Directory.Move(RetainedGames(root), active);
        try { File.Delete(Path.Combine(active, RetainedGamesReceipt)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool HasManagedRetainedGames(string root)
    {
        var retained = RetainedGames(root);
        if (!PlainDirectoryExists(retained)) return false;
        if (!ReceiptMatchesRoot(retained, root))
            throw new IOException("Could not verify that the following game data belongs to this Sakana installation. Move the folder to a safe location before continuing:\n" + retained);
        return true;
    }

    private static bool ReceiptMatchesRoot(string games, string root)
    {
        var receipt = Path.Combine(games, RetainedGamesReceipt);
        return PlainFileExists(receipt) && new FileInfo(receipt).Length <= 128 * 1024 &&
            string.Equals(File.ReadAllText(receipt), root, StringComparison.OrdinalIgnoreCase);
    }

    public static IOException DataConflict(string root)
    {
        return new IOException("Two game data folders exist. Back up both folders before continuing:\n" + Games(root) + "\n" + RetainedGames(root));
    }

#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static bool RegisterUninstaller(string root)
    {
        if (!IsSakanaInstall(root)) return false;
        var source = Path.Combine(root, "current", UninstallExeName);
        if (!PlainFileExists(source)) return false;
        using (var entry = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true))
        {
            var location = entry == null ? null : entry.GetValue("InstallLocation") as string;
            if (entry == null || string.IsNullOrEmpty(location))
            {
                return false;
            }

            string normalizedLocation;
            try
            {
                normalizedLocation = NormalizeRoot(location);
            }
            catch (IOException)
            {
                return false;
            }

            if (!string.Equals(normalizedLocation, root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // The Windows updater stops executables inside the installation directory.
            // Run the uninstaller from beside it so it can wait for the native cleanup.
            var helper = Path.Combine(EnsureSupportDirectory(root), UninstallExeName);
            var command = QuoteArgument(helper) + " " + QuoteArgument(root);
            if ((ReadAttributes(helper) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                throw new IOException("The uninstaller is a reparse point: " + helper);
            if (PlainFileExists(helper) && FilesHaveSameContent(source, helper) &&
                string.Equals(entry.GetValue("UninstallString") as string, command, StringComparison.Ordinal) &&
                string.Equals(entry.GetValue("QuietUninstallString") as string, command + " --silent", StringComparison.Ordinal))
            {
                return true;
            }

            var temporary = helper + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temporary);
                if (File.Exists(helper)) File.Replace(temporary, helper, null);
                else File.Move(temporary, helper);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }

            entry.SetValue("UninstallString", command, RegistryValueKind.String);
            entry.SetValue("QuietUninstallString", command + " --silent", RegistryValueKind.String);
            return true;
        }
    }

    private static bool FilesHaveSameContent(string firstPath, string secondPath)
    {
        var firstInfo = new FileInfo(firstPath);
        var secondInfo = new FileInfo(secondPath);
        if (!firstInfo.Exists || !secondInfo.Exists || firstInfo.Length != secondInfo.Length) return false;
        var bufferA = new byte[16384];
        var bufferB = new byte[16384];
        using (var streamA = File.OpenRead(firstPath))
        using (var streamB = File.OpenRead(secondPath))
        {
            while (true)
            {
                var readA = streamA.Read(bufferA, 0, bufferA.Length);
                var readB = streamB.Read(bufferB, 0, bufferB.Length);
                if (readA != readB) return false;
                if (readA == 0) return true;
                for (var i = 0; i < readA; i++)
                {
                    if (bufferA[i] != bufferB[i]) return false;
                }
            }
        }
    }

    public static string QuoteArgument(string argument)
    {
        // Windows argv requires runs of backslashes before a quote to be escaped.
        return "\"" + System.Text.RegularExpressions.Regex.Replace(argument, @"(\\*)(""|$)", m =>
            m.Groups[1].Value + m.Groups[1].Value + (m.Groups[2].Value.Length > 0 ? "\\\"" : "")) + "\"";
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr processHandle, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

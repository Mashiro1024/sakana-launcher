using System.Text.Json;

namespace Sakana.Infrastructure;

/// <summary>
/// Persists an optional custom Sakana root storage folder (e.g. D:\Games\Sakana) in a tiny
/// bootstrap file under %LOCALAPPDATA%\Sakana\storage-root.json so users can move instances
/// and game files off the C: drive cleanly, matching Prism Launcher / PCL2 flexibility.
/// </summary>
public static class StorageRootConfig
{
    private const string BootstrapFileName = "storage-root.json";

    public static string GetDefaultDataDirectory()
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(localAppData, "Sakana");
    }

    public static string GetBootstrapConfigPath() =>
        Path.Combine(GetDefaultDataDirectory(), BootstrapFileName);

    public static string? TryGetConfiguredDataDirectory()
    {
        try
        {
            var path = GetBootstrapConfigPath();
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var payload = JsonSerializer.Deserialize<StorageRootPayload>(json);
            if (string.IsNullOrWhiteSpace(payload?.CustomDataDirectory))
            {
                return null;
            }

            return ValidateCustomDataDirectory(payload.CustomDataDirectory);
        }
        catch
        {
            return null;
        }
    }

    public static void SetCustomDataDirectory(string? customDirectory)
    {
        var bootstrapPath = GetBootstrapConfigPath();
        if (string.IsNullOrWhiteSpace(customDirectory))
        {
            if (File.Exists(bootstrapPath))
            {
                File.Delete(bootstrapPath);
            }

            return;
        }

        var full = ValidateCustomDataDirectory(customDirectory);
        Directory.CreateDirectory(full);
        Directory.CreateDirectory(Path.GetDirectoryName(bootstrapPath)!);
        var json = JsonSerializer.Serialize(new StorageRootPayload(full), new JsonSerializerOptions { WriteIndented = true });
        var temporaryPath = $"{bootstrapPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, json);
            WindowsSecureVault.TryRestrictPathToCurrentUser(temporaryPath);
            File.Move(temporaryPath, bootstrapPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static string ValidateCustomDataDirectory(string customDirectory)
    {
        var input = customDirectory.Trim();
        if (!Path.IsPathFullyQualified(input) ||
            (OperatingSystem.IsWindows() &&
             (input.Length < 3 || !char.IsAsciiLetter(input[0]) || input[1] != ':' ||
              input[2] is not ('\\' or '/'))))
        {
            throw new ArgumentException("请输入有效的本地绝对文件夹路径。", nameof(customDirectory));
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        var driveRoot = Path.GetPathRoot(full)!;
        if (full.Equals(driveRoot, StringComparison.OrdinalIgnoreCase) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) ||
            IsWithinDirectory(full, AppContext.BaseDirectory) ||
            IsWithinDirectory(AppContext.BaseDirectory, full))
        {
            throw new ArgumentException("数据目录不能是磁盘根目录、系统目录或程序安装目录。", nameof(customDirectory));
        }

        if (!Directory.Exists(driveRoot))
        {
            throw new DirectoryNotFoundException($"找不到数据目录所在的磁盘：{driveRoot}");
        }

        for (string? ancestor = full; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            try
            {
                var attributes = File.GetAttributes(ancestor);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                {
                    throw new ArgumentException("数据目录必须使用实际文件夹。", nameof(customDirectory));
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }

        return full;
    }

    private static bool IsWithinDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var parent = Path.TrimEndingDirectorySeparator(directory);
        return Path.TrimEndingDirectorySeparator(path).Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record StorageRootPayload(string CustomDataDirectory);
}

using System.Text.Json;

namespace Sakana.Infrastructure;

/// <summary>Resolves this launcher's data layout and keeps compatibility with the per-user
/// custom storage preference written by earlier releases.</summary>
public sealed class StorageRootConfig
{
    internal const string BootstrapFileName = "storage-root.json";
    private readonly string _programDirectory;
    private readonly string _launcherDirectory;

    public StorageRootConfig(string programDirectory, string? localAppData = null, string? packageDataDirectory = null)
    {
        _programDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory));
        var parent = Path.GetDirectoryName(_programDirectory);
        var directoryName = Path.GetFileName(_programDirectory);
        // Velopack replaces current on update. Unpackaged test builds use an app subdirectory.
        _launcherDirectory = parent is not null &&
            (directoryName.Equals("current", StringComparison.OrdinalIgnoreCase) ||
             directoryName.Equals("app", StringComparison.OrdinalIgnoreCase))
            ? parent : _programDirectory;
        DefaultDataDirectory = Path.GetFullPath(Path.Combine(packageDataDirectory ?? _launcherDirectory, "Games"));

        localAppData ??= Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        LegacySakanaDataDirectory = Path.GetFullPath(Path.Combine(localAppData, "Sakana"));
        LegacyAuroraDataDirectory = Path.GetFullPath(Path.Combine(localAppData, "Aurora"));
    }

    public string DefaultDataDirectory { get; }
    public string BootstrapConfigPath => Path.Combine(LegacySakanaDataDirectory, BootstrapFileName);
    internal string LegacySakanaDataDirectory { get; }
    internal string LegacyAuroraDataDirectory { get; }

    public string? TryGetConfiguredDataDirectory() =>
        TryResolveConfiguredDataDirectory(out var configured, out _) ? configured : null;

    public bool TryResolveConfiguredDataDirectory(out string? configuredDirectory, out Exception? unavailableError)
    {
        configuredDirectory = null;
        unavailableError = null;
        try
        {
            var path = BootstrapConfigPath;
            if (!File.Exists(path))
            {
                return false;
            }

            var json = File.ReadAllText(path);
            var payload = JsonSerializer.Deserialize<StorageRootPayload>(json);
            if (string.IsNullOrWhiteSpace(payload?.CustomDataDirectory))
            {
                return false;
            }

            configuredDirectory = ValidateCustomDataDirectory(payload.CustomDataDirectory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            unavailableError = exception;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void SetCustomDataDirectory(string? customDirectory)
    {
        var bootstrapPath = BootstrapConfigPath;
        var full = string.IsNullOrWhiteSpace(customDirectory) ? null : ValidateCustomDataDirectory(customDirectory);
        if (full is null || full.Equals(DefaultDataDirectory, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(bootstrapPath))
            {
                File.Delete(bootstrapPath);
            }

            return;
        }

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

    public string ValidateCustomDataDirectory(string customDirectory)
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
        var supportDirectory = _launcherDirectory + ".SakanaData";
        if (full.Equals(driveRoot, StringComparison.OrdinalIgnoreCase) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            IsWithinDirectory(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) ||
            (IsWithinDirectory(full, _launcherDirectory) && !full.Equals(DefaultDataDirectory, StringComparison.OrdinalIgnoreCase)) ||
            IsWithinDirectory(_launcherDirectory, full) ||
            IsWithinDirectory(full, supportDirectory) ||
            (IsWithinDirectory(full, _programDirectory) && !full.Equals(DefaultDataDirectory, StringComparison.OrdinalIgnoreCase)) ||
            IsWithinDirectory(_programDirectory, full))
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

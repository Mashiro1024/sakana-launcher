using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Centralized validation and normalization rules for instance & global launch settings.
/// </summary>
internal static class InstanceLaunchSettingsValidator
{
    public const int MinimumMemoryLimitMb = 256;
    public const int MaximumMemoryLimitMb = 65536;

    public static IReadOnlyDictionary<string, string> ReadEnvironmentVariables(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The saved custom environment variables are invalid JSON.", exception);
        }
    }

    public static void Validate(InstanceLaunchSettings settings)
    {
        if (!settings.UseAutomaticMemory &&
            (settings.MinMemoryMb is < MinimumMemoryLimitMb or > MaximumMemoryLimitMb ||
             settings.MaxMemoryMb is < MinimumMemoryLimitMb or > MaximumMemoryLimitMb ||
             settings.MinMemoryMb > settings.MaxMemoryMb))
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Memory values must be whole numbers between 256 MB and 65536 MB, with minimum not greater than maximum.");
        }

        if (settings.WindowWidth is < 640 or > 16384 || settings.WindowHeight is < 480 or > 16384)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Game window width must be 640–16384 and height must be 480–16384.");
        }

        if (settings.CustomJavaArguments.Length > 8192 || settings.CustomJavaArguments.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
        {
            throw new ArgumentException("Custom Java arguments are too long or contain unsupported control characters.", nameof(settings));
        }

        if (settings.CustomEnvironmentVariables is null || settings.CustomEnvironmentVariables.Count > 64)
        {
            throw new ArgumentException("Use no more than 64 custom environment variables.", nameof(settings));
        }

        foreach (var pair in settings.CustomEnvironmentVariables)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128 || pair.Key.Contains('=') || pair.Key.Any(char.IsControl) ||
                pair.Value.Length > 4096 || pair.Value.Any(character => character is '\0' or '\r' or '\n'))
            {
                throw new ArgumentException("Environment variables must use a valid name and a single-line value of at most 4096 characters.", nameof(settings));
            }
        }

        ValidateHookCommand(settings.PreLaunchCommand, "启动前命令");
        ValidateHookCommand(settings.PostExitCommand, "退出后命令");
    }

    public static void ValidateHookCommand(string? command, string label)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        if (command.Length > 4096 || command.Any(c => c is '\0' or '\r' or '\n'))
        {
            throw new ArgumentException($"{label}长度不能超过 4096 个字符，且必须是单行命令。");
        }
    }

    public static string? NormalizeJavaPath(string? javaPath)
    {
        if (string.IsNullOrWhiteSpace(javaPath)) return null;
        var fullPath = JavaRuntimeInspector.NormalizeExecutablePath(javaPath);
        if (!string.Equals(Path.GetFileName(fullPath), "java.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose java.exe as the custom Java executable.", nameof(javaPath));
        }

        return fullPath;
    }

    public static InstanceProfile ApplyGlobalSettings(InstanceProfile profile, GlobalLaunchSettings settings) => profile with
    {
        UseAutomaticMemory = settings.UseAutomaticMemory,
        MinMemoryMb = settings.MinMemoryMb,
        MaxMemoryMb = settings.MaxMemoryMb,
        JavaExecutablePath = settings.JavaExecutablePath,
        CustomJavaArguments = settings.CustomJavaArguments,
        CustomEnvironmentVariablesJson = settings.CustomEnvironmentVariablesJson,
        Fullscreen = settings.Fullscreen,
        WindowWidth = settings.WindowWidth,
        WindowHeight = settings.WindowHeight,
        PreLaunchCommand = settings.PreLaunchCommand ?? string.Empty,
        PostExitCommand = settings.PostExitCommand ?? string.Empty
    };

    public static string NormalizeRequired(string value, string label, int maxLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var normalized = value.Trim();
        if (normalized.Length > maxLength)
        {
            throw new ArgumentException($"{label} must be {maxLength} characters or fewer.", nameof(value));
        }

        return normalized;
    }
}

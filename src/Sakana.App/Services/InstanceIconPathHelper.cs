namespace Sakana.App.Services;

/// <summary>
/// Centralizes symlink/reparse-point and root-containment validation for instance icons and Explorer directory opens.
/// </summary>
internal static class InstanceIconPathHelper
{
    internal static bool TryResolveSafeIconPath(
        string? dataDirectory,
        string? directoryName,
        string? iconFileName,
        out string iconPath)
    {
        iconPath = string.Empty;
        if (string.IsNullOrWhiteSpace(dataDirectory) ||
            string.IsNullOrWhiteSpace(directoryName) ||
            string.IsNullOrWhiteSpace(iconFileName) ||
            !string.Equals(Path.GetFileName(directoryName), directoryName, StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(iconFileName), iconFileName, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var instancesRoot = Path.GetFullPath(Path.Combine(dataDirectory, "instances"));
            if (!Directory.Exists(instancesRoot) || IsReparsePoint(instancesRoot))
            {
                return false;
            }

            var instanceDir = Path.GetFullPath(Path.Combine(instancesRoot, directoryName));
            if (!IsStrictlyUnder(instancesRoot, instanceDir) ||
                !Directory.Exists(instanceDir) ||
                IsReparsePoint(instanceDir))
            {
                return false;
            }

            var candidate = Path.GetFullPath(Path.Combine(instanceDir, iconFileName));
            if (!IsStrictlyUnder(instanceDir, candidate) ||
                !File.Exists(candidate) ||
                IsReparsePoint(candidate))
            {
                return false;
            }

            iconPath = candidate;
            return true;
        }
        catch
        {
            iconPath = string.Empty;
            return false;
        }
    }

    internal static bool TryResolveSafeDirectoryUnderRoot(
        string? rootDirectory,
        string? targetDirectory,
        out string fullDirectoryPath)
    {
        fullDirectoryPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(targetDirectory))
        {
            return false;
        }

        try
        {
            var fullRoot = NormalizeDirectoryPath(Path.GetFullPath(rootDirectory));
            var fullTarget = NormalizeDirectoryPath(Path.GetFullPath(targetDirectory));
            var sameAsRoot = string.Equals(fullRoot, fullTarget, StringComparison.OrdinalIgnoreCase);
            if (!sameAsRoot && !IsStrictlyUnder(fullRoot, fullTarget))
            {
                return false;
            }

            if (Directory.Exists(fullRoot) && IsReparsePoint(fullRoot))
            {
                return false;
            }

            // Walk each existing ancestor between fullTarget and fullRoot to reject junctions/symlinks.
            var cursor = fullTarget;
            while (!string.IsNullOrEmpty(cursor))
            {
                if (Directory.Exists(cursor) && IsReparsePoint(cursor))
                {
                    return false;
                }

                if (File.Exists(cursor))
                {
                    return false;
                }

                if (string.Equals(cursor, fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var parent = Path.GetDirectoryName(cursor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                cursor = NormalizeDirectoryPath(parent);
            }

            fullDirectoryPath = fullTarget;
            return true;
        }
        catch
        {
            fullDirectoryPath = string.Empty;
            return false;
        }
    }

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsStrictlyUnder(string parentDir, string candidatePath)
    {
        var normalizedParent = NormalizeDirectoryPath(parentDir);
        var prefix = normalizedParent.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedParent
            : normalizedParent + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

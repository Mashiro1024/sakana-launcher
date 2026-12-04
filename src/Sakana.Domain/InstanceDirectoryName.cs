using System.Text;

namespace Sakana.Domain;

/// <summary>
/// Resolves and validates the on-disk directory name for a Minecraft instance.
/// Instance IDs remain stable database keys; the visible profile name is the folder name.
/// </summary>
public static class InstanceDirectoryName
{
    public const int MaximumLength = 64;

    private static readonly char[] InvalidCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string Validate(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Keep the existing on-disk lookup rules for profiles created by older versions.
        if (GetValidationError(name, includeWin32Aliases: false) is { } error)
        {
            throw new ArgumentException(error, nameof(name));
        }
        return name;
    }

    public static string ValidateNewName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (GetValidationError(name, includeWin32Aliases: true) is { } error)
        {
            throw new ArgumentException(error, nameof(name));
        }
        return name;
    }

    public static string? GetNewNameValidationError(string name) =>
        GetValidationError(name, includeWin32Aliases: true);

    private static string? GetValidationError(string name, bool includeWin32Aliases)
    {
        if (name.Length is < 1 or > MaximumLength ||
            name is "." or ".." ||
            name.Equals(".deleting", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase) ||
            name.Any(character => char.IsControl(character) || InvalidCharacters.Contains(character)) ||
            name.EndsWith(' ') || name.EndsWith('.'))
        {
            return "实例名称会直接作为文件夹名称，请使用 1–64 个字符，并避免 Windows 不允许的字符、末尾空格或句点。";
        }

        if (IsReservedDeviceName(name, includeWin32Aliases))
        {
            return "该名称是 Windows 保留的设备名称，不能用作实例文件夹。";
        }

        return null;
    }

    /// <summary>Produces an editable folder name from an external pack title.</summary>
    public static string SuggestForModpack(string? title)
    {
        var builder = new StringBuilder(MaximumLength);
        Span<char> characters = stackalloc char[2];
        foreach (var rune in (title ?? string.Empty).Trim().EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > MaximumLength)
            {
                break;
            }

            if (Rune.IsControl(rune))
            {
                builder.Append(' ');
            }
            else if (rune.IsAscii && InvalidCharacters.Contains((char)rune.Value))
            {
                // Keep punctuation readable using its Windows-safe fullwidth equivalent.
                builder.Append((char)(rune.Value + 0xFEE0));
            }
            else
            {
                var written = rune.EncodeToUtf16(characters);
                builder.Append(characters[..written]);
            }
        }

        var name = TrimDirectorySuffix(builder.ToString().TrimStart());
        if (name.Length == 0)
        {
            return "Minecraft";
        }

        if (name.Equals(".deleting", StringComparison.OrdinalIgnoreCase) || IsReservedDeviceName(name, includeWin32Aliases: true))
        {
            if (name.Length == MaximumLength)
            {
                name = TrimDirectorySuffix(name[..(char.IsLowSurrogate(name[^1]) ? MaximumLength - 2 : MaximumLength - 1)]);
            }

            name = "_" + name;
        }

        return name;
    }

    public static string ForProfile(InstanceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return ForName(profile.Name, profile.Id);
    }

    public static string ForName(string name, Guid fallbackId)
    {
        try
        {
            return Validate(name);
        }
        catch (ArgumentException)
        {
            // Keep older profiles with names Windows cannot use accessible until they are renamed.
            return fallbackId.ToString("N");
        }
    }

    private static string TrimDirectorySuffix(string name)
    {
        var end = name.Length;
        while (end > 0 && (name[end - 1] == '.' || char.IsWhiteSpace(name[end - 1])))
        {
            end--;
        }

        return name[..end];
    }

    private static bool IsReservedDeviceName(string directoryName, bool includeWin32Aliases)
    {
        var name = directoryName.Split('.', 2)[0];
        if (includeWin32Aliases)
        {
            name = name.TrimEnd(' ');
        }

        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            var digit = name[^1];
            return digit is >= '1' and <= '9' || (includeWin32Aliases && digit is '¹' or '²' or '³');
        }

        return includeWin32Aliases &&
            (name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase));
    }
}

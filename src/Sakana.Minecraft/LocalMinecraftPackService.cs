using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed partial class LocalMinecraftPackService(string dataDirectory) : ILocalPackService
{
    private const string DisabledSuffix = ".disabled";
    private const long MaximumPackFileBytes = 2L * 1024 * 1024 * 1024;
    private const int MaximumMetadataBytes = 256 * 1024;
    private const int MaximumZipEntries = 100_000;
    private const int MaxDirectorySizeScanFiles = 2_500;
    private const int MaximumPackCacheEntries = 2048;

    private readonly record struct PackCacheKey(string Directory, string NormalizedName, long Length, long LastWriteUtcTicks, MinecraftLocalPackKind Kind);
    private readonly ConcurrentDictionary<PackCacheKey, MinecraftLocalPack> _zipPackCache = new();

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        MaxDepth = 24,
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public Task<IReadOnlyList<string>> ListWorldsAsync(string instanceDirectoryName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var instanceDirectory = Path.Combine(dataDirectory, "instances", InstanceDirectoryName.Validate(instanceDirectoryName), "game");
        var savesDirectory = Path.Combine(instanceDirectory, "saves");
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            if (!Directory.Exists(savesDirectory))
            {
                return [];
            }

            return Directory.EnumerateDirectories(savesDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => IsWorldDirectory(path, cancellationToken))
                .Select(path => Path.GetFileName(path)!)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray()!;
        }, cancellationToken);
    }

    private static bool IsWorldDirectory(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var name = Path.GetFileName(path);
            return TryNormalizeWorldName(name, out _) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                File.Exists(Path.Combine(path, "level.dat"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Task<IReadOnlyList<MinecraftLocalPack>> ListAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string? worldName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = GetPackDirectory(instanceDirectoryName, kind, worldName);
        return Task.Run<IReadOnlyList<MinecraftLocalPack>>(() =>
        {
            Directory.CreateDirectory(directory);
            if (_zipPackCache.Count > MaximumPackCacheEntries)
            {
                _zipPackCache.Clear();
            }

            var packs = new Dictionary<string, MinecraftLocalPack>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var diskName = Path.GetFileName(path);
                var isEnabled = diskName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                var fileName = isEnabled
                    ? diskName
                    : diskName.EndsWith($".zip{DisabledSuffix}", StringComparison.OrdinalIgnoreCase)
                        ? diskName[..^DisabledSuffix.Length]
                        : null;
                if (fileName is null || !TryNormalizeFileName(fileName, out var normalizedName))
                {
                    continue;
                }

                var pack = ReadZipPackCached(directory, path, normalizedName, kind, isEnabled);
                if (!packs.TryGetValue(normalizedName, out var current) || (!current.IsEnabled && pack.IsEnabled))
                {
                    packs[normalizedName] = pack;
                }
            }

            foreach (var dirPath in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var diskName = Path.GetFileName(dirPath);
                if (string.IsNullOrWhiteSpace(diskName) || diskName.StartsWith('.'))
                {
                    continue;
                }

                var isEnabled = !diskName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
                var baseName = isEnabled ? diskName : diskName[..^DisabledSuffix.Length];
                if (!TryNormalizeEntryName(baseName, requireZipExtension: false, out var normalizedDirName) ||
                    !IsDirectoryPack(dirPath, kind))
                {
                    continue;
                }

                var dirPack = ReadDirectoryPack(dirPath, normalizedDirName, kind, isEnabled);
                if (!packs.TryGetValue(normalizedDirName, out var existing) || (!existing.IsEnabled && dirPack.IsEnabled))
                {
                    packs[normalizedDirName] = dirPack;
                }
            }

            return packs.Values
                .OrderBy(pack => pack.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(pack => pack.FileName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);
    }

    private MinecraftLocalPack ReadZipPackCached(
        string directory,
        string path,
        string normalizedName,
        MinecraftLocalPackKind kind,
        bool isEnabled)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return ReadPack(path, normalizedName, kind, isEnabled);
            }

            var key = new PackCacheKey(directory, normalizedName, info.Length, info.LastWriteTimeUtc.Ticks, kind);
            if (_zipPackCache.TryGetValue(key, out var cached))
            {
                return cached.IsEnabled == isEnabled ? cached : cached with { IsEnabled = isEnabled };
            }

            var parsed = ReadPack(path, normalizedName, kind, isEnabled);
            _zipPackCache[key] = parsed;
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReadPack(path, normalizedName, kind, isEnabled);
        }
    }

    public async Task<LocalPackImportResult> ImportAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        IReadOnlyCollection<string> sourcePaths,
        string? worldName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count == 0)
        {
            return new LocalPackImportResult(0, 0);
        }

        var sources = sourcePaths.Select(path => ValidateSource(path, kind, cancellationToken)).ToArray();
        var directory = GetPackDirectory(instanceDirectoryName, kind, worldName);
        Directory.CreateDirectory(directory);
        var knownNames = GetKnownNames(directory);
        var importedCount = 0;
        var skippedCount = 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!knownNames.Add(source.FileName))
            {
                skippedCount++;
                continue;
            }

            var destination = Path.Combine(directory, source.FileName);
            var temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.part");
            try
            {
                await using (var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                }

                File.Move(temporaryPath, destination, overwrite: false);
                importedCount++;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        return new LocalPackImportResult(importedCount, skippedCount);
    }

    public Task SetEnabledAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string fileName,
        bool isEnabled,
        string? worldName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedName = NormalizeEntryName(fileName);
        var directory = GetPackDirectory(instanceDirectoryName, kind, worldName);
        Directory.CreateDirectory(directory);
        var enabledPath = Path.Combine(directory, normalizedName);
        var disabledPath = enabledPath + DisabledSuffix;
        if (isEnabled)
        {
            if (File.Exists(enabledPath) || Directory.Exists(enabledPath))
            {
                return Task.CompletedTask;
            }

            if (File.Exists(disabledPath))
            {
                File.Move(disabledPath, enabledPath, overwrite: false);
                return Task.CompletedTask;
            }

            if (Directory.Exists(disabledPath))
            {
                EnsureNotReparsePoint(disabledPath);
                Directory.Move(disabledPath, enabledPath);
                return Task.CompletedTask;
            }

            throw new FileNotFoundException("The pack file no longer exists in this instance.", disabledPath);
        }
        else
        {
            if (File.Exists(disabledPath) || Directory.Exists(disabledPath))
            {
                return Task.CompletedTask;
            }

            if (File.Exists(enabledPath))
            {
                File.Move(enabledPath, disabledPath, overwrite: false);
                return Task.CompletedTask;
            }

            if (Directory.Exists(enabledPath))
            {
                EnsureNotReparsePoint(enabledPath);
                Directory.Move(enabledPath, disabledPath);
                return Task.CompletedTask;
            }

            throw new FileNotFoundException("The pack file no longer exists in this instance.", enabledPath);
        }
    }

    public Task RemoveAsync(
        string instanceDirectoryName,
        MinecraftLocalPackKind kind,
        string fileName,
        string? worldName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedName = NormalizeEntryName(fileName);
        var directory = GetPackDirectory(instanceDirectoryName, kind, worldName);
        var enabledPath = Path.Combine(directory, normalizedName);
        var disabledPath = enabledPath + DisabledSuffix;
        var removed = false;
        if (File.Exists(enabledPath))
        {
            File.Delete(enabledPath);
            removed = true;
        }
        else if (Directory.Exists(enabledPath))
        {
            EnsureNotReparsePoint(enabledPath);
            Directory.Delete(enabledPath, recursive: true);
            removed = true;
        }

        if (File.Exists(disabledPath))
        {
            File.Delete(disabledPath);
            removed = true;
        }
        else if (Directory.Exists(disabledPath))
        {
            EnsureNotReparsePoint(disabledPath);
            Directory.Delete(disabledPath, recursive: true);
            removed = true;
        }

        if (!removed)
        {
            throw new FileNotFoundException("The pack file no longer exists in this instance.", enabledPath);
        }

        return Task.CompletedTask;
    }

    private SourcePack ValidateSource(string sourcePath, MinecraftLocalPackKind kind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("A selected pack file could not be found.", fullPath);
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length is <= 0 or > MaximumPackFileBytes)
        {
            throw new InvalidDataException("Pack archives must be larger than 0 bytes and no larger than 2 GB.");
        }

        var fileName = Path.GetFileName(fullPath);
        if (!TryNormalizeFileName(fileName, out var normalizedName))
        {
            throw new InvalidDataException($"Select a .zip pack archive: {fileName}");
        }

        ValidateArchive(fullPath, kind, cancellationToken);
        return new SourcePack(fullPath, normalizedName);
    }

    private static void ValidateArchive(string path, MinecraftLocalPackKind kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count > MaximumZipEntries)
        {
            throw new InvalidDataException($"The pack archive contains more than {MaximumZipEntries} entries.");
        }

        var isSupported = kind switch
        {
            MinecraftLocalPackKind.ResourcePack => FindRootMetadataEntry(archive) is not null,
            MinecraftLocalPackKind.DataPack => FindRootMetadataEntry(archive) is not null &&
                archive.Entries.Any(entry => NormalizeArchivePath(entry.FullName).StartsWith("data/", StringComparison.OrdinalIgnoreCase)),
            MinecraftLocalPackKind.ShaderPack => IsShaderPackArchive(archive),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (!isSupported)
        {
            var expected = kind switch
            {
                MinecraftLocalPackKind.ResourcePack => "root pack.mcmeta",
                MinecraftLocalPackKind.DataPack => "root pack.mcmeta and a data/ folder",
                _ => "a shaders/ folder"
            };
            throw new InvalidDataException($"This archive does not look like a {GetDisplayName(kind)}; it must contain {expected}.");
        }
    }

    private static ZipArchiveEntry? FindRootMetadataEntry(ZipArchive archive) =>
        archive.Entries.FirstOrDefault(entry =>
            string.Equals(NormalizeArchivePath(entry.FullName), "pack.mcmeta", StringComparison.OrdinalIgnoreCase));

    private static bool IsShaderPackArchive(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            var normalized = NormalizeArchivePath(entry.FullName).TrimEnd('/');
            if (normalized.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "shaders", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "shaders.properties", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Iris and OptiFine also load shaderpacks wrapped inside a single top-level folder.
            var firstSlash = normalized.IndexOf('/');
            if (firstSlash > 0 && firstSlash + 1 < normalized.Length)
            {
                var subPath = normalized[(firstSlash + 1)..];
                if (subPath.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(subPath, "shaders", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(subPath, "shaders.properties", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string NormalizeArchivePath(string fullName) =>
        fullName.Replace('\\', '/').TrimStart('/');

    private static MinecraftLocalPack ReadPack(string path, string fileName, MinecraftLocalPackKind kind, bool isEnabled)
    {
        var displayName = Path.GetFileNameWithoutExtension(fileName);
        string? details = null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            if ((kind is MinecraftLocalPackKind.ResourcePack or MinecraftLocalPackKind.DataPack) &&
                FindRootMetadataEntry(archive) is { Length: <= MaximumMetadataBytes } metadataEntry)
            {
                using var stream = metadataEntry.Open();
                details = ParsePackMetadataDetails(stream, kind);
            }
            else if (kind == MinecraftLocalPackKind.ShaderPack)
            {
                details = IsShaderPackArchive(archive) ? "光影包" : "未读取到光影元数据";
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // Keep damaged archives visible so users can remove them.
        }

        return new MinecraftLocalPack(fileName, displayName, details, new FileInfo(path).Length, isEnabled);
    }

    private static bool IsDirectoryPack(string dirPath, MinecraftLocalPackKind kind) => kind switch
    {
        MinecraftLocalPackKind.ResourcePack => File.Exists(Path.Combine(dirPath, "pack.mcmeta")),
        MinecraftLocalPackKind.DataPack => File.Exists(Path.Combine(dirPath, "pack.mcmeta")) &&
                                           Directory.Exists(Path.Combine(dirPath, "data")),
        MinecraftLocalPackKind.ShaderPack => Directory.Exists(Path.Combine(dirPath, "shaders")) ||
                                             File.Exists(Path.Combine(dirPath, "shaders.properties")),
        _ => false
    };

    private static MinecraftLocalPack ReadDirectoryPack(string dirPath, string folderName, MinecraftLocalPackKind kind, bool isEnabled)
    {
        string? details = null;
        try
        {
            if (kind is MinecraftLocalPackKind.ResourcePack or MinecraftLocalPackKind.DataPack)
            {
                var metaPath = Path.Combine(dirPath, "pack.mcmeta");
                if (File.Exists(metaPath) && new FileInfo(metaPath).Length <= MaximumMetadataBytes)
                {
                    using var stream = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    details = ParsePackMetadataDetails(stream, kind);
                }
                details = string.IsNullOrWhiteSpace(details) ? "文件夹包" : $"{details} · 文件夹";
            }
            else if (kind == MinecraftLocalPackKind.ShaderPack)
            {
                details = "光影包 · 文件夹";
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
        }

        long totalBytes = 0;
        try
        {
            var scanned = 0;
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint
                     }))
            {
                totalBytes += new FileInfo(file).Length;
                if (++scanned >= MaxDirectorySizeScanFiles)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new MinecraftLocalPack(folderName, folderName, details, totalBytes, isEnabled);
    }

    private static string? ParsePackMetadataDetails(Stream stream, MinecraftLocalPackKind kind)
    {
        using var memory = ArchiveMetadataReader.Read(stream, MaximumMetadataBytes);
        var rawBytes = memory.ToArray();
        if (rawBytes.Length == 0)
        {
            return null;
        }

        var jsonBytes = System.Text.Unicode.Utf8.IsValid(rawBytes)
            ? rawBytes
            : Encoding.UTF8.GetBytes(Encoding.Latin1.GetString(rawBytes));
        using var document = JsonDocument.Parse(jsonBytes, LenientJsonOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("pack", out var pack) ||
            pack.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? details = null;
        if (pack.TryGetProperty("description", out var description))
        {
            details = GetDescriptionText(description);
        }

        if (pack.TryGetProperty("pack_format", out var format) && format.TryGetInt32(out var packFormat))
        {
            var formatName = kind == MinecraftLocalPackKind.DataPack ? "数据包格式" : "资源格式";
            details = string.IsNullOrWhiteSpace(details) ? $"{formatName} {packFormat}" : $"{details} · {formatName} {packFormat}";
        }

        return details;
    }

    private static string? GetDescriptionText(JsonElement description)
    {
        var sb = new StringBuilder();
        AppendTextComponent(description, sb, depth: 0);
        if (sb.Length == 0)
        {
            return null;
        }

        var cleaned = StripMinecraftFormatting(sb.ToString());
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        return cleaned.Length > 240 ? $"{cleaned[..237]}…" : cleaned;
    }

    private static void AppendTextComponent(JsonElement element, StringBuilder builder, int depth)
    {
        if (depth > 8 || builder.Length > 512)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                builder.Append(element.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendTextComponent(item, builder, depth + 1);
                }
                break;
            case JsonValueKind.Object:
                if (element.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    builder.Append(textProp.GetString());
                }
                else if (element.TryGetProperty("translate", out var transProp) && transProp.ValueKind == JsonValueKind.String)
                {
                    builder.Append(transProp.GetString());
                }

                if (element.TryGetProperty("extra", out var extraProp) && extraProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var extra in extraProp.EnumerateArray())
                    {
                        AppendTextComponent(extra, builder, depth + 1);
                    }
                }
                break;
        }
    }

    internal static string StripMinecraftFormatting(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var lines = input.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var cleanedLines = new List<string>(lines.Length);
        foreach (var rawLine in lines)
        {
            var cleanedLine = CleanSingleLine(rawLine);
            if (cleanedLine.Length > 0)
            {
                cleanedLines.Add(cleanedLine);
            }
        }

        return string.Join(" · ", cleanedLines);
    }

    private static string CleanSingleLine(string input)
    {
        var sb = new StringBuilder(input.Length);
        var lastWasSpace = true;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '§')
            {
                // Skip §x§r§g§b§r§g§b hex formatting or standard 2-char §<code>
                if (i + 13 < input.Length && (input[i + 1] is 'x' or 'X') && input[i + 2] == '§')
                {
                    i += 13;
                }
                else if (i + 1 < input.Length)
                {
                    i++;
                }

                continue;
            }

            // Skip supplementary Private Use Area glyphs (U+F0000..U+10FFFF) used for custom Minecraft font icons.
            if (char.IsHighSurrogate(ch) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                var codePoint = char.ConvertToUtf32(ch, input[i + 1]);
                if (codePoint >= 0xF0000)
                {
                    i++;
                    continue;
                }

                sb.Append(ch);
                sb.Append(input[++i]);
                lastWasSpace = false;
                continue;
            }

            // Skip BMP Private Use Area (U+E000..U+F8FF), block elements (U+2580..U+259F, e.g. █),
            // decorative solid square icon placeholders (■ □ ▪ ▫ ◼ ◾), replacement char , and zero-width controls.
            if (ch is (>= '\uE000' and <= '\uF8FF') or
                (>= '\u2580' and <= '\u259F') or
                '\u25A0' or '\u25A1' or '\u25AA' or '\u25AB' or '\u25FC' or '\u25FD' or '\u25FE' or '\u25FF' or
                '\uFFFD' or '\uFE0E' or '\uFE0F' or '\uFEFF' or (>= '\u200B' and <= '\u200D'))
            {
                continue;
            }

            if (char.IsControl(ch) || ch == '\t')
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            lastWasSpace = false;
            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    private static HashSet<string> GetKnownNames(string directory)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(fileName);
            }
            else if (fileName.EndsWith($".zip{DisabledSuffix}", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(fileName[..^DisabledSuffix.Length]);
            }
        }

        foreach (var dirPath in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
        {
            var dirName = Path.GetFileName(dirPath);
            if (string.IsNullOrWhiteSpace(dirName)) continue;
            names.Add(dirName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                ? dirName[..^DisabledSuffix.Length]
                : dirName);
        }

        return names;
    }

    private string GetPackDirectory(string instanceDirectoryName, MinecraftLocalPackKind kind, string? worldName)
    {
        var gameDirectory = Path.Combine(dataDirectory, "instances", InstanceDirectoryName.Validate(instanceDirectoryName), "game");
        return kind switch
        {
            MinecraftLocalPackKind.ResourcePack => Path.Combine(gameDirectory, "resourcepacks"),
            MinecraftLocalPackKind.ShaderPack => Path.Combine(gameDirectory, "shaderpacks"),
            MinecraftLocalPackKind.DataPack => GetWorldDataPackDirectory(gameDirectory, worldName),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static string GetWorldDataPackDirectory(string gameDirectory, string? worldName)
    {
        if (!TryNormalizeWorldName(worldName, out var normalizedName))
        {
            throw new InvalidOperationException("Choose a world before managing its data packs.");
        }

        var savesDirectory = Path.GetFullPath(Path.Combine(gameDirectory, "saves"));
        var worldDirectory = Path.GetFullPath(Path.Combine(savesDirectory, normalizedName));
        var savesPrefix = savesDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!worldDirectory.StartsWith(savesPrefix, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(worldDirectory) ||
            (File.GetAttributes(worldDirectory) & FileAttributes.ReparsePoint) != 0 ||
            !File.Exists(Path.Combine(worldDirectory, "level.dat")))
        {
            throw new DirectoryNotFoundException("The selected world could not be found in this instance.");
        }

        return Path.Combine(worldDirectory, "datapacks");
    }

    private static bool TryNormalizeWorldName(string? worldName, out string normalizedName)
    {
        normalizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(worldName) || worldName is "." or ".." ||
            !string.Equals(Path.GetFileName(worldName), worldName, StringComparison.Ordinal) ||
            worldName.Any(char.IsControl) || Path.GetInvalidFileNameChars().Any(worldName.Contains))
        {
            return false;
        }

        normalizedName = worldName;
        return true;
    }

    private static string GetDisplayName(MinecraftLocalPackKind kind) => kind switch
    {
        MinecraftLocalPackKind.ResourcePack => "资源包",
        MinecraftLocalPackKind.ShaderPack => "光影包",
        MinecraftLocalPackKind.DataPack => "数据包",
        _ => "内容包"
    };

    private static void EnsureNotReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing to modify a symbolic link or junction in the pack directory.");
        }
    }

    private static string NormalizeEntryName(string fileName) =>
        TryNormalizeEntryName(fileName, requireZipExtension: false, out var normalizedName)
            ? normalizedName
            : throw new InvalidDataException("The pack filename is invalid.");

    private static bool TryNormalizeFileName(string? fileName, out string normalizedName) =>
        TryNormalizeEntryName(fileName, requireZipExtension: true, out normalizedName);

    private static bool TryNormalizeEntryName(string? fileName, bool requireZipExtension, out string normalizedName)
    {
        normalizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            (requireZipExtension && !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ||
            fileName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) ||
            fileName.Any(char.IsControl) || Path.GetInvalidFileNameChars().Any(fileName.Contains))
        {
            return false;
        }

        normalizedName = fileName;
        return true;
    }

    private sealed record SourcePack(string Path, string FileName);
}

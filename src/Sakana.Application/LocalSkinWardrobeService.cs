using System.Buffers.Binary;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Manages the user's local Minecraft skin wardrobe under DataDirectory/skins/.
/// Automatically picks up any valid 64x64 or 64x32 PNG files placed in the folder.
/// </summary>
public sealed class LocalSkinWardrobeService
{
    private const string MetadataFileName = "wardrobe.json";
    private readonly string _skinsDirectory;
    private readonly string _metadataPath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public LocalSkinWardrobeService(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _skinsDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "skins");
        _metadataPath = Path.Combine(_skinsDirectory, MetadataFileName);
    }

    public string SkinsDirectory => _skinsDirectory;

    public async Task<IReadOnlyList<LocalSkinEntry>> ListSkinsAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_skinsDirectory);
            var metadata = await ReadMetadataUnlockedAsync(cancellationToken);
            var entries = new List<LocalSkinEntry>();

            foreach (var filePath in Directory.EnumerateFiles(_skinsDirectory, "*.png"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is < 24 or > 2 * 1024 * 1024)
                    {
                        continue;
                    }

                    var fileName = info.Name;
                    var isSlim = metadata.TryGetValue(fileName, out var meta) && meta.IsSlim;
                    entries.Add(new LocalSkinEntry(
                        Path.GetFileNameWithoutExtension(fileName),
                        info.FullName,
                        isSlim,
                        new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
                }
                catch (IOException)
                {
                }
            }

            return entries
                .OrderByDescending(entry => entry.UpdatedAtUtc)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<LocalSkinEntry> SaveSkinAsync(
        string preferredName,
        byte[] pngBytes,
        bool isSlim,
        CancellationToken cancellationToken = default)
    {
        ValidateSkinPng(pngBytes);

        await _lock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_skinsDirectory);
            var safeBase = SanitizeSkinName(preferredName);
            var fileName = $"{safeBase}.png";
            var fullPath = Path.Combine(_skinsDirectory, fileName);

            var suffix = 2;
            while (File.Exists(fullPath))
            {
                // If identical content already exists with the same name, overwrite metadata cleanly
                var existing = await File.ReadAllBytesAsync(fullPath, cancellationToken);
                if (existing.AsSpan().SequenceEqual(pngBytes))
                {
                    break;
                }

                fileName = $"{safeBase} ({suffix++}).png";
                fullPath = Path.Combine(_skinsDirectory, fileName);
            }

            await File.WriteAllBytesAsync(fullPath, pngBytes, cancellationToken);
            var metadata = await ReadMetadataUnlockedAsync(cancellationToken);
            metadata[fileName] = new SkinMetadata(isSlim);
            await SaveMetadataUnlockedAsync(metadata, cancellationToken);

            var info = new FileInfo(fullPath);
            return new LocalSkinEntry(
                Path.GetFileNameWithoutExtension(fileName),
                fullPath,
                isSlim,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<LocalSkinEntry> ImportSkinFileAsync(
        string sourceFilePath,
        bool isSlim,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        var fullSource = Path.GetFullPath(sourceFilePath.Trim());
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException("找不到所选的皮肤 PNG 文件。", fullSource);
        }

        var bytes = await File.ReadAllBytesAsync(fullSource, cancellationToken);
        var preferredName = Path.GetFileNameWithoutExtension(fullSource);
        return await SaveSkinAsync(preferredName, bytes, isSlim, cancellationToken);
    }

    public async Task UpdateSkinModelAsync(
        string filePath,
        bool isSlim,
        CancellationToken cancellationToken = default)
    {
        var fullPath = EnsureInsideSkinsDirectory(filePath);
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var metadata = await ReadMetadataUnlockedAsync(cancellationToken);
            metadata[Path.GetFileName(fullPath)] = new SkinMetadata(isSlim);
            await SaveMetadataUnlockedAsync(metadata, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task DeleteSkinAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var fullPath = EnsureInsideSkinsDirectory(filePath);
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            var metadata = await ReadMetadataUnlockedAsync(cancellationToken);
            if (metadata.Remove(Path.GetFileName(fullPath)))
            {
                await SaveMetadataUnlockedAsync(metadata, cancellationToken);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public static void ValidateSkinPng(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 24 || bytes.Length > 1024 * 1024)
        {
            throw new InvalidDataException("皮肤 PNG 文件大小无效（不能超过 1 MB）。");
        }

        ReadOnlySpan<byte> header = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!bytes.AsSpan(0, 8).SequenceEqual(header))
        {
            throw new InvalidDataException("所选文件不是有效的 PNG 图片。");
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width != 64 || (height != 64 && height != 32))
        {
            throw new InvalidDataException($"Minecraft 官方皮肤要求尺寸为 64×64 或 64×32 像素（当前为 {width}×{height}）。");
        }
    }

    private string EnsureInsideSkinsDirectory(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath.Trim());
        var root = Path.GetFullPath(_skinsDirectory);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("文件路径不在本地皮肤衣柜目录内。");
        }

        return fullPath;
    }

    private static string SanitizeSkinName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Trim().Where(ch => !invalid.Contains(ch)).ToArray()).Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = $"skin-{DateTime.Now:yyyyMMdd-HHmmss}";
        }

        if (cleaned.Length > 48)
        {
            cleaned = cleaned[..48].Trim();
        }

        return cleaned;
    }

    private async Task<Dictionary<string, SkinMetadata>> ReadMetadataUnlockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_metadataPath))
        {
            return new Dictionary<string, SkinMetadata>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var json = await File.ReadAllTextAsync(_metadataPath, cancellationToken);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, SkinMetadata>>(json);
            return parsed is null
                ? new Dictionary<string, SkinMetadata>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SkinMetadata>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, SkinMetadata>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveMetadataUnlockedAsync(Dictionary<string, SkinMetadata> metadata, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_metadataPath, json, cancellationToken);
    }

    private sealed record SkinMetadata(bool IsSlim);
}

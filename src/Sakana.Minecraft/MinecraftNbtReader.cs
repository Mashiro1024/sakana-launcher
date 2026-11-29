using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Sakana.Minecraft;

internal sealed record MinecraftLevelDatInfo(
    string? DisplayName,
    string GameModeLabel,
    string DifficultyLabel,
    bool IsHardcore,
    bool CommandsAllowed,
    string? MinecraftVersion,
    DateTimeOffset? LastPlayedUtc,
    long? Seed);

internal sealed record MinecraftServerDatEntry(
    string Name,
    string Address,
    string? IconBase64,
    bool Hidden);

/// <summary>Bounded reader for Minecraft Java Edition NBT files (level.dat and servers.dat).</summary>
internal static class MinecraftNbtReader
{
    private const int MaxPayloadBytes = 16 * 1024 * 1024;
    private const int MaxDepth = 64;
    private const int MaxTagCount = 250_000;
    private const int MaxCollectionLength = 1_000_000;

    public static MinecraftLevelDatInfo? TryReadLevelDat(string levelDatPath)
    {
        try
        {
            if (!File.Exists(levelDatPath) || (File.GetAttributes(levelDatPath) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            if (ReadRootCompound(levelDatPath) is not { } root)
            {
                return null;
            }

            var data = root.TryGetValue("Data", out var dataObj) && dataObj is Dictionary<string, object?> dataMap
                ? dataMap
                : root;

            var displayName = TryGetString(data, "LevelName");
            var isHardcore = TryGetByte(data, "hardcore") == 1;
            var gameType = TryGetInt(data, "GameType");
            var gameModeLabel = isHardcore
                ? "极限"
                : gameType switch
                {
                    0 => "生存",
                    1 => "创造",
                    2 => "冒险",
                    3 => "旁观",
                    _ => "未知模式"
                };

            var difficulty = TryGetByte(data, "Difficulty");
            var difficultyLabel = difficulty switch
            {
                0 => "和平",
                1 => "简单",
                2 => "普通",
                3 => "困难",
                _ => "普通"
            };

            var commandsAllowed = TryGetByte(data, "allowCommands") == 1;

            string? version = null;
            if (data.TryGetValue("Version", out var versionObj) && versionObj is Dictionary<string, object?> versionMap)
            {
                version = TryGetString(versionMap, "Name");
            }

            DateTimeOffset? lastPlayed = null;
            if (TryGetLong(data, "LastPlayed") is long epochMs && epochMs > 0)
            {
                try
                {
                    lastPlayed = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (ArgumentOutOfRangeException)
                {
                    lastPlayed = null;
                }
            }

            long? seed = null;
            if (data.TryGetValue("WorldGenSettings", out var genObj) && genObj is Dictionary<string, object?> genMap)
            {
                seed = TryGetLong(genMap, "seed");
            }

            seed ??= TryGetLong(data, "RandomSeed");

            return new MinecraftLevelDatInfo(
                displayName,
                gameModeLabel,
                difficultyLabel,
                isHardcore,
                commandsAllowed,
                version,
                lastPlayed,
                seed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public static IReadOnlyList<MinecraftServerDatEntry> TryReadServersDat(string serversDatPath)
    {
        try
        {
            if (!File.Exists(serversDatPath) || (File.GetAttributes(serversDatPath) & FileAttributes.ReparsePoint) != 0)
            {
                return [];
            }

            if (ReadRootCompound(serversDatPath) is not { } root)
            {
                return [];
            }

            if (!root.TryGetValue("servers", out var serversObj) || serversObj is not List<object?> list)
            {
                return [];
            }

            var results = new List<MinecraftServerDatEntry>(list.Count);
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> entry)
                {
                    continue;
                }

                var ip = TryGetString(entry, "ip")?.Trim();
                if (string.IsNullOrWhiteSpace(ip))
                {
                    continue;
                }

                var name = TryGetString(entry, "name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = ip;
                }

                var icon = TryGetString(entry, "icon")?.Trim();
                var hidden = TryGetByte(entry, "hidden") == 1;
                results.Add(new MinecraftServerDatEntry(name, ip, string.IsNullOrWhiteSpace(icon) ? null : icon, hidden));
            }

            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    internal static Dictionary<string, object?>? ReadRootCompound(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length == 0 || fs.Length > MaxPayloadBytes)
        {
            return null;
        }

        var raw = ReadAllBounded(fs, MaxPayloadBytes);
        byte[] payload;
        if (raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            using var compressed = new MemoryStream(raw);
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            payload = ReadAllBounded(gzip, MaxPayloadBytes);
        }
        else
        {
            payload = raw;
        }

        var reader = new NbtByteReader(payload);
        var rootTag = reader.ReadByte();
        if (rootTag != 10)
        {
            return null;
        }

        _ = reader.ReadString();
        return reader.ReadCompound(0);
    }

    private static byte[] ReadAllBounded(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                throw new InvalidDataException("NBT payload exceeds the 16 MB safety limit.");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static string? TryGetString(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var val) ? val as string : null;

    private static byte? TryGetByte(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var val) && val is byte b ? b : null;

    private static int? TryGetInt(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var val) && val is int i ? i : null;

    private static long? TryGetLong(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var val) && val is long l ? l : null;

    private sealed class NbtByteReader(byte[] data)
    {
        private int _offset;
        private int _tagCount;

        public byte ReadByte()
        {
            EnsureRemaining(1);
            return data[_offset++];
        }

        private short ReadInt16()
        {
            EnsureRemaining(2);
            var val = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(_offset, 2));
            _offset += 2;
            return val;
        }

        private ushort ReadUInt16()
        {
            EnsureRemaining(2);
            var val = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(_offset, 2));
            _offset += 2;
            return val;
        }

        private int ReadInt32()
        {
            EnsureRemaining(4);
            var val = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(_offset, 4));
            _offset += 4;
            return val;
        }

        private long ReadInt64()
        {
            EnsureRemaining(8);
            var val = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(_offset, 8));
            _offset += 8;
            return val;
        }

        private float ReadSingle()
        {
            EnsureRemaining(4);
            var val = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(_offset, 4));
            _offset += 4;
            return val;
        }

        private double ReadDouble()
        {
            EnsureRemaining(8);
            var val = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(_offset, 8));
            _offset += 8;
            return val;
        }

        public string ReadString()
        {
            var len = ReadUInt16();
            EnsureRemaining(len);
            var text = Encoding.UTF8.GetString(data, _offset, len);
            _offset += len;
            return text;
        }

        public Dictionary<string, object?> ReadCompound(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("NBT nesting depth exceeds safety limit.");
            }

            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (true)
            {
                var tagType = ReadByte();
                if (tagType == 0)
                {
                    return map;
                }

                CountTag();
                var name = ReadString();
                map[name] = ReadPayload(tagType, depth + 1);
            }
        }

        private List<object?> ReadList(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("NBT list depth exceeds safety limit.");
            }

            var itemType = ReadByte();
            var count = ReadInt32();
            if (count < 0 || count > MaxCollectionLength)
            {
                throw new InvalidDataException("Invalid NBT list length.");
            }

            var list = new List<object?>(Math.Min(count, 256));
            for (var i = 0; i < count; i++)
            {
                CountTag();
                list.Add(ReadPayload(itemType, depth + 1));
            }

            return list;
        }

        private object? ReadPayload(byte tagType, int depth) => tagType switch
        {
            1 => ReadByte(),
            2 => ReadInt16(),
            3 => ReadInt32(),
            4 => ReadInt64(),
            5 => ReadSingle(),
            6 => ReadDouble(),
            7 => SkipSizedArray(1),
            8 => ReadString(),
            9 => ReadList(depth),
            10 => ReadCompound(depth),
            11 => SkipSizedArray(4),
            12 => SkipSizedArray(8),
            _ => throw new InvalidDataException($"Unsupported NBT tag type: {tagType}")
        };

        private object? SkipSizedArray(int elementBytes)
        {
            var count = ReadInt32();
            if (count < 0 || count > MaxCollectionLength)
            {
                throw new InvalidDataException("Invalid NBT array length.");
            }

            var byteCount = (long)count * elementBytes;
            if (byteCount > int.MaxValue || _offset + byteCount > data.Length)
            {
                throw new InvalidDataException("Truncated NBT array.");
            }

            _offset += (int)byteCount;
            return null;
        }

        private void EnsureRemaining(int bytes)
        {
            if (bytes < 0 || _offset + bytes > data.Length)
            {
                throw new InvalidDataException("Unexpected end of NBT stream.");
            }
        }

        private void CountTag()
        {
            if (++_tagCount > MaxTagCount)
            {
                throw new InvalidDataException("NBT tag count exceeds safety limit.");
            }
        }
    }
}

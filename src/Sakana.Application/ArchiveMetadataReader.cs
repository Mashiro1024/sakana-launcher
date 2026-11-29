using System.IO.Compression;

namespace Sakana.Application;

/// <summary>Reads ZIP metadata without trusting the uncompressed length declared in the archive.</summary>
public static class ArchiveMetadataReader
{
    public static MemoryStream Read(ZipArchiveEntry entry, int maximumBytes)
    {
        if (entry.Length > maximumBytes)
        {
            throw new InvalidDataException("压缩包元数据超过安全上限。");
        }

        using var stream = entry.Open();
        return Read(stream, maximumBytes);
    }

    public static MemoryStream Read(Stream stream, int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        var result = new MemoryStream();
        var buffer = new byte[Math.Min(maximumBytes, 16 * 1024) + 1];
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, maximumBytes - result.Length + 1))) != 0)
            {
                if (read > maximumBytes - result.Length)
                {
                    throw new InvalidDataException("压缩包元数据超过安全上限。");
                }

                result.Write(buffer, 0, read);
            }

            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}

using System.IO.Compression;

namespace Sakana.Application;

/// <summary>Limits the whole modpack rather than capping any individual content file.</summary>
public static class ModpackArchiveLimits
{
    private const long GiB = 1L << 30;
    public const long MaximumArchiveBytes = 32 * GiB;
    public const long MaximumExpandedBytes = 64 * GiB;

    public static void ValidateArchiveSize(long bytes)
    {
        if (bytes > MaximumArchiveBytes)
        {
            throw new InvalidDataException($"The modpack archive exceeds the {MaximumArchiveBytes / GiB} GiB size limit.");
        }
    }

    public static ZipArchive OpenRead(string archivePath)
    {
        var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            ValidateArchiveSize(file.Length);
            return new ZipArchive(file, ZipArchiveMode.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static long AddExpandedBytes(long totalBytes, long entryBytes)
    {
        if (entryBytes < 0)
        {
            throw new InvalidDataException("The modpack declares a negative file size.");
        }

        if (entryBytes > MaximumExpandedBytes - totalBytes)
        {
            throw new InvalidDataException($"The modpack's extracted files exceed the {MaximumExpandedBytes / GiB} GiB total size limit.");
        }

        return totalBytes + entryBytes;
    }

    // The caller budgets the declared length before opening the entry. Never write beyond it.
    public static void CopyEntry(ZipArchiveEntry entry, Stream destination, byte[] buffer, CancellationToken cancellationToken)
    {
        var remaining = entry.Length;
        using var source = entry.Open();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (read > remaining)
            {
                throw new InvalidDataException($"The modpack file expanded beyond its declared size: {entry.FullName}");
            }

            destination.Write(buffer, 0, read);
            remaining -= read;
        }

        if (remaining != 0)
        {
            throw new InvalidDataException($"The modpack file size did not match its archive entry: {entry.FullName}");
        }
    }
}

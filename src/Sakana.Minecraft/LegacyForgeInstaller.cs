using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Minecraft;

internal static class LegacyForgeInstaller
{
    private const string InstallProfileEntry = "install_profile.json";
    private const long MaximumProfileBytes = 4 * 1024 * 1024;
    private const long MaximumEmbeddedLibraryBytes = 128 * 1024 * 1024;

    internal static async Task<MojangVersionMetadata?> TryInstallAsync(
        string installerPath,
        string gameDirectory,
        string expectedMinecraftVersion,
        string expectedLoaderVersion,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(installerPath);
        var profileEntries = archive.Entries
            .Where(entry => string.Equals(entry.FullName, InstallProfileEntry, StringComparison.Ordinal))
            .ToArray();
        if (profileEntries.Length != 1 || profileEntries[0].Length > MaximumProfileBytes)
        {
            return null;
        }

        await using var profileStream = profileEntries[0].Open();
        using var profileDocument = await JsonDocument.ParseAsync(profileStream, cancellationToken: cancellationToken);
        var root = profileDocument.RootElement;
        if (!root.TryGetProperty("versionInfo", out var versionInfo) || versionInfo.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Processor-based installers may also embed a launch profile, but must still run their
        // processor pipeline to generate patched client artifacts. Only handle the old SimpleInstaller layout.
        if (root.TryGetProperty("processors", out _))
        {
            return null;
        }

        if (!root.TryGetProperty("install", out var install) || install.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The legacy Forge installer is missing its install metadata.");
        }

        var expectedCoordinate = $"net.minecraftforge:forge:{expectedMinecraftVersion}-{expectedLoaderVersion}";
        var coordinate = ReadRequiredString(install, "path");
        var minecraftVersion = ReadRequiredString(install, "minecraft");
        var embeddedLibraryName = ReadRequiredString(install, "filePath");
        if (!string.Equals(coordinate, expectedCoordinate, StringComparison.Ordinal) ||
            !string.Equals(minecraftVersion, expectedMinecraftVersion, StringComparison.Ordinal) ||
            Path.GetFileName(embeddedLibraryName) != embeddedLibraryName ||
            embeddedLibraryName is "." or ".." ||
            embeddedLibraryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("The legacy Forge installer metadata does not match the selected loader.");
        }

        var profileJson = Encoding.UTF8.GetBytes(versionInfo.GetRawText());
        var profile = MojangMetadataClient.DeserializeForgeFamilyProfile(
            profileJson,
            MinecraftLoaderType.Forge,
            expectedLoaderVersion,
            expectedMinecraftVersion);

        var expectedTarget = ReadRequiredString(install, "target");
        if (!string.Equals(profile.Id, expectedTarget, StringComparison.Ordinal) ||
            !profile.Libraries.Any(library => string.Equals(library.Name, coordinate, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("The legacy Forge profile does not reference its embedded client library.");
        }

        var embeddedLibrary = archive.Entries
            .Where(entry => string.Equals(entry.FullName, embeddedLibraryName, StringComparison.Ordinal))
            .ToArray();
        if (embeddedLibrary.Length != 1 || embeddedLibrary[0].Length is <= 0 or > MaximumEmbeddedLibraryBytes)
        {
            throw new InvalidDataException("The legacy Forge installer has no valid embedded client library.");
        }

        var libraryRelativePath = MinecraftInstaller.BuildMavenPath(coordinate);
        var libraryPath = GetContainedPath(gameDirectory, Path.Combine("libraries", libraryRelativePath));
        var versionDirectory = GetContainedPath(gameDirectory, Path.Combine("versions", profile.Id));
        Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
        Directory.CreateDirectory(versionDirectory);

        await CopyEntryAtomicallyAsync(embeddedLibrary[0], libraryPath, cancellationToken);
        var versionJsonPath = Path.Combine(versionDirectory, $"{profile.Id}.json");
        await WriteAtomicallyAsync(versionJsonPath, profileJson, cancellationToken);
        return profile;
    }

    private static string ReadRequiredString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"The legacy Forge installer is missing '{property}'.");

    private static string GetContainedPath(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(relativePath, root);
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The legacy Forge installer contains a path outside the game directory.");
        }

        return fullPath;
    }

    private static async Task CopyEntryAtomicallyAsync(
        ZipArchiveEntry entry,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = entry.Open())
            await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await source.CopyToAsync(target, cancellationToken);
                if (target.Length != entry.Length)
                {
                    throw new InvalidDataException("The embedded legacy Forge library has an unexpected length.");
                }
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

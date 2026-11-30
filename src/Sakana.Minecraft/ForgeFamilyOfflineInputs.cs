using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sakana.Minecraft;

internal sealed record ForgeFamilyOfflineInputs(IReadOnlyList<InstallArtifact> Artifacts, byte[]? InstallProfileOverlay)
{
    private const string SimpleInstaller = "net/minecraftforge/installer/SimpleInstaller.class";
    internal const string ProfileEntryName = "install_profile.json";
    internal const string MainClass = "net.minecraftforge.installer.SimpleInstaller";

    internal static async Task<ForgeFamilyOfflineInputs?> TryCreateAsync(
        string installerPath,
        string relativeGameDirectory,
        string minecraftVersion,
        DownloadArtifact? clientMappings,
        CancellationToken cancellationToken,
        bool requireMirror = true)
    {
        using var installer = ZipFile.OpenRead(installerPath);
        if (installer.GetEntry(SimpleInstaller) is not { Length: > 0 and <= 1048576 } mainClass ||
            installer.GetEntry(ProfileEntryName) is not { } profileEntry)
        {
            return null;
        }

        await using var classStream = mainClass.Open();
        var classBytes = new byte[(int)mainClass.Length];
        await classStream.ReadExactlyAsync(classBytes, cancellationToken);
        // CONSTANT_Utf8 entry for the CLI flag. Inspect the verified JAR so this
        // works across releases without assuming a loader version cutoff.
        if (classBytes.AsSpan().IndexOf("\0\aoffline"u8) < 0)
        {
            return null;
        }

        using var profile = await ReadJsonAsync(profileEntry, cancellationToken);
        if (!profile.RootElement.TryGetProperty("json", out var versionProperty) ||
            versionProperty.ValueKind != JsonValueKind.String ||
            installer.GetEntry(versionProperty.GetString()!.TrimStart('/')) is not { } versionEntry)
        {
            return null;
        }

        using var version = await ReadJsonAsync(versionEntry, cancellationToken);
        var artifacts = new Dictionary<string, InstallArtifact>(StringComparer.OrdinalIgnoreCase);
        AddLibraries(profile.RootElement);
        AddLibraries(version.RootElement);

        var overlay = CreateMappingOverlay(profile.RootElement);
        return new ForgeFamilyOfflineInputs(artifacts.Values.ToArray(), overlay);

        byte[]? CreateMappingOverlay(JsonElement installProfile)
        {
            if (!installProfile.TryGetProperty("processors", out var processors))
            {
                return null;
            }

            var mappingProcessors = processors.EnumerateArray()
                .Select((processor, index) => (processor, index))
                .Where(item => UsesClientMappingDownload(item.processor))
                .Select(item => item.index)
                .ToArray();
            if (mappingProcessors.Length == 0)
            {
                return null;
            }

            if (clientMappings is null || !IsSha1(clientMappings.Sha1) ||
                !Uri.TryCreate(clientMappings.Url, UriKind.Absolute, out var mappingsUri) ||
                SakanaNetworkHandler.TryRewriteToBmclApi(mappingsUri) is null)
            {
                throw new InvalidDataException($"Minecraft {minecraftVersion} has no verifiable client mappings download.");
            }

            var coordinate = installProfile.GetProperty("data").GetProperty("MOJMAPS").GetProperty("client").GetString();
            if (coordinate is null || !coordinate.StartsWith('[') || !coordinate.EndsWith(']'))
            {
                throw new InvalidDataException("The loader installer contains an invalid client mappings coordinate.");
            }

            var relativeMappings = MinecraftInstaller.BuildMavenPath(coordinate[1..^1]);
            if (!IsMavenPath(relativeMappings.Replace(Path.DirectorySeparatorChar, '/')))
            {
                throw new InvalidDataException("The loader installer contains an invalid client mappings path.");
            }

            var mappingsPath = Path.Combine(relativeGameDirectory, "libraries", relativeMappings);
            artifacts.Add(mappingsPath, new InstallArtifact(mappingsPath, clientMappings.Url, clientMappings.Sha1, clientMappings.Size)
            {
                RequireMirror = requireMirror
            });

            // The installer skips a processor whose declared outputs match their hashes.
            // Supply the verified mappings as that output and keep the authenticated JAR intact.
            var localProfile = JsonNode.Parse(installProfile.GetRawText())!;
            foreach (var index in mappingProcessors)
            {
                var processor = localProfile["processors"]![index]!.AsObject();
                var outputs = processor["outputs"] as JsonObject ?? new JsonObject();
                outputs["{MOJMAPS}"] = clientMappings.Sha1!.ToLowerInvariant();
                processor["outputs"] = outputs;
            }

            return JsonSerializer.SerializeToUtf8Bytes(localProfile);
        }

        void AddLibraries(JsonElement metadata)
        {
            if (!metadata.TryGetProperty("libraries", out var libraries))
            {
                return;
            }

            foreach (var library in libraries.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!library.TryGetProperty("downloads", out var downloads) ||
                    !downloads.TryGetProperty("artifact", out var entry) ||
                    !entry.TryGetProperty("url", out var url) ||
                    string.IsNullOrWhiteSpace(url.GetString()))
                {
                    // Libraries with no URL are supplied by the JAR or generated by a processor.
                    continue;
                }

                var path = entry.TryGetProperty("path", out var pathProperty)
                    ? pathProperty.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(path) || !IsMavenPath(path))
                {
                    throw new InvalidDataException("The loader installer contains an invalid Maven artifact path.");
                }

                if (installer.GetEntry($"maven/{path}") is not null)
                {
                    continue;
                }

                var sha1 = entry.TryGetProperty("sha1", out var digest) ? digest.GetString() : null;
                if (!IsSha1(sha1))
                {
                    throw new InvalidDataException($"The loader installer provides no valid checksum for {path}.");
                }

                var size = entry.TryGetProperty("size", out var sizeProperty) && sizeProperty.TryGetInt64(out var length) && length > 0
                    ? length
                    : (long?)null;
                var destination = Path.Combine(relativeGameDirectory, "libraries", path.Replace('/', Path.DirectorySeparatorChar));
                if (artifacts.TryGetValue(destination, out var previous))
                {
                    if (!string.Equals(previous.Sha1, sha1, StringComparison.OrdinalIgnoreCase) ||
                        (previous.Size.HasValue && size.HasValue && previous.Size != size))
                    {
                        throw new InvalidDataException($"The loader installer provides conflicting checksums or sizes for {path}.");
                    }

                    continue;
                }

                // BMCLAPI and its public university mirrors serve the Maven path
                // independently of the repository that published the checksum.
                var mirrorPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
                artifacts.Add(destination, new InstallArtifact(
                    destination, requireMirror ? $"https://bmclapi2.bangbang93.com/maven/{mirrorPath}" : url.GetString()!, sha1, size)
                {
                    RequireMirror = requireMirror
                });
            }
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("The loader installer's embedded metadata is too large.");
        }

        await using var stream = entry.Open();
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static bool UsesClientMappingDownload(JsonElement processor)
    {
        if ((processor.TryGetProperty("sides", out var sides) &&
             !sides.EnumerateArray().Any(side => side.ValueEquals("client"))) ||
            !processor.TryGetProperty("args", out var arguments))
        {
            return false;
        }

        var args = arguments.EnumerateArray().Select(arg => arg.GetString()).ToList();
        var taskIndex = args.IndexOf("--task");
        var outputIndex = args.IndexOf("--output");
        return taskIndex >= 0 && taskIndex + 1 < args.Count && args[taskIndex + 1] == "DOWNLOAD_MOJMAPS" &&
               outputIndex >= 0 && outputIndex + 1 < args.Count && args[outputIndex + 1] == "{MOJMAPS}";
    }

    private static bool IsMavenPath(string path) =>
        path.Split('/').All(part => part.Length > 0 && part[^1] != '.' &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+'));

    private static bool IsSha1(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
}

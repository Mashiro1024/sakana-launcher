using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Pure static inspector for local Minecraft archives (Prism / MultiMC ZIP, generic modpack ZIP,
/// CurseForge manifest probe, and external .minecraft / PCL2 version JSON & directories).
/// </summary>
internal static class ExternalArchiveAnalyzer
{
    public const long MaxInstanceArchiveUncompressedBytes = 8L * 1024 * 1024 * 1024;
    public const int MaxInstanceArchiveEntries = 50_000;
    private const long MaxInspectedModJarBytes = 32L * 1024 * 1024;
    private const long MaxTotalModJarScanBytes = 256L * 1024 * 1024;
    private const int MaxInspectedModJarCount = 48;

    private static readonly HashSet<string> GenericModpackExcludedTopLevelEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "versions", "libraries", "assets", "runtime", "natives", "logs", "crash-reports",
        ".fabric", ".mixin.out", "launcher_profiles.json", "launcher_accounts.json",
        "launcher_msa_credentials.bin", "session.lock"
    };

    private static readonly HashSet<string> GenericWrapperIgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".minecraft", "minecraft", "overrides", "mods", "config", "defaultconfigs",
        "saves", "resourcepacks", "shaderpacks", "versions", "datapacks", "kubejs", "scripts"
    };

    public sealed record PrismArchiveLayout(string RootPrefix, PrismArchiveDescription Description);
    public sealed record GenericModpackArchiveLayout(string GameRootPrefix, GenericModpackArchiveDescription Description);

    public static PrismArchiveLayout AnalyzePrismArchive(ZipArchive archive, string archivePath, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaxInstanceArchiveEntries)
        {
            throw new InvalidDataException("Prism / MultiMC 压缩包文件数量超过安全上限。");
        }

        ZipArchiveEntry? mmcPackEntry = null;
        ZipArchiveEntry? instanceCfgEntry = null;
        var rootPrefix = string.Empty;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectArchiveLink(entry);
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length is 1 or 2)
            {
                var fileName = segments[^1];
                var candidatePrefix = segments.Length == 2 ? segments[0] + "/" : string.Empty;
                if (fileName.Equals("mmc-pack.json", StringComparison.OrdinalIgnoreCase) && mmcPackEntry is null)
                {
                    mmcPackEntry = entry;
                    rootPrefix = candidatePrefix;
                }
                else if (fileName.Equals("instance.cfg", StringComparison.OrdinalIgnoreCase) && instanceCfgEntry is null)
                {
                    instanceCfgEntry = entry;
                    if (mmcPackEntry is null) rootPrefix = candidatePrefix;
                }
            }
        }

        if (mmcPackEntry is null && instanceCfgEntry is null)
        {
            throw new InvalidDataException("此压缩包不是有效的 Prism / MultiMC 实例（缺少 mmc-pack.json 或 instance.cfg）。");
        }

        string? minecraftVersion = null;
        var loaderType = MinecraftLoaderType.Vanilla;
        string? loaderVersion = null;

        if (mmcPackEntry is not null && mmcPackEntry.Length <= 4 * 1024 * 1024)
        {
            using var stream = ArchiveMetadataReader.Read(mmcPackEntry, 4 * 1024 * 1024);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
            {
                foreach (var comp in comps.EnumerateArray())
                {
                    var uid = comp.TryGetProperty("uid", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    var ver = comp.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(ver)) continue;

                    if (uid.Equals("net.minecraft", StringComparison.OrdinalIgnoreCase)) minecraftVersion = ver.Trim();
                    else if (uid.Equals("net.fabricmc.fabric-loader", StringComparison.OrdinalIgnoreCase)) { loaderType = MinecraftLoaderType.Fabric; loaderVersion = ver.Trim(); }
                    else if (uid.Equals("org.quiltmc.quilt-loader", StringComparison.OrdinalIgnoreCase)) { loaderType = MinecraftLoaderType.Quilt; loaderVersion = ver.Trim(); }
                    else if (uid.Equals("net.neoforged", StringComparison.OrdinalIgnoreCase)) { loaderType = MinecraftLoaderType.NeoForge; loaderVersion = ver.Trim(); }
                    else if (uid.Equals("net.minecraftforge", StringComparison.OrdinalIgnoreCase)) { loaderType = MinecraftLoaderType.Forge; loaderVersion = ver.Trim(); }
                }
            }
        }

        string? cfgName = null;
        string? notes = null;
        int? minMem = null;
        int? maxMem = null;
        string? jvmArgs = null;

        if (instanceCfgEntry is not null && instanceCfgEntry.Length <= 1024 * 1024)
        {
            using var stream = ArchiveMetadataReader.Read(instanceCfgEntry, 1024 * 1024);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (string.IsNullOrEmpty(value)) continue;

                if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) cfgName = UnescapeIniString(value);
                else if (key.Equals("notes", StringComparison.OrdinalIgnoreCase)) notes = UnescapeIniString(value);
                else if (key.Equals("JvmArgs", StringComparison.OrdinalIgnoreCase)) jvmArgs = UnescapeIniString(value);
                else if (key.Equals("MinMemAlloc", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var minVal)) minMem = minVal;
                else if (key.Equals("MaxMemAlloc", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var maxVal)) maxMem = maxVal;
                else if (key.Equals("IntendedVersion", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(minecraftVersion)) minecraftVersion = value;
            }
        }

        if (string.IsNullOrWhiteSpace(minecraftVersion))
        {
            throw new InvalidDataException("无法从 Prism / MultiMC 压缩包中识别 Minecraft 版本（缺少 net.minecraft 组件）。");
        }

        int fileCount = 0;
        long uncompressedBytes = 0;
        bool hasWorlds = false, hasMods = false, hasResourcePacks = false, hasShaderPacks = false;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);
            if (!TryMapPrismGameRelativePath(normalized, rootPrefix, out var rel) || ShouldExcludeGenericGameFile(rel)) continue;

            fileCount++;
            uncompressedBytes += entry.Length;
            if (fileCount > MaxInstanceArchiveEntries || uncompressedBytes > MaxInstanceArchiveUncompressedBytes)
            {
                throw new InvalidDataException("Prism / MultiMC 压缩包文件数量或体积超过安全上限。");
            }

            if (rel.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)) hasWorlds = true;
            else if (rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) hasMods = true;
            else if (rel.StartsWith("resourcepacks/", StringComparison.OrdinalIgnoreCase)) hasResourcePacks = true;
            else if (rel.StartsWith("shaderpacks/", StringComparison.OrdinalIgnoreCase)) hasShaderPacks = true;
        }

        var displayName = !string.IsNullOrWhiteSpace(cfgName)
            ? cfgName.Trim()
            : Path.GetFileNameWithoutExtension(archivePath);

        return new PrismArchiveLayout(
            rootPrefix,
            new PrismArchiveDescription(
                displayName, minecraftVersion, loaderType, loaderVersion, notes,
                minMem, maxMem, jvmArgs, fileCount, uncompressedBytes,
                hasWorlds, hasMods, hasResourcePacks, hasShaderPacks));
    }

    public static bool TryMapPrismGameRelativePath(string normalizedEntry, string rootPrefix, out string relativeFromGame)
    {
        relativeFromGame = string.Empty;
        if (!string.IsNullOrEmpty(rootPrefix))
        {
            if (!normalizedEntry.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            normalizedEntry = normalizedEntry[rootPrefix.Length..];
        }

        if (normalizedEntry.StartsWith(".minecraft/", StringComparison.OrdinalIgnoreCase))
        {
            relativeFromGame = normalizedEntry[".minecraft/".Length..];
            return !string.IsNullOrEmpty(relativeFromGame);
        }

        if (normalizedEntry.StartsWith("minecraft/", StringComparison.OrdinalIgnoreCase))
        {
            relativeFromGame = normalizedEntry["minecraft/".Length..];
            return !string.IsNullOrEmpty(relativeFromGame);
        }

        return false;
    }

    public static (string? McVersion, MinecraftLoaderType LoaderType, string? LoaderVersion) ParseExternalVersionJson(string jsonPath, string fallbackName)
    {
        try
        {
            var info = new FileInfo(jsonPath);
            if (!info.Exists || info.Length > 8 * 1024 * 1024) return (null, MinecraftLoaderType.Vanilla, null);

            using var stream = File.OpenRead(jsonPath);
            return ParseExternalVersionJsonStream(stream, fallbackName);
        }
        catch
        {
            return (null, MinecraftLoaderType.Vanilla, null);
        }
    }

    public static (string? McVersion, MinecraftLoaderType LoaderType, string? LoaderVersion) ParseExternalVersionJsonStream(Stream stream, string fallbackName)
    {
        try
        {
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, MinecraftLoaderType.Vanilla, null);

            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : fallbackName;
            var inheritsFrom = root.TryGetProperty("inheritsFrom", out var inhEl) && inhEl.ValueKind == JsonValueKind.String ? inhEl.GetString() : null;

            var loaderType = MinecraftLoaderType.Vanilla;
            string? loaderVersion = null;

            if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
            {
                foreach (var lib in libs.EnumerateArray())
                {
                    if (!lib.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                    var coord = nameEl.GetString() ?? string.Empty;
                    var parts = coord.Split(':');
                    if (parts.Length < 3) continue;

                    var group = parts[0];
                    var artifact = parts[1];
                    var ver = parts[2];

                    if (group.Equals("net.fabricmc", StringComparison.OrdinalIgnoreCase) && artifact.Equals("fabric-loader", StringComparison.OrdinalIgnoreCase))
                    {
                        loaderType = MinecraftLoaderType.Fabric;
                        loaderVersion = ver;
                    }
                    else if (group.Equals("org.quiltmc", StringComparison.OrdinalIgnoreCase) && artifact.Equals("quilt-loader", StringComparison.OrdinalIgnoreCase))
                    {
                        loaderType = MinecraftLoaderType.Quilt;
                        loaderVersion = ver;
                    }
                    else if (group.Equals("net.neoforged", StringComparison.OrdinalIgnoreCase) && (artifact.Equals("neoforge", StringComparison.OrdinalIgnoreCase) || artifact.Equals("fancymodloader", StringComparison.OrdinalIgnoreCase)))
                    {
                        loaderType = MinecraftLoaderType.NeoForge;
                        loaderVersion ??= ver;
                    }
                    else if (group.Equals("net.minecraftforge", StringComparison.OrdinalIgnoreCase) && (artifact.Equals("forge", StringComparison.OrdinalIgnoreCase) || artifact.Equals("fmlloader", StringComparison.OrdinalIgnoreCase)))
                    {
                        loaderType = MinecraftLoaderType.Forge;
                        var dash = ver.IndexOf('-');
                        loaderVersion ??= dash > 0 && dash + 1 < ver.Length ? ver[(dash + 1)..] : ver;
                    }
                }
            }

            var inspectId = id ?? fallbackName;
            if (loaderType == MinecraftLoaderType.Vanilla)
            {
                var fabricMatch = Regex.Match(inspectId, @"fabric[-_]loader[-_]([^\s\-]+)", RegexOptions.IgnoreCase);
                var quiltMatch = Regex.Match(inspectId, @"quilt[-_]loader[-_]([^\s\-]+)", RegexOptions.IgnoreCase);
                var neoMatch = Regex.Match(inspectId, @"neoforge[-_]([^\s]+)", RegexOptions.IgnoreCase);
                var forgeMatch = Regex.Match(inspectId, @"(?<!neo)forge[-_]([^\s]+)", RegexOptions.IgnoreCase);

                if (fabricMatch.Success) { loaderType = MinecraftLoaderType.Fabric; loaderVersion = fabricMatch.Groups[1].Value; }
                else if (quiltMatch.Success) { loaderType = MinecraftLoaderType.Quilt; loaderVersion = quiltMatch.Groups[1].Value; }
                else if (neoMatch.Success) { loaderType = MinecraftLoaderType.NeoForge; loaderVersion = neoMatch.Groups[1].Value; }
                else if (forgeMatch.Success) { loaderType = MinecraftLoaderType.Forge; loaderVersion = forgeMatch.Groups[1].Value; }
            }

            string? mcVersion = !string.IsNullOrWhiteSpace(inheritsFrom) ? inheritsFrom.Trim() : null;
            if (string.IsNullOrWhiteSpace(mcVersion) && root.TryGetProperty("clientVersion", out var cvEl) && cvEl.ValueKind == JsonValueKind.String)
            {
                mcVersion = cvEl.GetString()?.Trim();
            }

            if (string.IsNullOrWhiteSpace(mcVersion))
            {
                var mcMatch = Regex.Match(inspectId, @"\b(\d+\.\d+(?:\.\d+)?(?:[-_](?:pre|rc)\d+)?)\b");
                mcVersion = mcMatch.Success ? mcMatch.Groups[1].Value : inspectId.Trim();
            }

            return (mcVersion, loaderType, loaderVersion);
        }
        catch
        {
            return (null, MinecraftLoaderType.Vanilla, null);
        }
    }

    public static bool IsArchiveMetadataClutter(string normalizedPath)
    {
        if (normalizedPath.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) return true;
        var slash = normalizedPath.LastIndexOf('/');
        var fileName = slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
        return fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCurseForgeManifestEntry(ZipArchiveEntry entry)
    {
        const int maximumManifestBytes = 8 * 1024 * 1024;
        if (entry.Length <= 0 || entry.Length > maximumManifestBytes) return false;
        try
        {
            using var stream = ArchiveMetadataReader.Read(entry, maximumManifestBytes);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("manifestType", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) return false;
            return string.Equals(typeEl.GetString(), "minecraftModpack", StringComparison.OrdinalIgnoreCase) &&
                   doc.RootElement.TryGetProperty("minecraft", out var mcEl) &&
                   mcEl.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    public static GenericModpackArchiveLayout? TryAnalyzeGenericModpackLayout(
        ZipArchive archive,
        string archivePath,
        bool inspectModJars,
        CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaxInstanceArchiveEntries)
        {
            throw new InvalidDataException("整合包压缩包包含的条目数量超过安全上限。");
        }

        var prefixMap = new Dictionary<string, GenericPrefixSignals>(StringComparer.OrdinalIgnoreCase);
        var allVersionJsonEntries = new List<ZipArchiveEntry>();
        var topLevelDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            if (IsArchiveMetadataClutter(normalized)) continue;
            LocalStorageMaintenanceService.ValidateSafeArchiveEntryPath(normalized);

            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) continue;
            if (segments.Length >= 2) topLevelDirs.Add(segments[0]);

            var maxDepth = Math.Min(3, segments.Length - 1);
            for (var i = 0; i <= maxDepth; i++)
            {
                var prefix = i == 0 ? string.Empty : string.Join('/', segments[..i]) + "/";
                var token = segments[i];
                GenericPrefixSignals GetSignals()
                {
                    if (!prefixMap.TryGetValue(prefix, out var sig))
                    {
                        sig = new GenericPrefixSignals();
                        if (i > 0 && (segments[i - 1].Equals(".minecraft", StringComparison.OrdinalIgnoreCase) ||
                                      segments[i - 1].Equals("minecraft", StringComparison.OrdinalIgnoreCase)))
                        {
                            sig.IsDotMinecraftPrefix = true;
                        }
                        prefixMap[prefix] = sig;
                    }
                    return sig;
                }

                if (i < segments.Length - 1)
                {
                    if (token.Equals("mods", StringComparison.OrdinalIgnoreCase))
                    {
                        var sig = GetSignals();
                        sig.HasMods = true;
                        if (segments.Length == i + 2 && IsModJarFileName(segments[^1])) sig.ModJarCount++;
                    }
                    else if (token.Equals("config", StringComparison.OrdinalIgnoreCase) || token.Equals("defaultconfigs", StringComparison.OrdinalIgnoreCase))
                    {
                        GetSignals().HasConfig = true;
                    }
                    else if (token.Equals("saves", StringComparison.OrdinalIgnoreCase))
                    {
                        var sig = GetSignals();
                        sig.HasWorlds = true;
                        if (segments[^1].Equals("level.dat", StringComparison.OrdinalIgnoreCase)) sig.HasLevelDat = true;
                    }
                    else if (token.Equals("resourcepacks", StringComparison.OrdinalIgnoreCase))
                    {
                        var sig = GetSignals();
                        sig.HasResourcePacks = true;
                        if (segments[^1].EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || segments[^1].Equals("pack.mcmeta", StringComparison.OrdinalIgnoreCase))
                        {
                            sig.HasStrongResourcePack = true;
                        }
                    }
                    else if (token.Equals("shaderpacks", StringComparison.OrdinalIgnoreCase)) GetSignals().HasShaderPacks = true;
                    else if (token.Equals("kubejs", StringComparison.OrdinalIgnoreCase))
                    {
                        var sig = GetSignals();
                        sig.HasKubeJs = true;
                        sig.HasExtraModpackDir = true;
                    }
                    else if (token.Equals("datapacks", StringComparison.OrdinalIgnoreCase) || token.Equals("scripts", StringComparison.OrdinalIgnoreCase))
                    {
                        GetSignals().HasExtraModpackDir = true;
                    }
                    else if (token.Equals("versions", StringComparison.OrdinalIgnoreCase) &&
                             i + 2 == segments.Length - 1 &&
                             segments[i + 2].Equals(segments[i + 1] + ".json", StringComparison.OrdinalIgnoreCase))
                    {
                        GetSignals().VersionJsonEntries.Add(entry);
                        allVersionJsonEntries.Add(entry);
                    }
                }
                else
                {
                    if (token.Equals("options.txt", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("optionsof.txt", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("servers.dat", StringComparison.OrdinalIgnoreCase))
                    {
                        GetSignals().HasGameConfigFile = true;
                    }
                    else if (i > 0 && token.Equals(segments[i - 1] + ".json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!allVersionJsonEntries.Contains(entry)) allVersionJsonEntries.Add(entry);
                    }
                }
            }
        }

        var best = prefixMap
            .Where(kv => kv.Value.IsQualifyingMinecraftRoot)
            .OrderByDescending(kv => kv.Value.Score)
            .ThenBy(kv => kv.Key.Count(c => c == '/'))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (best.Value is null) return null;

        var gameRootPrefix = best.Key;
        int fileCount = 0;
        long uncompressedBytes = 0;
        int modJarCount = 0;
        bool hasMods = false, hasConfig = false, hasWorlds = false, hasResourcePacks = false, hasShaderPacks = false;
        var modJarEntries = new List<ZipArchiveEntry>();

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            if (IsArchiveMetadataClutter(normalized)) continue;
            if (!TryMapGenericGameRelativePath(normalized, gameRootPrefix, out var rel)) continue;
            if (ShouldExcludeGenericGameFile(rel)) continue;

            fileCount++;
            uncompressedBytes += Math.Max(0, entry.Length);
            if (fileCount > MaxInstanceArchiveEntries || uncompressedBytes > MaxInstanceArchiveUncompressedBytes)
            {
                throw new InvalidDataException("整合包压缩包文件数量或体积超过安全上限。");
            }

            if (rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
            {
                hasMods = true;
                var afterMods = rel["mods/".Length..];
                if (!afterMods.Contains('/') && IsModJarFileName(afterMods))
                {
                    modJarCount++;
                    if (inspectModJars && modJarEntries.Count < MaxInspectedModJarCount) modJarEntries.Add(entry);
                }
            }
            else if (rel.StartsWith("config/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("defaultconfigs/", StringComparison.OrdinalIgnoreCase)) hasConfig = true;
            else if (rel.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)) hasWorlds = true;
            else if (rel.StartsWith("resourcepacks/", StringComparison.OrdinalIgnoreCase)) hasResourcePacks = true;
            else if (rel.StartsWith("shaderpacks/", StringComparison.OrdinalIgnoreCase)) hasShaderPacks = true;
        }

        string? detectedMcVersion = null;
        var detectedLoader = MinecraftLoaderType.Vanilla;
        string? detectedLoaderVersion = null;
        var detectionSource = string.Empty;

        if (inspectModJars)
        {
            foreach (var verEntry in allVersionJsonEntries)
            {
                const int maximumVersionMetadataBytes = 8 * 1024 * 1024;
                if (verEntry.Length <= 0 || verEntry.Length > maximumVersionMetadataBytes) continue;
                try
                {
                    using var verStream = ArchiveMetadataReader.Read(verEntry, maximumVersionMetadataBytes);
                    var fallbackName = Path.GetFileNameWithoutExtension(verEntry.Name);
                    var (mcVer, loader, loaderVer) = ParseExternalVersionJsonStream(verStream, fallbackName);
                    if (!string.IsNullOrWhiteSpace(mcVer))
                    {
                        detectedMcVersion = mcVer;
                        detectedLoader = loader;
                        detectedLoaderVersion = loaderVer;
                        detectionSource = $"已从版本配置（{verEntry.Name}）自动识别";
                        break;
                    }
                }
                catch { }
            }

            if (modJarEntries.Count > 0 && (string.IsNullOrWhiteSpace(detectedMcVersion) || detectedLoader == MinecraftLoaderType.Vanilla))
            {
                var loaderVotes = new Dictionary<MinecraftLoaderType, int>();
                var versionVotes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                long totalScannedBytes = 0;
                int inspectedCount = 0;
                var sharedBuffer = new byte[64 * 1024];

                foreach (var modEntry in modJarEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    InspectModJarMetadata(modEntry, loaderVotes, versionVotes, sharedBuffer, ref totalScannedBytes, ref inspectedCount, cancellationToken);
                    if (totalScannedBytes >= MaxTotalModJarScanBytes) break;
                }

                var topLoader = loaderVotes.OrderByDescending(kv => kv.Value).Select(kv => (MinecraftLoaderType?)kv.Key).FirstOrDefault();
                var topVersion = versionVotes
                    .OrderByDescending(kv => kv.Value)
                    .ThenByDescending(kv => kv.Key.Count(c => c == '.'))
                    .ThenByDescending(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => kv.Key)
                    .FirstOrDefault();

                if (detectedLoader == MinecraftLoaderType.Vanilla && topLoader is { } inferredLoader) detectedLoader = inferredLoader;
                if (string.IsNullOrWhiteSpace(detectedMcVersion) && !string.IsNullOrWhiteSpace(topVersion)) detectedMcVersion = topVersion;
                if (string.IsNullOrEmpty(detectionSource) && (!string.IsNullOrWhiteSpace(detectedMcVersion) || detectedLoader != MinecraftLoaderType.Vanilla))
                {
                    detectionSource = $"已扫描 {Math.Max(1, inspectedCount)} 个模组元数据自动推断";
                }
            }

            var archiveStem = Path.GetFileNameWithoutExtension(archivePath);
            var wrapperHint = topLevelDirs.Count == 1 ? topLevelDirs.First() : string.Empty;
            var nameHint = $"{archiveStem} {wrapperHint}";

            if (string.IsNullOrWhiteSpace(detectedMcVersion))
            {
                var versionMatch = Regex.Match(nameHint, @"(?<!\d)(1\.\d{1,2}(?:\.\d{1,2})?|2[5-9]\.\d{1,2}(?:\.\d{1,2})?)(?!\d)");
                if (versionMatch.Success)
                {
                    detectedMcVersion = versionMatch.Groups[1].Value;
                    if (string.IsNullOrEmpty(detectionSource)) detectionSource = "已根据压缩包名称推断";
                }
            }

            if (detectedLoader == MinecraftLoaderType.Vanilla)
            {
                var inferredFromName = InferLoaderFromNameHint(nameHint);
                if (inferredFromName != MinecraftLoaderType.Vanilla)
                {
                    detectedLoader = inferredFromName;
                    if (string.IsNullOrEmpty(detectionSource)) detectionSource = "已根据压缩包名称推断";
                }
            }
        }

        var suggestedName = ResolveGenericPackSuggestedName(archivePath, topLevelDirs);
        var loaderText = detectedLoader == MinecraftLoaderType.Vanilla
            ? "原版（Vanilla）"
            : string.IsNullOrWhiteSpace(detectedLoaderVersion)
                ? detectedLoader.ToString()
                : $"{detectedLoader} {detectedLoaderVersion}";

        var summary = !string.IsNullOrWhiteSpace(detectedMcVersion)
            ? $"{(string.IsNullOrEmpty(detectionSource) ? "已自动识别" : detectionSource)}：Minecraft {detectedMcVersion} · {loaderText}（可在下方确认或修改）。"
            : detectedLoader != MinecraftLoaderType.Vanilla
                ? $"{(string.IsNullOrEmpty(detectionSource) ? "已自动识别" : detectionSource)}加载器为 {loaderText}，未能自动确认 Minecraft 版本，请在下方选择。"
                : "已识别为普通整合包目录结构，但未能自动推断游戏版本与加载器，请在下方手动选择。";

        return new GenericModpackArchiveLayout(
            gameRootPrefix,
            new GenericModpackArchiveDescription(
                suggestedName, detectedMcVersion, detectedLoader, detectedLoaderVersion, summary,
                fileCount, uncompressedBytes, modJarCount, hasMods, hasConfig, hasWorlds, hasResourcePacks, hasShaderPacks));
    }

    public static bool TryMapGenericGameRelativePath(string normalizedEntry, string gameRootPrefix, out string relativeFromGame)
    {
        relativeFromGame = string.Empty;
        if (!string.IsNullOrEmpty(gameRootPrefix))
        {
            if (!normalizedEntry.StartsWith(gameRootPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            relativeFromGame = normalizedEntry[gameRootPrefix.Length..];
            return !string.IsNullOrEmpty(relativeFromGame);
        }

        relativeFromGame = normalizedEntry;
        return !string.IsNullOrEmpty(relativeFromGame);
    }

    public static bool ShouldExcludeGenericGameFile(string relativeFromGame)
    {
        if (relativeFromGame.EndsWith("/session.lock", StringComparison.OrdinalIgnoreCase) ||
            relativeFromGame.Equals("session.lock", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var slash = relativeFromGame.IndexOf('/');
        var firstSegment = slash >= 0 ? relativeFromGame[..slash] : relativeFromGame;
        return GenericModpackExcludedTopLevelEntries.Contains(firstSegment);
    }

    public static int CountValidWorlds(string savesDir)
    {
        if (!Directory.Exists(savesDir)) return 0;
        var count = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(savesDir))
            {
                if (File.Exists(Path.Combine(dir, "level.dat"))) count++;
            }
        }
        catch { }
        return count;
    }

    public static int CountModJars(string modsDir)
    {
        if (!Directory.Exists(modsDir)) return 0;
        try
        {
            return Directory.EnumerateFiles(modsDir)
                .Count(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase));
        }
        catch { return 0; }
    }

    public static bool HasAnyFiles(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        try { return Directory.EnumerateFileSystemEntries(dir).Any(); }
        catch { return false; }
    }

    public static void CopySafeSubDirectory(string sourceDir, string destDir, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sourceDir)) return;
        try
        {
            if ((File.GetAttributes(sourceDir) & FileAttributes.ReparsePoint) != 0) return;
        }
        catch (IOException) { return; }

        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(destDir, name), overwrite: true);
            }
            catch (IOException) { }
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CopySafeSubDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), cancellationToken);
        }
    }

    private sealed class GenericPrefixSignals
    {
        public bool HasMods { get; set; }
        public int ModJarCount { get; set; }
        public bool HasConfig { get; set; }
        public bool HasWorlds { get; set; }
        public bool HasLevelDat { get; set; }
        public bool HasResourcePacks { get; set; }
        public bool HasStrongResourcePack { get; set; }
        public bool HasShaderPacks { get; set; }
        public bool HasGameConfigFile { get; set; }
        public bool HasKubeJs { get; set; }
        public bool HasExtraModpackDir { get; set; }
        public bool IsDotMinecraftPrefix { get; set; }
        public List<ZipArchiveEntry> VersionJsonEntries { get; } = [];

        public bool IsQualifyingMinecraftRoot
        {
            get
            {
                if (ModJarCount > 0 || HasLevelDat || HasGameConfigFile || HasKubeJs || HasStrongResourcePack || VersionJsonEntries.Count > 0) return true;
                var dirHits = (HasMods ? 1 : 0) + (HasConfig ? 1 : 0) + (HasWorlds ? 1 : 0) + (HasResourcePacks ? 1 : 0) + (HasShaderPacks ? 1 : 0) + (HasExtraModpackDir ? 1 : 0);
                return (IsDotMinecraftPrefix && dirHits >= 1) || dirHits >= 2;
            }
        }

        public int Score =>
            (ModJarCount > 0 ? 12 : (HasMods ? 4 : 0)) +
            (HasLevelDat ? 10 : (HasWorlds ? 3 : 0)) +
            (HasConfig ? 4 : 0) + (HasResourcePacks ? 3 : 0) + (HasShaderPacks ? 3 : 0) +
            (HasGameConfigFile ? 5 : 0) + (HasKubeJs ? 5 : 0) + (HasExtraModpackDir ? 2 : 0) +
            (VersionJsonEntries.Count > 0 ? 4 : 0) + (IsDotMinecraftPrefix ? 2 : 0);
    }

    private static string UnescapeIniString(string raw)
    {
        var trimmed = raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' ? raw[1..^1] : raw;
        return trimmed
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\r", string.Empty, StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);
    }

    private static bool IsModJarFileName(string fileName) =>
        fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);

    private static string ResolveGenericPackSuggestedName(string archivePath, HashSet<string> topLevelDirs)
    {
        if (topLevelDirs.Count == 1)
        {
            var onlyDir = topLevelDirs.First().Trim();
            if (!string.IsNullOrWhiteSpace(onlyDir) && !GenericWrapperIgnoredNames.Contains(onlyDir))
            {
                return onlyDir.Length > 64 ? onlyDir[..64] : onlyDir;
            }
        }

        var stem = Path.GetFileNameWithoutExtension(archivePath).Trim();
        if (string.IsNullOrWhiteSpace(stem)) stem = "导入的整合包";
        return stem.Length > 64 ? stem[..64] : stem;
    }

    private static MinecraftLoaderType InferLoaderFromNameHint(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return MinecraftLoaderType.Vanilla;
        if (Regex.IsMatch(text, @"\bneoforge\b", RegexOptions.IgnoreCase) || text.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) return MinecraftLoaderType.NeoForge;
        if (Regex.IsMatch(text, @"\bquilt\b", RegexOptions.IgnoreCase)) return MinecraftLoaderType.Quilt;
        if (Regex.IsMatch(text, @"\bfabric\b", RegexOptions.IgnoreCase)) return MinecraftLoaderType.Fabric;
        if (Regex.IsMatch(text, @"(?<!neo)\bforge\b", RegexOptions.IgnoreCase)) return MinecraftLoaderType.Forge;
        return MinecraftLoaderType.Vanilla;
    }

    private static void InspectModJarMetadata(
        ZipArchiveEntry modEntry,
        Dictionary<MinecraftLoaderType, int> loaderVotes,
        Dictionary<string, int> versionVotes,
        byte[] sharedBuffer,
        ref long totalScannedBytes,
        ref int inspectedCount,
        CancellationToken cancellationToken)
    {
        var jarFileName = modEntry.Name;
        var fileLoaderHint = InferLoaderFromNameHint(jarFileName);
        if (fileLoaderHint != MinecraftLoaderType.Vanilla) AddVote(loaderVotes, fileLoaderHint, 1);

        var fileMcMatch = Regex.Match(jarFileName, @"(?:mc|[-_+])(1\.\d{1,2}(?:\.\d{1,2})?|2[5-9]\.\d{1,2}(?:\.\d{1,2})?)(?:[-_+.]|$)", RegexOptions.IgnoreCase);
        if (fileMcMatch.Success) AddVote(versionVotes, fileMcMatch.Groups[1].Value, 1);
        if (modEntry.Length <= 0 || modEntry.Length > MaxInspectedModJarBytes) return;

        try
        {
            using var ms = new MemoryStream((int)Math.Min(modEntry.Length, MaxInspectedModJarBytes));
            using (var source = modEntry.Open())
            {
                int read;
                while ((read = source.Read(sharedBuffer, 0, sharedBuffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ms.Length + read > MaxInspectedModJarBytes) return;
                    ms.Write(sharedBuffer, 0, read);
                }
            }

            totalScannedBytes += ms.Length;
            ms.Position = 0;

            using var jar = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var fabricEntry = jar.GetEntry("fabric.mod.json");
            var quiltEntry = jar.GetEntry("quilt.mod.json");
            var neoTomlEntry = jar.GetEntry("META-INF/neoforge.mods.toml");
            var modsTomlEntry = jar.GetEntry("META-INF/mods.toml");
            var mcmodInfoEntry = jar.GetEntry("mcmod.info");

            var detectedInJar = new HashSet<MinecraftLoaderType>();
            string? modsTomlText = null;
            var modsTomlIsNeoForge = false;

            if (modsTomlEntry is not null && modsTomlEntry.Length <= 512 * 1024)
            {
                modsTomlText = ReadSmallEntryText(modsTomlEntry);
                modsTomlIsNeoForge = Regex.IsMatch(modsTomlText, @"modId\s*=\s*[""']neoforge[""']", RegexOptions.IgnoreCase);
            }

            if (quiltEntry is not null) detectedInJar.Add(MinecraftLoaderType.Quilt);
            if (fabricEntry is not null) detectedInJar.Add(MinecraftLoaderType.Fabric);
            if (neoTomlEntry is not null || modsTomlIsNeoForge) detectedInJar.Add(MinecraftLoaderType.NeoForge);
            if ((modsTomlEntry is not null && !modsTomlIsNeoForge) || mcmodInfoEntry is not null) detectedInJar.Add(MinecraftLoaderType.Forge);

            if (detectedInJar.Count > 0)
            {
                inspectedCount++;
                var loaderWeight = detectedInJar.Count == 1 ? 3 : 1;
                foreach (var loader in detectedInJar) AddVote(loaderVotes, loader, loaderWeight);
            }

            if (fabricEntry is not null && fabricEntry.Length <= 512 * 1024) ParseFabricModJson(ReadSmallEntryText(fabricEntry), loaderVotes, versionVotes);
            if (quiltEntry is not null && quiltEntry.Length <= 512 * 1024) ParseQuiltModJson(ReadSmallEntryText(quiltEntry), loaderVotes, versionVotes);
            if (neoTomlEntry is not null && neoTomlEntry.Length <= 512 * 1024) ParseModsTomlMinecraftRange(ReadSmallEntryText(neoTomlEntry), versionVotes);
            if (!string.IsNullOrEmpty(modsTomlText)) ParseModsTomlMinecraftRange(modsTomlText, versionVotes);
            if (mcmodInfoEntry is not null && mcmodInfoEntry.Length <= 512 * 1024) ParseMcmodInfo(ReadSmallEntryText(mcmodInfoEntry), versionVotes);
        }
        catch { }
    }

    private static string ReadSmallEntryText(ZipArchiveEntry entry)
    {
        using var stream = ArchiveMetadataReader.Read(entry, 512 * 1024);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static void RejectArchiveLink(ZipArchiveEntry entry)
    {
        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
        {
            throw new InvalidDataException($"压缩包包含不允许的符号链接条目：{entry.FullName}");
        }
    }

    private static void ParseFabricModJson(string json, Dictionary<MinecraftLoaderType, int> loaderVotes, Dictionary<string, int> versionVotes)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                var id = idEl.GetString();
                if (string.Equals(id, "fabric-api", StringComparison.OrdinalIgnoreCase) || string.Equals(id, "fabric", StringComparison.OrdinalIgnoreCase))
                {
                    AddVote(loaderVotes, MinecraftLoaderType.Fabric, 10);
                }
            }
            if (root.TryGetProperty("depends", out var depends) && depends.ValueKind == JsonValueKind.Object && depends.TryGetProperty("minecraft", out var mcDep))
            {
                ExtractMinecraftVersionVotesFromJsonElement(mcDep, versionVotes);
            }
        }
        catch { }
    }

    private static void ParseQuiltModJson(string json, Dictionary<MinecraftLoaderType, int> loaderVotes, Dictionary<string, int> versionVotes)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("quilt_loader", out var ql) || ql.ValueKind != JsonValueKind.Object) return;
            if (ql.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                var id = idEl.GetString();
                if (string.Equals(id, "qsl", StringComparison.OrdinalIgnoreCase) || string.Equals(id, "quilted_fabric_api", StringComparison.OrdinalIgnoreCase))
                {
                    AddVote(loaderVotes, MinecraftLoaderType.Quilt, 10);
                }
            }
            if (ql.TryGetProperty("depends", out var deps) && deps.ValueKind == JsonValueKind.Array)
            {
                foreach (var dep in deps.EnumerateArray())
                {
                    if (dep.ValueKind != JsonValueKind.Object) continue;
                    if (dep.TryGetProperty("id", out var depId) && depId.ValueKind == JsonValueKind.String &&
                        string.Equals(depId.GetString(), "minecraft", StringComparison.OrdinalIgnoreCase) &&
                        dep.TryGetProperty("versions", out var versionsEl))
                    {
                        ExtractMinecraftVersionVotesFromJsonElement(versionsEl, versionVotes);
                    }
                }
            }
        }
        catch { }
    }

    private static void ParseModsTomlMinecraftRange(string toml, Dictionary<string, int> versionVotes)
    {
        foreach (var block in Regex.Split(toml, @"(?=\[\[dependencies)", RegexOptions.IgnoreCase))
        {
            if (!Regex.IsMatch(block, @"modId\s*=\s*[""']minecraft[""']", RegexOptions.IgnoreCase)) continue;
            var rangeMatch = Regex.Match(block, @"versionRange\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (rangeMatch.Success) ExtractMinecraftVersionVotesFromRange(rangeMatch.Groups[1].Value, versionVotes);
        }
    }

    private static void ParseMcmodInfo(string json, Dictionary<string, int> versionVotes)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var list = doc.RootElement;
            if (list.ValueKind == JsonValueKind.Object && list.TryGetProperty("modList", out var modList)) list = modList;
            if (list.ValueKind != JsonValueKind.Array) return;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("mcversion", out var mcEl) && mcEl.ValueKind == JsonValueKind.String)
                {
                    ExtractMinecraftVersionVotesFromRange(mcEl.GetString() ?? string.Empty, versionVotes);
                }
            }
        }
        catch { }
    }

    private static void ExtractMinecraftVersionVotesFromJsonElement(JsonElement element, Dictionary<string, int> versionVotes)
    {
        if (element.ValueKind == JsonValueKind.String) ExtractMinecraftVersionVotesFromRange(element.GetString() ?? string.Empty, versionVotes);
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) ExtractMinecraftVersionVotesFromRange(item.GetString() ?? string.Empty, versionVotes);
            }
        }
    }

    private static void ExtractMinecraftVersionVotesFromRange(string rawRange, Dictionary<string, int> versionVotes)
    {
        var range = rawRange.Trim();
        if (string.IsNullOrEmpty(range) || range == "*") return;
        var primaryPart = range;
        var commaIndex = primaryPart.IndexOf(',');
        if (commaIndex >= 0) primaryPart = primaryPart[..commaIndex];
        var ltIndex = primaryPart.IndexOf('<');
        if (ltIndex >= 0) primaryPart = primaryPart[..ltIndex];

        var match = Regex.Match(primaryPart, @"(?<!\d)(1\.\d{1,2}(?:\.\d{1,2})?|2[5-9]\.\d{1,2}(?:\.\d{1,2})?)(?!\d)");
        if (!match.Success) return;

        var version = match.Groups[1].Value;
        var isSpecific = version.Count(c => c == '.') >= 2 || !version.StartsWith("1.", StringComparison.Ordinal);
        var isExactOrNarrow = !range.StartsWith(">=", StringComparison.Ordinal) && !range.StartsWith(">", StringComparison.Ordinal) &&
                              !range.StartsWith("^", StringComparison.Ordinal) && !range.EndsWith(",)", StringComparison.Ordinal) &&
                              !range.EndsWith(",]", StringComparison.Ordinal);
        AddVote(versionVotes, version, (isExactOrNarrow ? 2 : 1) * (isSpecific ? 2 : 1));
    }

    private static void AddVote<TKey>(Dictionary<TKey, int> votes, TKey key, int delta) where TKey : notnull =>
        votes[key] = votes.TryGetValue(key, out var existing) ? existing + delta : delta;
}

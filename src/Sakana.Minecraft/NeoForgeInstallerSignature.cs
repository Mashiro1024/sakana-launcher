using System.IO.Compression;
using System.Text.Json;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace Sakana.Minecraft;

internal static class NeoForgeInstallerSignature
{
    private const long SigningKeyId = unchecked((long)0xB92D967CB16CE1EFUL);
    private const string SigningKeyFingerprint = "3E1F022858F81600E8268DCCB92D967CB16CE1EF";
    private const string ReleaseKeyServer = "keyserver.ubuntu.com";
    private static readonly Lazy<PgpPublicKey> ReleaseKey = new(LoadReleaseKey);
    private static readonly Lazy<Dictionary<string, string>> ArchivedDigests = new(LoadArchivedDigests);

    internal static string? GetArchivedDigest(Uri installerUri) =>
        ArchivedDigests.Value.GetValueOrDefault(installerUri.AbsolutePath);

    internal static IReadOnlyList<string> GetArchivedVersions(string minecraftVersionId)
    {
        var legacy = minecraftVersionId == "1.20.1";
        var prefix = legacy
            ? "/releases/net/neoforged/forge/1.20.1-"
            : $"/releases/net/neoforged/neoforge/{ForgeNeoForgeMetaClient.GetNeoForgePrefix(minecraftVersionId)}";
        return ArchivedDigests.Value.Keys
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(path => path.Split('/')[5])
            .Select(version => legacy ? MinecraftInstaller.NormalizeLegacyNeoForgeVersion(version) : version)
            .ToArray();
    }

    internal static bool HasSupportedSigner(byte[] signatureBytes)
    {
        try
        {
            return ReadSignature(signatureBytes) is { } signature && UsesReleaseKey(signature);
        }
        catch (Exception exception) when (exception is PgpException or IOException or ArgumentException)
        {
            return false;
        }
    }

    internal static async Task VerifyAsync(
        string installerPath,
        byte[] signatureBytes,
        string minecraftVersion,
        string loaderVersion,
        CancellationToken cancellationToken,
        Lazy<Task<PgpPublicKey>>? onlineReleaseKey = null)
    {
        try
        {
            var signature = ReadSignature(signatureBytes);
            if (signature is null || !UsesReleaseKey(signature))
            {
                throw new InvalidDataException("The NeoForge installer has no signature from a supported release key.");
            }

            var key = onlineReleaseKey is null
                ? ReleaseKey.Value
                : await onlineReleaseKey.Value.WaitAsync(cancellationToken);
            signature.InitVerify(key);
            await using (var installer = File.OpenRead(installerPath))
            {
                var buffer = new byte[64 * 1024];
                int bytesRead;
                while ((bytesRead = await installer.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
                {
                    signature.Update(buffer, 0, bytesRead);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!signature.Verify())
            {
                throw new InvalidDataException("The NeoForge release signature does not match the installer.");
            }

            // A valid signature on a different official release must not satisfy this request.
            using var archive = ZipFile.OpenRead(installerPath);
            var entry = archive.GetEntry("install_profile.json");
            if (entry is null || entry.Length > 4 * 1024 * 1024)
            {
                throw new InvalidDataException("The signed NeoForge installer has no valid install profile.");
            }

            using var stream = entry.Open();
            using var profile = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = profile.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.String ||
                version.GetString() != ExpectedProfileId(minecraftVersion, loaderVersion) ||
                !root.TryGetProperty("minecraft", out var game) ||
                game.ValueKind != JsonValueKind.String ||
                game.GetString() != minecraftVersion)
            {
                throw new InvalidDataException("The signed NeoForge installer does not match the requested Minecraft and NeoForge versions.");
            }
        }
        catch (Exception exception) when (exception is PgpException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("The NeoForge installer signature or signed profile is invalid.", exception);
        }
    }

    private static string ExpectedProfileId(string minecraftVersion, string loaderVersion) =>
        minecraftVersion == "1.20.1"
            ? $"1.20.1-forge-{MinecraftInstaller.NormalizeLegacyNeoForgeVersion(loaderVersion)}"
            : $"neoforge-{loaderVersion}";

    // SHA-512 sidecars from NeoForge Maven's legacy Forge and 20.2–20.4 release catalogs, captured 2026-11-29.
    private static Dictionary<string, string> LoadArchivedDigests()
    {
        using var resource = typeof(NeoForgeInstallerSignature).Assembly
            .GetManifestResourceStream("Sakana.Minecraft.NeoForgeArchivedInstallerDigests.json")
            ?? throw new InvalidDataException("The authenticated NeoForge archive digests are missing.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(resource)
            ?? throw new InvalidDataException("The authenticated NeoForge archive digests are invalid.");
    }

    private static PgpSignature? ReadSignature(byte[] signatureBytes)
    {
        using var encoded = new MemoryStream(signatureBytes, writable: false);
        using var decoded = PgpUtilities.GetDecoderStream(encoded);
        var packets = new PgpObjectFactory(decoded).NextPgpObject() as PgpSignatureList;
        return packets is { Count: 1 } ? packets[0] : null;
    }

    private static bool UsesReleaseKey(PgpSignature signature) =>
        signature.KeyId == SigningKeyId && signature.SignatureType == PgpSignature.BinaryDocument &&
        signature.HashAlgorithm is HashAlgorithmTag.Sha256 or HashAlgorithmTag.Sha384 or HashAlgorithmTag.Sha512;

    internal static async Task<PgpPublicKey> ResolveReleaseKeyAsync(HttpClient httpClient, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://{ReleaseKeyServer}/pks/lookup?op=get&search=0x{SigningKeyFingerprint}");
        request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [ReleaseKeyServer]);
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(64 * 1024, timeout.Token);
            using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            var key = ReadPinnedReleaseKey(content);
            cancellationToken.ThrowIfCancellationRequested();
            return key ?? ReleaseKey.Value;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or PgpException or ArgumentException or OperationCanceledException)
        {
            return ReleaseKey.Value;
        }
    }

    private static PgpPublicKey LoadReleaseKey()
    {
        // This key was authenticated against the installer and signature published by NeoForge Maven.
        using var resource = typeof(NeoForgeInstallerSignature).Assembly
            .GetManifestResourceStream("Sakana.Minecraft.NeoForgeReleaseSigningKey.asc")
            ?? throw new InvalidDataException("The NeoForge release signing key is missing.");
        return ReadPinnedReleaseKey(resource)
            ?? throw new InvalidDataException("The bundled NeoForge release signing key is invalid.");
    }

    private static PgpPublicKey? ReadPinnedReleaseKey(Stream stream)
    {
        using var decoded = PgpUtilities.GetDecoderStream(stream);
        var key = new PgpPublicKeyRingBundle(decoded).GetPublicKey(SigningKeyId);
        return key is not null && Convert.ToHexString(key.GetFingerprint()) == SigningKeyFingerprint ? key : null;
    }
}

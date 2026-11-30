using System.Security.Cryptography;

namespace Sakana.Minecraft;

internal static class MojangVerifiedMetadata
{
    internal static bool HasExpectedSha1(ReadOnlySpan<byte> bytes, string? expectedSha1) =>
        string.IsNullOrWhiteSpace(expectedSha1) ||
        Convert.ToHexString(SHA1.HashData(bytes)).Equals(expectedSha1, StringComparison.OrdinalIgnoreCase);

    internal static async Task<byte[]> GetBytesAsync(
        HttpClient http, string url, string? expectedSha1, string mismatchMessage, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1))
        {
            return await http.GetByteArrayAsync(url, cancellationToken);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(SakanaNetworkHandler.TrackMirrorTransferOptionKey, true);
        var (bytes, verified) = await ReadAndVerifyAsync(http, request, expectedSha1, cancellationToken);
        if (!verified && request.Options.TryGetValue(SakanaNetworkHandler.ServedFromMirrorOptionKey, out var fromMirror) && fromMirror)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var officialRequest = new HttpRequestMessage(HttpMethod.Get, url);
            officialRequest.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
            (bytes, verified) = await ReadAndVerifyAsync(http, officialRequest, expectedSha1, cancellationToken);
        }

        return verified ? bytes : throw new InvalidDataException(mismatchMessage);
    }

    private static async Task<(byte[] Bytes, bool Verified)> ReadAndVerifyAsync(
        HttpClient http, HttpRequestMessage request, string expectedSha1, CancellationToken cancellationToken)
    {
        var verified = false;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            verified = HasExpectedSha1(bytes, expectedSha1);
            return (bytes, verified);
        }
        finally
        {
            if (request.Options.TryGetValue(SakanaNetworkHandler.FinishMirrorTransferOptionKey, out var finish))
            {
                // A successful HTTP response counts as healthy only after the content passes verification.
                finish(cancellationToken.IsCancellationRequested ? null : verified);
            }
        }
    }
}

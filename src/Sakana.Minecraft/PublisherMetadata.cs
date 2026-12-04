namespace Sakana.Minecraft;

/// <summary>Fetches metadata that supplies hashes or instructions for executable code.
/// A download mirror may serve verified bytes, but cannot establish their expected identity.</summary>
internal static class PublisherMetadata
{
    internal static readonly IReadOnlyList<string> MojangHosts = ["piston-meta.mojang.com", "launchermeta.mojang.com"];
    internal static readonly IReadOnlyList<string> MojangFileHosts = ["piston-data.mojang.com", "launcher.mojang.com"];
    private const long MaxBytes = 16 * 1024 * 1024;

    internal static bool IsApprovedUrl(string? url, IReadOnlyList<string> hosts) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    internal static async Task<byte[]> GetBytesAsync(
        HttpClient http, string url, IReadOnlyList<string> hosts, CancellationToken cancellationToken)
    {
        if (!IsApprovedUrl(url, hosts))
        {
            throw new InvalidDataException("The publisher metadata URL is not on an approved HTTPS host.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
        request.Options.Set(SakanaNetworkHandler.ExactRedirectHostsOptionKey, hosts);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxBytes, timeout.Token);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new HttpRequestException("The publisher metadata request timed out.", exception);
        }
    }
}

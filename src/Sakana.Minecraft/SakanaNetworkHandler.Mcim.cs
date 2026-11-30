using System.Globalization;
using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed partial class SakanaNetworkHandler
{
    internal const string McimHost = "mod.mcimirror.top";
    internal static readonly HttpRequestOptionsKey<bool> AllowMcimMetadataOptionKey = new("Sakana.AllowMcimMetadata");
    private readonly SemaphoreSlim _mcimSlots = new(3);
    private static readonly TimeSpan McimCacheLifetime = TimeSpan.FromDays(1);

    private static bool CanSendToMcim(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.Content is null &&
        !request.Headers.Contains("Authorization") && !request.Headers.Contains("Cookie") &&
        !request.Headers.Contains("X-Api-Key") && !request.Headers.Contains("Proxy-Authorization");

    private static void SetMcimUserAgent(HttpRequestMessage request)
    {
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd($"Sakana/{UserAgentVersion}");
    }

    private static Uri? GetMcimModrinthMetadataUri(HttpRequestMessage original)
    {
        if (!original.Options.TryGetValue(AllowMcimMetadataOptionKey, out var allowed) || !allowed ||
            !CanSendToMcim(original) ||
            original.RequestUri is not { Scheme: "https", IsDefaultPort: true, UserInfo: "", IdnHost: "api.modrinth.com" } uri)
        {
            return null;
        }

        var route = uri.AbsolutePath.Split('/');
        if (route is not (["", "v2", "search"] or ["", "v2", "project", _] or ["", "v2", "project", _, "version"]))
        {
            return null;
        }

        return new Uri($"https://{McimHost}/modrinth{uri.PathAndQuery}");
    }

    private async Task<HttpResponseMessage?> TrySendMcimModrinthMetadataAsync(
        HttpRequestMessage original, Uri mirrorUri, CancellationToken cancellationToken)
    {
        var route = original.RequestUri!.AbsolutePath.Split('/');
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        HttpResponseMessage? response = null;
        try
        {
            using var request = CloneRequest(original, mirrorUri);
            request.Options.Set(AllowedRedirectHostsOptionKey, [McimHost]);
            response = await SendMcimAsync(request, metadata: true, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var payload = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var usable = route[2] == "search"
                ? root.ValueKind == JsonValueKind.Object && root.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Array
                : route.Length == 5
                    ? root.ValueKind == JsonValueKind.Array && root.EnumerateArray().Any(HasFreshMcimTimestamp)
                    : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id) &&
                      id.ValueKind == JsonValueKind.String && HasFreshMcimTimestamp(root);
            if (!usable)
            {
                return null;
            }

            var accepted = response;
            accepted.RequestMessage = original;
            response = null;
            return accepted;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendMcimAsync(HttpRequestMessage request, bool metadata, CancellationToken cancellationToken)
    {
        if (options.DownloadSource == DownloadSourcePreference.Official || !CanSendToMcim(request))
        {
            throw new HttpRequestException("MCIM is only available for public requests when mirrors are enabled.");
        }

        SetMcimUserAgent(request);
        // Limit all mirror requests. Follow file redirects through the response headers;
        // buffer API responses while holding a slot to limit large concurrent version lists.
        await _mcimSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await SendWithRedirectsAsync(request, cancellationToken).ConfigureAwait(false);
            try
            {
                if (metadata && response.IsSuccessStatusCode)
                {
                    await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                }

                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        finally
        {
            _mcimSlots.Release();
        }
    }

    internal static bool HasFreshMcimTimestamp(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        return IsFresh("checked_at") || IsFresh("sync_at");

        bool IsFresh(string name) =>
            item.TryGetProperty(name, out var date) && date.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) &&
            timestamp >= now - McimCacheLifetime && timestamp <= now.AddMinutes(5);
    }
}

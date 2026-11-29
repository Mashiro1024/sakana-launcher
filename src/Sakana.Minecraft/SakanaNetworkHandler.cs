using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Sakana.Domain;

namespace Sakana.Minecraft;

public sealed class SakanaDynamicWebProxy(NetworkRuntimeOptions options) : IWebProxy
{
    private ICredentials? _explicitCredentials;

    public ICredentials? Credentials
    {
        get
        {
            var configured = options.ProxyAddress;
            if (string.IsNullOrWhiteSpace(configured))
            {
                return _explicitCredentials ?? HttpClient.DefaultProxy.Credentials;
            }

            if (string.Equals(configured, ProxyAddressHelper.DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
            {
                return _explicitCredentials;
            }

            if (!string.IsNullOrEmpty(options.ProxyUsername) || !string.IsNullOrEmpty(options.ProxyPassword))
            {
                return new NetworkCredential(options.ProxyUsername, options.ProxyPassword);
            }

            if (Uri.TryCreate(configured, UriKind.Absolute, out var proxyUri) &&
                !string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                var sep = proxyUri.UserInfo.IndexOf(':');
                var user = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[..sep]) : Uri.UnescapeDataString(proxyUri.UserInfo);
                var pass = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[(sep + 1)..]) : string.Empty;
                return new NetworkCredential(user, pass);
            }

            return _explicitCredentials;
        }
        set => _explicitCredentials = value;
    }

    public Uri? GetProxy(Uri destination)
    {
        var configured = options.ProxyAddress;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return HttpClient.DefaultProxy.GetProxy(destination);
        }

        if (string.Equals(configured, ProxyAddressHelper.DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (Uri.TryCreate(configured, UriKind.Absolute, out var proxyUri) &&
            proxyUri.Scheme is "http" or "https" or "socks5" or "socks4" or "socks4a")
        {
            if (!string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                return new UriBuilder(proxyUri) { UserName = string.Empty, Password = string.Empty }.Uri;
            }

            return proxyUri;
        }

        return null;
    }

    public bool IsBypassed(Uri host)
    {
        var configured = options.ProxyAddress;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return HttpClient.DefaultProxy.IsBypassed(host);
        }

        if (string.Equals(configured, ProxyAddressHelper.DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return host.IsLoopback;
    }
}

public sealed class SakanaNetworkHandler(NetworkRuntimeOptions options, HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    private const string BmclApiHost = "bmclapi2.bangbang93.com";
    private static readonly Uri OfficialProbeUri = new("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");
    private static readonly Uri BmclProbeUri = new("https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json");
    private static readonly TimeSpan AutoProbeCacheTtl = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _autoProbeLock = new(1, 1);

    public static string UserAgentVersion =>
        typeof(SakanaNetworkHandler).Assembly.GetName().Version?.ToString(3) ?? "26.1.1";

    public static void ApplyStandardUserAgent(HttpClient client)
    {
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("Sakana", UserAgentVersion));
        client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("(+https://github.com/Mashiro1024/sakana-launcher)"));
    }

    public static HttpClient CreateHttpClient(NetworkRuntimeOptions options)
    {
        var socketsHandler = new SocketsHttpHandler
        {
            Proxy = new SakanaDynamicWebProxy(options),
            UseProxy = true,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
            MaxConnectionsPerServer = 256,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        var mirrorHandler = new SakanaNetworkHandler(options, socketsHandler);
        var client = new HttpClient(mirrorHandler) { Timeout = TimeSpan.FromMinutes(10) };
        ApplyStandardUserAgent(client);
        return client;
    }

    public static async Task<DownloadSourceProbeResult> ProbeSourcesAsync(
        NetworkRuntimeOptions options,
        CancellationToken cancellationToken = default)
    {
        using var socketsHandler = new SocketsHttpHandler
        {
            Proxy = new SakanaDynamicWebProxy(options),
            UseProxy = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None
        };
        using var probeClient = new HttpClient(socketsHandler) { Timeout = TimeSpan.FromSeconds(5) };
        ApplyStandardUserAgent(probeClient);

        var officialTask = MeasureProbeLatencyMsAsync(probeClient, OfficialProbeUri, cancellationToken);
        var bmclTask = MeasureProbeLatencyMsAsync(probeClient, BmclProbeUri, cancellationToken);
        await Task.WhenAll(officialTask, bmclTask).ConfigureAwait(false);

        var officialMs = officialTask.Result;
        var bmclMs = bmclTask.Result;
        var recommended = ChooseFasterSource(officialMs, bmclMs);
        options.LastOfficialLatencyMs = officialMs;
        options.LastBmclApiLatencyMs = bmclMs;
        options.ResolvedAutoSource = recommended;
        return new DownloadSourceProbeResult(recommended, officialMs, bmclMs);
    }

    internal static DownloadSourcePreference ChooseFasterSource(int? officialMs, int? bmclMs)
    {
        if (bmclMs is int b && officialMs is int o)
        {
            return b <= o ? DownloadSourcePreference.BmclApi : DownloadSourcePreference.Official;
        }

        if (bmclMs.HasValue)
        {
            return DownloadSourcePreference.BmclApi;
        }

        return DownloadSourcePreference.Official;
    }

    public static Uri? TryRewriteToBmclApi(Uri original)
    {
        if (original.Scheme != Uri.UriSchemeHttps || !original.IsDefaultPort || !string.IsNullOrEmpty(original.UserInfo))
        {
            return null;
        }

        var host = original.Host.ToLowerInvariant();
        var pathAndQuery = original.PathAndQuery;

        var rewrittenPath = host switch
        {
            "piston-meta.mojang.com" or "launchermeta.mojang.com" or "piston-data.mojang.com" or "launcher.mojang.com" => pathAndQuery,
            "resources.download.minecraft.net" => "/assets" + pathAndQuery,
            "libraries.minecraft.net" => "/maven" + pathAndQuery,
            "meta.fabricmc.net" => "/fabric-meta" + pathAndQuery,
            "maven.fabricmc.net" => "/maven" + pathAndQuery,
            "maven.minecraftforge.net" => "/maven" + pathAndQuery,
            "files.minecraftforge.net" when pathAndQuery.StartsWith("/maven/", StringComparison.OrdinalIgnoreCase) => pathAndQuery,
            "maven.neoforged.net" when pathAndQuery.StartsWith("/releases/", StringComparison.OrdinalIgnoreCase) =>
                "/maven/" + pathAndQuery["/releases/".Length..],
            _ => null
        };

        if (rewrittenPath is null)
        {
            return null;
        }

        return new Uri($"https://{BmclApiHost}{rewrittenPath}", UriKind.Absolute);
    }

    public static readonly HttpRequestOptionsKey<bool> BypassMirrorOptionKey = new("Sakana.BypassMirror");
    public static readonly HttpRequestOptionsKey<bool> ServedFromMirrorOptionKey = new("Sakana.ServedFromMirror");
    public static readonly HttpRequestOptionsKey<Action> ReportMirrorFailureCallbackKey = new("Sakana.ReportMirrorFailureCallback");
    internal static readonly HttpRequestOptionsKey<IReadOnlyList<string>> AllowedRedirectHostsOptionKey = new("Sakana.AllowedRedirectHosts");
    internal static readonly HttpRequestOptionsKey<bool> TrackMirrorTransferOptionKey = new("Sakana.TrackMirrorTransfer");
    internal static readonly HttpRequestOptionsKey<Action<bool?>> FinishMirrorTransferOptionKey = new("Sakana.FinishMirrorTransfer");
    private static readonly HttpRequestOptionsKey<ValidatedRedirect> ValidatedRedirectOptionKey = new("Sakana.ValidatedRedirect");

    private sealed record ValidatedRedirect(string Host, int Port, IPAddress[] Addresses);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bypassMirror = request.Options.TryGetValue(BypassMirrorOptionKey, out var bypass) && bypass;
        if (bypassMirror || request.Method != HttpMethod.Get ||
            request.Headers.Authorization is not null || request.Headers.Contains("Cookie") ||
            request.RequestUri is not { } originalUri ||
            TryRewriteToBmclApi(originalUri) is not { } mirrorUri)
        {
            return await SendWithRedirectsAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var effectiveSource = await ResolveEffectiveSourceAsync(cancellationToken).ConfigureAwait(false);
        if (effectiveSource == DownloadSourcePreference.BmclApi)
        {
            var mirrorResponse = await TrySendViaMirrorAsync(request, mirrorUri, cancellationToken).ConfigureAwait(false);
            if (mirrorResponse is not null)
            {
                return mirrorResponse;
            }
        }
        if (options.DownloadSource != DownloadSourcePreference.Auto)
        {
            return await SendWithRedirectsAsync(request, cancellationToken).ConfigureAwait(false);
        }

        using var officialTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        officialTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        var allowMirrorFallback = effectiveSource == DownloadSourcePreference.Official;
        HttpResponseMessage officialResponse;
        try
        {
            officialResponse = await SendWithRedirectsAsync(request, officialTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or OperationCanceledException)
        {
            if (allowMirrorFallback &&
                await TrySendViaMirrorAsync(request, mirrorUri, cancellationToken).ConfigureAwait(false) is { } fallback)
            {
                return fallback;
            }

            if (exception is OperationCanceledException)
            {
                throw new HttpRequestException("The official download source did not return headers in time.", exception);
            }
            throw;
        }

        if (!allowMirrorFallback || (int)officialResponse.StatusCode < 500)
        {
            return officialResponse;
        }

        try
        {
            var fallback = await TrySendViaMirrorAsync(request, mirrorUri, cancellationToken).ConfigureAwait(false);
            if (fallback is null)
            {
                return officialResponse;
            }

            officialResponse.Dispose();
            return fallback;
        }
        catch
        {
            officialResponse.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage?> TrySendViaMirrorAsync(
        HttpRequestMessage originalRequest,
        Uri mirrorUri,
        CancellationToken cancellationToken)
    {
        if (!options.TryBeginMirrorRequest(out var isProbe))
        {
            return null;
        }

        bool? succeeded = null;
        var deferCompletion = false;
        try
        {
            using var mirrorRequest = CloneRequest(originalRequest, mirrorUri);
            using var mirrorTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            mirrorTimeout.CancelAfter(IsLightweightMetadataRequest(mirrorUri) ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(20));
            var mirrorResponse = await SendWithRedirectsAsync(mirrorRequest, mirrorTimeout.Token).ConfigureAwait(false);
            var mirrorFinalUri = mirrorResponse.RequestMessage?.RequestUri;
            if ((mirrorResponse.IsSuccessStatusCode || mirrorResponse.StatusCode == HttpStatusCode.PartialContent) &&
                mirrorFinalUri is { Scheme: "https" })
            {
                deferCompletion = originalRequest.Options.TryGetValue(TrackMirrorTransferOptionKey, out var trackTransfer) && trackTransfer;
                if (deferCompletion)
                {
                    originalRequest.Options.Set(FinishMirrorTransferOptionKey, success => options.FinishMirrorRequest(isProbe, success));
                }
                else
                {
                    succeeded = true;
                    originalRequest.Options.Set(ReportMirrorFailureCallbackKey, () => options.RecordMirrorFailure());
                }

                originalRequest.Options.Set(ServedFromMirrorOptionKey, true);
                mirrorResponse.RequestMessage = originalRequest;
                return mirrorResponse;
            }

            // HTTP 404 on a single unmirrored sidecar/metadata file (e.g. NeoForge .sha1) must fall back to
            // official upstream for this request without tripping the global BMCLAPI circuit breaker.
            if (mirrorResponse.StatusCode != HttpStatusCode.NotFound)
            {
                succeeded = false;
            }

            mirrorResponse.Dispose();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            succeeded = false;
        }
        finally
        {
            if (!deferCompletion)
            {
                options.FinishMirrorRequest(isProbe, succeeded);
            }
        }

        return null;
    }

    private static bool IsLightweightMetadataRequest(Uri uri)
    {
        var path = uri.AbsolutePath;
        return path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".sha1", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".md5", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/forge/minecraft/", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/neoforge/list/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DownloadSourcePreference> ResolveEffectiveSourceAsync(CancellationToken cancellationToken)
    {
        var configured = options.DownloadSource;
        if (configured != DownloadSourcePreference.Auto)
        {
            return configured;
        }

        if (options.IsAutoProbeFresh(AutoProbeCacheTtl) && options.ResolvedAutoSource is { } cached)
        {
            return cached;
        }

        await _autoProbeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (options.IsAutoProbeFresh(AutoProbeCacheTtl) && options.ResolvedAutoSource is { } cachedInside)
            {
                return cachedInside;
            }

            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(4));

            var officialTask = MeasureInnerProbeAsync(OfficialProbeUri, probeTimeout.Token);
            var bmclTask = MeasureInnerProbeAsync(BmclProbeUri, probeTimeout.Token);
            await Task.WhenAll(officialTask, bmclTask).ConfigureAwait(false);

            var winner = ChooseFasterSource(officialTask.Result, bmclTask.Result);
            options.LastOfficialLatencyMs = officialTask.Result;
            options.LastBmclApiLatencyMs = bmclTask.Result;
            options.ResolvedAutoSource = winner;
            return winner;
        }
        catch
        {
            return DownloadSourcePreference.Official;
        }
        finally
        {
            _autoProbeLock.Release();
        }
    }

    private async Task<int?> MeasureInnerProbeAsync(Uri uri, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            using var resp = await SendWithRedirectsAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<int?> MeasureProbeLatencyMsAsync(HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(HttpRequestMessage original, CancellationToken cancellationToken)
    {
        var request = original;
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head ||
                    (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not Uri location)
                {
                    response.RequestMessage ??= request;
                    return response;
                }

                var current = request.RequestUri!;
                response.Dispose();
                if (redirects >= 5 || !Uri.TryCreate(current, location, out var target) ||
                    target.Scheme != Uri.UriSchemeHttps || !target.IsDefaultPort || target.IsLoopback ||
                    !string.IsNullOrEmpty(target.UserInfo) ||
                    (original.Options.TryGetValue(AllowedRedirectHostsOptionKey, out var allowlist) &&
                     !allowlist.Any(host => target.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase) ||
                         target.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))))
                {
                    throw new HttpRequestException("The server returned an unsupported download redirect.");
                }

                var addresses = await ResolvePublicRedirectAsync(target, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(request, original))
                {
                    request.Dispose();
                }

                request = CloneRequest(original, target);
                request.Options.Set(ValidatedRedirectOptionKey, new ValidatedRedirect(target.IdnHost, target.Port, addresses));
            }
        }
        finally
        {
            if (!ReferenceEquals(request, original))
            {
                request.Dispose();
            }
        }
    }

    private static async Task<IPAddress[]> ResolvePublicRedirectAsync(Uri target, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(target.IdnHost.Trim('[', ']'), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            throw new HttpRequestException("The download redirect host could not be resolved.", exception);
        }

        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
        {
            throw new HttpRequestException("The download redirect target did not resolve to a public address.");
        }

        return addresses;
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            return bytes[0] is not (0 or 10 or 127 or >= 224) &&
                   !(bytes[0] == 100 && (bytes[1] & 0xc0) == 64) &&
                   !(bytes[0] == 169 && bytes[1] == 254) &&
                   !(bytes[0] == 172 && (bytes[1] & 0xf0) == 16) &&
                   !(bytes[0] == 192 && bytes[1] == 168) &&
                   !(bytes[0] == 198 && bytes[1] is 18 or 19);
        }

        return (bytes[0] & 0xe0) == 0x20 && !address.IsIPv6Teredo &&
               !(bytes[0] == 0x20 && bytes[1] == 0x02); // Exclude 6to4 with embedded IPv4 destinations.
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (context.InitialRequestMessage.Options.TryGetValue(ValidatedRedirectOptionKey, out var redirect) &&
                endpoint.Host.Equals(redirect.Host, StringComparison.OrdinalIgnoreCase) && endpoint.Port == redirect.Port)
            {
                await socket.ConnectAsync(redirect.Addresses, endpoint.Port, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage original, Uri newUri)
    {
        var clone = new HttpRequestMessage(original.Method, newUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };
        foreach (var header in original.Headers)
        {
            if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase) ||
                (newUri.Authority != original.RequestUri?.Authority &&
                 (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                  header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                  header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in original.Options)
        {
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }

        return clone;
    }
}

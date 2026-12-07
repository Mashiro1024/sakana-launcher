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

public sealed partial class SakanaNetworkHandler(NetworkRuntimeOptions options, HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    internal const string BmclApiHost = "bmclapi2.bangbang93.com";
    private const string BmclMavenPath = "/maven/";
    private const string CernetMirrorHost = "mirrors.cernet.edu.cn";
    private static readonly string[] OfficialDownloadDomains =
        ["minecraftforge.net", "neoforged.net", "fabricmc.net", "quiltmc.org", "minecraft.net", "mojang.com",
         "minecraftservices.com", "maven.org", "maven.apache.org"];
    private static readonly Uri OfficialProbeUri = new("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");
    private static readonly Uri BmclProbeUri = new("https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json");
    private static readonly Uri McimProbeUri = new($"https://{McimHost}/modrinth/v2/project/sodium");

    public static string UserAgentVersion =>
        typeof(SakanaNetworkHandler).Assembly.GetName().Version?.ToString(3) ?? "26.2.0";

    public static void ApplyStandardUserAgent(HttpClient client) => ApplyStandardUserAgent(client.DefaultRequestHeaders);

    private static void ApplyStandardUserAgent(System.Net.Http.Headers.HttpRequestHeaders headers)
    {
        headers.UserAgent.Clear();
        headers.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("Sakana", UserAgentVersion));
        headers.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("(+https://github.com/Mashiro1024/sakana-launcher)"));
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

    public static async Task<bool> CheckProxyConnectivityAsync(
        NetworkRuntimeOptions options, CancellationToken cancellationToken = default)
    {
        using var socketsHandler = new SocketsHttpHandler
        {
            Proxy = new SakanaDynamicWebProxy(options),
            UseProxy = true,
            AllowAutoRedirect = false
        };
        using var client = new HttpClient(socketsHandler) { Timeout = TimeSpan.FromSeconds(5) };
        ApplyStandardUserAgent(client);

        var results = await Task.WhenAll(
            CheckEndpointAsync(OfficialProbeUri, HttpMethod.Head),
            CheckEndpointAsync(BmclProbeUri, HttpMethod.Head),
            CheckEndpointAsync(McimProbeUri, HttpMethod.Get)).ConfigureAwait(false);
        return results.Any(static reachable => reachable);

        async Task<bool> CheckEndpointAsync(Uri uri, HttpMethod method)
        {
            using var request = new HttpRequestMessage(method, uri);
            if (uri.IdnHost == McimHost)
            {
                SetMcimUserAgent(request);
            }

            try
            {
                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                exception is HttpRequestException or OperationCanceledException or IOException)
            {
                return false;
            }
        }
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
    internal static readonly HttpRequestOptionsKey<IReadOnlyList<string>> ExactRedirectHostsOptionKey = new("Sakana.ExactRedirectHosts");
    internal static readonly HttpRequestOptionsKey<bool> MirrorOnlyOptionKey = new("Sakana.MirrorOnly");
    internal static readonly HttpRequestOptionsKey<bool> TrackMirrorTransferOptionKey = new("Sakana.TrackMirrorTransfer");
    internal static readonly HttpRequestOptionsKey<Action<bool?>> FinishMirrorTransferOptionKey = new("Sakana.FinishMirrorTransfer");
    internal static readonly HttpRequestOptionsKey<DownloadTelemetryTracker.ConnectionScope> DownloadConnectionOptionKey = new("Sakana.DownloadConnection");
    private static readonly HttpRequestOptionsKey<ValidatedRedirect> ValidatedRedirectOptionKey = new("Sakana.ValidatedRedirect");

    private sealed record ValidatedRedirect(string Host, int Port, IPAddress[] Addresses);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { IdnHost: McimHost } directMcim)
        {
            var isMetadata = directMcim.AbsolutePath.StartsWith("/curseforge/v1/mods/", StringComparison.Ordinal);
            var isFile = directMcim.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal);
            if (directMcim.Scheme != Uri.UriSchemeHttps || !directMcim.IsDefaultPort || directMcim.UserInfo.Length != 0 ||
                (!isMetadata && !isFile) || (request.Headers.Range is not null && !isFile))
            {
                throw new HttpRequestException("Invalid MCIM request.");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(isMetadata ? 7 : 15));
            return await SendMcimAsync(request, isMetadata, deadline.Token).ConfigureAwait(false);
        }

        var source = options.DownloadSource;
        var requireMirror = request.Options.TryGetValue(MirrorOnlyOptionKey, out var mirrorOnly) && mirrorOnly;
        var bypassMirror = request.Options.TryGetValue(BypassMirrorOptionKey, out var bypass) && bypass;
        var originalUri = request.RequestUri;
        var canRoute = !bypassMirror && request.Method == HttpMethod.Get &&
            request.Headers.Authorization is null && !request.Headers.Contains("Cookie") && originalUri is not null;
        var bmclUri = canRoute
            ? requireMirror ? GetStrictMirrorUri(originalUri!) : TryRewriteToBmclApi(originalUri!)
            : null;
        var mcimUri = canRoute && !requireMirror && source != DownloadSourcePreference.Official
            ? GetMcimModrinthMetadataUri(request)
            : null;

        if (requireMirror)
        {
            if (bmclUri is null || source == DownloadSourcePreference.Official)
            {
                throw new HttpRequestException("This request cannot be sent to BMCLAPI.");
            }

            return await TrySendViaMirrorAsync(request, bmclUri, cancellationToken, requireMirror: true).ConfigureAwait(false)
                   ?? throw new HttpRequestException("The mirrors could not provide the requested artifact.");
        }

        if (bmclUri is null && mcimUri is null)
        {
            return await SendWithRedirectsAsync(request, cancellationToken).ConfigureAwait(false);
        }

        Task<HttpResponseMessage?> TryMirrorAsync() => mcimUri is not null
            ? TrySendMcimModrinthMetadataAsync(request, mcimUri, cancellationToken)
            : TrySendViaMirrorAsync(request, bmclUri!, cancellationToken);

        if (source == DownloadSourcePreference.BmclApi &&
            await TryMirrorAsync().ConfigureAwait(false) is { } mirrorResponse)
        {
            return mirrorResponse;
        }

        using var officialTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        officialTimeout.CancelAfter(mcimUri is not null || IsLightweightMetadataRequest(originalUri!)
            ? TimeSpan.FromSeconds(8)
            : TimeSpan.FromSeconds(20));
        HttpResponseMessage officialResponse;
        try
        {
            officialResponse = await SendWithRedirectsAsync(request, officialTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or OperationCanceledException)
        {
            if (source == DownloadSourcePreference.Auto &&
                await TryMirrorAsync().ConfigureAwait(false) is { } fallback)
            {
                return fallback;
            }

            if (exception is OperationCanceledException)
            {
                throw new HttpRequestException("The official download source did not return headers in time.", exception);
            }

            throw;
        }

        var status = officialResponse.StatusCode;
        if (source != DownloadSourcePreference.Auto ||
            ((int)status < 500 && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)))
        {
            return officialResponse;
        }

        try
        {
            var fallback = await TryMirrorAsync().ConfigureAwait(false);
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
        CancellationToken cancellationToken,
        bool requireMirror = false)
    {
        if (!requireMirror && originalRequest.Headers.Range is not null && options.IsMirrorCircuitOpen)
        {
            return null;
        }

        var admitted = options.TryBeginMirrorRequest(out var isProbe);
        if (!admitted && !requireMirror)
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
            HttpResponseMessage? mirrorResponse;
            if (requireMirror)
            {
                using var firstAttempt = CancellationTokenSource.CreateLinkedTokenSource(mirrorTimeout.Token);
                firstAttempt.CancelAfter(IsLightweightMetadataRequest(mirrorUri) ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(10));
                try
                {
                    mirrorResponse = await SendWithRedirectsAsync(mirrorRequest, firstAttempt.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is HttpRequestException or OperationCanceledException)
                {
                    mirrorResponse = null;
                }
            }
            else
            {
                mirrorResponse = await SendWithRedirectsAsync(mirrorRequest, mirrorTimeout.Token).ConfigureAwait(false);
            }

            var isMavenRequest = mirrorUri.AbsolutePath.StartsWith(BmclMavenPath, StringComparison.Ordinal);
            var nodeUri = mirrorResponse?.RequestMessage?.RequestUri ?? mirrorUri;
            if ((requireMirror && mirrorResponse is not { IsSuccessStatusCode: true }) ||
                (!nodeUri.IdnHost.Equals(mirrorUri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                 mirrorResponse is not null &&
                 (mirrorResponse.StatusCode == HttpStatusCode.Forbidden || (int)mirrorResponse.StatusCode >= 500 ||
                  (isMavenRequest && mirrorResponse.StatusCode == HttpStatusCode.NotFound))))
            {
                // Cernet can exclude the failed site and choose a node eligible for this connection.
                // For other resources, let BMCLAPI pick a node again within the same deadline.
                mirrorResponse?.Dispose();
                var retryUri = isMavenRequest
                    ? GetCernetMavenRetryUri(mirrorUri, nodeUri)
                    : mirrorUri;
                using var retryRequest = CloneRequest(originalRequest, retryUri);
                mirrorResponse = await SendWithRedirectsAsync(retryRequest, mirrorTimeout.Token).ConfigureAwait(false);
            }

            if (mirrorResponse is null)
            {
                return null;
            }

            var mirrorFinalUri = mirrorResponse.RequestMessage?.RequestUri;
            if (mirrorResponse.IsSuccessStatusCode && mirrorFinalUri is { Scheme: "https" } &&
                (!requireMirror || !IsOfficialDownloadHost(mirrorFinalUri.IdnHost)))
            {
                deferCompletion = admitted &&
                    originalRequest.Options.TryGetValue(TrackMirrorTransferOptionKey, out var trackTransfer) && trackTransfer;
                if (deferCompletion)
                {
                    originalRequest.Options.Set(FinishMirrorTransferOptionKey, success => options.FinishMirrorRequest(isProbe, success));
                }
                else if (admitted)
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
            if (admitted && !deferCompletion)
            {
                options.FinishMirrorRequest(isProbe, succeeded);
            }
        }

        return null;
    }

    private static Uri? GetStrictMirrorUri(Uri original)
    {
        if (original.Scheme != Uri.UriSchemeHttps || !original.IsDefaultPort || !string.IsNullOrEmpty(original.UserInfo))
        {
            return null;
        }

        if (original.IdnHost.Equals(BmclApiHost, StringComparison.OrdinalIgnoreCase))
        {
            return original.AbsolutePath.Length > BmclMavenPath.Length &&
                   original.AbsolutePath.StartsWith(BmclMavenPath, StringComparison.Ordinal)
                ? original
                : null;
        }

        var mirrorUri = TryRewriteToBmclApi(original);
        return mirrorUri is not null &&
               (mirrorUri.AbsolutePath.StartsWith(BmclMavenPath, StringComparison.Ordinal) || IsMojangClientMappingsUri(original))
            ? mirrorUri
            : null;
    }

    private static bool IsMojangClientMappingsUri(Uri uri)
    {
        const string prefix = "/v1/objects/";
        const string suffix = "/client.txt";
        const int hashLength = 40;
        var path = uri.AbsolutePath;
        if (uri.IdnHost is not ("piston-data.mojang.com" or "launcher.mojang.com") ||
            path.Length != prefix.Length + hashLength + suffix.Length ||
            !path.StartsWith(prefix, StringComparison.Ordinal) ||
            !path.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var character in path.AsSpan(prefix.Length, hashLength))
        {
            if (!char.IsAsciiHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static Uri GetCernetMavenRetryUri(Uri mirrorUri, Uri failedNode)
    {
        // MirrorZ site labels differ from some campus DNS labels. Unknown sites use regular selection.
        var siteLabel = failedNode.IdnHost.Split('.') is [.., var campus, "edu", "cn"]
            ? campus switch
            {
                "qlu" => "qlut",
                "cqu" or "hit" or "jcut" or "lzu" or "nju" or "nyist" or "ustc" => campus,
                _ => null
            }
            : null;
        var redirectHost = siteLabel is null ? CernetMirrorHost : $"avoid{siteLabel}.{CernetMirrorHost}";
        return new Uri($"https://{redirectHost}/bmclapi/{mirrorUri.PathAndQuery[BmclMavenPath.Length..]}");
    }

    private static bool IsOfficialDownloadHost(string host)
    {
        var dnsName = host.TrimEnd('.');
        return OfficialDownloadDomains.Any(domain => dnsName.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                                                  dnsName.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLightweightMetadataRequest(Uri uri)
    {
        var path = uri.AbsolutePath;
        return path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".sha1", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".sha512", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".md5", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/forge/minecraft/", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/neoforge/list/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(HttpRequestMessage original, CancellationToken cancellationToken)
    {
        var request = original;
        original.Options.TryGetValue(DownloadConnectionOptionKey, out var connection);
        var source = DownloadConnectionSource.Official;
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                if (connection is not null && request.RequestUri is { } uri)
                {
                    var host = uri.IdnHost;
                    if (host is BmclApiHost or McimHost or CernetMirrorHost or "neoforged.forgecdn.net" ||
                        host.EndsWith("." + CernetMirrorHost, StringComparison.OrdinalIgnoreCase))
                    {
                        source = DownloadConnectionSource.Mirror;
                    }
                    else if (IsOfficialDownloadHost(host) || host is "edge.forgecdn.net" or "mediafilez.forgecdn.net" or "cdn.modrinth.com")
                    {
                        source = DownloadConnectionSource.Official;
                    }

                    // CDN hops inherit the selected source unless they return to a known upstream host.
                    connection.SetSource(source);
                }

                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head ||
                    (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not Uri location)
                {
                    if (!response.IsSuccessStatusCode) connection?.SetSource(null);
                    response.RequestMessage ??= request;
                    return response;
                }

                var current = request.RequestUri!;
                response.Dispose();
                connection?.SetSource(null);
                if (redirects >= 5 || !Uri.TryCreate(current, location, out var target) ||
                    target.Scheme != Uri.UriSchemeHttps || !target.IsDefaultPort || target.IsLoopback ||
                    !string.IsNullOrEmpty(target.UserInfo) ||
                    (original.Options.TryGetValue(MirrorOnlyOptionKey, out var mirrorOnly) && mirrorOnly &&
                     (target.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || IsOfficialDownloadHost(target.IdnHost))) ||
                    (original.Options.TryGetValue(ExactRedirectHostsOptionKey, out var exactHosts) &&
                     !exactHosts.Contains(target.IdnHost, StringComparer.OrdinalIgnoreCase)) ||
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
        catch
        {
            connection?.SetSource(null);
            throw;
        }
        finally
        {
            if (!ReferenceEquals(request, original))
            {
                request.Dispose();
            }
        }
    }

    internal static Task<IPAddress[]> ResolvePublicHostAsync(Uri target, CancellationToken cancellationToken) =>
        ResolvePublicRedirectAsync(target, cancellationToken);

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

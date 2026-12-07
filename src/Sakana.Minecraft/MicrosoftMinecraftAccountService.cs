using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Minecraft;

/// <summary>
/// Implements Microsoft Public Client OAuth 2.0 (Authorization Code + PKCE S256 primary,
/// Device Authorization Grant fallback), Xbox Live/XSTS, and Minecraft Services account exchange.
/// Never uses or stores a client_secret.
/// </summary>
public sealed class MicrosoftMinecraftAccountService(
    HttpClient httpClient,
    IMicrosoftCredentialStore credentialStore) : IMinecraftAccountService
{
    private static readonly Uri AuthorizeEndpoint = new("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize");
    private static readonly Uri DeviceCodeEndpoint = new("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode");
    private static readonly Uri TokenEndpoint = new("https://login.microsoftonline.com/consumers/oauth2/v2.0/token");
    private static readonly Uri XboxUserEndpoint = new("https://user.auth.xboxlive.com/user/authenticate");
    private static readonly Uri XboxXstsEndpoint = new("https://xsts.auth.xboxlive.com/xsts/authorize");
    private static readonly Uri MinecraftLoginEndpoint = new("https://api.minecraftservices.com/authentication/login_with_xbox");
    private static readonly Uri MinecraftEntitlementsEndpoint = new("https://api.minecraftservices.com/entitlements/mcstore");
    private static readonly Uri MinecraftProfileEndpoint = new("https://api.minecraftservices.com/minecraft/profile");
    private static readonly Uri MinecraftSkinsEndpoint = new("https://api.minecraftservices.com/minecraft/profile/skins");
    private static readonly Uri MinecraftActiveSkinEndpoint = new("https://api.minecraftservices.com/minecraft/profile/skins/active");
    private static readonly Uri MinecraftActiveCapeEndpoint = new("https://api.minecraftservices.com/minecraft/profile/capes/active");
    private static readonly Uri MojangUsernameProfileEndpoint = new("https://api.mojang.com/users/profiles/minecraft/");
    private static readonly Uri MojangSessionProfileEndpoint = new("https://sessionserver.mojang.com/session/minecraft/profile/");
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = true
    };

    private static readonly TimeSpan AuthRequestTimeout = TimeSpan.FromSeconds(25);

    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _skinTextureCache = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedAccountSession> _sessionsByPlayerUuid = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<MinecraftAccountInfo>? _cachedAccountsSnapshot;

    // Raised while serializing credential-store access. Consumers should dispatch UI work without blocking.
    public event Action<IReadOnlyList<MinecraftAccountInfo>>? AccountsChanged;

    private sealed record CachedAccountSession(MinecraftAccountSession Session, string ClientId, DateTimeOffset ExpiresAtUtc);

    private static CancellationTokenSource CreateAuthTimeoutSource(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(AuthRequestTimeout);
        return cts;
    }

    public async Task<MinecraftAccountSession> SignInWithBrowserPkceAsync(
        string clientId,
        Action<Uri> openAuthorizationBrowser,
        CancellationToken cancellationToken = default,
        string? expectedPlayerUuid = null)
    {
        ArgumentNullException.ThrowIfNull(openAuthorizationBrowser);
        var normalizedClientId = ValidateClientId(clientId);

        var (codeVerifier, codeChallenge, state) = CreatePkceParameters();
        var ipv4Listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        TcpListener? ipv6Listener = null;
        try
        {
            ipv4Listener.Start();
            var port = ((IPEndPoint)ipv4Listener.LocalEndpoint).Port;
            try
            {
                ipv6Listener = new TcpListener(IPAddress.IPv6Loopback, port) { ExclusiveAddressUse = true };
                ipv6Listener.Start();
            }
            catch (SocketException)
            {
                ipv6Listener?.Stop();
                ipv6Listener = null;
            }

            var redirectUri = $"http://localhost:{port}";
            var authorizeUri = BuildPkceAuthorizeUri(normalizedClientId, redirectUri, codeChallenge, state);
            openAuthorizationBrowser(authorizeUri);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));
            var authCode = await WaitForLoopbackAuthCodeAsync(ipv4Listener, ipv6Listener, state, timeoutCts.Token);

            var oauth = await ExchangeAuthorizationCodeAsync(
                normalizedClientId,
                authCode,
                redirectUri,
                codeVerifier,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(oauth.RefreshToken))
            {
                throw new InvalidDataException("Microsoft did not issue a refresh token for Sakana. Check the application's offline_access configuration.");
            }

            return await FinalizeSignInAsync(normalizedClientId, oauth, cancellationToken, expectedPlayerUuid);
        }
        finally
        {
            try { ipv4Listener.Stop(); } catch { }
            try { ipv6Listener?.Stop(); } catch { }
        }
    }

    public async Task<MicrosoftDeviceCodePrompt> BeginSignInAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = ValidateClientId(clientId);
        using var reqTimeout = CreateAuthTimeoutSource(cancellationToken);
        using var response = await httpClient.PostAsync(
            DeviceCodeEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = normalizedClientId,
                ["scope"] = "XboxLive.signin offline_access"
            }),
            reqTimeout.Token);

        var payload = await ReadJsonAsync<DeviceCodeResponse>(response, "Microsoft device-code sign-in", reqTimeout.Token);
        if (string.IsNullOrWhiteSpace(payload.DeviceCode) || string.IsNullOrWhiteSpace(payload.UserCode) ||
            string.IsNullOrWhiteSpace(payload.VerificationUri))
        {
            throw new InvalidDataException("Microsoft returned an incomplete device-code challenge.");
        }

        if (!Uri.TryCreate(payload.VerificationUri, UriKind.Absolute, out var verificationUri) ||
            verificationUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(verificationUri.UserInfo))
        {
            throw new InvalidDataException("Microsoft returned an invalid device-code verification URL.");
        }

        var expiresInSeconds = Math.Clamp(payload.ExpiresIn, 60, 1800);
        return new MicrosoftDeviceCodePrompt(
            payload.DeviceCode,
            payload.UserCode,
            payload.VerificationUri,
            payload.Message ?? "Open the verification page and enter the displayed code.",
            DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds),
            Math.Clamp(payload.Interval, 1, 30));
    }

    public async Task<MinecraftAccountSession> CompleteSignInAsync(
        string clientId,
        MicrosoftDeviceCodePrompt prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var normalizedClientId = ValidateClientId(clientId);
        var oauth = await PollForOAuthTokenAsync(normalizedClientId, prompt, cancellationToken);
        if (string.IsNullOrWhiteSpace(oauth.RefreshToken))
        {
            throw new InvalidDataException("Microsoft did not issue a refresh token for Sakana. Check the application's offline_access configuration.");
        }

        return await FinalizeSignInAsync(normalizedClientId, oauth, cancellationToken);
    }

    private async Task<MinecraftAccountSession> FinalizeSignInAsync(
        string normalizedClientId,
        OAuthTokenResponse oauth,
        CancellationToken cancellationToken,
        string? expectedPlayerUuid = null)
    {
        var account = await CreateMinecraftSessionAsync(normalizedClientId, oauth.AccessToken, oauth.ExpiresIn, cancellationToken);
        if (expectedPlayerUuid is not null && !SamePlayerUuid(expectedPlayerUuid, account.Session.PlayerUuid))
        {
            throw new MinecraftAccountMismatchException();
        }

        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var credentialStoreState = await ReadCredentialStoreAsync(cancellationToken);
            var makeActive = expectedPlayerUuid is null || credentialStoreState.Accounts.Count == 0;
            UpsertCredential(credentialStoreState, normalizedClientId, oauth.RefreshToken, account.Session);
            if (makeActive) credentialStoreState.ActivePlayerUuid = account.Session.PlayerUuid;
            await SaveCredentialStoreAsync(credentialStoreState, cancellationToken);
            _sessionsByPlayerUuid[account.Session.PlayerUuid] = new CachedAccountSession(
                account.Session,
                normalizedClientId,
                DateTimeOffset.UtcNow.AddSeconds(account.ExpiresInSeconds));
        }
        finally
        {
            _sessionLock.Release();
        }

        return account.Session;
    }

    public static (string CodeVerifier, string CodeChallenge, string State) CreatePkceParameters()
    {
        var verifierBytes = RandomNumberGenerator.GetBytes(32);
        var stateBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            var verifier = Base64UrlEncode(verifierBytes);
            var challenge = ComputePkceS256Challenge(verifier);
            var state = Base64UrlEncode(stateBytes);
            return (verifier, challenge, state);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verifierBytes);
            CryptographicOperations.ZeroMemory(stateBytes);
        }
    }

    public static string ComputePkceS256Challenge(string codeVerifier)
    {
        var ascii = Encoding.ASCII.GetBytes(codeVerifier);
        var hash = SHA256.HashData(ascii);
        try
        {
            return Base64UrlEncode(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ascii);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Uri BuildPkceAuthorizeUri(string clientId, string redirectUri, string codeChallenge, string state)
    {
        var query = string.Join('&',
            $"client_id={Uri.EscapeDataString(clientId)}",
            "response_type=code",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            "response_mode=query",
            $"scope={Uri.EscapeDataString("XboxLive.signin offline_access")}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256",
            $"state={Uri.EscapeDataString(state)}",
            "prompt=select_account");
        return new Uri($"{AuthorizeEndpoint}?{query}", UriKind.Absolute);
    }

    private async Task<OAuthTokenResponse> ExchangeAuthorizationCodeAsync(
        string clientId,
        string authorizationCode,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        using var reqTimeout = CreateAuthTimeoutSource(cancellationToken);
        using var response = await httpClient.PostAsync(
            TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "authorization_code",
                ["code"] = authorizationCode,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = codeVerifier,
                ["scope"] = "XboxLive.signin offline_access"
            }),
            reqTimeout.Token);

        if (response.IsSuccessStatusCode)
        {
            var token = await ReadJsonAsync<OAuthTokenResponse>(response, "Microsoft authorization-code exchange", reqTimeout.Token);
            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new InvalidDataException("Microsoft returned an empty access token during sign-in.");
            }

            return token;
        }

        var error = await ReadOAuthErrorAsync(response, reqTimeout.Token);
        throw new MicrosoftOAuthException(error.Error ?? "oauth_error", "Microsoft 浏览器授权兑换令牌失败，请重试或改用设备代码登录。");
    }

    private static async Task<string> WaitForLoopbackAuthCodeAsync(
        TcpListener ipv4Listener,
        TcpListener? ipv6Listener,
        string expectedState,
        CancellationToken cancellationToken)
    {
        if (ipv6Listener is null)
        {
            return await ListenForLoopbackAuthCodeAsync(ipv4Listener, expectedState, cancellationToken);
        }

        using var listenersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ipv4 = ListenForLoopbackAuthCodeAsync(ipv4Listener, expectedState, listenersCts.Token);
        var ipv6 = ListenForLoopbackAuthCodeAsync(ipv6Listener, expectedState, listenersCts.Token);
        var completed = await Task.WhenAny(ipv4, ipv6);
        try
        {
            return await completed;
        }
        finally
        {
            await listenersCts.CancelAsync();
            try
            {
                await (completed == ipv4 ? ipv6 : ipv4);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or InvalidOperationException)
            {
                // The first authenticated callback determines the result.
            }
        }
    }

    private static async Task<string> ListenForLoopbackAuthCodeAsync(
        TcpListener listener,
        string expectedState,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            var outcome = await HandleLoopbackCallbackConnectionAsync(client, expectedState, cancellationToken);
            if (outcome.Ignored)
            {
                continue;
            }

            if (outcome.ErrorException is not null)
            {
                throw outcome.ErrorException;
            }

            return outcome.AuthorizationCode!;
        }
    }

    private sealed record LoopbackCallbackOutcome(bool Ignored, string? AuthorizationCode, Exception? ErrorException);

    private static async Task<LoopbackCallbackOutcome> HandleLoopbackCallbackConnectionAsync(
        TcpClient client,
        string expectedState,
        CancellationToken cancellationToken)
    {
        using var connTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        NetworkStream stream;
        try
        {
            stream = client.GetStream();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        await using var managedStream = stream;

        var buffer = new byte[16 * 1024];
        var totalRead = 0;
        var headerEnd = -1;
        try
        {
            while (totalRead < buffer.Length)
            {
                var read = await managedStream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), connTimeout.Token);
                if (read == 0) break;
                totalRead += read;
                var textSoFar = Encoding.ASCII.GetString(buffer, 0, totalRead);
                headerEnd = textSoFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0) break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Browser speculative preconnect socket sat idle until connTimeout; ignore and keep listening.
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        if (totalRead == 0)
        {
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        var requestText = Encoding.ASCII.GetString(buffer, 0, headerEnd >= 0 ? headerEnd : totalRead);
        var firstLineEnd = requestText.IndexOf("\r\n", StringComparison.Ordinal);
        var requestLine = firstLineEnd >= 0 ? requestText[..firstLineEnd] : requestText;
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await WriteLoopbackHttpResponseAsync(stream, "400 Bad Request", BuildCallbackHtml("无效的回调请求", "请关闭此标签页并在 Sakana Launcher 中重新发起登录。", isError: true), connTimeout.Token);
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        if (!string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLoopbackHttpResponseAsync(stream, "405 Method Not Allowed", BuildCallbackHtml("不支持的请求方式", "仅接受 OAuth GET 回调。", isError: true), connTimeout.Token);
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        var target = parts[1];
        var queryStart = target.IndexOf('?');
        var path = queryStart >= 0 ? target[..queryStart] : target;
        if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLoopbackHttpResponseAsync(stream, "204 No Content", string.Empty, connTimeout.Token);
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        var query = queryStart >= 0 && queryStart + 1 < target.Length ? target[(queryStart + 1)..] : string.Empty;
        var queryParams = ParseQueryString(query);

        queryParams.TryGetValue("state", out var receivedState);
        queryParams.TryGetValue("code", out var authCode);

        var expectedBytes = Encoding.UTF8.GetBytes(expectedState);
        var receivedBytes = Encoding.UTF8.GetBytes(receivedState ?? string.Empty);
        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, receivedBytes))
        {
            await WriteLoopbackHttpResponseAsync(
                stream,
                "400 Bad Request",
                BuildCallbackHtml("安全校验失败", "OAuth state 参数校验不匹配，已拒绝此请求。请继续在浏览器中完成登录。", isError: true),
                connTimeout.Token);
            return new LoopbackCallbackOutcome(Ignored: true, null, null);
        }

        if (queryParams.TryGetValue("error", out var oauthError) && !string.IsNullOrWhiteSpace(oauthError))
        {
            queryParams.TryGetValue("error_description", out var rawDesc);
            var safeDesc = SensitiveDataRedactor.Redact(rawDesc);
            if (safeDesc.Length > 200) safeDesc = safeDesc[..200] + "…";
            var isDeclined = string.Equals(oauthError, "access_denied", StringComparison.OrdinalIgnoreCase);
            oauthError = string.Concat(oauthError.Take(64).Where(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
            if (oauthError.Length == 0) oauthError = "oauth_error";
            await WriteLoopbackHttpResponseAsync(
                stream,
                "200 OK",
                BuildCallbackHtml(
                    isDeclined ? "已取消登录" : "授权未完成",
                    isDeclined ? "你已取消本次 Microsoft 账户授权，可以关闭此标签页返回 Sakana Launcher。" : "Microsoft 返回了授权错误，你可以返回 Sakana Launcher 重试或改用设备代码登录。",
                    isError: !isDeclined),
                connTimeout.Token);

            Exception ex = isDeclined
                ? new OperationCanceledException("Microsoft 账户授权已取消。")
                : new MicrosoftOAuthException(
                    oauthError,
                    string.IsNullOrWhiteSpace(safeDesc)
                        ? $"Microsoft 浏览器登录失败（{oauthError}）。若尚未配置 http://localhost 重定向 URI，可点击「改用设备代码登录」。"
                        : $"Microsoft 浏览器登录失败（{oauthError}）：{safeDesc}");
            return new LoopbackCallbackOutcome(Ignored: false, null, ex);
        }

        if (string.IsNullOrWhiteSpace(authCode))
        {
            await WriteLoopbackHttpResponseAsync(
                stream,
                "400 Bad Request",
                BuildCallbackHtml("缺少授权码", "未在回调参数中收到授权码，请返回 Sakana Launcher 重试。", isError: true),
                connTimeout.Token);
            return new LoopbackCallbackOutcome(Ignored: false, null, new InvalidDataException("Microsoft 浏览器回调中缺少授权码。"));
        }

        await WriteLoopbackHttpResponseAsync(
            stream,
            "200 OK",
            BuildCallbackHtml(
                "登录授权已完成",
                "已安全接收 Microsoft 授权响应，你现在可以关闭此标签页并返回 Sakana Launcher。",
                isError: false,
                showSuccessNote: true),
            connTimeout.Token);
        return new LoopbackCallbackOutcome(Ignored: false, authCode, null);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                result[SafeUnescape(pair.Replace('+', ' '))] = string.Empty;
            }
            else
            {
                var key = SafeUnescape(pair[..eq].Replace('+', ' '));
                var val = SafeUnescape(pair[(eq + 1)..].Replace('+', ' '));
                result[key] = val;
            }
        }

        return result;
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private const string CallbackUrlCleanScript = "try{if(location.search)history.replaceState(null,'','/auth-complete');}catch{}";
    private static readonly string CallbackScriptCspHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(CallbackUrlCleanScript)));

    private static async Task WriteLoopbackHttpResponseAsync(
        NetworkStream stream,
        string status,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(htmlBody);
        var header =
            $"HTTP/1.1 {status}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Pragma: no-cache\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            $"Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'sha256-{CallbackScriptCspHash}'\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        try
        {
            await stream.WriteAsync(headerBytes, cancellationToken);
            await stream.WriteAsync(bodyBytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
        {
            // The browser may close its tab once the launcher has received the callback.
        }
    }

    internal static string BuildCallbackHtml(string title, string description, bool isError, bool showSuccessNote = false)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeDesc = WebUtility.HtmlEncode(description);
        var badgeColor = isError ? "#c42b1c" : "#0f7b0f";
        var badgeGlyph = isError ? "!" : "✓";
        var footerNote = showSuccessNote ? """<p class="footer-note">热知识，启动器作者非常爱自己的老婆。</p>""" : string.Empty;
        return $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>{{safeTitle}} - Sakana Launcher</title>
              <script>{{CallbackUrlCleanScript}}</script>
              <style>
                body { margin: 0; font-family: "Segoe UI Variable", "Segoe UI", system-ui, sans-serif; background: #141414; color: #f5f5f5; display: flex; align-items: center; justify-content: center; min-height: 100vh; }
                .card { background: #1f1f1f; border: 1px solid #333; border-radius: 14px; padding: 32px 36px; max-width: 440px; text-align: center; box-shadow: 0 12px 32px rgba(0,0,0,.45); }
                .badge { width: 48px; height: 48px; border-radius: 50%; background: {{badgeColor}}; color: #fff; font-size: 24px; font-weight: 700; display: inline-flex; align-items: center; justify-content: center; margin-bottom: 16px; }
                h1 { margin: 0 0 10px; font-size: 20px; font-weight: 600; }
                p { margin: 0; font-size: 14px; line-height: 1.6; color: #bdbdbd; }
                .footer-note { margin-top: 22px; font-size: 12px; color: #929292; }
              </style>
            </head>
            <body>
              <div class="card">
                <div class="badge">{{badgeGlyph}}</div>
                <h1>{{safeTitle}}</h1>
                <p>{{safeDesc}}</p>
                {{footerNote}}
              </div>
            </body>
            </html>
            """;
    }

    public async Task<IReadOnlyList<MinecraftAccountInfo>> GetAccountsAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        _ = ValidateClientId(clientId);
        if (_sessionLock.CurrentCount == 0 && _cachedAccountsSnapshot is { } busySnapshot)
        {
            return busySnapshot;
        }

        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadCredentialStoreAsync(cancellationToken);
            return ToAccountInfoList(state);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task SetActiveAccountAsync(string playerUuid, CancellationToken cancellationToken = default)
    {
        var normalizedUuid = playerUuid?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedUuid))
        {
            throw new ArgumentException("Choose a verified Minecraft account.", nameof(playerUuid));
        }

        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadCredentialStoreAsync(cancellationToken);
            if (!state.Accounts.Any(account => string.Equals(account.PlayerUuid, normalizedUuid, StringComparison.OrdinalIgnoreCase)))
            {
                throw new KeyNotFoundException("The selected Minecraft account is no longer saved.");
            }

            state.ActivePlayerUuid = normalizedUuid;
            await SaveCredentialStoreAsync(state, cancellationToken);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task RemoveAccountAsync(string playerUuid, CancellationToken cancellationToken = default)
    {
        var normalizedUuid = playerUuid?.Trim() ?? string.Empty;
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadCredentialStoreAsync(cancellationToken);
            var removed = normalizedUuid.Length == 0
                ? state.Accounts.RemoveAll(account => string.IsNullOrWhiteSpace(account.PlayerUuid)) > 0
                : state.Accounts.RemoveAll(account => string.Equals(account.PlayerUuid, normalizedUuid, StringComparison.OrdinalIgnoreCase)) > 0;
            if (!removed)
            {
                throw new KeyNotFoundException("The selected Microsoft account is no longer saved.");
            }

            if (state.Accounts.Count == 0)
            {
                await ClearCredentialStoreAsync(cancellationToken);
                state.ActivePlayerUuid = null;
                _sessionsByPlayerUuid.Clear();
            }
            else if (normalizedUuid.Length == 0 || string.Equals(state.ActivePlayerUuid, normalizedUuid, StringComparison.OrdinalIgnoreCase))
            {
                state.ActivePlayerUuid = state.Accounts[0].PlayerUuid;
                await SaveCredentialStoreAsync(state, cancellationToken);
                if (normalizedUuid.Length > 0)
                {
                    _sessionsByPlayerUuid.TryRemove(normalizedUuid, out _);
                }
            }
            else
            {
                await SaveCredentialStoreAsync(state, cancellationToken);
                _sessionsByPlayerUuid.TryRemove(normalizedUuid, out _);
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public Task<MinecraftAccountSession?> GetCurrentSessionAsync(
        string clientId,
        CancellationToken cancellationToken = default) =>
        GetSessionForAccountAsync(clientId, playerUuid: null, cancellationToken: cancellationToken);

    public async Task<MinecraftAccountSession?> GetSessionForAccountAsync(
        string clientId,
        string? playerUuid,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = ValidateClientId(clientId);
        var normalizedPlayerUuid = string.IsNullOrWhiteSpace(playerUuid) ? null : playerUuid.Trim();
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadCredentialStoreAsync(cancellationToken);
            var savedCredential = normalizedPlayerUuid is null
                ? FindActiveCredential(state)
                : state.Accounts.FirstOrDefault(account =>
                    string.Equals(account.PlayerUuid, normalizedPlayerUuid, StringComparison.OrdinalIgnoreCase) ||
                    SamePlayerUuid(account.PlayerUuid, normalizedPlayerUuid));
            if (savedCredential is null)
            {
                if (normalizedPlayerUuid is not null)
                {
                    _sessionsByPlayerUuid.TryRemove(normalizedPlayerUuid, out _);
                    throw new MinecraftAccountRequiredException(
                        "The Microsoft account selected for this instance is no longer saved. Sign in again or choose another account in the launch settings.",
                        normalizedPlayerUuid);
                }

                _sessionsByPlayerUuid.Clear();
                return null;
            }

            if (!string.IsNullOrWhiteSpace(savedCredential.PlayerUuid) &&
                _sessionsByPlayerUuid.TryGetValue(savedCredential.PlayerUuid, out var cachedSession) &&
                string.Equals(cachedSession.ClientId, normalizedClientId, StringComparison.OrdinalIgnoreCase) &&
                cachedSession.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
            {
                return cachedSession.Session;
            }

            if (!string.Equals(savedCredential.ClientId, normalizedClientId, StringComparison.OrdinalIgnoreCase))
            {
                throw new MinecraftAccountRequiredException(
                    "The configured Microsoft client ID changed. Sign in again with the current ID.", normalizedPlayerUuid);
            }

            OAuthTokenResponse oauth;
            try
            {
                oauth = await RefreshOAuthTokenAsync(normalizedClientId, savedCredential.RefreshToken, cancellationToken);
            }
            catch (MicrosoftOAuthException exception) when (exception.Error == "invalid_grant")
            {
                var removedAccountWasActive = string.Equals(
                    state.ActivePlayerUuid,
                    savedCredential.PlayerUuid,
                    StringComparison.OrdinalIgnoreCase);
                state.Accounts.Remove(savedCredential);
                if (!string.IsNullOrWhiteSpace(savedCredential.PlayerUuid))
                {
                    _sessionsByPlayerUuid.TryRemove(savedCredential.PlayerUuid, out _);
                }

                if (state.Accounts.Count == 0)
                {
                    await ClearCredentialStoreAsync(cancellationToken);
                }
                else if (removedAccountWasActive)
                {
                    state.ActivePlayerUuid = state.Accounts[0].PlayerUuid;
                    await SaveCredentialStoreAsync(state, cancellationToken);
                }
                else
                {
                    await SaveCredentialStoreAsync(state, cancellationToken);
                }
                return null;
            }

            var rotatedRefreshToken = string.IsNullOrWhiteSpace(oauth.RefreshToken)
                ? savedCredential.RefreshToken
                : oauth.RefreshToken;
            // Persist the rotated OAuth refresh token IMMEDIATELY before downstream Xbox/Minecraft calls
            // so a transient failure never leaves the stale invalidated refresh token on disk.
            if (!string.Equals(rotatedRefreshToken, savedCredential.RefreshToken, StringComparison.Ordinal))
            {
                var idx = state.Accounts.FindIndex(a => string.Equals(a.PlayerUuid, savedCredential.PlayerUuid, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    state.Accounts[idx] = savedCredential with { RefreshToken = rotatedRefreshToken };
                    await SaveCredentialStoreAsync(state, CancellationToken.None);
                }
            }

            var account = await CreateMinecraftSessionAsync(normalizedClientId, oauth.AccessToken, oauth.ExpiresIn, cancellationToken);
            UpsertCredential(state, normalizedClientId, rotatedRefreshToken, account.Session);
            if (normalizedPlayerUuid is null)
            {
                state.ActivePlayerUuid = account.Session.PlayerUuid;
            }
            await SaveCredentialStoreAsync(state, cancellationToken);
            _sessionsByPlayerUuid[account.Session.PlayerUuid] = new CachedAccountSession(
                account.Session,
                normalizedClientId,
                DateTimeOffset.UtcNow.AddSeconds(account.ExpiresInSeconds));
            return account.Session;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            var state = await ReadCredentialStoreAsync(cancellationToken);
            var activeCredential = FindActiveCredential(state);
            if (activeCredential is not null)
            {
                state.Accounts.Remove(activeCredential);
                if (!string.IsNullOrWhiteSpace(activeCredential.PlayerUuid))
                {
                    _sessionsByPlayerUuid.TryRemove(activeCredential.PlayerUuid, out _);
                }
            }

            if (state.Accounts.Count == 0)
            {
                await ClearCredentialStoreAsync(cancellationToken);
                state.ActivePlayerUuid = null;
                _sessionsByPlayerUuid.Clear();
            }
            else
            {
                state.ActivePlayerUuid = state.Accounts[0].PlayerUuid;
                await SaveCredentialStoreAsync(state, cancellationToken);
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<OAuthTokenResponse> PollForOAuthTokenAsync(
        string clientId,
        MicrosoftDeviceCodePrompt prompt,
        CancellationToken cancellationToken)
    {
        var deadline = prompt.ExpiresAtUtc;
        var interval = prompt.PollingIntervalSeconds;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken);
            using var reqTimeout = CreateAuthTimeoutSource(cancellationToken);
            using var response = await httpClient.PostAsync(
                TokenEndpoint,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = clientId,
                    ["device_code"] = prompt.DeviceCode
                }),
                reqTimeout.Token);

            if (response.IsSuccessStatusCode)
            {
                return await ReadJsonAsync<OAuthTokenResponse>(response, "Microsoft token exchange", reqTimeout.Token);
            }

            var oauthError = await ReadOAuthErrorAsync(response, reqTimeout.Token);
            switch (oauthError.Error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval = Math.Min(interval + 5, 60);
                    continue;
                case "authorization_declined":
                    throw new InvalidOperationException("Microsoft account sign-in was declined.");
                case "expired_token":
                case "bad_verification_code":
                    throw new InvalidOperationException("The Microsoft sign-in code expired. Start sign-in again.");
                default:
                    throw new MicrosoftOAuthException(oauthError.Error ?? "oauth_error", "Microsoft account sign-in could not be completed.");
            }
        }

        throw new TimeoutException("The Microsoft sign-in code expired. Start sign-in again.");
    }

    private async Task<OAuthTokenResponse> RefreshOAuthTokenAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        using var reqTimeout = CreateAuthTimeoutSource(cancellationToken);
        using var response = await httpClient.PostAsync(
            TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = "XboxLive.signin offline_access"
            }),
            reqTimeout.Token);

        if (response.IsSuccessStatusCode)
        {
            var token = await ReadJsonAsync<OAuthTokenResponse>(response, "Microsoft token refresh", reqTimeout.Token);
            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new InvalidDataException("Microsoft returned an empty access token during refresh.");
            }

            return token;
        }

        var error = await ReadOAuthErrorAsync(response, reqTimeout.Token);
        throw new MicrosoftOAuthException(error.Error ?? "oauth_error", "Microsoft account access needs to be renewed.");
    }

    private async Task<(MinecraftAccountSession Session, int ExpiresInSeconds)> CreateMinecraftSessionAsync(
        string clientId,
        string microsoftAccessToken,
        int microsoftExpiresInSeconds,
        CancellationToken cancellationToken)
    {
        var xboxUser = await PostJsonAsync<XboxTokenResponse>(XboxUserEndpoint, new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = $"d={microsoftAccessToken}"
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        }, "Xbox Live authentication", cancellationToken);

        var xsts = await PostJsonAsync<XboxTokenResponse>(XboxXstsEndpoint, new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xboxUser.Token }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        }, "Xbox XSTS authorization", cancellationToken);

        var claims = xsts.DisplayClaims?.Xui?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(claims?.UserHash))
        {
            throw new InvalidDataException("Xbox XSTS did not return a user identity claim.");
        }

        var minecraftToken = await PostJsonAsync<MinecraftTokenResponse>(MinecraftLoginEndpoint, new
        {
            identityToken = $"XBL3.0 x={claims.UserHash};{xsts.Token}",
            ensureLegacyEnabled = true
        }, "Minecraft Services account exchange", cancellationToken);

        var hasEntitlement = false;
        try
        {
            using var entTimeout = CreateAuthTimeoutSource(cancellationToken);
            using var entitlementRequest = new HttpRequestMessage(HttpMethod.Get, MinecraftEntitlementsEndpoint);
            entitlementRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", minecraftToken.AccessToken);
            using var entitlementResponse = await httpClient.SendAsync(entitlementRequest, entTimeout.Token);
            if (entitlementResponse.IsSuccessStatusCode)
            {
                var entitlements = await ReadJsonAsync<MinecraftEntitlementsResponse>(entitlementResponse, "Minecraft ownership check", entTimeout.Token);
                hasEntitlement = entitlements.Items?.Any(item => item.Name is "game_minecraft" or "product_minecraft") == true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // PC Game Pass accounts may return empty entitlements; verify via /minecraft/profile below.
        }

        using var profTimeout = CreateAuthTimeoutSource(cancellationToken);
        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileEndpoint);
        profileRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", minecraftToken.AccessToken);
        using var profileResponse = await httpClient.SendAsync(profileRequest, profTimeout.Token);
        if (profileResponse.StatusCode == HttpStatusCode.NotFound && !hasEntitlement)
        {
            throw new InvalidOperationException("This Microsoft account does not have a Minecraft Java Edition entitlement.");
        }

        var profile = await ReadJsonAsync<MinecraftProfileResponse>(profileResponse, "Minecraft profile lookup", profTimeout.Token);
        if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new InvalidDataException("Minecraft Services returned an incomplete player profile.");
        }

        var activeSkin = profile.Skins?.FirstOrDefault(skin =>
            string.Equals(skin.State, "ACTIVE", StringComparison.OrdinalIgnoreCase));
        var skinTextureUrl = TryGetOfficialSkinTextureUrl(activeSkin?.Url);
        var skinVariant = activeSkin?.Variant;
        if (skinTextureUrl is null)
        {
            var sessionSkin = await TryGetSkinFromSessionProfileAsync(profile.Id, cancellationToken);
            skinTextureUrl = sessionSkin.TextureUrl;
            skinVariant ??= sessionSkin.Variant;
        }

        var capes = ExtractCapes(profile);
        var session = new MinecraftAccountSession(
            profile.Name,
            profile.Id,
            minecraftToken.AccessToken,
            clientId,
            "msa",
            claims.XboxId,
            userPropertiesJson: "{}",
            skinTextureUrl: skinTextureUrl,
            skinVariant: skinVariant,
            capes: capes);
        return (session, Math.Min(minecraftToken.ExpiresIn, microsoftExpiresInSeconds));
    }

    public async Task<byte[]?> DownloadSkinTextureAsync(string textureUrl, CancellationToken cancellationToken = default)
    {
        var safeUrl = TryGetOfficialSkinTextureUrl(textureUrl);
        if (safeUrl is null)
        {
            return null;
        }

        if (_skinTextureCache.TryGetValue(safeUrl, out var cached))
        {
            return cached;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, safeUrl);
            request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, ["textures.minecraft.net"]);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is > 2 * 1024 * 1024)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var memory = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                if (memory.Length + read > 2 * 1024 * 1024)
                {
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            var bytes = memory.ToArray();
            if (bytes.Length == 0)
            {
                return null;
            }

            if (_skinTextureCache.Count >= 16)
            {
                _skinTextureCache.Clear();
            }

            _skinTextureCache[safeUrl] = bytes;
            return bytes;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    public async Task<MinecraftAccountSession> UploadSkinAsync(
        string clientId,
        string? playerUuid,
        string pngFilePath,
        bool isSlim,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pngFilePath);
        var fullPath = Path.GetFullPath(pngFilePath.Trim());
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("找不到所选的皮肤 PNG 文件。", fullPath);
        }

        if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Sakana refused to read a redirected skin file.");
        }

        if (fileInfo.Length is <= 0 or > 1024 * 1024)
        {
            throw new InvalidDataException("皮肤 PNG 文件超过 1 MB 限制。");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        ValidateMinecraftSkinPng(bytes);

        var session = await GetSessionForAccountAsync(clientId, playerUuid, cancellationToken)
            ?? throw new InvalidOperationException("请先登录 Microsoft 账户后再上传皮肤。");

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(isSlim ? "slim" : "classic"), "variant");
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        content.Add(fileContent, "file", Path.GetFileName(fullPath));

        using var request = new HttpRequestMessage(HttpMethod.Post, MinecraftSkinsEndpoint) { Content = content };
        using var response = await SendMinecraftProfileRequestAsync(request, session, cancellationToken);
        var updatedProfile = await ReadJsonAsync<MinecraftProfileResponse>(response, "Minecraft 皮肤上传", cancellationToken);
        return await UpdateSessionFromProfileAsync(session, updatedProfile, cancellationToken);
    }

    public async Task<MinecraftAccountSession> ResetSkinAsync(
        string clientId,
        string? playerUuid,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionForAccountAsync(clientId, playerUuid, cancellationToken)
            ?? throw new InvalidOperationException("请先登录 Microsoft 账户后再重设皮肤。");

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, MinecraftActiveSkinEndpoint);
        using var deleteResponse = await SendMinecraftProfileRequestAsync(deleteRequest, session, cancellationToken);
        if (!deleteResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(await FormatSanitizedApiErrorAsync(deleteResponse, "重设默认皮肤", cancellationToken));
        }

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileEndpoint);
        using var profileResponse = await SendMinecraftProfileRequestAsync(profileRequest, session, cancellationToken);
        var updatedProfile = await ReadJsonAsync<MinecraftProfileResponse>(profileResponse, "刷新 Minecraft 资料", cancellationToken);
        return await UpdateSessionFromProfileAsync(session, updatedProfile, cancellationToken);
    }

    public async Task<FetchedSkinTexture> FetchSkinFromUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var trimmed = username?.Trim() ?? string.Empty;
        if (trimmed.Length is < 1 or > 16 || !trimmed.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
        {
            throw new ArgumentException("请输入有效的 Minecraft 正版用户名（1-16 个字母、数字或下划线）。", nameof(username));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var lookupResponse = await httpClient.GetAsync(
            new Uri(MojangUsernameProfileEndpoint, Uri.EscapeDataString(trimmed)),
            timeout.Token);
        if (lookupResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
        {
            throw new KeyNotFoundException($"找不到名为“{trimmed}”的 Minecraft 正版玩家。");
        }

        var lookup = await ReadJsonAsync<MojangUsernameLookupResponse>(lookupResponse, "查询玩家皮肤", timeout.Token);
        if (string.IsNullOrWhiteSpace(lookup.Id))
        {
            throw new KeyNotFoundException($"找不到名为“{trimmed}”的 Minecraft 正版玩家。");
        }

        var (textureUrl, variant) = await TryGetSkinFromSessionProfileAsync(lookup.Id, timeout.Token);
        if (string.IsNullOrWhiteSpace(textureUrl))
        {
            throw new InvalidOperationException($"玩家“{lookup.Name ?? trimmed}”当前使用默认皮肤，或暂时无法从 Mojang 获取皮肤纹理。");
        }

        var bytes = await DownloadSkinTextureAsync(textureUrl, timeout.Token)
            ?? throw new InvalidOperationException("下载该玩家的皮肤纹理失败，请检查网络后重试。");
        ValidateMinecraftSkinPng(bytes);
        var isSlim = string.Equals(variant, "SLIM", StringComparison.OrdinalIgnoreCase);
        return new FetchedSkinTexture(bytes, isSlim, string.IsNullOrWhiteSpace(lookup.Name) ? trimmed : lookup.Name);
    }

    public async Task<byte[]> DownloadExternalSkinPngAsync(string url, CancellationToken cancellationToken = default)
    {
        var trimmed = url?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.IsLoopback ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("请输入有效的 HTTPS 皮肤图片链接（PNG，64×64 或 64×32）。", nameof(url));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await SakanaNetworkHandler.ResolvePublicHostAsync(uri, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"下载皮肤图片失败（HTTP {(int)response.StatusCode}）。");
        }

        if (response.Content.Headers.ContentLength is > 1024 * 1024)
        {
            throw new InvalidDataException("皮肤 PNG 文件超过 1 MB 限制。");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) break;
            if (memory.Length + read > 1024 * 1024)
            {
                throw new InvalidDataException("皮肤 PNG 文件超过 1 MB 限制。");
            }
            memory.Write(buffer, 0, read);
        }

        var bytes = memory.ToArray();
        ValidateMinecraftSkinPng(bytes);
        return bytes;
    }

    public async Task<MinecraftAccountSession> SetActiveCapeAsync(
        string clientId,
        string? playerUuid,
        string? capeId,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionForAccountAsync(clientId, playerUuid, cancellationToken)
            ?? throw new InvalidOperationException("请先登录 Microsoft 账户后再设置披风。");

        if (string.IsNullOrWhiteSpace(capeId))
        {
            using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, MinecraftActiveCapeEndpoint);
            using var deleteResponse = await SendMinecraftProfileRequestAsync(deleteRequest, session, cancellationToken);
            if (!deleteResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(await FormatSanitizedApiErrorAsync(deleteResponse, "隐藏披风", cancellationToken));
            }
        }
        else
        {
            using var putRequest = new HttpRequestMessage(HttpMethod.Put, MinecraftActiveCapeEndpoint)
            {
                Content = JsonContent.Create(new { capeId = capeId.Trim() }, options: ApiJsonOptions)
            };
            using var putResponse = await SendMinecraftProfileRequestAsync(putRequest, session, cancellationToken);
            if (!putResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(await FormatSanitizedApiErrorAsync(putResponse, "切换披风", cancellationToken));
            }
        }

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileEndpoint);
        using var profileResponse = await SendMinecraftProfileRequestAsync(profileRequest, session, cancellationToken);
        var updatedProfile = await ReadJsonAsync<MinecraftProfileResponse>(profileResponse, "刷新 Minecraft 资料", cancellationToken);
        return await UpdateSessionFromProfileAsync(session, updatedProfile, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendMinecraftProfileRequestAsync(
        HttpRequestMessage request,
        MinecraftAccountSession session,
        CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var timeout = CreateAuthTimeoutSource(cancellationToken);
        var response = await httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Unauthorized &&
            _sessionsByPlayerUuid.TryGetValue(session.PlayerUuid, out var cached) &&
            string.Equals(cached.Session.AccessToken, session.AccessToken, StringComparison.Ordinal))
        {
            _sessionsByPlayerUuid.TryRemove(new KeyValuePair<string, CachedAccountSession>(session.PlayerUuid, cached));
        }

        return response;
    }

    private async Task<MinecraftAccountSession> UpdateSessionFromProfileAsync(
        MinecraftAccountSession current,
        MinecraftProfileResponse profile,
        CancellationToken cancellationToken)
    {
        var activeSkin = profile.Skins?.FirstOrDefault(skin =>
            string.Equals(skin.State, "ACTIVE", StringComparison.OrdinalIgnoreCase));
        var skinTextureUrl = profile.Skins is not null
            ? TryGetOfficialSkinTextureUrl(activeSkin?.Url)
            : current.SkinTextureUrl;
        var skinVariant = activeSkin?.Variant ?? current.SkinVariant;
        var capes = ExtractCapes(profile);

        var updated = new MinecraftAccountSession(
            string.IsNullOrWhiteSpace(profile.Name) ? current.PlayerName : profile.Name,
            string.IsNullOrWhiteSpace(profile.Id) ? current.PlayerUuid : profile.Id,
            current.AccessToken,
            current.ClientId,
            current.UserType,
            current.Xuid,
            current.UserPropertiesJson,
            current.IsDemoUser,
            current.LegacySessionId,
            skinTextureUrl,
            skinVariant,
            capes);

        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            if (_sessionsByPlayerUuid.TryGetValue(updated.PlayerUuid, out var existing) &&
                string.Equals(existing.Session.AccessToken, current.AccessToken, StringComparison.Ordinal))
            {
                _sessionsByPlayerUuid[updated.PlayerUuid] = existing with { Session = updated };
            }
        }
        finally
        {
            _sessionLock.Release();
        }

        if (skinTextureUrl is not null)
        {
            _skinTextureCache.TryRemove(skinTextureUrl, out _);
        }

        return updated;
    }

    private static IReadOnlyList<MinecraftCapeInfo> ExtractCapes(MinecraftProfileResponse profile)
    {
        if (profile.Capes is null || profile.Capes.Count == 0)
        {
            return Array.Empty<MinecraftCapeInfo>();
        }

        return profile.Capes
            .Where(cape => !string.IsNullOrWhiteSpace(cape.Id))
            .Select(cape => new MinecraftCapeInfo(
                cape.Id!,
                string.IsNullOrWhiteSpace(cape.Alias) ? cape.Id! : cape.Alias!,
                TryGetOfficialSkinTextureUrl(cape.Url),
                string.Equals(cape.State, "ACTIVE", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private static void ValidateMinecraftSkinPng(byte[] bytes)
    {
        if (bytes.Length < 24 || bytes.Length > 1024 * 1024)
        {
            throw new InvalidDataException("皮肤 PNG 文件大小无效（不能超过 1 MB）。");
        }

        ReadOnlySpan<byte> pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!bytes.AsSpan(0, 8).SequenceEqual(pngHeader))
        {
            throw new InvalidDataException("所选文件不是有效的 PNG 图片。");
        }

        var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width != 64 || (height != 64 && height != 32))
        {
            throw new InvalidDataException($"Minecraft 官方皮肤要求尺寸为 64×64 或 64×32 像素（当前为 {width}×{height}）。");
        }
    }

    private async Task<(string? TextureUrl, string? Variant)> TryGetSkinFromSessionProfileAsync(
        string playerUuid,
        CancellationToken cancellationToken)
    {
        var normalizedUuid = playerUuid.Replace("-", string.Empty, StringComparison.Ordinal);
        if (normalizedUuid.Length != 32 || !normalizedUuid.All(Uri.IsHexDigit))
        {
            return (null, null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await httpClient.GetAsync(
                new Uri(MojangSessionProfileEndpoint, normalizedUuid),
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null);
            }

            var profileJson = await response.Content.ReadAsStringAsync(timeout.Token);
            var sessionProfile = JsonSerializer.Deserialize<MojangSessionProfileResponse>(profileJson, ApiJsonOptions);
            var encodedTextures = sessionProfile?.Properties?.FirstOrDefault(property =>
                string.Equals(property.Name, "textures", StringComparison.OrdinalIgnoreCase))?.Value;
            if (string.IsNullOrWhiteSpace(encodedTextures))
            {
                return (null, null);
            }

            var textureJson = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encodedTextures));
            var texturePayload = JsonSerializer.Deserialize<MojangTexturePayload>(textureJson, ApiJsonOptions);
            var skin = texturePayload?.Textures?.Skin;
            var textureUrl = TryGetOfficialSkinTextureUrl(skin?.Url);
            if (textureUrl is null)
            {
                return (null, null);
            }

            var variant = string.Equals(skin?.Metadata?.Model, "slim", StringComparison.OrdinalIgnoreCase)
                ? "SLIM"
                : "CLASSIC";
            return (textureUrl, variant);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
        catch (HttpRequestException)
        {
            return (null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }

    private static string? TryGetOfficialSkinTextureUrl(string? rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !uri.IsDefaultPort ||
            !string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Minecraft profile APIs commonly return the texture host over HTTP.
        // Keep the host allowlist and upgrade it before exposing the URL to the UI.
        return new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = -1
        }.Uri.AbsoluteUri;
    }

    private async Task<T> PostJsonAsync<T>(Uri endpoint, object body, string operation, CancellationToken cancellationToken)
    {
        using var reqTimeout = CreateAuthTimeoutSource(cancellationToken);
        using var response = await httpClient.PostAsync(endpoint, JsonContent.Create(body, options: ApiJsonOptions), reqTimeout.Token);
        return await ReadJsonAsync<T>(response, operation, reqTimeout.Token);
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var apiError = TryDeserialize<ApiErrorResponse>(content);
            if (response.StatusCode == HttpStatusCode.Forbidden &&
                operation.Contains("Minecraft Services", StringComparison.OrdinalIgnoreCase))
            {
                throw new MinecraftClientIdNotAuthorizedException();
            }

            if (operation.Contains("XSTS", StringComparison.OrdinalIgnoreCase) &&
                TryTranslateXstsError(content) is { } xstsFriendlyMessage)
            {
                throw new InvalidOperationException(xstsFriendlyMessage);
            }

            var detail = SanitizeErrorDetail(apiError?.ErrorMessage ?? apiError?.Message);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                ? $"{operation} failed with HTTP {(int)response.StatusCode}."
                : $"{operation} failed: {detail}");
        }

        return JsonSerializer.Deserialize<T>(content, ApiJsonOptions)
            ?? throw new InvalidDataException($"{operation} returned an empty response.");
    }

    private static string? TryTranslateXstsError(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("XErr", out var xerrEl) &&
                xerrEl.TryGetInt64(out var xerr))
            {
                return xerr switch
                {
                    2148916233 => "此 Microsoft 账户尚未创建 Xbox 档案。请先登录 xbox.com 创建 Xbox 玩家档案后再重试。",
                    2148916235 => "当前账户所在地区暂不支持 Xbox Live 服务。",
                    2148916236 or 2148916237 => "此 Microsoft 账户需要在 Xbox 官网完成成人年龄验证后才能登录。",
                    2148916238 => "此账户为未成年人账户，需要由家长将其加入 Microsoft 家庭组并允许 Xbox/Minecraft 访问。",
                    _ => null
                };
            }
        }
        catch
        {
        }

        return null;
    }

    private static async Task<string> FormatSanitizedApiErrorAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        try
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var apiError = TryDeserialize<ApiErrorResponse>(content);
            var detail = SanitizeErrorDetail(apiError?.ErrorMessage ?? apiError?.Message);
            return string.IsNullOrWhiteSpace(detail)
                ? $"{operation}失败（HTTP {statusCode}）。"
                : $"{operation}失败（HTTP {statusCode}）：{detail}";
        }
        catch
        {
            return $"{operation}失败（HTTP {statusCode}）。";
        }
    }

    private static string? SanitizeErrorDetail(string? rawDetail)
    {
        if (string.IsNullOrWhiteSpace(rawDetail))
        {
            return null;
        }

        var redacted = SensitiveDataRedactor.Redact(rawDetail).Trim();
        return redacted.Length > 240 ? redacted[..240] + "…" : redacted;
    }

    private static async Task<OAuthErrorResponse> ReadOAuthErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return TryDeserialize<OAuthErrorResponse>(content) ?? new OAuthErrorResponse("oauth_error", null);
    }

    private async Task<SavedMicrosoftCredentialStore> ReadCredentialStoreAsync(CancellationToken cancellationToken)
    {
        string? value;
        try
        {
            value = await credentialStore.ReadAsync(cancellationToken);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Data directory moved across machines/Windows profiles: clear unreadable DPAPI blob so user can re-sign in cleanly.
            try { await ClearCredentialStoreAsync(cancellationToken); } catch { }
            return new SavedMicrosoftCredentialStore();
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            PublishAccountsSnapshot([]);
            return new SavedMicrosoftCredentialStore();
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("accounts", out _))
            {
                var parsed = JsonSerializer.Deserialize<SavedMicrosoftCredentialStore>(value, ApiJsonOptions)
                    ?? new SavedMicrosoftCredentialStore();
                PublishAccountsSnapshot(ToAccountInfoList(parsed));
                return parsed;
            }
        }
        catch (JsonException)
        {
            try { await ClearCredentialStoreAsync(cancellationToken); } catch { }
            return new SavedMicrosoftCredentialStore();
        }

        var legacyCredential = TryDeserialize<SavedMicrosoftCredential>(value);
        if (legacyCredential is null)
        {
            try { await ClearCredentialStoreAsync(cancellationToken); } catch { }
            return new SavedMicrosoftCredentialStore();
        }

        var migrated = new SavedMicrosoftCredentialStore();
        migrated.Accounts.Add(legacyCredential);
        migrated.ActivePlayerUuid = legacyCredential.PlayerUuid;
        PublishAccountsSnapshot(ToAccountInfoList(migrated));
        return migrated;
    }

    private async Task SaveCredentialStoreAsync(SavedMicrosoftCredentialStore state, CancellationToken cancellationToken)
    {
        await credentialStore.WriteAsync(JsonSerializer.Serialize(state, ApiJsonOptions), cancellationToken);
        PublishAccountsSnapshot(ToAccountInfoList(state));
    }

    private async Task ClearCredentialStoreAsync(CancellationToken cancellationToken)
    {
        await credentialStore.ClearAsync(cancellationToken);
        PublishAccountsSnapshot([]);
    }

    private void PublishAccountsSnapshot(IReadOnlyList<MinecraftAccountInfo> accounts)
    {
        var previous = _cachedAccountsSnapshot;
        _cachedAccountsSnapshot = accounts;
        if (previous is not null && !previous.SequenceEqual(accounts))
        {
            AccountsChanged?.Invoke(accounts);
        }
    }

    private static IReadOnlyList<MinecraftAccountInfo> ToAccountInfoList(SavedMicrosoftCredentialStore state)
    {
        var activeCredential = FindActiveCredential(state);
        return state.Accounts
            .Select(account => new MinecraftAccountInfo(
                string.IsNullOrWhiteSpace(account.PlayerName) ? "待验证的账户" : account.PlayerName,
                account.PlayerUuid ?? string.Empty,
                ReferenceEquals(account, activeCredential),
                string.IsNullOrWhiteSpace(account.PlayerUuid) || string.IsNullOrWhiteSpace(account.PlayerName)))
            .ToArray();
    }

    private static SavedMicrosoftCredential? FindActiveCredential(SavedMicrosoftCredentialStore state)
    {
        if (state.Accounts.Count == 0)
        {
            return null;
        }

        return state.Accounts.FirstOrDefault(account =>
                   !string.IsNullOrWhiteSpace(state.ActivePlayerUuid) &&
                   string.Equals(account.PlayerUuid, state.ActivePlayerUuid, StringComparison.OrdinalIgnoreCase))
               ?? state.Accounts[0];
    }

    private static bool SamePlayerUuid(string? first, string? second) =>
        Guid.TryParse(first, out var left) && Guid.TryParse(second, out var right) && left == right;

    private static void UpsertCredential(
        SavedMicrosoftCredentialStore state,
        string clientId,
        string refreshToken,
        MinecraftAccountSession session)
    {
        var updated = new SavedMicrosoftCredential(clientId, refreshToken, session.PlayerUuid, session.PlayerName);
        var existingIndex = state.Accounts.FindIndex(account =>
            string.Equals(account.PlayerUuid, session.PlayerUuid, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            state.Accounts[existingIndex] = updated;
        }
        else
        {
            state.Accounts.Add(updated);
        }
    }

    private static T? TryDeserialize<T>(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content, ApiJsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string ValidateClientId(string clientId)
    {
        if (!Guid.TryParse(clientId?.Trim(), out var parsed))
        {
            throw new ArgumentException("Enter Sakana's Microsoft application (client) ID in Settings first.", nameof(clientId));
        }

        return parsed.ToString("D");
    }

    private sealed class SavedMicrosoftCredentialStore
    {
        [JsonPropertyName("accounts")]
        public List<SavedMicrosoftCredential> Accounts { get; set; } = [];

        [JsonPropertyName("activePlayerUuid")]
        public string? ActivePlayerUuid { get; set; }
    }

    private sealed record SavedMicrosoftCredential(
        [property: JsonPropertyName("clientId")] string ClientId,
        [property: JsonPropertyName("refreshToken")] string RefreshToken,
        [property: JsonPropertyName("playerUuid")] string? PlayerUuid = null,
        [property: JsonPropertyName("playerName")] string? PlayerName = null)
    {
        public override string ToString() => "SavedMicrosoftCredential(RefreshToken=[redacted])";
    }

    private sealed record DeviceCodeResponse(
        [property: JsonPropertyName("device_code")] string DeviceCode,
        [property: JsonPropertyName("user_code")] string UserCode,
        [property: JsonPropertyName("verification_uri")] string VerificationUri,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("interval")] int Interval);

    private sealed record OAuthTokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn)
    {
        public override string ToString() => "OAuthTokenResponse(Tokens=[redacted])";
    }

    private sealed record OAuthErrorResponse(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? Description);

    private sealed record XboxTokenResponse(
        [property: JsonPropertyName("Token")] string Token,
        [property: JsonPropertyName("DisplayClaims")] XboxDisplayClaims? DisplayClaims)
    {
        public override string ToString() => "XboxTokenResponse(Token=[redacted])";
    }

    private sealed record XboxDisplayClaims(
        [property: JsonPropertyName("xui")] IReadOnlyList<XboxUserClaim>? Xui);

    private sealed record XboxUserClaim(
        [property: JsonPropertyName("uhs")] string? UserHash,
        [property: JsonPropertyName("xid")] string? XboxId);

    private sealed record MinecraftTokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn)
    {
        public override string ToString() => "MinecraftTokenResponse(AccessToken=[redacted])";
    }

    private sealed record MinecraftEntitlementsResponse(
        [property: JsonPropertyName("items")] IReadOnlyList<MinecraftEntitlement>? Items);

    private sealed record MinecraftEntitlement(
        [property: JsonPropertyName("name")] string? Name);

    private sealed record MinecraftProfileResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("skins")] IReadOnlyList<MinecraftProfileSkin>? Skins,
        [property: JsonPropertyName("capes")] IReadOnlyList<MinecraftProfileCape>? Capes = null);

    private sealed record MinecraftProfileSkin(
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("variant")] string? Variant);

    private sealed record MinecraftProfileCape(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("alias")] string? Alias);

    private sealed record MojangSessionProfileResponse(
        [property: JsonPropertyName("properties")] IReadOnlyList<MojangProfileProperty>? Properties);

    private sealed record MojangUsernameLookupResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record MojangProfileProperty(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("value")] string? Value);

    private sealed record MojangTexturePayload(
        [property: JsonPropertyName("textures")] MojangTextureCollection? Textures);

    private sealed record MojangTextureCollection(
        [property: JsonPropertyName("SKIN")] MojangSkinTexture? Skin);

    private sealed record MojangSkinTexture(
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("metadata")] MojangSkinMetadata? Metadata);

    private sealed record MojangSkinMetadata(
        [property: JsonPropertyName("model")] string? Model);

    private sealed record ApiErrorResponse(
        [property: JsonPropertyName("errorMessage")] string? ErrorMessage,
        [property: JsonPropertyName("message")] string? Message);

    private sealed class MicrosoftOAuthException(string error, string message) : InvalidOperationException(message)
    {
        public string Error { get; } = error;
    }
}

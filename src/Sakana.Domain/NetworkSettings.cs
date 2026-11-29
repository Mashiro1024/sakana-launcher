namespace Sakana.Domain;

public enum DownloadSourcePreference
{
    Official = 0,
    BmclApi = 1,
    Auto = 2
}

public sealed record DownloadSourceProbeResult(
    DownloadSourcePreference RecommendedSource,
    int? OfficialLatencyMs,
    int? BmclApiLatencyMs);

public sealed record ProxyCredentials(string Username, string Password)
{
    public override string ToString() => $"ProxyCredentials(Username={Username}, Password=[redacted])";
}

public sealed record ProxyCredentialStatus(bool HasCredentials, string Username);

public enum ProxyMode
{
    System = 0,
    None = 1,
    Socks5 = 2,
    Http = 3
}

public sealed record ProxyUiState(ProxyMode Mode, string Host, int Port);

public static class ProxyAddressHelper
{
    public const string DirectProxySentinel = "none";

    public static (string SanitizedAddress, ProxyCredentials? EmbeddedCredentials) SplitAndSanitize(string? rawProxyAddress)
    {
        var trimmed = rawProxyAddress?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return (string.Empty, null);
        }

        if (string.Equals(trimmed, DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
        {
            return (DirectProxySentinel, null);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5" or "socks4" or "socks4a") ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("代理地址格式无效，请使用如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080，留空则跟随系统代理。", nameof(rawProxyAddress));
        }

        ProxyCredentials? embedded = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var sep = uri.UserInfo.IndexOf(':');
            var user = sep >= 0 ? Uri.UnescapeDataString(uri.UserInfo[..sep]) : Uri.UnescapeDataString(uri.UserInfo);
            var pass = sep >= 0 ? Uri.UnescapeDataString(uri.UserInfo[(sep + 1)..]) : string.Empty;
            if (!string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(pass))
            {
                embedded = new ProxyCredentials(user, pass);
            }
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty
        };
        var sanitized = builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped).TrimEnd('/');
        return (sanitized, embedded);
    }

    public static ProxyUiState ParseUiState(string? proxyAddress)
    {
        var trimmed = proxyAddress?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new ProxyUiState(ProxyMode.System, string.Empty, 7890);
        }

        if (string.Equals(trimmed, DirectProxySentinel, StringComparison.OrdinalIgnoreCase))
        {
            return new ProxyUiState(ProxyMode.None, string.Empty, 7890);
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.HostNameType == UriHostNameType.IPv6
                ? uri.Host.Trim('[', ']')
                : uri.Host;
            var isSocks = uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase);
            var port = uri.Port is >= 1 and <= 65535 ? uri.Port : (isSocks ? 1080 : 7890);
            return new ProxyUiState(isSocks ? ProxyMode.Socks5 : ProxyMode.Http, host, port);
        }

        return new ProxyUiState(ProxyMode.System, string.Empty, 7890);
    }

    public static string BuildAddress(ProxyMode mode, string? host, int port)
    {
        if (mode == ProxyMode.System)
        {
            return string.Empty;
        }

        if (mode == ProxyMode.None)
        {
            return DirectProxySentinel;
        }

        var cleanedHost = (host ?? string.Empty).Trim();
        if (cleanedHost.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(cleanedHost, UriKind.Absolute, out var pasted))
        {
            cleanedHost = pasted.Host.Trim('[', ']');
        }

        if (string.IsNullOrWhiteSpace(cleanedHost) ||
            cleanedHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            cleanedHost.Contains('/') || cleanedHost.Contains('\\') || cleanedHost.Contains('@'))
        {
            throw new ArgumentException("请输入有效的代理服务器地址（例如 127.0.0.1 或 proxy.example.com）。", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "代理端口必须在 1 到 65535 之间。");
        }

        var scheme = mode == ProxyMode.Socks5 ? "socks5" : "http";
        var formattedHost = cleanedHost.Contains(':') && !cleanedHost.StartsWith('[')
            ? $"[{cleanedHost}]"
            : cleanedHost;
        var candidate = $"{scheme}://{formattedHost}:{port}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out _))
        {
            throw new ArgumentException("代理服务器地址或端口格式无效。", nameof(host));
        }

        return candidate;
    }
}

public sealed class NetworkRuntimeOptions
{
    public const int MirrorCircuitFailureThreshold = 4;
    public static readonly TimeSpan MirrorCircuitCooldown = TimeSpan.FromMinutes(3);

    private volatile DownloadSourcePreference _downloadSource = DownloadSourcePreference.Auto;
    private volatile string _proxyAddress = string.Empty;
    private volatile string _proxyUsername = string.Empty;
    private volatile string _proxyPassword = string.Empty;
    private int _resolvedAutoSource = -1;
    private long _lastAutoProbeTicks;
    private int _lastOfficialLatencyMs = -1;
    private int _lastBmclApiLatencyMs = -1;
    private readonly object _mirrorCircuitSync = new();
    private int _consecutiveMirrorFailures;
    private long _mirrorCircuitOpenUntilTick;
    private bool _mirrorProbeInProgress;

    public bool IsMirrorCircuitOpen
    {
        get
        {
            lock (_mirrorCircuitSync)
            {
                return _mirrorProbeInProgress || Environment.TickCount64 < _mirrorCircuitOpenUntilTick;
            }
        }
    }

    public int ConsecutiveMirrorFailures
    {
        get
        {
            lock (_mirrorCircuitSync)
            {
                return _consecutiveMirrorFailures;
            }
        }
    }

    public bool TryBeginMirrorRequest(out bool isProbe)
    {
        lock (_mirrorCircuitSync)
        {
            isProbe = false;
            if (_mirrorCircuitOpenUntilTick == 0)
            {
                return true;
            }

            if (_mirrorProbeInProgress || Environment.TickCount64 < _mirrorCircuitOpenUntilTick)
            {
                return false;
            }

            _mirrorProbeInProgress = isProbe = true;
            return true;
        }
    }

    public void FinishMirrorRequest(bool isProbe, bool? succeeded)
    {
        lock (_mirrorCircuitSync)
        {
            if (isProbe)
            {
                _mirrorProbeInProgress = false;
            }
            else if (_mirrorCircuitOpenUntilTick != 0)
            {
                // Requests admitted before the circuit opened cannot change its state.
                return;
            }

            if (succeeded == true)
            {
                ResetMirrorCircuitBreaker();
            }
            else if (succeeded == false)
            {
                RecordMirrorFailure();
            }
        }
    }

    public void RecordMirrorSuccess() => ResetMirrorCircuitBreaker();

    public bool RecordMirrorFailure(TimeSpan? customCooldown = null)
    {
        lock (_mirrorCircuitSync)
        {
            if (_consecutiveMirrorFailures < MirrorCircuitFailureThreshold)
            {
                _consecutiveMirrorFailures++;
            }

            if (_consecutiveMirrorFailures < MirrorCircuitFailureThreshold)
            {
                return false;
            }

            var cooldownMs = (long)Math.Max(100, (customCooldown ?? MirrorCircuitCooldown).TotalMilliseconds);
            _mirrorCircuitOpenUntilTick = Environment.TickCount64 + cooldownMs;
            return true;
        }
    }

    public void ResetMirrorCircuitBreaker()
    {
        lock (_mirrorCircuitSync)
        {
            _consecutiveMirrorFailures = 0;
            _mirrorCircuitOpenUntilTick = 0;
            _mirrorProbeInProgress = false;
        }
    }

    public DownloadSourcePreference DownloadSource
    {
        get => _downloadSource;
        set
        {
            _downloadSource = value;
            if (value != DownloadSourcePreference.Auto)
            {
                ResetAutoProbeCache();
            }
        }
    }

    public string ProxyAddress
    {
        get => _proxyAddress;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (!string.Equals(_proxyAddress, normalized, StringComparison.Ordinal))
            {
                _proxyAddress = normalized;
                ResetAutoProbeCache();
            }
        }
    }

    public string ProxyUsername
    {
        get => _proxyUsername;
        set => _proxyUsername = value?.Trim() ?? string.Empty;
    }

    public string ProxyPassword
    {
        get => _proxyPassword;
        set => _proxyPassword = value ?? string.Empty;
    }

    public void SetProxyCredentials(ProxyCredentials? credentials)
    {
        _proxyUsername = credentials?.Username ?? string.Empty;
        _proxyPassword = credentials?.Password ?? string.Empty;
    }

    public override string ToString() =>
        $"NetworkRuntimeOptions(Source={_downloadSource}, Proxy={SensitiveDataRedactor.Redact(_proxyAddress)}, HasProxyAuth={!string.IsNullOrEmpty(_proxyUsername) || !string.IsNullOrEmpty(_proxyPassword)})";

    public DownloadSourcePreference? ResolvedAutoSource
    {
        get
        {
            var raw = Volatile.Read(ref _resolvedAutoSource);
            return raw >= 0 ? (DownloadSourcePreference)raw : null;
        }
        set
        {
            Volatile.Write(ref _resolvedAutoSource, value.HasValue ? (int)value.Value : -1);
            Interlocked.Exchange(ref _lastAutoProbeTicks, value.HasValue ? DateTimeOffset.UtcNow.UtcTicks : 0);
        }
    }

    public bool IsAutoProbeFresh(TimeSpan ttl)
    {
        var ticks = Interlocked.Read(ref _lastAutoProbeTicks);
        if (ticks <= 0 || Volatile.Read(ref _resolvedAutoSource) < 0)
        {
            return false;
        }

        return DateTimeOffset.UtcNow - new DateTimeOffset(ticks, TimeSpan.Zero) < ttl;
    }

    public int? LastOfficialLatencyMs
    {
        get
        {
            var v = Volatile.Read(ref _lastOfficialLatencyMs);
            return v >= 0 ? v : null;
        }
        set => Volatile.Write(ref _lastOfficialLatencyMs, value ?? -1);
    }

    public int? LastBmclApiLatencyMs
    {
        get
        {
            var v = Volatile.Read(ref _lastBmclApiLatencyMs);
            return v >= 0 ? v : null;
        }
        set => Volatile.Write(ref _lastBmclApiLatencyMs, value ?? -1);
    }

    public void ResetAutoProbeCache()
    {
        Volatile.Write(ref _resolvedAutoSource, -1);
        Interlocked.Exchange(ref _lastAutoProbeTicks, 0);
        Volatile.Write(ref _lastOfficialLatencyMs, -1);
        Volatile.Write(ref _lastBmclApiLatencyMs, -1);
        ResetMirrorCircuitBreaker();
    }
}

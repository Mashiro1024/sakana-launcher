using System.Text.RegularExpressions;

namespace Sakana.Domain;

/// <summary>
/// Centralized defense-in-depth redactor for logs, exception messages, and captured process/hook output.
/// Ensures OAuth tokens, JWTs, Xbox/Minecraft bearer credentials, and proxy passwords never hit disk logs.
/// </summary>
public static partial class SensitiveDataRedactor
{
    private const string Redacted = "[redacted]";

    // Bearer / Basic <token>
    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex BearerTokenRegex();

    // XBL3.0 x=<uhs>;<token>
    [GeneratedRegex(@"(?i)XBL3\.0\s+x=[^;\s""']+;[^\s""',}]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex XblHeaderRegex();

    // RpsTicket d=<token>
    [GeneratedRegex(@"(?i)(RpsTicket[""']?\s*[:=]\s*[""']?d=)[^""'\s,}]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex RpsTicketRegex();

    // Compact JWT or JWE with a JSON header. A direct-encryption JWE can have an empty second segment.
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]+\.(?:[A-Za-z0-9_-]*\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)(?![A-Za-z0-9_.-])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)(""(?:(?:access|refresh|id)_?token|token|device_code|code_verifier|client_secret|password|authorization|x-api-key|identityToken)""\s*:\s*"")(?:\\.|[^""\\])*("")", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"(?i)((?:\b(?:access_token|refresh_token|id_token|device_code|code_verifier|client_secret|password)|(?:^|[?&])code)=)[^&\s""']+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)(-D(?:https?\.proxyPassword|socksProxyPassword|java\.net\.socks\.password)=)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\s""']+)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex ProxyPasswordRegex();

    [GeneratedRegex(@"(?i)(""(-D(?:https?\.proxyPassword|socksProxyPassword|java\.net\.socks\.password))=)(?:\\.|[^""\\])*("")", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex QuotedProxyPasswordRegex();

    // Proxy or HTTP(S)/SOCKS URI embedded credentials: scheme://[user]:pass@host
    [GeneratedRegex(@"(?i)\b((?:https?|socks4a?|socks5)://)([^/\s:@]*):([^/\s@]+)@", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex ProxyUriCredentialsRegex();

    // Minecraft CLI token flags
    [GeneratedRegex(@"(?i)(--(?:accessToken|session)(?:\s+|=))(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\s""']+)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex MinecraftCliTokenRegex();

    public static string Redact(string? input, IReadOnlyList<string>? extraSensitiveValues = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        var result = input;
        if (extraSensitiveValues is { Count: > 0 })
        {
            foreach (var secret in extraSensitiveValues)
            {
                if (!string.IsNullOrEmpty(secret))
                {
                    result = result.Replace(secret, Redacted, StringComparison.Ordinal);
                }
            }
        }

        result = ReplaceSecret(JsonSecretRegex(), result, $"$1{Redacted}$2");
        result = ReplaceSecret(MinecraftCliTokenRegex(), result, $"$1{Redacted}");
        result = ReplaceSecret(QuotedProxyPasswordRegex(), result, $"$1{Redacted}$3");
        result = ReplaceSecret(ProxyPasswordRegex(), result, $"$1{Redacted}");
        result = ReplaceSecret(QuerySecretRegex(), result, $"$1{Redacted}");
        result = ReplaceSecret(ProxyUriCredentialsRegex(), result, $"$1{Redacted}@");
        result = ReplaceSecret(BearerTokenRegex(), result, $"$1 {Redacted}");
        result = ReplaceSecret(XblHeaderRegex(), result, $"XBL3.0 x={Redacted};{Redacted}");
        result = ReplaceSecret(RpsTicketRegex(), result, $"$1{Redacted}");
        result = ReplaceSecret(JwtRegex(), result, "[redacted-jwt]");
        return result;
    }

    private static string ReplaceSecret(Regex regex, string input, string replacement)
    {
        try
        {
            return regex.Replace(input, replacement);
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed for input that could not be checked for secrets.
            return Redacted;
        }
    }
}

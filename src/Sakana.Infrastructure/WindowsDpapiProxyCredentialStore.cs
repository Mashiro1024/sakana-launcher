using System.Text.Json;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Infrastructure;

/// <summary>
/// Stores optional HTTP/SOCKS proxy authentication credentials encrypted via WindowsSecureVault
/// (Windows Credential Manager KEK + DPAPI CurrentUser + owner-only NTFS ACLs) so proxy passwords
/// are never stored in plaintext inside SQLite.
/// </summary>
public sealed class WindowsDpapiProxyCredentialStore : IProxyCredentialStore
{
    private readonly WindowsSecureVault _vault;

    public WindowsDpapiProxyCredentialStore(
        string dataDirectory,
        string? credentialManagerTarget = WindowsSecureVault.DefaultCredentialManagerTarget)
    {
        var credentialDirectory = Path.Combine(dataDirectory, "credentials");
        _vault = new WindowsSecureVault(
            credentialDirectory,
            "proxy-auth.bin",
            "Sakana Launcher proxy credential",
            credentialManagerTarget);
    }

    public async Task<ProxyCredentials?> ReadAsync(CancellationToken cancellationToken = default)
    {
        string? raw;
        try
        {
            raw = await _vault.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            try { await _vault.ClearAsync(cancellationToken).ConfigureAwait(false); } catch { }
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<StoredProxyCredentials>(raw);
            if (payload is null || (string.IsNullOrEmpty(payload.Username) && string.IsNullOrEmpty(payload.Password)))
            {
                return null;
            }

            return new ProxyCredentials(payload.Username ?? string.Empty, payload.Password ?? string.Empty);
        }
        catch (JsonException)
        {
            try { await _vault.ClearAsync(cancellationToken).ConfigureAwait(false); } catch { }
            return null;
        }
    }

    public async Task WriteAsync(ProxyCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.Username) && string.IsNullOrEmpty(credentials.Password))
        {
            await _vault.ClearAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var json = JsonSerializer.Serialize(new StoredProxyCredentials(credentials.Username.Trim(), credentials.Password));
        await _vault.WriteAsync(json, cancellationToken).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        _vault.ClearAsync(cancellationToken);

    private sealed record StoredProxyCredentials(string Username, string Password);
}

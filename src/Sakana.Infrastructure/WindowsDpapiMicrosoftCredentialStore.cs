using Sakana.Application;

namespace Sakana.Infrastructure;

/// <summary>
/// Stores Microsoft OAuth refresh credentials encrypted for the current Windows user
/// via Windows Credential Manager vault KEK + DPAPI + owner-only NTFS ACLs.
/// </summary>
public sealed class WindowsDpapiMicrosoftCredentialStore : IMicrosoftCredentialStore
{
    private readonly WindowsSecureVault _vault;

    public WindowsDpapiMicrosoftCredentialStore(
        string dataDirectory,
        string? credentialManagerTarget = WindowsSecureVault.DefaultCredentialManagerTarget)
    {
        var credentialDirectory = Path.Combine(dataDirectory, "credentials");
        _vault = new WindowsSecureVault(
            credentialDirectory,
            "microsoft-auth.bin",
            "Sakana Launcher Microsoft credential",
            credentialManagerTarget);
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
        _vault.ReadAsync(cancellationToken);

    public Task WriteAsync(string value, CancellationToken cancellationToken = default) =>
        _vault.WriteAsync(value, cancellationToken);

    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        _vault.ClearAsync(cancellationToken);
}

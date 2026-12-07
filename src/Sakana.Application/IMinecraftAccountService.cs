using Sakana.Domain;

namespace Sakana.Application;

public interface IMinecraftAccountService
{
    // A bound sign-in must match the requested player and preserve any existing default account.
    Task<MinecraftAccountSession> SignInWithBrowserPkceAsync(
        string clientId,
        Action<Uri> openAuthorizationBrowser,
        CancellationToken cancellationToken = default,
        string? expectedPlayerUuid = null);
    Task<MicrosoftDeviceCodePrompt> BeginSignInAsync(string clientId, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession> CompleteSignInAsync(string clientId, MicrosoftDeviceCodePrompt prompt, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftAccountInfo>> GetAccountsAsync(string clientId, CancellationToken cancellationToken = default);
    Task SetActiveAccountAsync(string playerUuid, CancellationToken cancellationToken = default);
    Task RemoveAccountAsync(string playerUuid, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession?> GetCurrentSessionAsync(string clientId, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession?> GetSessionForAccountAsync(string clientId, string? playerUuid, CancellationToken cancellationToken = default);
    Task<byte[]?> DownloadSkinTextureAsync(string textureUrl, CancellationToken cancellationToken = default);
    Task<FetchedSkinTexture> FetchSkinFromUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadExternalSkinPngAsync(string url, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession> UploadSkinAsync(string clientId, string? playerUuid, string pngFilePath, bool isSlim, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession> ResetSkinAsync(string clientId, string? playerUuid, CancellationToken cancellationToken = default);
    Task<MinecraftAccountSession> SetActiveCapeAsync(string clientId, string? playerUuid, string? capeId, CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

public interface IMicrosoftCredentialStore
{
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);
    Task WriteAsync(string value, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IProxyCredentialStore
{
    Task<ProxyCredentials?> ReadAsync(CancellationToken cancellationToken = default);
    Task WriteAsync(ProxyCredentials credentials, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

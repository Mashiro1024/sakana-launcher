using Velopack;
using Velopack.Sources;

namespace Sakana.App.Services;

/// <summary>
/// Wraps Velopack's <see cref="UpdateManager"/> for Sakana's GitHub Releases feed.
/// Safely degrades to a no-op when running from Debug builds, MSIX, or non-Velopack folders.
/// </summary>
public static class AppUpdateService
{
    public const string RepositoryUrl = "https://github.com/Mashiro1024/sakana-launcher";

    public static UpdateManager CreateManager() =>
        new(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));

    public static bool IsManagedByVelopack
    {
        get
        {
            try
            {
                return CreateManager().IsInstalled;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool IsPortable
    {
        get
        {
            try
            {
                var mgr = CreateManager();
                return mgr.IsInstalled && mgr.IsPortable;
            }
            catch
            {
                return false;
            }
        }
    }

    public static async Task<(UpdateManager Manager, UpdateInfo? Update)?> TryCheckForUpdatesAsync()
    {
        try
        {
            var mgr = CreateManager();
            if (!mgr.IsInstalled)
            {
                return null;
            }

            var update = await mgr.CheckForUpdatesAsync();
            return (mgr, update);
        }
        catch
        {
            return null;
        }
    }

    public static async Task DownloadAndRestartAsync(
        UpdateManager manager,
        UpdateInfo update,
        Action<int>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        await manager.DownloadUpdatesAsync(update, progress: onProgress, cancelToken: cancellationToken);
        manager.ApplyUpdatesAndRestart(update.TargetFullRelease);
    }
}

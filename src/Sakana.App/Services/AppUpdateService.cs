using Sakana.Domain;
using Sakana.Minecraft;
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
        new(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false, downloader: new SakanaVelopackFileDownloader()));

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
        if (App.CurrentApp.LauncherService.IsDataDirectoryInUse)
        {
            throw new InvalidOperationException("当前有游戏、下载或实例操作正在运行，请等待完成后再应用更新。");
        }

        await manager.DownloadUpdatesAsync(update, progress: onProgress, cancelToken: cancellationToken);
        await App.CurrentApp.LauncherService.RunDataDirectoryChangeAsync(async () =>
        {
            // A managed Java runtime now lives under the install root too. Do not let the
            // updater stop a running game or interrupt a download that is still writing here.
            cancellationToken.ThrowIfCancellationRequested();
            await App.CurrentApp.ScheduleUpdateAndCloseAsync(() => manager.WaitExitThenApplyUpdates(
                update.TargetFullRelease, silent: false, restart: true));
        });
    }

    /// <summary>
    /// Routes Velopack GitHub API and asset downloads through Sakana's configured proxy,
    /// encrypted proxy credentials, direct-mode bypass, and TLS settings.
    /// </summary>
    private sealed class SakanaVelopackFileDownloader : IFileDownloader
    {
        public async Task DownloadFile(
            string url,
            string targetFile,
            Action<int> progress,
            IDictionary<string, string>? headers = null,
            double timeout = 30,
            CancellationToken cancelToken = default)
        {
            using var client = CreateClient(timeout);
            using var request = CreateRequest(url, headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancelToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength;
            var parentDir = Path.GetDirectoryName(Path.GetFullPath(targetFile));
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var tempFile = $"{targetFile}.{Guid.NewGuid():N}.part";
            try
            {
                await using (var source = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false))
                await using (var destination = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long written = 0;
                    var lastPct = -1;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancelToken).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancelToken).ConfigureAwait(false);
                        written += read;
                        if (totalBytes is > 0)
                        {
                            var pct = (int)Math.Clamp(written * 100L / totalBytes.Value, 0, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                progress?.Invoke(pct);
                            }
                        }
                    }
                }

                File.Move(tempFile, targetFile, overwrite: true);
                progress?.Invoke(100);
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch (IOException) { }
                }
            }
        }

        public async Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        {
            using var client = CreateClient(timeout);
            using var request = CreateRequest(url, headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        public async Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        {
            using var client = CreateClient(timeout);
            using var request = CreateRequest(url, headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        private static HttpClient CreateClient(double timeoutMinutes)
        {
            var options = App.CurrentApp?.NetworkRuntimeOptions ?? new NetworkRuntimeOptions();
            var client = SakanaNetworkHandler.CreateHttpClient(options);
            if (double.IsFinite(timeoutMinutes) && timeoutMinutes > 0)
            {
                client.Timeout = TimeSpan.FromMinutes(Math.Clamp(timeoutMinutes, 0.1, 60));
            }

            return client;
        }

        private static HttpRequestMessage CreateRequest(string url, IDictionary<string, string>? headers)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Refusing non-HTTPS update URL: {url}");
            }

            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
            if (headers is not null)
            {
                foreach (var (key, value) in headers)
                {
                    if (!string.IsNullOrWhiteSpace(key) && value is not null)
                    {
                        request.Headers.TryAddWithoutValidation(key, value);
                    }
                }
            }

            return request;
        }
    }
}

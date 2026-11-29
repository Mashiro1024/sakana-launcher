using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sakana.Application;
using Sakana.Domain;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Sakana.App.Services;

public sealed class PlayerAvatarCacheService(IMinecraftAccountService accountService, string dataDirectory)
{
    private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromHours(6);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string>? AvatarUpdated;

    public async Task<ImageSource?> GetAvatarImageAsync(
        string playerUuid,
        string playerName,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playerUuid))
        {
            return null;
        }

        var sanitizedId = SanitizeUuid(playerUuid);
        var cachePath = Path.Combine(dataDirectory, "cache", "avatars", $"{sanitizedId}.png");

        if (!forceRefresh && File.Exists(cachePath))
        {
            try
            {
                var info = new FileInfo(cachePath);
                if (info.Length > 0)
                {
                    var cachedImage = await LoadBitmapFromFileAsync(cachePath);
                    if (DateTime.UtcNow - info.LastWriteTimeUtc > DiskCacheTtl)
                    {
                        _ = RefreshAvatarDiskCacheAsync(playerUuid, playerName, cachePath, CancellationToken.None);
                    }

                    return cachedImage;
                }
            }
            catch
            {
            }
        }

        var refreshed = await RefreshAvatarDiskCacheAsync(playerUuid, playerName, cachePath, cancellationToken);
        if (refreshed && File.Exists(cachePath))
        {
            try
            {
                return await LoadBitmapFromFileAsync(cachePath);
            }
            catch
            {
            }
        }

        return null;
    }

    public void Invalidate(string playerUuid)
    {
        if (string.IsNullOrWhiteSpace(playerUuid)) return;
        var cachePath = Path.Combine(dataDirectory, "cache", "avatars", $"{SanitizeUuid(playerUuid)}.png");
        try
        {
            if (File.Exists(cachePath))
            {
                File.Delete(cachePath);
            }
        }
        catch
        {
        }

        AvatarUpdated?.Invoke(playerUuid);
    }

    private async Task<bool> RefreshAvatarDiskCacheAsync(
        string playerUuid,
        string playerName,
        string cachePath,
        CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(playerUuid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            byte[]? skinPngBytes = null;
            try
            {
                var session = await accountService.GetSessionForAccountAsync(
                    LauncherSettings.MicrosoftOAuthClientId,
                    playerUuid,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(session?.SkinTextureUrl))
                {
                    skinPngBytes = await accountService.DownloadSkinTextureAsync(session.SkinTextureUrl, cancellationToken);
                }
            }
            catch
            {
            }

            if ((skinPngBytes is null || skinPngBytes.Length == 0) && !string.IsNullOrWhiteSpace(playerName))
            {
                try
                {
                    var fetched = await accountService.FetchSkinFromUsernameAsync(playerName, cancellationToken);
                    skinPngBytes = fetched.PngBytes;
                }
                catch
                {
                }
            }

            if (skinPngBytes is null || skinPngBytes.Length == 0)
            {
                return false;
            }

            var texture = await DecodeStraightBgraAsync(skinPngBytes);
            if (texture is null)
            {
                return false;
            }

            const int avatarSize = 64;
            var avatarBgra = MinecraftSkin3DRenderer.RenderAvatarHeadBgra(texture.Value, avatarSize);
            var avatarPng = await EncodeBgraToPngAsync(avatarBgra, avatarSize, avatarSize);

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tmpPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tmpPath, avatarPng, cancellationToken);
            File.Move(tmpPath, cachePath, overwrite: true);
            AvatarUpdated?.Invoke(playerUuid);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<MinecraftSkin3DRenderer.TextureBuffer?> DecodeStraightBgraAsync(byte[] pngBytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(pngBytes.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var bytes = pixelData.DetachPixelData();
        var buffer = new MinecraftSkin3DRenderer.TextureBuffer(bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
        return buffer.IsValid ? buffer : null;
    }

    private static async Task<byte[]> EncodeBgraToPngAsync(byte[] bgraPixels, uint width, uint height)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            width,
            height,
            96,
            96,
            bgraPixels);
        await encoder.FlushAsync();

        var size = (int)stream.Size;
        var result = new byte[size];
        stream.Seek(0);
        await stream.ReadAsync(result.AsBuffer(), (uint)size, InputStreamOptions.None);
        return result;
    }

    private static async Task<BitmapImage> LoadBitmapFromFileAsync(string filePath)
    {
        var bytes = await File.ReadAllBytesAsync(filePath);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private static string SanitizeUuid(string uuid) =>
        new(uuid.Where(char.IsLetterOrDigit).ToArray());
}

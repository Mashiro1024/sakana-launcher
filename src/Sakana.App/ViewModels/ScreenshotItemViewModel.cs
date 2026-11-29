using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace Sakana.App.ViewModels;

public sealed class ScreenshotItemViewModel : ViewModelBase
{
    private string _path;
    private string _fileName;
    private BitmapImage? _imageSource;

    public ScreenshotItemViewModel(string path, Guid profileId, string instanceName, bool showInstanceName)
    {
        _path = path;
        ProfileId = profileId;
        InstanceName = instanceName;
        ShowInstanceName = showInstanceName;
        _fileName = System.IO.Path.GetFileName(path);
        CapturedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToLocalTime();
    }

    public string Path => _path;
    public Guid ProfileId { get; }
    public string InstanceName { get; }
    public bool ShowInstanceName { get; }
    public string FileName => _fileName;
    public DateTimeOffset CapturedAt { get; }

    public BitmapImage? ImageSource
    {
        get => _imageSource;
        private set
        {
            if (ReferenceEquals(_imageSource, value)) return;
            _imageSource = value;
            OnPropertyChanged();
        }
    }

    public string CapturedAtLabel => ShowInstanceName
        ? $"{InstanceName} · {CapturedAt:yyyy/MM/dd HH:mm}"
        : CapturedAt.ToString("yyyy/MM/dd HH:mm");

    public async Task LoadThumbnailAsync()
    {
        ImageSource = await LoadBitmapFromBytesAsync(_path, decodePixelWidth: 420);
    }

    public void UpdateRenamedPath(string newPath)
    {
        _path = newPath;
        _fileName = System.IO.Path.GetFileName(newPath);
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(FileName));
    }

    public static async Task<BitmapImage> LoadBitmapFromBytesAsync(string filePath, int decodePixelWidth = 0)
    {
        var bytes = await File.ReadAllBytesAsync(filePath);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var bitmap = new BitmapImage();
        if (decodePixelWidth > 0)
        {
            bitmap.DecodePixelWidth = decodePixelWidth;
        }

        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}

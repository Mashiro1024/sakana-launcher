using System.Runtime.InteropServices;

namespace Sakana.App.Services;

internal static class InteractionSounds
{
    private const uint AsyncFileWithoutFallback = 0x00020003; // SND_FILENAME | SND_ASYNC | SND_NODEFAULT
    private static bool _isEnabled;

    public static bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;

            _isEnabled = value;
            if (!value) PlaySound(null, IntPtr.Zero, 0);
        }
    }

    public static void PlayNavigation(bool backward) => Play(backward ? "back.wav" : "forward.wav");

    public static void PlayFolder() => Play("folder.wav");

    private static void Play(string fileName)
    {
        if (!IsEnabled) return;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", fileName);
        // Windows plays these short cues in the launcher's audio session without blocking the UI.
        PlaySound(path, IntPtr.Zero, AsyncFileWithoutFallback);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);
}

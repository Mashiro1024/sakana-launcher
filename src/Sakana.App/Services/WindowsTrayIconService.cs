using System.Runtime.InteropServices;

namespace Sakana.App.Services;

/// <summary>
/// Lightweight, zero-dependency native Win32 system tray icon backed by Shell_NotifyIconW
/// and comctl32 SetWindowSubclass for safe WinUI 3 window integration.
/// </summary>
public sealed class WindowsTrayIconService : IDisposable
{
    private const uint WmAppTrayCallback = 0x8000 + 0x101; // WM_APP + 257
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmNull = 0x0000;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdRestore = 1001;
    private const uint CmdHideToTray = 1004;
    private const uint CmdQuickLaunch = 1002;
    private const uint CmdExit = 1003;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private static readonly nuint SubclassId = 0x5A4B4E01;

    private readonly IntPtr _hwnd;
    private readonly SubclassProcDelegate _subclassProc;
    private readonly uint _wmTaskbarCreated;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _subclassInstalled;
    private bool _isVisible;
    private bool _disposed;
    private string _tooltip = "Sakana Launcher";

    public WindowsTrayIconService(IntPtr hwnd, string? iconPath)
    {
        _hwnd = hwnd;
        _subclassProc = WindowSubclassProc;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        LoadTrayIcon(iconPath);
        if (_hwnd != IntPtr.Zero)
        {
            _subclassInstalled = SetWindowSubclass(_hwnd, _subclassProc, SubclassId, 0);
        }
    }

    public string? QuickLaunchLabel { get; set; }

    public Func<bool>? IsWindowHiddenInTray { get; set; }

    public bool IsVisible => _isVisible;

    public event Action? RestoreRequested;
    public event Action? HideToTrayRequested;
    public event Action? QuickLaunchRequested;
    public event Action? ExitRequested;

    public void Show(string? tooltip = null)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            _tooltip = TruncateTooltip(tooltip);
        }

        var data = CreateNotifyData();
        if (_isVisible)
        {
            Shell_NotifyIconW(NimModify, ref data);
        }
        else if (Shell_NotifyIconW(NimAdd, ref data))
        {
            _isVisible = true;
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || string.IsNullOrWhiteSpace(tooltip)) return;
        _tooltip = TruncateTooltip(tooltip);
        if (_isVisible)
        {
            var data = CreateNotifyData();
            Shell_NotifyIconW(NimModify, ref data);
        }
    }

    public void Hide()
    {
        if (_disposed || !_isVisible || _hwnd == IntPtr.Zero) return;
        var data = CreateNotifyData();
        Shell_NotifyIconW(NimDelete, ref data);
        _isVisible = false;
    }

    public void BringWindowToForeground()
    {
        if (_hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(_hwnd);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_isVisible && _hwnd != IntPtr.Zero)
            {
                var data = CreateNotifyData();
                Shell_NotifyIconW(NimDelete, ref data);
                _isVisible = false;
            }

            if (_subclassInstalled && _hwnd != IntPtr.Zero)
            {
                RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
                _subclassInstalled = false;
            }

            if (_ownsIcon && _hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
            }
        }
        catch
        {
        }
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (_wmTaskbarCreated != 0 && uMsg == _wmTaskbarCreated)
        {
            if (!_disposed && _isVisible)
            {
                var data = CreateNotifyData();
                Shell_NotifyIconW(NimAdd, ref data);
            }
            return IntPtr.Zero;
        }

        if (uMsg == WmAppTrayCallback)
        {
            var mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseEvent is WmLButtonUp or WmLButtonDblClk)
            {
                RestoreRequested?.Invoke();
            }
            else if (mouseEvent == WmRButtonUp)
            {
                ShowContextMenu();
            }

            return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_hwnd == IntPtr.Zero) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            var hidden = IsWindowHiddenInTray?.Invoke() ?? false;
            AppendMenuW(menu, MfString, CmdRestore, AppLanguageService.T("打开 Sakana Launcher"));
            SetMenuDefaultItem(menu, CmdRestore, 0);
            if (!hidden)
            {
                AppendMenuW(menu, MfString, CmdHideToTray, AppLanguageService.T("隐藏到系统托盘"));
            }
            if (!string.IsNullOrWhiteSpace(QuickLaunchLabel))
            {
                var label = QuickLaunchLabel.Replace("&", "&&", StringComparison.Ordinal);
                AppendMenuW(menu, MfString, CmdQuickLaunch, AppLanguageService.Format("快速启动：{0}", label));
            }

            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdExit, AppLanguageService.T("退出 Sakana"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, 0, 0);

            if (cmd == CmdRestore)
            {
                RestoreRequested?.Invoke();
            }
            else if (cmd == CmdHideToTray)
            {
                HideToTrayRequested?.Invoke();
            }
            else if (cmd == CmdQuickLaunch)
            {
                QuickLaunchRequested?.Invoke();
            }
            else if (cmd == CmdExit)
            {
                ExitRequested?.Invoke();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void LoadTrayIcon(string? iconPath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            var cx = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
            var cy = Math.Max(16, GetSystemMetrics(SmCySmIcon));
            var loaded = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
            if (loaded == IntPtr.Zero)
            {
                loaded = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LrLoadFromFile | LrDefaultSize);
            }
            if (loaded != IntPtr.Zero)
            {
                _hIcon = loaded;
                _ownsIcon = true;
                return;
            }
        }

        _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
        _ownsIcon = false;
    }

    private NOTIFYICONDATAW CreateNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmAppTrayCallback,
        hIcon = _hIcon,
        szTip = _tooltip
    };

    private static string TruncateTooltip(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}

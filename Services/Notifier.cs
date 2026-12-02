using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Bilbo.Services;

/// <summary>
/// "Done" messages while Bilbo is in the background: a Windows notification (through a tray icon that exists only
/// while the message is up) and a flashing taskbar button. Plain Win32 calls, so no WinForms in the app.
/// </summary>
public sealed class Notifier(IntPtr hwnd) : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO
    {
        public int cbSize;
        public IntPtr hwnd;
        public int dwFlags;
        public int uCount;
        public int dwTimeout;
    }

    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const int NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    const int NIIF_USER = 0x4, NIIF_LARGE_ICON = 0x20, NIIF_RESPECT_QUIET_TIME = 0x80;
    const int FLASHW_ALL = 0x3, FLASHW_TIMERNOFG = 0xC;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FLASHWINFO info);

    /// <summary>How long the tray icon stays after a message (Windows keeps the message in the notification center).</summary>
    static readonly TimeSpan IconLifetime = TimeSpan.FromSeconds(30);

    IntPtr icon;
    bool added;
    DispatcherTimer? removeTimer;

    public void Notify(string title, string text)
    {
        if (icon == IntPtr.Zero && Environment.ProcessPath is { } exe) ExtractIconEx(exe, 0, out icon, out _, 1);
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_ICON | NIF_TIP | NIF_INFO,
            hIcon = icon,
            szTip = "Bilbo",
            szInfoTitle = Trim(title, 63),
            szInfo = Trim(text, 255),
            dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON | NIIF_RESPECT_QUIET_TIME,
            hBalloonIcon = icon,
        };
        added = Shell_NotifyIcon(added ? NIM_MODIFY : NIM_ADD, ref data) || added;

        removeTimer ??= new DispatcherTimer { Interval = IconLifetime };
        removeTimer.Tick -= RemoveIcon;
        removeTimer.Tick += RemoveIcon;
        removeTimer.Stop();
        removeTimer.Start();

        var flash = new FLASHWINFO
        {
            cbSize = Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
        };
        FlashWindowEx(ref flash); // until the window comes to the front
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    void RemoveIcon(object? sender, EventArgs e)
    {
        removeTimer?.Stop();
        if (!added) return;
        var data = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = 1 };
        Shell_NotifyIcon(NIM_DELETE, ref data);
        added = false;
    }

    public void Dispose()
    {
        RemoveIcon(null, EventArgs.Empty);
        if (icon != IntPtr.Zero) DestroyIcon(icon);
        icon = IntPtr.Zero;
    }
}

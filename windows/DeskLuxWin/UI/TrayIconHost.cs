using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using WinForms = System.Windows.Forms;

namespace DeskLuxWin.UI;

/// <summary>
/// Direct Win32 Shell_NotifyIconW host on the WPF Dispatcher thread with TaskbarCreated recovery
/// and 4 global hotkeys: Ctrl+Alt+D (flyout), Ctrl+Alt+- (dim), Ctrl+Alt+= (brighten), Ctrl+Alt+L (match local).
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 43;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint ICON_UID = 1;
    private const int HOTKEY_FLYOUT = 0xD351;
    private const int HOTKEY_DOWN = 0xD352;
    private const int HOTKEY_UP = 0xD353;
    private const int HOTKEY_MATCH = 0xD354;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_D = 0x44;
    private const uint VK_L = 0x4C;
    private const uint VK_OEM_PLUS = 0xBB;
    private const uint VK_OEM_MINUS = 0xBD;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private WinForms.ContextMenuStrip? _contextMenu;
    private IntPtr _currentHicon;
    private string _tooltip;
    private bool _added;
    private bool _disposed;

    public bool FlyoutHotkeyRegistered { get; }
    public bool StepHotkeysRegistered { get; }
    public bool MatchHotkeyRegistered { get; }

    public event Action<Point>? LeftClicked;
    public event Action? ContextMenuOpening;
    public event Action<Point?>? FlyoutHotkeyPressed;
    public event Action? StepDownHotkeyPressed;
    public event Action? StepUpHotkeyPressed;
    public event Action? MatchHotkeyPressed;

    public TrayIconHost(IntPtr initialHicon, string tooltip, WinForms.ContextMenuStrip contextMenu)
    {
        _currentHicon = initialHicon;
        _tooltip = TruncateTip(tooltip);
        _contextMenu = contextMenu;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("DeskLuxWinTrayHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = unchecked((int)0x80000000)
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        RegisterIcon();
        FlyoutHotkeyRegistered = RegisterHotKey(_hwndSource.Handle, HOTKEY_FLYOUT, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_D);
        bool downOk = RegisterHotKey(_hwndSource.Handle, HOTKEY_DOWN, MOD_CONTROL | MOD_ALT, VK_OEM_MINUS);
        bool upOk = RegisterHotKey(_hwndSource.Handle, HOTKEY_UP, MOD_CONTROL | MOD_ALT, VK_OEM_PLUS);
        StepHotkeysRegistered = downOk && upOk;
        MatchHotkeyRegistered = RegisterHotKey(_hwndSource.Handle, HOTKEY_MATCH, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_L);
    }

    public void UpdateIconAndTooltip(IntPtr newHicon, string tooltip)
    {
        if (_disposed)
        {
            if (newHicon != IntPtr.Zero) TrayIconRenderer.DestroyIcon(newHicon);
            return;
        }

        string safeTip = TruncateTip(tooltip);
        var oldHicon = _currentHicon;
        _currentHicon = newHicon;
        _tooltip = safeTip;

        if (!_added)
        {
            RegisterIcon();
        }
        else
        {
            var data = BuildData(NIF_ICON | NIF_TIP);
            if (!Shell_NotifyIconW(NIM_MODIFY, ref data)) RegisterIcon();
        }

        if (oldHicon != IntPtr.Zero && oldHicon != _currentHicon)
            TrayIconRenderer.DestroyIcon(oldHicon);
    }

    public Point? TryGetAnchorPoint()
    {
        if (!_added || _disposed) return null;
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _hwndSource.Handle,
            uID = ICON_UID,
            guidItem = Guid.Empty
        };
        if (Shell_NotifyIconGetRect(ref id, out RECT r) == 0 && (r.Right > r.Left || r.Bottom > r.Top))
            return new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        return null;
    }

    private void RegisterIcon()
    {
        var data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private NOTIFYICONDATAW BuildData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwndSource.Handle,
        uID = ICON_UID,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _currentHicon,
        szTip = _tooltip
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _taskbarCreatedMsg)
        {
            _added = false;
            RegisterIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_FLYOUT) FlyoutHotkeyPressed?.Invoke(TryGetAnchorPoint());
            else if (id == HOTKEY_DOWN) StepDownHotkeyPressed?.Invoke();
            else if (id == HOTKEY_UP) StepUpHotkeyPressed?.Invoke();
            else if (id == HOTKEY_MATCH) MatchHotkeyPressed?.Invoke();
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP)
            {
                LeftClicked?.Invoke(TryGetAnchorPoint() ?? WinForms.Cursor.Position);
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_contextMenu == null) return;
        ContextMenuOpening?.Invoke();
        SetForegroundWindow(_hwndSource.Handle);
        _contextMenu.Show(WinForms.Cursor.Position);
    }

    private static string TruncateTip(string tip) => tip.Length > 127 ? tip[..127] : tip;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterHotKey(_hwndSource.Handle, HOTKEY_FLYOUT);
        UnregisterHotKey(_hwndSource.Handle, HOTKEY_DOWN);
        UnregisterHotKey(_hwndSource.Handle, HOTKEY_UP);
        UnregisterHotKey(_hwndSource.Handle, HOTKEY_MATCH);
        if (_added)
        {
            var data = BuildData(0);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }
        if (_currentHicon != IntPtr.Zero)
        {
            TrayIconRenderer.DestroyIcon(_currentHicon);
            _currentHicon = IntPtr.Zero;
        }
        _contextMenu?.Dispose();
        _contextMenu = null;
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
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
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
}

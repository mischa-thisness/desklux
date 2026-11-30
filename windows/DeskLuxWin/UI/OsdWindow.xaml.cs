using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace DeskLuxWin.UI;

public partial class OsdWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    private readonly DispatcherTimer _hideTimer;
    private long _showGeneration;

    public OsdWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1450) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOutAndHide(_showGeneration);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    public void ShowStatus(double targetNits, double maxNits, string detail, string title = "Desk Brightness")
    {
        _showGeneration++;
        TitleText.Text = title;
        NitsText.Text = $"{Math.Round(targetNits):F0} nits";
        DetailText.Text = detail;

        double ratio = Math.Clamp(targetNits / Math.Max(80.0, maxNits), 0.04, 1.0);
        BarFill.Width = Math.Round(274.0 * ratio);

        bool needsFadeIn = !IsVisible || Opacity < 0.25;
        BeginAnimation(OpacityProperty, null);

        if (!IsVisible)
        {
            Opacity = 0.0;
            Show();
        }
        UpdateLayout();
        PositionBottomCenter();

        if (needsFadeIn)
        {
            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            Opacity = 1.0;
        }

        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void FadeOutAndHide(long gen)
    {
        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_showGeneration == gen)
            {
                Hide();
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void PositionBottomCenter()
    {
        var cursor = WinForms.Cursor.Position;
        var screen = WinForms.Screen.FromPoint(cursor);
        var (sx, sy) = GetTargetMonitorDpiScale(cursor);

        double wDip = ActualWidth > 0 ? ActualWidth : 334;
        double hDip = ActualHeight > 0 ? ActualHeight : 102;
        int wPx = (int)Math.Round(wDip * sx);
        int hPx = (int)Math.Round(hDip * sy);
        int bottomMarginPx = (int)Math.Round(32.0 * sy);

        int xPx = screen.WorkingArea.Left + (screen.WorkingArea.Width - wPx) / 2;
        int yPx = screen.WorkingArea.Bottom - hPx - bottomMarginPx;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HWND_TOPMOST, xPx, yPx, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            Left = Math.Round(xPx / sx);
            Top = Math.Round(yPx / sy);
        }
    }

    private (double ScaleX, double ScaleY) GetTargetMonitorDpiScale(System.Drawing.Point physicalPt)
    {
        try
        {
            IntPtr hMon = MonitorFromPoint(new POINT { X = physicalPt.X, Y = physicalPt.Y }, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 && dpiX >= 72 && dpiY >= 72)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch { }
        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}

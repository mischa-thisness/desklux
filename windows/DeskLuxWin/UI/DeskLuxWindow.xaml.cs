using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DeskLuxWin.ViewModels;
using WinForms = System.Windows.Forms;

namespace DeskLuxWin.UI;

public partial class DeskLuxWindow : Window
{
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    private readonly DeskLuxViewModel _vm;
    private DateTime _lastHiddenAt = DateTime.MinValue;
    private DateTime _lastShownAt = DateTime.MinValue;
    private System.Drawing.Point? _lastAnchorPhysical;

    public event Action? QuitRequested;

    public DeskLuxWindow(DeskLuxViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = _vm;

        SizeChanged += (_, _) => { if (IsVisible) PositionNearTray(_lastAnchorPhysical); };
        Deactivated += (_, _) =>
        {
            if (IsVisible && (DateTime.UtcNow - _lastShownAt).TotalMilliseconds > 450)
                HideFlyout();
        };
    }

    public bool WasJustHidden => (DateTime.UtcNow - _lastHiddenAt).TotalMilliseconds < 250;

    public void ToggleFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        if (IsVisible) HideFlyout();
        else ShowFlyout(anchorPhysical);
    }

    public void ShowFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        _lastAnchorPhysical = anchorPhysical;
        _lastShownAt = DateTime.UtcNow;
        _ = _vm.RefreshAsync(showStatus: false);
        Show();
        UpdateLayout();
        PositionNearTray(anchorPhysical);
        Activate();
        Focus();
    }

    public void HideFlyout()
    {
        _lastHiddenAt = DateTime.UtcNow;
        Hide();
    }

    public void PositionNearTray(System.Drawing.Point? anchorPhysical = null)
    {
        var pt = anchorPhysical ?? WinForms.Cursor.Position;
        var screen = anchorPhysical.HasValue
            ? WinForms.Screen.FromPoint(anchorPhysical.Value)
            : (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.FromPoint(pt));
        var (sx, sy) = GetTargetMonitorDpiScale(pt);

        double wDip = ActualWidth > 0 ? ActualWidth : Width;
        double hDip = ActualHeight > 0 ? ActualHeight : 560;
        int wPx = (int)Math.Round(wDip * sx);
        int hPx = (int)Math.Round(hDip * sy);

        var wa = screen.WorkingArea;
        var sc = screen.Bounds;

        bool hasTopBar = (wa.Top - sc.Top) > (int)Math.Round(10 * sy);
        bool hasBottomBar = (sc.Bottom - wa.Bottom) > (int)Math.Round(10 * sy);
        bool anchorTop = anchorPhysical.HasValue
            ? (pt.Y < (wa.Top + wa.Bottom) / 2)
            : (hasTopBar || !hasBottomBar);

        int marginPx = (int)Math.Round(4 * sx);
        int gapPx = (int)Math.Round(2 * sy);
        int leftPx = anchorPhysical.HasValue ? pt.X - (wPx / 2) : wa.Right - wPx - marginPx;
        int topPx = anchorTop ? wa.Top + gapPx : wa.Bottom - hPx - gapPx;

        leftPx = Math.Clamp(leftPx, wa.Left - marginPx, Math.Max(wa.Left - marginPx, wa.Right - wPx + marginPx));
        topPx = Math.Clamp(topPx, wa.Top - marginPx, Math.Max(wa.Top - marginPx, wa.Bottom - hPx + marginPx));

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HWND_TOPMOST, leftPx, topPx, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            Left = Math.Round(leftPx / sx);
            Top = Math.Round(topPx / sy);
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

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
        else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
        {
            _vm.StepFromHotkey(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.OemPlus || e.Key == Key.Add)
        {
            _vm.StepFromHotkey(+1);
            e.Handled = true;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _vm.RefreshAsync(showStatus: true);
    private void TabControl_Click(object sender, RoutedEventArgs e) => _vm.ActiveTab = 0;
    private void TabCalibrate_Click(object sender, RoutedEventArgs e) => _vm.ActiveTab = 1;
    private void MasterStepDown_Click(object sender, RoutedEventArgs e) => _vm.StepFromHotkey(-1);
    private void MasterStepUp_Click(object sender, RoutedEventArgs e) => _vm.StepFromHotkey(+1);

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string tag)
            _ = _vm.ApplyPresetAsync(tag);
    }

    private void CalAnchor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double nits))
        {
            _ = _vm.SetCalibrationTargetAsync(nits);
        }
    }

    private void RetinaMinus_Click(object sender, RoutedEventArgs e) => _vm.RetinaNits -= 5;
    private void RetinaPlus_Click(object sender, RoutedEventArgs e) => _vm.RetinaNits += 5;
    private void RetinaScaleMinus_Click(object sender, RoutedEventArgs e) => _vm.AdjustRetinaScale(-0.01);
    private void RetinaScalePlus_Click(object sender, RoutedEventArgs e) => _vm.AdjustRetinaScale(+0.01);

    private void LegionMinus_Click(object sender, RoutedEventArgs e) => _vm.LegionWmi -= 1;
    private void LegionPlus_Click(object sender, RoutedEventArgs e) => _vm.LegionWmi += 1;
    private void LegionTrimMinus_Click(object sender, RoutedEventArgs e) => _vm.AdjustLegionTrim(-1);
    private void LegionTrimPlus_Click(object sender, RoutedEventArgs e) => _vm.AdjustLegionTrim(+1);

    private void ToggleSyncPeer_Click(object sender, RoutedEventArgs e) => _vm.SyncPeer = !_vm.SyncPeer;
    private void ToggleFollowFn_Click(object sender, RoutedEventArgs e) => _vm.FollowLaptopKeys = !_vm.FollowLaptopKeys;
    private void ToggleCapSwift_Click(object sender, RoutedEventArgs e) => _vm.LockToSwiftMax = !_vm.LockToSwiftMax;
    private void MatchLocal_Click(object sender, RoutedEventArgs e) => _ = _vm.SyncFromCurrentDisplayAsync();
    private void TogglePatches_Click(object sender, RoutedEventArgs e) => _vm.RequestCalibrationStudio();
    private void SaveCalibration_Click(object sender, RoutedEventArgs e) => _ = _vm.SaveCalibrationPointAsync();
    private void PushConfig_Click(object sender, RoutedEventArgs e) => _ = _vm.SyncConfigToMacAsync();
    private void DisplaysOffKeepAwake_Click(object sender, RoutedEventArgs e) => _vm.TurnOffAllDisplaysKeepAwake();
    private void Quit_Click(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}

using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using DeskLuxWin.ViewModels;

namespace DeskLuxWin.UI;

public partial class CalibrationPatchWindow : Window
{
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private readonly Rectangle _physicalBounds;
    private readonly DeskLuxViewModel? _vm;
    private readonly string _role; // "swift" | "legion" | "other"
    private readonly bool _isFullScreen;
    private readonly bool _isRemotePassive;
    private string _pattern = "split";

    public event Action? CloseAllRequested;
    public event Action<string>? PatternChangeRequested;
    public event Action? ToggleFullScreenRequested;
    public event Action? NextScreenRequested;

    public CalibrationPatchWindow(
        string displayTitle,
        string role,
        Rectangle physicalBounds,
        bool showControlDock,
        bool isFullScreen,
        DeskLuxViewModel? vm,
        bool isRemotePassive = false,
        bool showNextScreen = false)
    {
        InitializeComponent();
        _physicalBounds = physicalBounds;
        _role = role;
        _isFullScreen = isFullScreen;
        _isRemotePassive = isRemotePassive;
        _vm = vm;
        DataContext = vm;

        ShowActivated = !isRemotePassive;
        DisplayTitleText.Text = displayTitle;
        ControlDock.Visibility = showControlDock ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleMode.Visibility = isRemotePassive ? Visibility.Collapsed : Visibility.Visible;
        BtnToggleMode.Content = isFullScreen ? "⤡ Windowed (F)" : "⤢ Full-Screen All (F)";
        BtnNextScreen.Visibility = (!isFullScreen && !isRemotePassive && showNextScreen) ? Visibility.Visible : Visibility.Collapsed;

        if (!isFullScreen)
        {
            ResizeMode = ResizeMode.CanResize;
            MinWidth = 780;
            MinHeight = 500;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12)
            });
            MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
            };
        }
        else
        {
            ResizeMode = ResizeMode.NoResize;
        }

        SourceInitialized += (_, _) => ApplyExactPhysicalBounds();
        Loaded += (_, _) =>
        {
            ApplyExactPhysicalBounds();
            UpdateDisplayBadge();
            HighlightPatternButton();
        };

        if (_vm != null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void ApplyExactPhysicalBounds()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        uint flags = SWP_SHOWWINDOW | (_isRemotePassive ? SWP_NOACTIVATE : 0u);
        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            _physicalBounds.Left,
            _physicalBounds.Top,
            _physicalBounds.Width,
            _physicalBounds.Height,
            flags);
    }

    public void SetPattern(string pattern)
    {
        _pattern = pattern.ToLowerInvariant();
        PatternSplit.Visibility = _pattern == "split" ? Visibility.Visible : Visibility.Collapsed;
        PatternWhite.Visibility = _pattern == "white" ? Visibility.Visible : Visibility.Collapsed;
        PatternGray.Visibility = _pattern == "gray" ? Visibility.Visible : Visibility.Collapsed;
        PatternUi.Visibility = _pattern == "ui" ? Visibility.Visible : Visibility.Collapsed;
        HighlightPatternButton();
    }

    private void HighlightPatternButton()
    {
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x44, 0xFF, 0xB8, 0x4D));
        var activeFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB8, 0x4D));
        var normalBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
        var normalFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xF7, 0xFA));

        void StyleBtn(System.Windows.Controls.Button b, bool active)
        {
            b.Background = active ? activeBg : normalBg;
            b.Foreground = active ? activeFg : normalFg;
        }

        StyleBtn(BtnPatSplit, _pattern == "split");
        StyleBtn(BtnPatWhite, _pattern == "white");
        StyleBtn(BtnPatGray, _pattern == "gray");
        StyleBtn(BtnPatUi, _pattern == "ui");
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeskLuxViewModel.SwiftReadout) or nameof(DeskLuxViewModel.SwiftBadge)
            or nameof(DeskLuxViewModel.LegionReadout) or nameof(DeskLuxViewModel.LegionBadge)
            or nameof(DeskLuxViewModel.TargetNitsLabel))
        {
            Dispatcher.BeginInvoke(UpdateDisplayBadge);
        }
    }

    private void UpdateDisplayBadge()
    {
        if (_vm == null) return;
        if (_role == "swift")
            DisplayValueText.Text = $"{_vm.SwiftReadout} · {_vm.SwiftBadge}";
        else if (_role == "legion")
            DisplayValueText.Text = $"{_vm.LegionReadout} · {_vm.LegionBadge}";
        else
            DisplayValueText.Text = $"Target {_vm.TargetNitsLabel}";
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseAllRequested?.Invoke();
            e.Handled = true;
        }
        else if (e.Key is Key.D1 or Key.NumPad1) { PatternChangeRequested?.Invoke("split"); e.Handled = true; }
        else if (e.Key is Key.D2 or Key.NumPad2) { PatternChangeRequested?.Invoke("white"); e.Handled = true; }
        else if (e.Key is Key.D3 or Key.NumPad3) { PatternChangeRequested?.Invoke("gray"); e.Handled = true; }
        else if (e.Key is Key.D4 or Key.NumPad4) { PatternChangeRequested?.Invoke("ui"); e.Handled = true; }
        else if (e.Key is Key.OemMinus or Key.Subtract) { _vm?.StepFromHotkey(-1, showOsd: false); e.Handled = true; }
        else if (e.Key is Key.OemPlus or Key.Add) { _vm?.StepFromHotkey(+1, showOsd: false); e.Handled = true; }
        else if (e.Key == Key.F && !_isRemotePassive) { ToggleFullScreenRequested?.Invoke(); e.Handled = true; }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => CloseAllRequested?.Invoke();
    private void ToggleFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreenRequested?.Invoke();
    private void NextScreen_Click(object sender, RoutedEventArgs e) => NextScreenRequested?.Invoke();

    private void Pattern_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string pat)
            PatternChangeRequested?.Invoke(pat);
    }

    private void Anchor_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is System.Windows.Controls.Button b && b.Tag is string s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double nits))
        {
            _ = _vm.SetCalibrationTargetAsync(nits);
        }
    }

    private void SwiftMinus_Click(object sender, RoutedEventArgs e) { if (_vm != null) _vm.SwiftValue -= (_vm.SwiftMax > 100 ? 4 : 2); }
    private void SwiftPlus_Click(object sender, RoutedEventArgs e)  { if (_vm != null) _vm.SwiftValue += (_vm.SwiftMax > 100 ? 4 : 2); }
    private void LegionMinus_Click(object sender, RoutedEventArgs e) { if (_vm != null) _vm.LegionWmi -= 1; }
    private void LegionPlus_Click(object sender, RoutedEventArgs e)  { if (_vm != null) _vm.LegionWmi += 1; }
    private void RetinaMinus_Click(object sender, RoutedEventArgs e) { if (_vm != null) _vm.RetinaNits -= 5; }
    private void RetinaPlus_Click(object sender, RoutedEventArgs e)  { if (_vm != null) _vm.RetinaNits += 5; }
    private void SaveAnchor_Click(object sender, RoutedEventArgs e)  { if (_vm != null) _ = _vm.SaveCalibrationPointAsync(); }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm != null) _vm.PropertyChanged -= OnVmPropertyChanged;
        base.OnClosed(e);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}

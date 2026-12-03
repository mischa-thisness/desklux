using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using DeskLuxWin.Services;
using DeskLuxWin.UI;
using DeskLuxWin.ViewModels;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace DeskLuxWin;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\DeskLuxWin_SingleInstance_v1";

    private Mutex? _singleInstanceMutex;
    private readonly List<EventWaitHandle> _ipcEvents = new();
    private readonly List<RegisteredWaitHandle> _ipcRegs = new();
    private readonly Dictionary<string, WinForms.ToolStripMenuItem> _presetMenuItems = new(StringComparer.OrdinalIgnoreCase);

    private DeskLuxCoordinator? _coord;
    private DeskLuxViewModel? _vm;
    private DeskLuxAgentServer? _agentServer;
    private DeskLuxWindow? _window;
    private OsdWindow? _osd;
    private TrayIconHost? _tray;
    private DispatcherTimer? _displayChangeDebounce;

    private readonly List<CalibrationPatchWindow> _patches = new();
    private string _currentCalPattern = "split";
    private bool _calFullScreen = true;
    private int _calScreenIndex;
    private bool _syncedPeerOverlay;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Support exporting multi-size matching AppIcon (.ico) during build
        int icoIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--export-icon", StringComparison.OrdinalIgnoreCase));
        if (icoIdx >= 0 && icoIdx + 1 < e.Args.Length)
        {
            TrayIconRenderer.SaveAppIconFile(e.Args[icoIdx + 1]);
            Shutdown(0);
            return;
        }

        if (CliRunner.IsCliInvocation(e.Args))
        {
            int code = CliRunner.Run(e.Args);
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            if (!TrySignalEvent(CliRunner.ToggleEventName))
                TrySignalEvent(CliRunner.WakeEventName);
            Shutdown();
            return;
        }

        _coord = new DeskLuxCoordinator();
        _vm = new DeskLuxViewModel(Dispatcher, _coord);
        _agentServer = new DeskLuxAgentServer(_coord, _vm, onStateChanged: () =>
            Dispatcher.BeginInvoke(() => { if (_vm != null) _ = _vm.RefreshAsync(showStatus: false); }));
        _agentServer.ListenerStateChanged += () => Dispatcher.BeginInvoke(UpdateTrayVisuals);
        // Peer changes, config push and lock from an agent wait for a click here (deny after 30 s).
        _agentServer.ConfirmHandler = (request, ct) =>
            Dispatcher.InvokeAsync(() => AgentConfirmWindow.AskAsync(request, ct)).Task.Unwrap();
        _agentServer.Start();
        _window = new DeskLuxWindow(_vm);
        _window.QuitRequested += () => Shutdown();
        _osd = new OsdWindow();

        RegisterIpcEvent(CliRunner.ToggleEventName, () =>
            Dispatcher.BeginInvoke(() => _window?.ToggleFlyout(_tray?.TryGetAnchorPoint())));
        RegisterIpcEvent(CliRunner.WakeEventName, () =>
            Dispatcher.BeginInvoke(() => _window?.ShowFlyout(_tray?.TryGetAnchorPoint())));
        RegisterIpcEvent(CliRunner.RefreshEventName, () =>
            Dispatcher.BeginInvoke(() => { if (_vm != null) _ = _vm.RefreshAsync(showStatus: false); }));
        RegisterIpcEvent(CliRunner.RefreshLocalEventName, () =>
            Dispatcher.BeginInvoke(() => { if (_vm != null) _ = _vm.RefreshAsync(showStatus: false, queryPeer: false); }));
        RegisterIpcEvent(CliRunner.CalibrateEventName, () =>
            Dispatcher.BeginInvoke(ToggleCalibrationPatches));
        RegisterIpcEvent(CliRunner.OsdEventName, () =>
            Dispatcher.BeginInvoke(HandleCliOsdSignal));
        RegisterIpcEvent(CliRunner.PatchEventName, () =>
            Dispatcher.BeginInvoke(HandleCliPatchSignal));
        RegisterIpcEvent(CliRunner.SuppressWmiEventName, () =>
            _coord?.LocalEngine.SuppressWmiEcho(2200));
        // No display-power event: any process in the session could signal it and bypass the agent
        // guardrails. `--displays-off` turns the displays off from the CLI process instead.

        _vm.OsdRequested += (nits, maxNits, detail, title) =>
            Dispatcher.BeginInvoke(() => _osd?.ShowStatus(nits, maxNits, detail, title));
        _vm.TrayNeedsUpdate += () =>
        {
            UpdateTrayVisuals();
            _agentServer?.BroadcastSseStatus();
        };
        _vm.CalibrationStudioRequested += ToggleCalibrationPatches;
        _vm.BeforeDisplaysOffRequested += () => Dispatcher.BeginInvoke(() => _window?.HideFlyout());

        IntPtr hicon = TrayIconRenderer.CreateSunHicon(_vm.TargetNits, _vm.MasterMaxNits, syncedOnline: false);
        _tray = new TrayIconHost(hicon, TrayTooltipText(), BuildContextMenu());
        _tray.LeftClicked += anchor =>
        {
            if (_window == null || _window.WasJustHidden) return;
            _window.ToggleFlyout(anchor);
        };
        _tray.ContextMenuOpening += () =>
        {
            _window?.HideFlyout();
            RefreshContextMenuPresetLabels();
        };
        _tray.FlyoutHotkeyPressed += anchor => _window?.ToggleFlyout(anchor);
        _tray.StepDownHotkeyPressed += () => _vm?.StepFromHotkey(-1);
        _tray.StepUpHotkeyPressed += () => _vm?.StepFromHotkey(+1);
        _tray.MatchHotkeyPressed += () => { if (_vm != null) _ = _vm.SyncFromCurrentDisplayAsync(); };

        _displayChangeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _displayChangeDebounce.Tick += (_, _) =>
        {
            _displayChangeDebounce.Stop();
            if (_vm != null) _ = _vm.RefreshAsync(showStatus: false);
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _ = _vm.RefreshAsync(showStatus: false);
    }

    private static bool TrySignalEvent(string name)
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(name);
            existing.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RegisterIpcEvent(string name, Action handler)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        var reg = ThreadPool.RegisterWaitForSingleObject(
            ev,
            (_, _) => handler(),
            null, Timeout.Infinite, executeOnlyOnce: false);
        _ipcEvents.Add(ev);
        _ipcRegs.Add(reg);
    }

    private void HandleCliOsdSignal()
    {
        try
        {
            if (!File.Exists(CliRunner.OsdPayloadPath)) return;
            string json = File.ReadAllText(CliRunner.OsdPayloadPath);
            var payload = JsonSerializer.Deserialize<CliOsdPayload>(json);
            if (payload != null)
            {
                double maxNits = payload.MaxNits > 0 ? payload.MaxNits : (_vm?.MasterMaxNits ?? 500.0);
                string title = string.IsNullOrWhiteSpace(payload.Title) ? "Desk Brightness" : payload.Title;
                _osd?.ShowStatus(payload.TargetNits, maxNits, payload.Detail ?? "", title);
            }
        }
        catch { }
    }

    private void HandleCliPatchSignal()
    {
        try
        {
            if (!File.Exists(CliRunner.PatchPayloadPath)) return;
            string mode = File.ReadAllText(CliRunner.PatchPayloadPath).Trim();
            if (!string.IsNullOrEmpty(mode))
                ApplyRemotePatch(mode);
        }
        catch { }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _displayChangeDebounce?.Stop();
            _displayChangeDebounce?.Start();
        });
    }

    private void UpdateTrayVisuals()
    {
        if (_tray == null || _vm == null) return;
        IntPtr icon = TrayIconRenderer.CreateSunHicon(_vm.TargetNits, _vm.MasterMaxNits, _vm.TraySyncedOnline);
        _tray.UpdateIconAndTooltip(icon, TrayTooltipText());
    }

    /// <summary>Tray tooltip; leads with the reason when the agent API could not open its port.</summary>
    private string TrayTooltipText()
    {
        string tip = _vm?.TrayTooltip ?? "DeskLux";
        return _agentServer?.BindError is { } bindError ? $"Agent API off: {bindError}\n{tip}" : tip;
    }

    private (string Role, string Title) ClassifyScreen(WinForms.Screen screen, int screenCount)
    {
        string? swiftGdi = _vm?.CachedSwift?.GdiDeviceName;
        string? legionGdi = _vm?.CachedLegion?.GdiDeviceName;

        if (!string.IsNullOrEmpty(swiftGdi) &&
            string.Equals(screen.DeviceName, swiftGdi, StringComparison.OrdinalIgnoreCase))
        {
            return ("swift", "ASUS PG32UCDP (Swift · Reference)");
        }

        if (!string.IsNullOrEmpty(legionGdi) &&
            string.Equals(screen.DeviceName, legionGdi, StringComparison.OrdinalIgnoreCase))
        {
            return ("legion", "Lenovo Legion Pro 7 OLED");
        }

        // Fallback heuristic before first CCD refresh completes
        bool likelySwift = screen.Bounds.Width >= 3200 || (screen.Primary && screenCount > 1 && _vm?.CachedSwift != null);
        if (likelySwift)
            return ("swift", "ASUS PG32UCDP (Swift · Reference)");
        if (_vm?.CachedLegion != null)
            return ("legion", "Lenovo Legion Pro 7 OLED");
        return ("other", $"Display ({screen.Bounds.Width}×{screen.Bounds.Height})");
    }

    private void ToggleCalibrationPatches()
    {
        if (_patches.Count > 0)
        {
            CloseCalibrationStudio(syncPeerOff: _syncedPeerOverlay);
            return;
        }
        OpenCalibrationStudio(fullScreen: _calFullScreen, syncPeer: true);
    }

    private void OpenCalibrationStudio(bool fullScreen, bool syncPeer)
    {
        ClosePatchWindowsOnly();

        _window?.HideFlyout();
        _calFullScreen = fullScreen;
        var screens = WinForms.Screen.AllScreens;
        if (screens.Length == 0) return;

        if (fullScreen)
        {
            for (int i = 0; i < screens.Length; i++)
            {
                var screen = screens[i];
                bool isPrimary = screen.Primary || (i == 0 && WinForms.Screen.PrimaryScreen == null);
                var (role, title) = ClassifyScreen(screen, screens.Length);

                var win = new CalibrationPatchWindow(
                    title, role, screen.Bounds,
                    showControlDock: isPrimary,
                    isFullScreen: true,
                    vm: _vm,
                    isRemotePassive: false,
                    showNextScreen: false);
                win.SetPattern(_currentCalPattern);
                win.CloseAllRequested += () => CloseCalibrationStudio(syncPeerOff: _syncedPeerOverlay);
                win.PatternChangeRequested += ChangeCalibrationPattern;
                win.ToggleFullScreenRequested += () => OpenCalibrationStudio(fullScreen: false, syncPeer: false);
                win.Closed += (_, _) => _patches.Remove(win);
                _patches.Add(win);
                win.Show();
                if (isPrimary) win.Activate();
            }
        }
        else
        {
            var targetScreen = screens[_calScreenIndex % screens.Length];
            int w = Math.Min(1100, (int)(targetScreen.WorkingArea.Width * 0.78));
            int h = Math.Min(760, (int)(targetScreen.WorkingArea.Height * 0.78));
            var rect = new Rectangle(
                targetScreen.WorkingArea.Left + (targetScreen.WorkingArea.Width - w) / 2,
                targetScreen.WorkingArea.Top + (targetScreen.WorkingArea.Height - h) / 2,
                w, h);
            var (role, _) = ClassifyScreen(targetScreen, screens.Length);
            var win = new CalibrationPatchWindow(
                "DeskLux Calibration Studio (Drag Window)", role, rect,
                showControlDock: true,
                isFullScreen: false,
                vm: _vm,
                isRemotePassive: false,
                showNextScreen: screens.Length > 1);
            win.SetPattern(_currentCalPattern);
            win.CloseAllRequested += () => CloseCalibrationStudio(syncPeerOff: _syncedPeerOverlay);
            win.PatternChangeRequested += ChangeCalibrationPattern;
            win.ToggleFullScreenRequested += () => OpenCalibrationStudio(fullScreen: true, syncPeer: false);
            win.NextScreenRequested += () =>
            {
                var currentScreens = WinForms.Screen.AllScreens;
                if (currentScreens.Length > 1)
                {
                    _calScreenIndex = (_calScreenIndex + 1) % currentScreens.Length;
                    OpenCalibrationStudio(fullScreen: false, syncPeer: false);
                }
            };
            win.Closed += (_, _) => _patches.Remove(win);
            _patches.Add(win);
            win.Show();
            win.Activate();
        }

        if (syncPeer && _coord != null && _vm?.SyncPeer == true)
        {
            _syncedPeerOverlay = true;
            string sub = $"{Math.Round(_vm.RetinaNits):F0} nits · BetterDisplay";
            _ = _coord.MacBridge.SetMacCalibrationOverlayAsync(_currentCalPattern, sub);
        }
    }

    /// <summary>
    /// Driven remotely by `DeskLuxWin.exe patch &lt;split|white|gray|ui|off&gt;` from the macOS peer (dock-free full-screen patches).
    /// </summary>
    private void ApplyRemotePatch(string mode)
    {
        string low = mode.Trim().ToLowerInvariant();
        if (low == "off")
        {
            CloseCalibrationStudio(syncPeerOff: false);
            return;
        }

        string pat = low is "split" or "white" or "gray" or "ui" ? low : "split";
        _currentCalPattern = pat;

        if (_patches.Count > 0)
        {
            foreach (var p in _patches) p.SetPattern(pat);
            return;
        }

        var screens = WinForms.Screen.AllScreens;
        if (screens.Length == 0) return;

        _syncedPeerOverlay = false;
        foreach (var screen in screens)
        {
            var (role, title) = ClassifyScreen(screen, screens.Length);
            var win = new CalibrationPatchWindow(
                title, role, screen.Bounds,
                showControlDock: false,
                isFullScreen: true,
                vm: _vm,
                isRemotePassive: true,
                showNextScreen: false);
            win.SetPattern(pat);
            win.CloseAllRequested += () => CloseCalibrationStudio(syncPeerOff: false);
            win.PatternChangeRequested += ChangeCalibrationPattern;
            win.Closed += (_, _) => _patches.Remove(win);
            _patches.Add(win);
            win.Show();
        }
    }

    private void ChangeCalibrationPattern(string pattern)
    {
        _currentCalPattern = pattern;
        foreach (var p in _patches) p.SetPattern(pattern);
        if (_syncedPeerOverlay && _coord != null && _vm?.SyncPeer == true)
        {
            string sub = $"{Math.Round(_vm.RetinaNits):F0} nits · BetterDisplay";
            _ = _coord.MacBridge.SetMacCalibrationOverlayAsync(pattern, sub);
        }
    }

    private void ClosePatchWindowsOnly()
    {
        foreach (var p in _patches.ToList()) { try { p.Close(); } catch { } }
        _patches.Clear();
    }

    private void CloseCalibrationStudio(bool syncPeerOff = true)
    {
        bool shouldNotifyPeer = syncPeerOff && _syncedPeerOverlay;
        _syncedPeerOverlay = false;
        ClosePatchWindowsOnly();
        if (shouldNotifyPeer && _coord != null && _vm?.SyncPeer == true)
        {
            _ = _coord.MacBridge.SetMacCalibrationOverlayAsync("off", "");
        }
    }

    private WinForms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open DeskLux (Ctrl+Alt+D)", null, (_, _) => _window?.ShowFlyout(_tray?.TryGetAnchorPoint()));
        menu.Items.Add("Calibration Studio…", null, (_, _) => ToggleCalibrationPatches());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Turn Off All Displays (Keep Awake)", null, (_, _) => _vm?.TurnOffAllDisplaysKeepAwake());
        menu.Items.Add("Wake All Displays", null, (_, _) => _vm?.WakeAllDisplays());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        _presetMenuItems.Clear();
        foreach (var (key, label) in DeskLuxConfig.OrderedPresetKeys)
        {
            string capturedKey = key;
            var item = new WinForms.ToolStripMenuItem(FormatPresetMenuLabel(capturedKey, label), null,
                (_, _) => { if (_vm != null) _ = _vm.ApplyPresetAsync(capturedKey); });
            _presetMenuItems[capturedKey] = item;
            menu.Items.Add(item);
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Match All Displays to Local Display (Ctrl+Alt+L)", null, (_, _) => { if (_vm != null) _ = _vm.SyncFromCurrentDisplayAsync(); });
        menu.Items.Add("Sync All 3 Displays Now", null, (_, _) => { if (_vm != null) _vm.ApplyTargetNow(_vm.TargetNits, showOsd: true, title: "Synced All Displays"); });
        menu.Items.Add("Refresh All 3 Displays", null, (_, _) => { if (_vm != null) _ = _vm.RefreshAsync(showStatus: true); });
        menu.Items.Add($"Push Config → {_coord?.PeerHostName ?? "Peer"}", null, (_, _) => { if (_vm != null) _ = _vm.SyncConfigToMacAsync(); });
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Recent Agent Activity…", null, (_, _) => ShowAgentActivity());
        menu.Items.Add("Quit DeskLux", null, (_, _) => Shutdown());
        return menu;
    }

    /// <summary>The newest entries of the agent audit log (agent-audit.jsonl next to config.json).</summary>
    private static void ShowAgentActivity()
    {
        var entries = AgentAccess.ReadAuditEntries(20);
        string text = entries.Count == 0
            ? "No agent changes have been recorded yet."
            : AgentAccess.FormatAuditEntries(entries);
        System.Windows.MessageBox.Show(
            text + "\nFull log: " + AgentAccess.AuditLogPath,
            "DeskLux: recent agent activity",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private string FormatPresetMenuLabel(string key, string displayName)
    {
        if (_coord != null && _coord.Config.TryGetPreset(key, out double nits))
            return $"Preset: {displayName} ({Math.Round(nits):F0} nits)";
        return $"Preset: {displayName}";
    }

    private void RefreshContextMenuPresetLabels()
    {
        foreach (var (key, label) in DeskLuxConfig.OrderedPresetKeys)
        {
            if (_presetMenuItems.TryGetValue(key, out var item))
                item.Text = FormatPresetMenuLabel(key, label);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _displayChangeDebounce?.Stop();
        ClosePatchWindowsOnly();
        foreach (var reg in _ipcRegs) { try { reg.Unregister(null); } catch { } }
        foreach (var ev in _ipcEvents) { try { ev.Dispose(); } catch { } }
        _ipcRegs.Clear();
        _ipcEvents.Clear();
        _agentServer?.Dispose();
        _tray?.Dispose();
        _vm?.Dispose();
        _coord?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}

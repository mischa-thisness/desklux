using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using DeskLuxWin.Services;

namespace DeskLuxWin.ViewModels;

public sealed class DeskLuxViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DeskLuxCoordinator _coord;
    private readonly DispatcherTimer _masterDebounce;
    private readonly DispatcherTimer _peerDebounce;
    private readonly DispatcherTimer _legionDebounce;
    private readonly DispatcherTimer _swiftDebounce;
    private readonly DispatcherTimer _retinaDebounce;
    private FileSystemWatcher? _configWatcher;
    private System.Threading.Timer? _configWatchDebounce;
    private bool _configErrorShown;
    private const int ConfigWatchDebounceMs = 150;
    private const string ConfigUnreadableStatus = "config.json unreadable · using last good settings · changes are not saved until it is fixed";
    private DateTime _ignoreConfigWatchUntilUtc = DateTime.MinValue;

    private bool _suppressCallbacks;
    private bool _isRefreshing;
    private bool _refreshQueriesPeer;
    private bool _fullRefreshPending;
    private bool _fullRefreshPendingShowStatus;
    private double _targetNits = 240;
    private double _masterMaxNits = 500;
    private double _swiftValue = 240;
    private double _swiftMin = 80;
    private double _swiftMax = 480;
    private bool _swiftIsHdr = true;
    private string _swiftOwner = "local";
    private string _swiftReadout = "240 nits";
    private string _swiftBadge = "Local · HDR SDR-White";

    private double _legionWmi = 70;
    private string _legionReadout = "70% (~240n)";
    private string _legionBadge = "Local · HDR + WMI";
    private int _legionTrimOffset;

    private double _retinaNits = 240;
    private double _retinaScale = 1.0;
    private bool _macOnline;
    private int _macLatencyMs;
    private string _retinaReadout = "240 nits";
    private string _retinaBadge = "Peer · Connecting…";

    private bool _syncPeer = true;
    private bool _followLaptopKeys = true;
    private bool _lockToSwiftMax;
    private int _activeTab;
    private string _statusMessage = "Ready · Ctrl+Alt+D flyout · Ctrl+Alt+− / = step · Ctrl+Alt+L match";
    private string _curveSummary = "";

    private LocalMonitorInfo? _cachedSwift;
    private LocalMonitorInfo? _cachedLegion;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<double, double, string, string>? OsdRequested;
    public event Action? TrayNeedsUpdate;
    public event Action? CalibrationStudioRequested;
    public event Action? BeforeDisplaysOffRequested;

    public DeskLuxViewModel(Dispatcher dispatcher, DeskLuxCoordinator coordinator)
    {
        _dispatcher = dispatcher;
        _coord = coordinator;

        ApplyConfigFieldsToLocal(_coord.Config);
        _swiftOwner = _coord.LocalHostName;
        _swiftBadge = $"{_coord.LocalHostName} · HDR SDR-White";
        _legionBadge = $"{_coord.LocalHostName} · HDR + WMI";
        _retinaBadge = $"{_coord.PeerHostName} · Connecting…";
        RefreshCurveSummary();
        if (_coord.Config.LoadError != null)
        {
            _configErrorShown = true;
            _statusMessage = ConfigUnreadableStatus;
        }

        _masterDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
        _masterDebounce.Tick += (_, _) => { _masterDebounce.Stop(); _ = ApplyMasterLocalThenPeerAsync(showOsd: false, immediatePeer: false); };

        _peerDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(105) };
        _peerDebounce.Tick += (_, _) => { _peerDebounce.Stop(); _ = PushPeerOnlyAsync(respectCooldown: true); };

        _swiftDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
        _swiftDebounce.Tick += (_, _) => { _swiftDebounce.Stop(); _ = ApplySwiftDirectAsync(); };

        _legionDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _legionDebounce.Tick += (_, _) => { _legionDebounce.Stop(); _ = ApplyLegionDirectAsync(); };

        _retinaDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        _retinaDebounce.Tick += (_, _) => { _retinaDebounce.Stop(); _ = ApplyRetinaDirectAsync(); };

        _coord.LocalEngine.ExternalLaptopBrightnessChanged += OnExternalLaptopWmiChanged;
        if (_followLaptopKeys) _coord.LocalEngine.StartLaptopBrightnessWatcher();
        StartConfigWatcher();
    }

    public DeskLuxConfig Config => _coord.Config;
    public LocalMonitorInfo? CachedSwift => _cachedSwift;
    public LocalMonitorInfo? CachedLegion => _cachedLegion;
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (_isRefreshing != value)
            {
                _isRefreshing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(NotRefreshing));
            }
        }
    }
    public bool NotRefreshing => !_isRefreshing;
    public bool SwiftAvailable => !string.Equals(_swiftOwner, "none", StringComparison.OrdinalIgnoreCase);

    public double TargetNits
    {
        get => _targetNits;
        set
        {
            double clamped = _coord.Config.ClampTargetNits(value);
            if (Math.Abs(_targetNits - clamped) < 0.5) return;
            _targetNits = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TargetNitsLabel));
            NotifyPresetAndAnchorHighlightsChanged();
            if (!_suppressCallbacks)
            {
                PreviewIndividualSlidersForTarget(clamped);
                _masterDebounce.Stop();
                _masterDebounce.Start();
            }
        }
    }

    public string TargetNitsLabel => $"{Math.Round(_targetNits):F0} nits";

    public double MasterMaxNits
    {
        get => _masterMaxNits;
        private set { if (Math.Abs(_masterMaxNits - value) > 0.1) { _masterMaxNits = value; OnPropertyChanged(); } }
    }

    public double RetinaMinNits => _coord.Config.Displays.Retina.MinNits;
    public double RetinaMaxNits => _coord.Config.Displays.Retina.MaxNits;
    public string CapSwiftLabel => $"⚿ Cap Swift {Math.Round(_coord.Config.Displays.Swift.MaxSdrNits):F0}n";

    // Dynamic preset nits labels (exact parity with macOS DeskLuxPopoverView)
    public string PresetNightNits => FormatPresetNits("night", 90);
    public string PresetDimNits => FormatPresetNits("dim", 140);
    public string PresetDeskNits => FormatPresetNits("desk", 200);
    public string PresetMatchNits => FormatPresetNits("match", 240);
    public string PresetBrightNits => FormatPresetNits("bright", 265);
    public string PresetMaxNits => FormatPresetNits("max", 450);

    private string FormatPresetNits(string key, double fallback) =>
        _coord.Config.TryGetPreset(key, out double v) ? $"{Math.Round(v):F0}" : $"{Math.Round(fallback):F0}";

    // Active preset & anchor highlights
    public bool IsPresetNight => IsNearPreset("night");
    public bool IsPresetDim => IsNearPreset("dim");
    public bool IsPresetDesk => IsNearPreset("desk");
    public bool IsPresetMatch => IsNearPreset("match");
    public bool IsPresetBright => IsNearPreset("bright");
    public bool IsPresetMax => IsNearPreset("max");

    public bool IsAnchor100 => Math.Abs(_targetNits - 100.0) <= 2.5;
    public bool IsAnchor160 => Math.Abs(_targetNits - 160.0) <= 2.5;
    public bool IsAnchor200 => Math.Abs(_targetNits - 200.0) <= 2.5;
    public bool IsAnchor240 => Math.Abs(_targetNits - 240.0) <= 2.5;
    public bool IsAnchor265 => Math.Abs(_targetNits - 265.0) <= 2.5;

    private bool IsNearPreset(string key) =>
        _coord.Config.TryGetPreset(key, out double v) && Math.Abs(_targetNits - v) <= 2.5;

    private void NotifyPresetAndAnchorHighlightsChanged()
    {
        OnPropertyChanged(nameof(IsPresetNight));
        OnPropertyChanged(nameof(IsPresetDim));
        OnPropertyChanged(nameof(IsPresetDesk));
        OnPropertyChanged(nameof(IsPresetMatch));
        OnPropertyChanged(nameof(IsPresetBright));
        OnPropertyChanged(nameof(IsPresetMax));
        OnPropertyChanged(nameof(IsAnchor100));
        OnPropertyChanged(nameof(IsAnchor160));
        OnPropertyChanged(nameof(IsAnchor200));
        OnPropertyChanged(nameof(IsAnchor240));
        OnPropertyChanged(nameof(IsAnchor265));
    }

    private void NotifyConfigLabelsChanged()
    {
        OnPropertyChanged(nameof(PresetNightNits));
        OnPropertyChanged(nameof(PresetDimNits));
        OnPropertyChanged(nameof(PresetDeskNits));
        OnPropertyChanged(nameof(PresetMatchNits));
        OnPropertyChanged(nameof(PresetBrightNits));
        OnPropertyChanged(nameof(PresetMaxNits));
        OnPropertyChanged(nameof(CapSwiftLabel));
        OnPropertyChanged(nameof(RetinaMinNits));
        OnPropertyChanged(nameof(RetinaMaxNits));
    }

    public double SwiftValue
    {
        get => _swiftValue;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), _swiftMin, _swiftMax);
            if (Math.Abs(_swiftValue - clamped) < 0.5) return;
            _swiftValue = clamped;
            SwiftReadout = _swiftIsHdr ? $"{clamped:F0} nits" : $"{clamped:F0}%";
            OnPropertyChanged();
            if (!_suppressCallbacks)
            {
                _swiftDebounce.Stop();
                _swiftDebounce.Start();
            }
        }
    }

    public double SwiftMin { get => _swiftMin; private set { _swiftMin = value; OnPropertyChanged(); } }
    public double SwiftMax { get => _swiftMax; private set { _swiftMax = value; OnPropertyChanged(); } }
    public bool SwiftIsHdr => _swiftIsHdr;
    public string SwiftOwner { get => _swiftOwner; private set { _swiftOwner = value; OnPropertyChanged(); OnPropertyChanged(nameof(SwiftRefHeader)); OnPropertyChanged(nameof(SwiftAvailable)); } }
    public string SwiftRefHeader => $"Swift Reference ({_swiftOwner})";
    public string SwiftReadout { get => _swiftReadout; private set { _swiftReadout = value; OnPropertyChanged(); } }
    public string SwiftBadge { get => _swiftBadge; private set { _swiftBadge = value; OnPropertyChanged(); } }

    public double LegionWmi
    {
        get => _legionWmi;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_legionWmi - clamped) < 0.5) return;
            _legionWmi = clamped;
            double est = _coord.Config.LegionWmiToNits((int)clamped);
            LegionReadout = $"{clamped:F0}% (~{Math.Round(est):F0}n)";
            OnPropertyChanged();
            if (!_suppressCallbacks)
            {
                _legionDebounce.Stop();
                _legionDebounce.Start();
            }
        }
    }

    public string LegionReadout { get => _legionReadout; private set { _legionReadout = value; OnPropertyChanged(); } }
    public string LegionBadge { get => _legionBadge; private set { _legionBadge = value; OnPropertyChanged(); } }
    public int LegionTrimOffset { get => _legionTrimOffset; private set { _legionTrimOffset = value; OnPropertyChanged(); OnPropertyChanged(nameof(LegionTrimLabel)); } }
    public string LegionTrimLabel => $"WMI Trim: {(_legionTrimOffset >= 0 ? $"+{_legionTrimOffset}" : $"{_legionTrimOffset}")}%";

    public double RetinaNits
    {
        get => _retinaNits;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), _coord.Config.Displays.Retina.MinNits, _coord.Config.Displays.Retina.MaxNits);
            if (Math.Abs(_retinaNits - clamped) < 0.5) return;
            _retinaNits = clamped;
            RetinaReadout = $"{clamped:F0} nits";
            OnPropertyChanged();
            if (!_suppressCallbacks)
            {
                _retinaDebounce.Stop();
                _retinaDebounce.Start();
            }
        }
    }

    public double RetinaScale { get => _retinaScale; private set { _retinaScale = value; OnPropertyChanged(); OnPropertyChanged(nameof(RetinaScaleLabel)); } }
    public string RetinaScaleLabel => $"Scale: {_retinaScale:F3}x";

    public bool MacOnline
    {
        get => _macOnline;
        private set
        {
            if (_macOnline != value)
            {
                _macOnline = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PeerHeaderPillText));
                OnPropertyChanged(nameof(PeerPillState));
            }
        }
    }

    public string LocalHostName => _coord.LocalHostName;
    public string PeerHostName => _coord.PeerHostName;
    public string SyncPeerButtonLabel => $"⇄ Sync {PeerHostName}";
    public string PushConfigButtonLabel => $"↗ Push Config → {PeerHostName}";
    public string SaveAndSyncButtonLabel => $"✓ Save Anchor Point + Sync {PeerHostName}";

    /// <summary>0 = Sync Off (neutral), 1 = Online (green), 2 = Offline (coral)</summary>
    public int PeerPillState => !_syncPeer ? 0 : (_macOnline ? 1 : 2);

    public string PeerHeaderPillText =>
        !_syncPeer ? $"{PeerHostName} Sync Off" : (_macOnline ? $"{PeerHostName} · {_macLatencyMs} ms" : $"{PeerHostName} · Offline");

    public string RetinaReadout { get => _retinaReadout; private set { _retinaReadout = value; OnPropertyChanged(); } }
    public string RetinaBadge { get => _retinaBadge; private set { _retinaBadge = value; OnPropertyChanged(); } }

    public bool SyncPeer
    {
        get => _syncPeer;
        set
        {
            if (_syncPeer == value) return;
            _syncPeer = value;
            _coord.Config.SyncPeer = value;
            SaveConfigSelf();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PeerHeaderPillText));
            OnPropertyChanged(nameof(PeerPillState));
            OnPropertyChanged(nameof(DisplaysOffScopePill));
            StatusMessage = value ? $"{PeerHostName} Peer Mesh sync enabled" : $"Local-only mode ({PeerHostName} sync paused)";
            TrayNeedsUpdate?.Invoke();
        }
    }

    public bool FollowLaptopKeys
    {
        get => _followLaptopKeys;
        set
        {
            if (_followLaptopKeys == value) return;
            _followLaptopKeys = value;
            _coord.Config.FollowLaptopKeys = value;
            SaveConfigSelf();
            if (value) _coord.LocalEngine.StartLaptopBrightnessWatcher();
            else _coord.LocalEngine.StopLaptopBrightnessWatcher();
            OnPropertyChanged();
            StatusMessage = value ? "Following Legion Fn brightness keys" : "Legion Fn key follow paused";
        }
    }

    public bool LockToSwiftMax
    {
        get => _lockToSwiftMax;
        set
        {
            if (_lockToSwiftMax == value) return;
            _lockToSwiftMax = value;
            _coord.Config.LockToSwiftMax = value;
            SaveConfigSelf();
            MasterMaxNits = _coord.Config.EffectiveMaxNits;
            if (_targetNits > MasterMaxNits) ApplyTargetNow(MasterMaxNits, showOsd: false);
            OnPropertyChanged();
            StatusMessage = value
                ? $"Capped master slider to Swift SDR max ({_coord.Config.Displays.Swift.MaxSdrNits:F0} nits)"
                : "Full luminance range unlocked (15–500 nits)";
        }
    }

    public int ActiveTab
    {
        get => _activeTab;
        set { if (_activeTab != value) { _activeTab = value; OnPropertyChanged(); } }
    }

    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }
    public string CurveSummary { get => _curveSummary; private set { _curveSummary = value; OnPropertyChanged(); } }

    public string DisplaysOffScopePill => _syncPeer ? "Mesh · Awake" : "Local · Awake";

    public bool TraySyncedOnline => _syncPeer && _macOnline;

    public string TrayTooltip =>
        $"DeskLux — {Math.Round(_targetNits):F0} nits | Swift {SwiftReadout} [{SwiftOwner}] · Retina {(_macOnline ? RetinaReadout : "offline")} · Legion {_legionWmi:F0}%";

    private void ApplyConfigFieldsToLocal(DeskLuxConfig cfg)
    {
        _targetNits = cfg.ClampTargetNits(cfg.TargetNits);
        _syncPeer = cfg.SyncPeer;
        _followLaptopKeys = cfg.FollowLaptopKeys;
        _lockToSwiftMax = cfg.LockToSwiftMax;
        _masterMaxNits = cfg.EffectiveMaxNits;
        _retinaScale = cfg.Displays.Retina.NitsScale;
        _legionTrimOffset = cfg.Displays.Legion.TrimOffset;
    }

    private void SaveConfigSelf()
    {
        _ignoreConfigWatchUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
        if (_coord.Config.Save()) return;

        // Nothing was written, so do not swallow the next watcher event (it may be the user's fix).
        _ignoreConfigWatchUntilUtc = DateTime.MinValue;
        string message = DeskLuxConfig.LastLoadStatus.Valid ? "Settings could not be saved to config.json" : ConfigUnreadableStatus;
        _configErrorShown = !DeskLuxConfig.LastLoadStatus.Valid;
        if (_dispatcher.CheckAccess()) StatusMessage = message;
        else _ = _dispatcher.BeginInvoke(() => StatusMessage = message);
    }

    private void StartConfigWatcher()
    {
        try
        {
            Directory.CreateDirectory(DeskLuxConfig.ConfigDir);
            _configWatcher = new FileSystemWatcher(DeskLuxConfig.ConfigDir, "config.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            // Editors and other writers raise several events per save and may be caught mid-write:
            // wait until the file has been quiet for a moment before reloading it.
            _configWatchDebounce = new System.Threading.Timer(_ =>
            {
                if (DateTime.UtcNow < _ignoreConfigWatchUntilUtc) return;
                _dispatcher.BeginInvoke(() =>
                {
                    if (DateTime.UtcNow < _ignoreConfigWatchUntilUtc) return;
                    HandleExternalConfigChange();
                });
            }, null, Timeout.Infinite, Timeout.Infinite);
            FileSystemEventHandler handler = (_, _) =>
            {
                if (DateTime.UtcNow < _ignoreConfigWatchUntilUtc) return;
                try { _configWatchDebounce?.Change(ConfigWatchDebounceMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
            };
            _configWatcher.Changed += handler;
            _configWatcher.Created += handler;
            _configWatcher.Renamed += (_, _) => handler(this, new FileSystemEventArgs(WatcherChangeTypes.Changed, DeskLuxConfig.ConfigDir, "config.json"));
        }
        catch { }
    }

    private void HandleExternalConfigChange()
    {
        double oldTarget = _targetNits;
        bool oldFollow = _followLaptopKeys;
        _coord.ReloadConfig();
        _suppressCallbacks = true;
        try
        {
            ApplyConfigFieldsToLocal(_coord.Config);
            PreviewIndividualSlidersForTarget(_targetNits);
            OnPropertyChanged(nameof(TargetNits));
            OnPropertyChanged(nameof(TargetNitsLabel));
            OnPropertyChanged(nameof(MasterMaxNits));
            OnPropertyChanged(nameof(SyncPeer));
            OnPropertyChanged(nameof(FollowLaptopKeys));
            OnPropertyChanged(nameof(LockToSwiftMax));
            OnPropertyChanged(nameof(RetinaScale));
            OnPropertyChanged(nameof(RetinaScaleLabel));
            OnPropertyChanged(nameof(LegionTrimOffset));
            OnPropertyChanged(nameof(LegionTrimLabel));
            OnPropertyChanged(nameof(PeerHeaderPillText));
            OnPropertyChanged(nameof(PeerPillState));
            OnPropertyChanged(nameof(DisplaysOffScopePill));
            NotifyConfigLabelsChanged();
            NotifyPresetAndAnchorHighlightsChanged();
        }
        finally
        {
            _suppressCallbacks = false;
        }
        if (_followLaptopKeys != oldFollow)
        {
            if (_followLaptopKeys) _coord.LocalEngine.StartLaptopBrightnessWatcher();
            else _coord.LocalEngine.StopLaptopBrightnessWatcher();
        }
        RefreshCurveSummary();
        if (_coord.Config.LoadError != null)
        {
            _configErrorShown = true;
            StatusMessage = ConfigUnreadableStatus;
        }
        else if (_configErrorShown)
        {
            _configErrorShown = false;
            StatusMessage = "config.json is readable again · settings reloaded";
        }
        else if (Math.Abs(_targetNits - oldTarget) >= 0.5)
            StatusMessage = $"Synced externally → {Math.Round(_targetNits):F0} nits";
        TrayNeedsUpdate?.Invoke();
    }

    /// <summary>
    /// Re-reads display state into the UI. With <paramref name="queryPeer"/> false only this
    /// machine's displays are read and the last known peer readouts are kept; that is the path
    /// for a change the peer itself just pushed here, so it is not asked for its status again.
    /// </summary>
    public async Task RefreshAsync(bool showStatus = false, bool queryPeer = true)
    {
        if (IsRefreshing)
        {
            // A full refresh must not be lost behind a local-only one that is already running.
            if (queryPeer && !_refreshQueriesPeer)
            {
                _fullRefreshPending = true;
                _fullRefreshPendingShowStatus |= showStatus;
            }
            return;
        }
        IsRefreshing = true;
        _refreshQueriesPeer = queryPeer;
        try
        {
            if (showStatus)
            {
                _coord.MacBridge.ReloadMeshCredentials();
                _coord.MacBridge.ClearOfflineCooldown();
            }
            _coord.ReloadConfig();
            var st = await _coord.GetStatusAsync(queryPeer: queryPeer);

            _dispatcher.Invoke(() =>
            {
                _suppressCallbacks = true;
                try
                {
                    _cachedSwift = st.Local.Swift;
                    _cachedLegion = st.Local.Legion;
                    ApplyConfigFieldsToLocal(_coord.Config);

                    OnPropertyChanged(nameof(TargetNits));
                    OnPropertyChanged(nameof(TargetNitsLabel));
                    OnPropertyChanged(nameof(MasterMaxNits));
                    OnPropertyChanged(nameof(SyncPeer));
                    OnPropertyChanged(nameof(FollowLaptopKeys));
                    OnPropertyChanged(nameof(LockToSwiftMax));
                    OnPropertyChanged(nameof(DisplaysOffScopePill));
                    OnPropertyChanged(nameof(RetinaScale));
                    OnPropertyChanged(nameof(RetinaScaleLabel));
                    OnPropertyChanged(nameof(LegionTrimOffset));
                    OnPropertyChanged(nameof(LegionTrimLabel));
                    NotifyConfigLabelsChanged();
                    NotifyPresetAndAnchorHighlightsChanged();

                    // Without a peer query the owner is only known when Swift is attached here.
                    if (queryPeer || st.Local.Swift != null)
                        SwiftOwner = st.SwiftOwner;
                    if (st.Local.Swift != null)
                    {
                        _swiftIsHdr = st.Local.Swift.HdrEnabled;
                        if (_swiftIsHdr)
                        {
                            SwiftMin = _coord.Config.Displays.Swift.MinHdrSdrWhiteNits;
                            SwiftMax = _coord.Config.Displays.Swift.MaxHdrSdrWhiteNits;
                            _swiftValue = Math.Clamp(Math.Round(st.Local.Swift.SdrWhiteNits), SwiftMin, SwiftMax);
                            SwiftReadout = $"{_swiftValue:F0} nits";
                            SwiftBadge = $"{st.LocalHost} · HDR SDR-White";
                        }
                        else
                        {
                            SwiftMin = 0;
                            SwiftMax = 100;
                            _swiftValue = st.Local.Swift.DdcBrightness ?? _coord.Config.NitsToSwiftSdrPercent(_targetNits);
                            SwiftReadout = $"{_swiftValue:F0}%";
                            SwiftBadge = $"{st.LocalHost} · SDR DDC/CI";
                        }
                        OnPropertyChanged(nameof(SwiftValue));
                    }
                    else if (!queryPeer)
                    {
                        // Peer not queried: keep the last known Swift owner, badge and readout.
                    }
                    else if (st.Mac.SwiftPresentOnMac)
                    {
                        _swiftIsHdr = false;
                        SwiftMin = 0;
                        SwiftMax = 100;
                        _swiftValue = Math.Round((st.Mac.SwiftBrightness01 ?? 0.5) * 100.0);
                        SwiftReadout = $"{_swiftValue:F0}%";
                        SwiftBadge = st.Mac.SwiftHdrOnMac ? $"{st.PeerHost} · BetterDisplay HDR" : $"{st.PeerHost} · BetterDisplay";
                        OnPropertyChanged(nameof(SwiftValue));
                    }
                    else
                    {
                        SwiftBadge = st.Mac.Online ? "Not attached" : $"Owner unknown ({st.PeerHost} offline)";
                        SwiftReadout = "—";
                    }

                    if (st.Local.Legion != null)
                    {
                        _legionWmi = st.Local.Legion.WmiBrightness ?? _coord.Config.NitsToLegionWmi(_targetNits);
                        double est = st.Local.Legion.EstimatedNits;
                        LegionReadout = $"{_legionWmi:F0}% (~{Math.Round(est):F0}n)";
                        LegionBadge = st.Local.Legion.HdrEnabled ? $"{st.LocalHost} · HDR + WMI" : $"{st.LocalHost} · SDR + WMI";
                        OnPropertyChanged(nameof(LegionWmi));
                    }
                    else
                    {
                        LegionBadge = "Not detected";
                    }

                    if (queryPeer)
                    {
                        _macLatencyMs = st.Mac.LatencyMs;
                        MacOnline = st.Mac.Online && st.Mac.RetinaPresent;
                        OnPropertyChanged(nameof(PeerHeaderPillText));
                        OnPropertyChanged(nameof(PeerPillState));
                        OnPropertyChanged(nameof(SyncPeerButtonLabel));
                        OnPropertyChanged(nameof(PushConfigButtonLabel));
                        OnPropertyChanged(nameof(SaveAndSyncButtonLabel));
                        if (st.Mac.Online && st.Mac.RetinaNits.HasValue)
                        {
                            _retinaNits = Math.Round(st.Mac.RetinaNits.Value);
                            RetinaReadout = $"{_retinaNits:F0} nits";
                            RetinaBadge = $"{st.PeerHost} · BetterDisplay ({_macLatencyMs} ms)";
                            OnPropertyChanged(nameof(RetinaNits));
                        }
                        else
                        {
                            RetinaBadge = $"{st.PeerHost} · {(st.Mac.Error ?? "Offline")}";
                            RetinaReadout = "Offline";
                        }
                    }

                    RefreshCurveSummary();
                    if (showStatus)
                    {
                        StatusMessage = $"Refreshed · Swift [{SwiftOwner}] {SwiftReadout} · Retina {RetinaReadout} · Legion {LegionReadout}";
                    }
                }
                finally
                {
                    _suppressCallbacks = false;
                }
                TrayNeedsUpdate?.Invoke();
            });
        }
        finally
        {
            IsRefreshing = false;
        }

        if (_fullRefreshPending)
        {
            bool pendingShowStatus = _fullRefreshPendingShowStatus;
            _fullRefreshPending = false;
            _fullRefreshPendingShowStatus = false;
            await RefreshAsync(pendingShowStatus, queryPeer: true);
        }
    }

    public void StepFromHotkey(int stepDelta, bool showOsd = true)
    {
        double next = _coord.Config.StepNits(_targetNits, stepDelta);
        ApplyTargetNow(next, showOsd: showOsd, title: "Desk Brightness");
    }

    public Task ApplyPresetAsync(string presetName)
    {
        if (!_coord.Config.TryGetPreset(presetName, out double nits)) return Task.CompletedTask;
        string title = $"Preset: {char.ToUpperInvariant(presetName[0])}{presetName[1..].ToLowerInvariant()}";
        ApplyTargetNow(nits, showOsd: true, title: title);
        return Task.CompletedTask;
    }

    public Task SetCalibrationTargetAsync(double nits)
    {
        ApplyTargetNow(nits, showOsd: false, title: "Calibration Anchor");
        StatusMessage = $"Anchor {Math.Round(nits):F0} nits — match Retina & Legion to Swift visually, then Save.";
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads the current local display luminance (Swift if attached, else Legion WMI)
    /// and syncs all 3 displays to match it (1:1 parity with macOS Match Mac / ⌃⌥⌘L).
    /// </summary>
    public async Task SyncFromCurrentDisplayAsync()
    {
        var snap = await Task.Run(() => _coord.LocalEngine.QuerySnapshot(_coord.Config, includeDdcForSdr: true));
        _cachedSwift = snap.Swift;
        _cachedLegion = snap.Legion;

        double? measured = null;
        string src = "Local";
        if (snap.Swift != null)
        {
            measured = snap.Swift.EstimatedNits;
            src = "Swift";
        }
        else if (snap.Legion != null && snap.Legion.WmiBrightness.HasValue)
        {
            measured = snap.Legion.EstimatedNits;
            src = "Legion";
        }

        if (!measured.HasValue)
        {
            StatusMessage = "Local display brightness readout unavailable";
            return;
        }

        ApplyTargetNow(measured.Value, showOsd: true, title: $"Matched to {src}");
    }

    public void ApplyTargetNow(double requestedNits, bool showOsd, string title = "Desk Brightness")
    {
        double clamped = _coord.Config.ClampTargetNits(requestedNits);
        _masterDebounce.Stop();
        _peerDebounce.Stop();

        _suppressCallbacks = true;
        _targetNits = clamped;
        PreviewIndividualSlidersForTarget(clamped);
        OnPropertyChanged(nameof(TargetNits));
        OnPropertyChanged(nameof(TargetNitsLabel));
        NotifyPresetAndAnchorHighlightsChanged();
        _suppressCallbacks = false;

        _ = ApplyMasterLocalThenPeerAsync(showOsd: showOsd, title: title, immediatePeer: true);
    }

    public void AdjustRetinaScale(double delta)
    {
        double next = Math.Clamp(Math.Round(_retinaScale + delta, 3), 0.60, 1.60);
        RetinaScale = next;
        _coord.Config.Displays.Retina.NitsScale = next;
        SaveConfigSelf();
        RefreshCurveSummary();
        double newRet = _coord.Config.NitsToRetinaNits(_targetNits);
        RetinaNits = newRet;
        StatusMessage = $"Retina scale → {next:F3}x (Retina {newRet:F0} nits)";
    }

    public void AdjustLegionTrim(int delta)
    {
        int next = Math.Clamp(_legionTrimOffset + delta, -15, 15);
        LegionTrimOffset = next;
        _coord.Config.Displays.Legion.TrimOffset = next;
        SaveConfigSelf();
        RefreshCurveSummary();
        int newWmi = _coord.Config.NitsToLegionWmi(_targetNits);
        LegionWmi = newWmi;
        StatusMessage = $"Legion WMI trim → {(next >= 0 ? $"+{next}" : $"{next}")}% (WMI {newWmi}%)";
    }

    public async Task SaveCalibrationPointAsync()
    {
        double refNits = (SwiftAvailable && _swiftIsHdr) ? _swiftValue : _targetNits;
        int? swiftSdrPct = (SwiftAvailable && !_swiftIsHdr) ? (int)Math.Round(_swiftValue) : null;
        double? retinaActual = _macOnline ? _retinaNits : null;

        _ignoreConfigWatchUntilUtc = DateTime.UtcNow.AddMilliseconds(1200);
        var (ok, msg) = await _coord.SaveCalibrationPointAsync(
            referenceNits: refNits,
            legionWmi: (int)Math.Round(_legionWmi),
            retinaMeasuredNits: retinaActual,
            swiftSdrPercent: swiftSdrPct,
            pushToMac: _syncPeer);

        RetinaScale = _coord.Config.Displays.Retina.NitsScale;
        LegionTrimOffset = _coord.Config.Displays.Legion.TrimOffset;
        RefreshCurveSummary();
        StatusMessage = ok ? $"Saved: {msg}" : $"Error: {msg}";
    }

    public async Task SyncConfigToMacAsync()
    {
        string peer = PeerHostName;
        StatusMessage = $"Pushing config.json to {peer}…";
        var (ok, detail) = await _coord.MacBridge.PushConfigToMacAsync(_coord.Config.ToJson());
        StatusMessage = ok ? $"Calibration config pushed to {peer}." : $"Push failed: {detail}";
    }

    public void RequestCalibrationStudio() => CalibrationStudioRequested?.Invoke();

    public void TurnOffAllDisplaysKeepAwake()
    {
        BeforeDisplaysOffRequested?.Invoke();
        bool syncNow = _syncPeer;
        StatusMessage = syncNow
            ? "Turning off all mesh displays (keeping machines awake)…"
            : "Turning off Legion displays (keeping machine awake)…";
        _ = Task.Run(async () =>
        {
            await Task.Delay(220);
            var res = await _coord.TurnOffAllDisplaysKeepAwakeAsync(includePeer: syncNow, delayMs: 180, dryRun: false);
            _ = _dispatcher.BeginInvoke(() => StatusMessage = res.Detail);
        });
    }

    public void WakeAllDisplays()
    {
        bool syncNow = _syncPeer;
        StatusMessage = "Waking mesh displays…";
        _ = Task.Run(async () =>
        {
            var (_, detail, _) = await _coord.WakeAllDisplaysAsync(includePeer: syncNow);
            _ = _dispatcher.BeginInvoke(() => StatusMessage = detail);
        });
    }

    private void PreviewIndividualSlidersForTarget(double nits)
    {
        if (_cachedSwift != null)
        {
            if (_swiftIsHdr)
            {
                _swiftValue = Math.Clamp(Math.Round(_coord.Config.NitsToSwiftHdrSdrWhite(nits) * 80.0 / 1000.0), SwiftMin, SwiftMax);
                SwiftReadout = $"{_swiftValue:F0} nits";
            }
            else
            {
                _swiftValue = _coord.Config.NitsToSwiftSdrPercent(nits);
                SwiftReadout = $"{_swiftValue:F0}%";
            }
            OnPropertyChanged(nameof(SwiftValue));
        }
        else if (string.Equals(_swiftOwner, PeerHostName, StringComparison.OrdinalIgnoreCase))
        {
            _swiftValue = _coord.Config.NitsToSwiftSdrPercent(nits);
            SwiftReadout = $"{_swiftValue:F0}%";
            OnPropertyChanged(nameof(SwiftValue));
        }

        _legionWmi = _coord.Config.NitsToLegionWmi(nits);
        LegionReadout = $"{_legionWmi:F0}% (~{Math.Round(nits):F0}n)";
        OnPropertyChanged(nameof(LegionWmi));

        _retinaNits = Math.Round(_coord.Config.NitsToRetinaNits(nits));
        if (_macOnline) RetinaReadout = $"{_retinaNits:F0} nits";
        OnPropertyChanged(nameof(RetinaNits));
    }

    private async Task ApplyMasterLocalThenPeerAsync(bool showOsd, string title = "Desk Brightness", bool immediatePeer = false)
    {
        double nits = _targetNits;
        bool doPeer = _syncPeer;

        if (showOsd)
        {
            string detail = $"Swift {SwiftReadout} · Retina {(doPeer ? $"{_retinaNits:F0} nits" : "off")} · Legion {_legionWmi:F0}%";
            OsdRequested?.Invoke(nits, _masterMaxNits, detail, title);
        }

        var localTask = Task.Run(() =>
        {
            if (_cachedSwift == null && _cachedLegion == null)
            {
                var snap = _coord.LocalEngine.QuerySnapshot(_coord.Config, includeDdcForSdr: false);
                _cachedSwift = snap.Swift;
                _cachedLegion = snap.Legion;
            }
            if (_cachedSwift != null) _coord.LocalEngine.SetSwiftForNits(_coord.Config, nits, _cachedSwift);
            if (_cachedLegion != null) _coord.LocalEngine.SetLegionForNits(_coord.Config, nits, _cachedLegion);
        });

        Task? peerTask = null;
        if (doPeer && immediatePeer)
        {
            _coord.MacBridge.ClearOfflineCooldown();
            peerTask = PushPeerOnlyAsync(respectCooldown: false);
        }

        await localTask;

        _coord.Config.TargetNits = nits;
        SaveConfigSelf();
        TrayNeedsUpdate?.Invoke();

        if (!doPeer)
        {
            StatusMessage = $"Local synced → {Math.Round(nits):F0} nits";
        }
        else if (peerTask != null)
        {
            await peerTask;
        }
        else
        {
            _peerDebounce.Stop();
            _peerDebounce.Start();
        }
    }

    private async Task PushPeerOnlyAsync(bool respectCooldown)
    {
        if (!_syncPeer) return;
        double nits = _targetNits;
        double retNits = _coord.Config.NitsToRetinaNits(nits);
        var (ok, ms, detail) = await _coord.MacBridge.SetMacTargetNitsAsync(
            _coord.Config,
            nits,
            onlyDisplay: null,
            showOsd: false,
            respectCooldown: respectCooldown);
        _dispatcher.Invoke(() =>
        {
            string peer = PeerHostName;
            if (ms > 0) _macLatencyMs = ms;
            MacOnline = ok;
            OnPropertyChanged(nameof(PeerHeaderPillText));
            OnPropertyChanged(nameof(PeerPillState));
            RetinaBadge = ok ? $"{peer} · BetterDisplay ({ms} ms)" : $"{peer} · {detail}";
            if (ok) RetinaReadout = $"{Math.Round(retNits):F0} nits";
            StatusMessage = ok
                ? $"Synced {Math.Round(nits):F0} nits across all 3 displays ({ms} ms)"
                : $"Local synced · {peer} offline ({detail})";
            TrayNeedsUpdate?.Invoke();
        });
    }

    private async Task ApplySwiftDirectAsync()
    {
        double val = _swiftValue;
        bool hdr = _swiftIsHdr;
        if (_cachedSwift != null)
        {
            var (ok, detail) = await Task.Run(() => _coord.LocalEngine.SetSwiftDirect(_coord.Config, val, hdr, _cachedSwift));
            StatusMessage = ok ? $"Swift [{LocalHostName}] → {detail}" : $"Swift error: {detail}";
        }
        else if (_syncPeer)
        {
            var (ok, ms, detail) = await _coord.MacBridge.SetMacBrightnessAsync(_coord.Config, null, val / 100.0, respectCooldown: false);
            StatusMessage = ok ? $"Swift [{PeerHostName}] → {val:F0}% ({ms} ms)" : $"Swift [{PeerHostName}] error: {detail}";
        }
    }

    private async Task ApplyLegionDirectAsync()
    {
        int wmi = (int)Math.Round(_legionWmi);
        var (ok, _, detail) = await Task.Run(() => _coord.LocalEngine.SetLegionWmiDirect(_coord.Config, wmi, _cachedLegion));
        StatusMessage = ok ? $"Legion → {detail}" : "Legion WMI error";
    }

    private async Task ApplyRetinaDirectAsync()
    {
        double nits = _retinaNits;
        string peer = PeerHostName;
        var (ok, ms, detail) = await _coord.MacBridge.SetMacBrightnessAsync(_coord.Config, nits, null, respectCooldown: false);
        if (ms > 0) _macLatencyMs = ms;
        MacOnline = ok;
        OnPropertyChanged(nameof(PeerHeaderPillText));
        OnPropertyChanged(nameof(PeerPillState));
        RetinaBadge = ok ? $"{peer} · BetterDisplay ({ms} ms)" : $"{peer} · {detail}";
        StatusMessage = ok ? $"Retina → {nits:F0} nits ({ms} ms)" : $"Retina error: {detail}";
        TrayNeedsUpdate?.Invoke();
    }

    private void OnExternalLaptopWmiChanged(int wmiPercent)
    {
        if (!_followLaptopKeys) return;
        double mappedNits = _coord.Config.ClampTargetNits(_coord.Config.LegionWmiToNits(wmiPercent));
        _dispatcher.BeginInvoke(() =>
        {
            _suppressCallbacks = true;
            _legionWmi = wmiPercent;
            LegionReadout = $"{wmiPercent}% (~{Math.Round(mappedNits):F0}n)";
            _targetNits = mappedNits;
            if (_cachedSwift != null)
            {
                if (_swiftIsHdr)
                {
                    _swiftValue = Math.Clamp(Math.Round(_coord.Config.NitsToSwiftHdrSdrWhite(mappedNits) * 80.0 / 1000.0), SwiftMin, SwiftMax);
                    SwiftReadout = $"{_swiftValue:F0} nits";
                }
                else
                {
                    _swiftValue = _coord.Config.NitsToSwiftSdrPercent(mappedNits);
                    SwiftReadout = $"{_swiftValue:F0}%";
                }
                OnPropertyChanged(nameof(SwiftValue));
            }
            else if (string.Equals(_swiftOwner, PeerHostName, StringComparison.OrdinalIgnoreCase))
            {
                _swiftValue = _coord.Config.NitsToSwiftSdrPercent(mappedNits);
                SwiftReadout = $"{_swiftValue:F0}%";
                OnPropertyChanged(nameof(SwiftValue));
            }
            _retinaNits = Math.Round(_coord.Config.NitsToRetinaNits(mappedNits));
            if (_macOnline) RetinaReadout = $"{_retinaNits:F0} nits";
            OnPropertyChanged(nameof(LegionWmi));
            OnPropertyChanged(nameof(TargetNits));
            OnPropertyChanged(nameof(TargetNitsLabel));
            OnPropertyChanged(nameof(RetinaNits));
            NotifyPresetAndAnchorHighlightsChanged();
            _suppressCallbacks = false;

            _ = Task.Run(() =>
            {
                if (_cachedSwift != null) _coord.LocalEngine.SetSwiftForNits(_coord.Config, mappedNits, _cachedSwift);
            });
            _coord.Config.TargetNits = mappedNits;
            SaveConfigSelf();

            OsdRequested?.Invoke(mappedNits, _masterMaxNits,
                $"Swift {SwiftReadout} · Retina {(_syncPeer ? $"{_retinaNits:F0} nits" : "off")} · Legion {wmiPercent}%",
                "Followed Legion Keys");
            TrayNeedsUpdate?.Invoke();

            if (_syncPeer)
            {
                _peerDebounce.Stop();
                _peerDebounce.Start();
            }
        });
    }

    private void RefreshCurveSummary()
    {
        var pts = _coord.Config.Displays.Legion.WmiCurve
            .Where(p => p is { Length: >= 2 })
            .OrderBy(p => p[0])
            .Select(p => $"{p[0]:F0}n→{p[1]:F0}%");
        string trimStr = _coord.Config.Displays.Legion.TrimOffset >= 0
            ? $"+{_coord.Config.Displays.Legion.TrimOffset}%"
            : $"{_coord.Config.Displays.Legion.TrimOffset}%";
        CurveSummary =
            $"Legion WMI: {string.Join("  ", pts)}\n" +
            $"Retina scale: {_coord.Config.Displays.Retina.NitsScale:F3}x (offset {_coord.Config.Displays.Retina.NitsOffset:F0}n) · Legion trim: {trimStr}";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _configWatcher?.Dispose();
        _configWatchDebounce?.Dispose();
        _masterDebounce.Stop();
        _peerDebounce.Stop();
        _swiftDebounce.Stop();
        _legionDebounce.Stop();
        _retinaDebounce.Stop();
        _coord.LocalEngine.ExternalLaptopBrightnessChanged -= OnExternalLaptopWmiChanged;
    }
}

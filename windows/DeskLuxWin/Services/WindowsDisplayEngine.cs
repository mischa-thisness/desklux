using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace DeskLuxWin.Services;

public sealed class LocalMonitorInfo
{
    public string Role { get; set; } = ""; // "swift" or "legion" or "other"
    public string FriendlyName { get; set; } = "";
    public string DevicePath { get; set; } = "";
    public string GdiDeviceName { get; set; } = ""; // e.g. \\.\DISPLAY1
    public uint AdapterLow { get; set; }
    public int AdapterHigh { get; set; }
    public uint TargetId { get; set; }
    public uint OutputTech { get; set; }
    public bool IsInternal => OutputTech == 11 || OutputTech == 0x80000000u || DevicePath.Contains("SDC420B", StringComparison.OrdinalIgnoreCase);
    public bool HdrSupported { get; set; }
    public bool HdrEnabled { get; set; }
    public uint BitsPerColor { get; set; }
    public uint SdrWhiteLevel { get; set; } // 1000 = 80 nits
    public double SdrWhiteNits => Math.Round(SdrWhiteLevel * 80.0 / 1000.0, 1);
    public int? DdcBrightness { get; set; } // 0..100
    public int? WmiBrightness { get; set; } // 0..100
    public string ControlMode { get; set; } = "";
    public double EstimatedNits { get; set; }
}

public sealed class LocalDisplaysSnapshot
{
    public LocalMonitorInfo? Swift { get; set; }
    public LocalMonitorInfo? Legion { get; set; }
    public List<LocalMonitorInfo> All { get; set; } = new();
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Direct Win32 CCD (HDR SDRWhiteLevel via 0xFFFFFFEE), dxva2 DDC/CI (VCP 0x10 for SDR),
/// and WMI (internal Legion Pro 7 OLED brightness + live Fn-key event watcher).
/// </summary>
public sealed class WindowsDisplayEngine : IDisposable
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;
    private const uint DISPLAYCONFIG_DEVICE_INFO_SET_SDR_WHITE_LEVEL = 0xFFFFFFEEu;

    private static readonly string CrossProcessWmiSuppressPath =
        Path.Combine(Path.GetTempPath(), "desklux-wmi-suppress.txt");

    private readonly object _wmiLock = new();
    private ManagementEventWatcher? _wmiWatcher;
    private long _suppressWmiEchoUntilTicks = DateTime.MinValue.Ticks;
    private int _lastReportedWmi = -1;
    private bool _disposed;

    public event Action<int>? ExternalLaptopBrightnessChanged;

    public void SuppressWmiEcho(int durationMs = 1500)
    {
        long target = DateTime.UtcNow.AddMilliseconds(Math.Max(200, durationMs)).Ticks;
        long current;
        do
        {
            current = Interlocked.Read(ref _suppressWmiEchoUntilTicks);
            if (current >= target) break;
        } while (Interlocked.CompareExchange(ref _suppressWmiEchoUntilTicks, target, current) != current);
    }

    public static void WriteCrossProcessWmiSuppress(int durationMs = 2000)
    {
        try
        {
            long untilTicks = DateTime.UtcNow.AddMilliseconds(Math.Max(300, durationMs)).Ticks;
            File.WriteAllText(CrossProcessWmiSuppressPath, untilTicks.ToString(CultureInfo.InvariantCulture));
        }
        catch { }
    }

    private static bool IsCrossProcessWmiSuppressed()
    {
        try
        {
            if (!File.Exists(CrossProcessWmiSuppressPath)) return false;
            string raw = File.ReadAllText(CrossProcessWmiSuppressPath).Trim();
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long untilTicks))
            {
                return DateTime.UtcNow.Ticks < untilTicks;
            }
        }
        catch { }
        return false;
    }

    public LocalDisplaysSnapshot QuerySnapshot(DeskLuxConfig cfg, bool includeDdcForSdr = true)
    {
        var snap = new LocalDisplaysSnapshot();
        var targets = QueryDisplayConfigTargets();
        int? wmi = GetWmiBrightness();

        foreach (var t in targets)
        {
            if (IsSwift(t, cfg.Displays.Swift))
            {
                t.Role = "swift";
                if (t.HdrEnabled)
                {
                    t.ControlMode = "HDR SDR-White";
                    t.EstimatedNits = cfg.SwiftHdrSdrWhiteToNits(t.SdrWhiteLevel);
                }
                else
                {
                    t.ControlMode = "SDR DDC/CI";
                    if (includeDdcForSdr)
                    {
                        t.DdcBrightness = GetDdcBrightness(cfg.Displays.Swift.FriendlyMatch, t.GdiDeviceName);
                    }
                    t.EstimatedNits = t.DdcBrightness.HasValue
                        ? cfg.SwiftSdrPercentToNits(t.DdcBrightness.Value)
                        : cfg.TargetNits;
                }
                snap.Swift = t;
            }
            else if (IsLegion(t, cfg.Displays.Legion))
            {
                t.Role = "legion";
                t.FriendlyName = string.IsNullOrWhiteSpace(t.FriendlyName)
                    ? cfg.Displays.Legion.Label
                    : t.FriendlyName;
                t.WmiBrightness = wmi;
                t.ControlMode = t.HdrEnabled ? "HDR + WMI" : "SDR + WMI";
                t.EstimatedNits = wmi.HasValue ? cfg.LegionWmiToNits(wmi.Value) : cfg.TargetNits;
                snap.Legion = t;
            }
            else
            {
                t.Role = "other";
            }
            snap.All.Add(t);
        }

        return snap;
    }

    public (bool Ok, string Mode, string Detail) SetSwiftForNits(DeskLuxConfig cfg, double targetNits, LocalMonitorInfo? cachedSwift = null)
    {
        var swift = cachedSwift ?? QuerySnapshot(cfg, includeDdcForSdr: false).Swift;
        if (swift == null)
            return (false, "absent", "PG32UCDP not attached to local Windows host");

        if (swift.HdrEnabled)
        {
            uint sdrLevel = cfg.NitsToSwiftHdrSdrWhite(targetNits);
            int rc = SetSdrWhiteLevel(swift.AdapterLow, swift.AdapterHigh, swift.TargetId, sdrLevel);
            double actualNits = sdrLevel * 80.0 / 1000.0;
            return (rc == 0, "HDR SDR-White", $"SDRWhiteLevel={sdrLevel} ({actualNits:F0} nits, rc={rc})");
        }
        else
        {
            int pct = cfg.NitsToSwiftSdrPercent(targetNits);
            bool ok = SetDdcBrightness(cfg.Displays.Swift.FriendlyMatch, pct, swift.GdiDeviceName);
            return (ok, "SDR DDC/CI", $"VCP 0x10={pct}%");
        }
    }

    public (bool Ok, string Detail) SetSwiftDirect(DeskLuxConfig cfg, double value, bool isHdr, LocalMonitorInfo? cachedSwift = null)
    {
        var swift = cachedSwift ?? QuerySnapshot(cfg, includeDdcForSdr: false).Swift;
        if (swift == null) return (false, "PG32UCDP not attached to local Windows host");

        if (isHdr || swift.HdrEnabled)
        {
            double clampedNits = Math.Clamp(value, cfg.Displays.Swift.MinHdrSdrWhiteNits, cfg.Displays.Swift.MaxHdrSdrWhiteNits);
            uint sdrLevel = (uint)Math.Clamp(Math.Round((clampedNits * 1000.0 / 80.0) / 50.0) * 50.0, 1000.0, 6000.0);
            int rc = SetSdrWhiteLevel(swift.AdapterLow, swift.AdapterHigh, swift.TargetId, sdrLevel);
            return (rc == 0, $"SDRWhiteLevel={sdrLevel} ({sdrLevel * 80.0 / 1000.0:F0} nits)");
        }
        else
        {
            int pct = Math.Clamp((int)Math.Round(value), 0, 100);
            bool ok = SetDdcBrightness(cfg.Displays.Swift.FriendlyMatch, pct, swift.GdiDeviceName);
            return (ok, $"VCP 0x10={pct}%");
        }
    }

    public (bool Ok, int WmiPercent, string Detail) SetLegionForNits(DeskLuxConfig cfg, double targetNits, LocalMonitorInfo? cachedLegion = null)
    {
        int wmiPct = cfg.NitsToLegionWmi(targetNits);
        return SetLegionWmiDirect(cfg, wmiPct, cachedLegion);
    }

    public (bool Ok, int WmiPercent, string Detail) SetLegionWmiDirect(DeskLuxConfig cfg, int wmiPercent, LocalMonitorInfo? cachedLegion = null)
    {
        int clamped = Math.Clamp(wmiPercent, 0, 100);
        if (cfg.Displays.Legion.KeepSdrWhiteAtBaseline && cachedLegion != null && cachedLegion.HdrEnabled && cachedLegion.SdrWhiteLevel != 1000)
        {
            SetSdrWhiteLevel(cachedLegion.AdapterLow, cachedLegion.AdapterHigh, cachedLegion.TargetId, 1000);
        }
        bool ok = SetWmiBrightness(clamped);
        return (ok, clamped, $"WMI={clamped}%");
    }

    public void StartLaptopBrightnessWatcher()
    {
        lock (_wmiLock)
        {
            if (_wmiWatcher != null || _disposed) return;
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                var query = new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent");
                _wmiWatcher = new ManagementEventWatcher(scope, query);
                _wmiWatcher.EventArrived += (_, args) =>
                {
                    try
                    {
                        long suppressTicks = Interlocked.Read(ref _suppressWmiEchoUntilTicks);
                        long nowTicks = DateTime.UtcNow.Ticks;
                        if (nowTicks < suppressTicks || IsCrossProcessWmiSuppressed()) return;
                        object? raw = args.NewEvent?.Properties["Brightness"]?.Value;
                        if (raw == null) return;
                        int val = Convert.ToInt32(raw);
                        if (val == Volatile.Read(ref _lastReportedWmi) && nowTicks < suppressTicks + TimeSpan.FromMilliseconds(250).Ticks) return;
                        Volatile.Write(ref _lastReportedWmi, val);
                        ExternalLaptopBrightnessChanged?.Invoke(val);
                    }
                    catch { }
                };
                _wmiWatcher.Start();
            }
            catch
            {
                _wmiWatcher = null;
            }
        }
    }

    public void StopLaptopBrightnessWatcher()
    {
        lock (_wmiLock)
        {
            if (_wmiWatcher != null)
            {
                try { _wmiWatcher.Stop(); } catch { }
                try { _wmiWatcher.Dispose(); } catch { }
                _wmiWatcher = null;
            }
        }
    }

    public int? GetWmiBrightness()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    return Convert.ToInt32(obj["CurrentBrightness"]);
                }
            }
        }
        catch { }
        return null;
    }

    public bool SetWmiBrightness(int percent)
    {
        byte val = (byte)Math.Clamp(percent, 0, 100);
        try
        {
            SuppressWmiEcho(1100);
            Volatile.Write(ref _lastReportedWmi, val);
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            bool any = false;
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, val });
                    any = true;
                }
            }
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSwift(LocalMonitorInfo m, SwiftDisplayConfig cfg) =>
        m.DevicePath.Contains(cfg.EdidPrefix, StringComparison.OrdinalIgnoreCase) ||
        m.FriendlyName.Contains(cfg.FriendlyMatch, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegion(LocalMonitorInfo m, LegionDisplayConfig cfg) =>
        m.DevicePath.Contains(cfg.EdidPrefix, StringComparison.OrdinalIgnoreCase) ||
        m.OutputTech == 11 ||
        m.OutputTech == 0x80000000u;

    private static List<LocalMonitorInfo> QueryDisplayConfigTargets()
    {
        var list = new List<LocalMonitorInfo>();
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
            return list;

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return list;

        var seen = new HashSet<(uint, int, uint)>();
        for (int i = 0; i < pathCount; i++)
        {
            var sInfo = paths[i].sourceInfo;
            var tInfo = paths[i].targetInfo;
            var key = (tInfo.adapterId.LowPart, tInfo.adapterId.HighPart, tInfo.id);
            if (!seen.Add(key)) continue;

            var srcReq = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = sInfo.adapterId,
                    id = sInfo.id
                }
            };
            DisplayConfigGetDeviceInfo(ref srcReq);

            var nameReq = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = tInfo.adapterId,
                    id = tInfo.id
                }
            };
            DisplayConfigGetDeviceInfo(ref nameReq);

            var acReq = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                    adapterId = tInfo.adapterId,
                    id = tInfo.id
                }
            };
            DisplayConfigGetDeviceInfo(ref acReq);

            var sdrReq = new DISPLAYCONFIG_SDR_WHITE_LEVEL
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SDR_WHITE_LEVEL>(),
                    adapterId = tInfo.adapterId,
                    id = tInfo.id
                }
            };
            DisplayConfigGetDeviceInfo(ref sdrReq);

            list.Add(new LocalMonitorInfo
            {
                FriendlyName = nameReq.monitorFriendlyDeviceName ?? "",
                DevicePath = nameReq.monitorDevicePath ?? "",
                GdiDeviceName = srcReq.viewGdiDeviceName ?? "",
                AdapterLow = tInfo.adapterId.LowPart,
                AdapterHigh = tInfo.adapterId.HighPart,
                TargetId = tInfo.id,
                OutputTech = tInfo.outputTechnology,
                HdrSupported = (acReq.value & 1u) != 0,
                HdrEnabled = (acReq.value & 2u) != 0,
                BitsPerColor = acReq.bitsPerColorChannel,
                SdrWhiteLevel = sdrReq.SDRWhiteLevel >= 1000 ? sdrReq.SDRWhiteLevel : 1000u
            });
        }

        return list;
    }

    public static int SetSdrWhiteLevel(uint adapterLow, int adapterHigh, uint targetId, uint sdrWhiteLevel)
    {
        var req = new DISPLAYCONFIG_SET_SDR_WHITE_LEVEL
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_SET_SDR_WHITE_LEVEL,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SET_SDR_WHITE_LEVEL>(),
                adapterId = new LUID { LowPart = adapterLow, HighPart = adapterHigh },
                id = targetId
            },
            SDRWhiteLevel = Math.Clamp(sdrWhiteLevel, 1000u, 6000u),
            finalValue = 1
        };
        return DisplayConfigSetDeviceInfo(ref req);
    }

    private static string GetMonitorGdiName(IntPtr hMon)
    {
        var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
        return GetMonitorInfoW(hMon, ref mi) ? (mi.szDevice ?? "") : "";
    }

    public static int? GetDdcBrightness(string descContains, string? gdiDeviceName = null)
    {
        int? found = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, _, _) =>
        {
            bool gdiMatch = !string.IsNullOrWhiteSpace(gdiDeviceName) &&
                            string.Equals(GetMonitorGdiName(hMon), gdiDeviceName, StringComparison.OrdinalIgnoreCase);
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                {
                    try
                    {
                        foreach (var pm in arr)
                        {
                            bool descMatch = pm.szPhysicalMonitorDescription != null &&
                                             pm.szPhysicalMonitorDescription.Contains(descContains, StringComparison.OrdinalIgnoreCase);
                            if (gdiMatch || descMatch)
                            {
                                if (GetVCPFeatureAndVCPFeatureReply(pm.hPhysicalMonitor, 0x10, IntPtr.Zero, out uint cur, out uint max) && max > 0)
                                {
                                    found = (int)Math.Round(cur * 100.0 / max);
                                    return false;
                                }
                            }
                        }
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, arr);
                    }
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static bool SetDdcBrightness(string descContains, int percent, string? gdiDeviceName = null)
    {
        bool ok = false;
        uint val = (uint)Math.Clamp(percent, 0, 100);
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, _, _) =>
        {
            bool gdiMatch = !string.IsNullOrWhiteSpace(gdiDeviceName) &&
                            string.Equals(GetMonitorGdiName(hMon), gdiDeviceName, StringComparison.OrdinalIgnoreCase);
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                {
                    try
                    {
                        foreach (var pm in arr)
                        {
                            bool descMatch = pm.szPhysicalMonitorDescription != null &&
                                             pm.szPhysicalMonitorDescription.Contains(descContains, StringComparison.OrdinalIgnoreCase);
                            if (gdiMatch || descMatch)
                            {
                                ok = SetVCPFeature(pm.hPhysicalMonitor, 0x10, val);
                                return false;
                            }
                        }
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, arr);
                    }
                }
            }
            return true;
        }, IntPtr.Zero);
        return ok;
    }

    public void Dispose()
    {
        _disposed = true;
        StopLaptopBrightnessWatcher();
    }

    // --- Win32 Interop ---
    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MONITORINFOEXW { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_TARGET_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation; public uint scaling; public DISPLAYCONFIG_RATIONAL refreshRate; public uint scanLineOrdering; [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_PATH_INFO { public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; public uint flags; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_MODE_INFO { public uint infoType; public uint id; public LUID adapterId; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] pad; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME { public DISPLAYCONFIG_DEVICE_INFO_HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DISPLAYCONFIG_TARGET_DEVICE_NAME { public DISPLAYCONFIG_DEVICE_INFO_HEADER header; public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId; public uint connectorInstance; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO { public DISPLAYCONFIG_DEVICE_INFO_HEADER header; public uint value; public uint colorEncoding; public uint bitsPerColorChannel; }
    [StructLayout(LayoutKind.Sequential)] private struct DISPLAYCONFIG_SDR_WHITE_LEVEL { public DISPLAYCONFIG_DEVICE_INFO_HEADER header; public uint SDRWhiteLevel; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct DISPLAYCONFIG_SET_SDR_WHITE_LEVEL { public DISPLAYCONFIG_DEVICE_INFO_HEADER header; public uint SDRWhiteLevel; public byte finalValue; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct PHYSICAL_MONITOR { public IntPtr hPhysicalMonitor; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription; }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pc, out uint mc);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pc, [Out] DISPLAYCONFIG_PATH_INFO[] p, ref uint mc, [Out] DISPLAYCONFIG_MODE_INFO[] m, IntPtr top);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME req);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME req);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO req);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL req);
    [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SET_SDR_WHITE_LEVEL req);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, PHYSICAL_MONITOR[] pPhysicalMonitorArray);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte bVCPCode, IntPtr pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);
}

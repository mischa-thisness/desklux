using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

// All P/Invokes target system DLLs; never load them from the exe's folder or PATH.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class Program
{
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_QUIT = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private const int SC_MONITORPOWER = 0xF170;
    private const int MONITOR_ON = -1;
    private const int MONITOR_OFF = 2;

    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private const uint ES_CONTINUOUS = 0x80000000;

    private const uint POWER_REQUEST_CONTEXT_VERSION = 0;
    private const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x00000001;
    private const int PowerRequestSystemRequired = 1;

    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const uint PM_REMOVE = 0x0001;

    private const uint DETACHED_PROCESS = 0x00000008;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;

    private const uint MOUSEEVENTF_MOVE = 0x0001;

    private const string StopEventName = @"Local\DisplayOffKeepAwake_Stop_v1";
    private const string ReadyEventName = @"Local\DisplayOffKeepAwake_Ready_v1";
    private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private static readonly string StateFilePath = Path.Combine(Path.GetTempPath(), "display-off-awake.json");

    private static bool _seenDisplayOff;
    private static long _displayOffTimestamp;
    private static string _displayState = "unknown";
    private static bool _shouldExitDaemon;
    private static WndProcDelegate _wndProcKeepAlive;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, uint Flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr[] pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT Context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr PowerRequest, int RequestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr PowerRequest, int RequestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(
        string lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static void EnsureConsoleOutput()
    {
        try
        {
            if (!Console.IsOutputRedirected)
            {
                AttachConsole(-1);
            }
        }
        catch { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool lockScreen = false;
        bool now = false;
        bool dryRun = false;
        bool keepAwake = false;
        bool keepAwakeDaemon = false;
        bool wakeCmd = false;
        bool statusCmd = false;
        int delayMs = 400;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg == "--lock" || arg == "-l")
            {
                lockScreen = true;
            }
            else if (arg == "--now")
            {
                now = true;
            }
            else if (arg == "--dry-run")
            {
                dryRun = true;
            }
            else if (arg == "--keep-awake" || arg == "-k")
            {
                keepAwake = true;
            }
            else if (arg == "--keep-awake-daemon")
            {
                keepAwakeDaemon = true;
            }
            else if (arg == "--wake")
            {
                wakeCmd = true;
            }
            else if (arg == "--status")
            {
                statusCmd = true;
            }
            else if ((arg == "--delay" || arg == "-d") && i + 1 < args.Length)
            {
                int parsed;
                if (int.TryParse(args[++i], out parsed) && parsed >= 0 && parsed <= 30000)
                {
                    delayMs = parsed;
                }
            }
        }

        if (statusCmd)
        {
            return RunStatus();
        }

        if (wakeCmd)
        {
            return RunWake();
        }

        if (dryRun)
        {
            return RunDryRun(keepAwake);
        }

        if (keepAwakeDaemon)
        {
            return RunKeepAwakeDaemon(lockScreen, now ? 0 : delayMs);
        }

        if (keepAwake)
        {
            if (!now)
            {
                WaitForInputRelease(4000);
                if (delayMs > 0)
                {
                    Thread.Sleep(delayMs);
                }
            }
            return LaunchDetachedKeepAwakeDaemon(lockScreen);
        }

        // Standard one-shot display-off (backward compatible)
        SignalStopExistingDaemon();
        if (!now)
        {
            WaitForInputRelease(4000);
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }

        return FireMonitorOffOnce(lockScreen);
    }

    private static int RunStatus()
    {
        EnsureConsoleOutput();
        bool running = false;
        int pid = 0;
        string state = "awake";
        try
        {
            if (File.Exists(StateFilePath))
            {
                string raw = File.ReadAllText(StateFilePath);
                pid = ExtractJsonInt(raw, "pid");
                string st = ExtractJsonString(raw, "display_state");
                if (!string.IsNullOrEmpty(st)) state = st;
                if (pid > 0)
                {
                    try
                    {
                        using (Process p = Process.GetProcessById(pid))
                        {
                            if (!p.HasExited && p.ProcessName.IndexOf("display-off", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                running = true;
                            }
                        }
                    }
                    catch { }
                }
                if (!running)
                {
                    try { File.Delete(StateFilePath); } catch { }
                    pid = 0;
                    state = "awake";
                }
            }
        }
        catch { }

        Console.WriteLine(string.Format(
            "{{\"keep_awake_guard_running\":{0},\"pid\":{1},\"display_state\":\"{2}\"}}",
            running ? "true" : "false",
            pid,
            state));
        return 0;
    }

    private static int RunWake()
    {
        EnsureConsoleOutput();
        bool stoppedGuard = SignalStopExistingDaemon();
        // Wake displays cleanly without keeping a persistent display-required assertion
        SetThreadExecutionState(ES_DISPLAY_REQUIRED);
        IntPtr shellHwnd = GetShellWindow();
        if (shellHwnd != IntPtr.Zero)
        {
            IntPtr res;
            SendMessageTimeout(shellHwnd, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_ON), SMTO_ABORTIFHUNG, 500, out res);
        }
        // Net-zero 1px micro-nudge reliably wakes DisplayPort OLEDs even on drivers that ignore (0, 0)
        mouse_event(MOUSEEVENTF_MOVE, 1, 0, 0, UIntPtr.Zero);
        Thread.Sleep(15);
        mouse_event(MOUSEEVENTF_MOVE, -1, 0, 0, UIntPtr.Zero);
        Console.WriteLine(string.Format("{{\"ok\":true,\"stopped_guard\":{0}}}", stoppedGuard ? "true" : "false"));
        return 0;
    }

    private static int RunDryRun(bool testKeepAwake)
    {
        EnsureConsoleOutput();
        IntPtr hwnd = CreateWindowEx(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            "STATIC",
            string.Empty,
            0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        bool winOk = hwnd != IntPtr.Zero;

        bool powerReqOk = true;
        bool execStateOk = true;
        bool notifyOk = true;

        if (testKeepAwake)
        {
            REASON_CONTEXT ctx = new REASON_CONTEXT();
            ctx.Version = POWER_REQUEST_CONTEXT_VERSION;
            ctx.Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING;
            ctx.SimpleReasonString = "DeskLux Dry-Run Keep-Awake Test";
            IntPtr hReq = PowerCreateRequest(ref ctx);
            if (hReq == IntPtr.Zero || hReq == new IntPtr(-1))
            {
                powerReqOk = false;
            }
            else
            {
                powerReqOk = PowerSetRequest(hReq, PowerRequestSystemRequired);
                PowerClearRequest(hReq, PowerRequestSystemRequired);
                CloseHandle(hReq);
            }

            uint prev = SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
            execStateOk = (prev != 0);
            SetThreadExecutionState(ES_CONTINUOUS);

            if (winOk)
            {
                Guid g = GUID_CONSOLE_DISPLAY_STATE;
                IntPtr hNotify = RegisterPowerSettingNotification(hwnd, ref g, DEVICE_NOTIFY_WINDOW_HANDLE);
                notifyOk = (hNotify != IntPtr.Zero);
                if (notifyOk) UnregisterPowerSettingNotification(hNotify);
            }
        }

        if (winOk) DestroyWindow(hwnd);
        bool allOk = winOk && powerReqOk && execStateOk && notifyOk;
        Console.WriteLine(string.Format(
            "{{\"ok\":{0},\"window_ok\":{1},\"keep_awake_tested\":{2},\"power_request_ok\":{3},\"exec_state_ok\":{4},\"display_notify_ok\":{5}}}",
            allOk ? "true" : "false",
            winOk ? "true" : "false",
            testKeepAwake ? "true" : "false",
            powerReqOk ? "true" : "false",
            execStateOk ? "true" : "false",
            notifyOk ? "true" : "false"));
        return allOk ? 0 : 1;
    }

    private static bool SignalStopExistingDaemon()
    {
        try
        {
            EventWaitHandle ev = EventWaitHandle.OpenExisting(StopEventName);
            try
            {
                ev.Set();
                Thread.Sleep(120);
                return true;
            }
            finally
            {
                ev.Close();
            }
        }
        catch
        {
            return false;
        }
    }

    private static int LaunchDetachedKeepAwakeDaemon(bool lockScreen)
    {
        EnsureConsoleOutput();
        SignalStopExistingDaemon();

        string exePath = Assembly.GetExecutingAssembly().Location;
        string childArgs = lockScreen ? "--keep-awake-daemon --lock --now" : "--keep-awake-daemon --now";
        string cmdLine = string.Format("\"{0}\" {1}", exePath, childArgs);

        EventWaitHandle readyEv = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEventName);
        try
        {
            readyEv.Reset();

            STARTUPINFO si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            PROCESS_INFORMATION pi;
            uint flags = DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB;
            bool ok = CreateProcess(exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, null, ref si, out pi);
            if (!ok)
            {
                // Fallback without CREATE_BREAKAWAY_FROM_JOB if job policy disallows breakaway
                flags = DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW;
                ok = CreateProcess(exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, null, ref si, out pi);
            }

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                Console.WriteLine(string.Format("{{\"ok\":false,\"error\":\"CreateProcess failed ({0})\"}}", err));
                return 1;
            }

            int childPid = pi.dwProcessId;
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);

            bool armed = readyEv.WaitOne(1800);
            Console.WriteLine(string.Format("{{\"ok\":{0},\"pid\":{1},\"keep_awake\":true,\"armed\":{2}}}",
                armed ? "true" : "false", childPid, armed ? "true" : "false"));
            return armed ? 0 : 1;
        }
        finally
        {
            readyEv.Close();
        }
    }

    private static IntPtr KeepAwakeWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_POWERBROADCAST && wParam.ToInt32() == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
        {
            try
            {
                POWERBROADCAST_SETTING pbs = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(lParam, typeof(POWERBROADCAST_SETTING));
                if (pbs.PowerSetting == GUID_CONSOLE_DISPLAY_STATE)
                {
                    int state = pbs.Data;
                    if (state == 0)
                    {
                        _seenDisplayOff = true;
                        _displayOffTimestamp = Stopwatch.GetTimestamp();
                        _displayState = "off";
                        WriteStateFile(_displayState);
                    }
                    else if (state == 2)
                    {
                        _displayState = "dimmed";
                        WriteStateFile(_displayState);
                    }
                    else if (state == 1)
                    {
                        _displayState = "on";
                        long elapsedTicks = Stopwatch.GetTimestamp() - _displayOffTimestamp;
                        long minDebounceTicks = (long)(Stopwatch.Frequency * 1.2);
                        if (_seenDisplayOff && elapsedTicks >= minDebounceTicks)
                        {
                            _shouldExitDaemon = true;
                        }
                    }
                }
            }
            catch { }
        }
        else if (msg == WM_DESTROY)
        {
            _shouldExitDaemon = true;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static int RunKeepAwakeDaemon(bool lockScreen, int delayMs)
    {
        if (delayMs > 0) Thread.Sleep(delayMs);

        string className = "DeskLuxDisplayOffAwake_" + Process.GetCurrentProcess().Id;
        IntPtr hInst = GetModuleHandle(null);
        _wndProcKeepAlive = new WndProcDelegate(KeepAwakeWndProc);

        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.lpfnWndProc = _wndProcKeepAlive;
        wc.hInstance = hInst;
        wc.lpszClassName = className;
        RegisterClassEx(ref wc);

        IntPtr hwnd = CreateWindowEx(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            className,
            "DeskLuxKeepAwakeGuard",
            0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        IntPtr hPowerReq = IntPtr.Zero;
        IntPtr hPowerNotify = IntPtr.Zero;
        EventWaitHandle stopEv = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);

        try
        {
            stopEv.Reset();

            // 1. Keep system (CPU, RAM, network, Tailscale, agents) awake WITHOUT preventing display sleep!
            REASON_CONTEXT ctx = new REASON_CONTEXT();
            ctx.Version = POWER_REQUEST_CONTEXT_VERSION;
            ctx.Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING;
            ctx.SimpleReasonString = "DeskLux Displays-Off Keep Machine Awake";
            hPowerReq = PowerCreateRequest(ref ctx);
            if (hPowerReq != IntPtr.Zero && hPowerReq != new IntPtr(-1))
            {
                PowerSetRequest(hPowerReq, PowerRequestSystemRequired);
            }
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);

            // 2. Subscribe to console display state transitions so assertion auto-releases on wake
            if (hwnd != IntPtr.Zero)
            {
                Guid g = GUID_CONSOLE_DISPLAY_STATE;
                hPowerNotify = RegisterPowerSettingNotification(hwnd, ref g, DEVICE_NOTIFY_WINDOW_HANDLE);
            }

            _seenDisplayOff = false;
            _displayState = "sleeping";
            _shouldExitDaemon = false;
            WriteStateFile(_displayState);

            // Signal caller that the keep-awake power request is active
            try
            {
                EventWaitHandle readyEv = EventWaitHandle.OpenExisting(ReadyEventName);
                try { readyEv.Set(); } finally { readyEv.Close(); }
            }
            catch { }

            if (lockScreen)
            {
                LockWorkStation();
                Thread.Sleep(250);
            }

            // 3. Turn off all attached Windows displays
            if (hwnd != IntPtr.Zero)
            {
                DefWindowProc(hwnd, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_OFF));
            }
            else
            {
                IntPtr shellHwnd = GetShellWindow();
                if (shellHwnd != IntPtr.Zero)
                {
                    IntPtr res;
                    SendMessageTimeout(shellHwnd, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_OFF), SMTO_ABORTIFHUNG, 1000, out res);
                }
            }

            // 4. Zero-CPU wait loop until display wakes back on, --wake signals StopEvent, or 18s failsafe if display never entered off
            DateTime startUtc = DateTime.UtcNow;
            IntPtr[] handles = new IntPtr[] { stopEv.SafeWaitHandle.DangerousGetHandle() };

            while (!_shouldExitDaemon)
            {
                uint waitMs = _seenDisplayOff ? 30000u : 1000u;
                uint waitRes = MsgWaitForMultipleObjects(1, handles, false, waitMs, QS_ALLINPUT);
                if (waitRes == WAIT_OBJECT_0)
                {
                    break;
                }

                MSG m;
                while (PeekMessage(out m, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    if (m.message == WM_QUIT)
                    {
                        _shouldExitDaemon = true;
                        break;
                    }
                    TranslateMessage(ref m);
                    DispatchMessage(ref m);
                }

                if (!_seenDisplayOff && (DateTime.UtcNow - startUtc).TotalSeconds > 18.0)
                {
                    // Display never confirmed OFF (e.g. user moved mouse immediately) — never leak a keep-awake request
                    break;
                }
            }

            return 0;
        }
        finally
        {
            if (hPowerNotify != IntPtr.Zero) UnregisterPowerSettingNotification(hPowerNotify);
            if (hPowerReq != IntPtr.Zero && hPowerReq != new IntPtr(-1))
            {
                PowerClearRequest(hPowerReq, PowerRequestSystemRequired);
                CloseHandle(hPowerReq);
            }
            SetThreadExecutionState(ES_CONTINUOUS);
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            try { UnregisterClass(className, hInst); } catch { }
            try
            {
                if (File.Exists(StateFilePath))
                {
                    int recorded = ExtractJsonInt(File.ReadAllText(StateFilePath), "pid");
                    if (recorded == Process.GetCurrentProcess().Id)
                    {
                        File.Delete(StateFilePath);
                    }
                }
            }
            catch { }
            stopEv.Close();
        }
    }

    private static void WriteStateFile(string displayState)
    {
        try
        {
            string json = string.Format(
                "{{\"pid\":{0},\"keep_awake\":true,\"display_state\":\"{1}\",\"updated_utc\":\"{2}\"}}",
                Process.GetCurrentProcess().Id,
                displayState,
                DateTime.UtcNow.ToString("o"));
            File.WriteAllText(StateFilePath, json);
        }
        catch { }
    }

    private static int ExtractJsonInt(string json, string key)
    {
        string needle = "\"" + key + "\":";
        int idx = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0;
        int pos = idx + needle.Length;
        while (pos < json.Length && (json[pos] == ' ' || json[pos] == '\t')) pos++;
        int start = pos;
        while (pos < json.Length && char.IsDigit(json[pos])) pos++;
        int val;
        return int.TryParse(json.Substring(start, pos - start), out val) ? val : 0;
    }

    private static string ExtractJsonString(string json, string key)
    {
        string needle = "\"" + key + "\":\"";
        int idx = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        int start = idx + needle.Length;
        int end = json.IndexOf('"', start);
        return end > start ? json.Substring(start, end - start) : "";
    }

    private static int FireMonitorOffOnce(bool lockScreen)
    {
        IntPtr ownHwnd = CreateWindowEx(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            "STATIC",
            string.Empty,
            0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (lockScreen)
        {
            LockWorkStation();
            Thread.Sleep(250);
        }

        if (ownHwnd != IntPtr.Zero)
        {
            try
            {
                DefWindowProc(ownHwnd, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_OFF));
            }
            finally
            {
                DestroyWindow(ownHwnd);
            }
            return 0;
        }

        IntPtr shellHwnd = GetShellWindow();
        if (shellHwnd != IntPtr.Zero)
        {
            IntPtr result;
            SendMessageTimeout(shellHwnd, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_OFF), SMTO_ABORTIFHUNG, 1000, out result);
        }
        return 0;
    }

    private static bool IsInputKey(int vk)
    {
        return (vk >= 0x01 && vk <= 0x06 && vk != 0x03)
            || vk == 0x08 || vk == 0x09 || vk == 0x0D
            || (vk >= 0x10 && vk <= 0x12)
            || vk == 0x1B || vk == 0x20
            || (vk >= 0x21 && vk <= 0x2E)
            || (vk >= 0x30 && vk <= 0x5D)
            || (vk >= 0x60 && vk <= 0x87)
            || (vk >= 0xA0 && vk <= 0xA5)
            || (vk >= 0xBA && vk <= 0xDF);
    }

    private static void WaitForInputRelease(int maxWaitMs)
    {
        int waited = 0;
        const int stepMs = 25;
        while (waited < maxWaitMs)
        {
            bool anyDown = false;
            for (int vk = 0x01; vk <= 0xDF; vk++)
            {
                if (!IsInputKey(vk)) continue;
                if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                {
                    anyDown = true;
                    break;
                }
            }
            if (!anyDown) break;
            Thread.Sleep(stepMs);
            waited += stepMs;
        }
    }
}

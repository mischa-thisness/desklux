using System.Diagnostics;
using System.IO;

namespace DeskLuxWin.Services;

public sealed class DeskStatusReport
{
    public string LocalHost { get; set; } = "";
    public string PeerHost { get; set; } = "";
    public double TargetNits { get; set; }
    public bool LockToSwiftMax { get; set; }
    public bool FollowLaptopKeys { get; set; }
    public bool SyncPeer { get; set; }
    public string PrimarySource { get; set; } = "auto";
    public string SwiftOwner { get; set; } = "unknown";
    public LocalDisplaysSnapshot Local { get; set; } = new();
    public MacDisplaysSnapshot Mac { get; set; } = new();
}

public sealed class DisplaysOffResult
{
    public bool Ok { get; set; }
    public bool KeepAwake { get; set; } = true;
    public bool MuteSonos { get; set; }
    public bool LockWorkstation { get; set; }
    /// <summary>
    /// Per-host lock outcome when a lock was requested, null otherwise. "local" is requested, dry_run,
    /// failed or not_run; "peer" is lock_unsupported_on_macos or not_run (the Mac is never locked).
    /// </summary>
    public Dictionary<string, string>? Lock { get; set; }
    public bool DryRun { get; set; }
    public bool IncludePeer { get; set; }
    public string Scope { get; set; } = "all";
    public string Detail { get; set; } = "";
    public string RawJson { get; set; } = "";
    public int TotalMs { get; set; }
}

public sealed class ApplyResult
{
    public double TargetNits { get; set; }
    public bool SwiftOk { get; set; }
    public string SwiftOwner { get; set; } = "none";
    public string SwiftDetail { get; set; } = "";
    public bool LegionOk { get; set; }
    public int LegionWmi { get; set; }
    public string LegionDetail { get; set; } = "";
    public bool MacOk { get; set; }
    public bool MacSkipped { get; set; }
    public double RetinaTargetNits { get; set; }
    public int MacLatencyMs { get; set; }
    public string MacDetail { get; set; } = "";
    public int TotalMs { get; set; }
}

/// <summary>
/// Orchestrates synchronized nits-calibrated brightness across:
///  1. External Reference OLED ("Swift") — dynamically driven on whichever host owns it
///  2. Local Windows OLED ("Legion") — local WMI
///  3. Remote macOS Display ("Retina") — BetterDisplay HTTP via Tailscale Peer Mesh
/// </summary>
public sealed class DeskLuxCoordinator : IDisposable
{
    public DeskLuxConfig Config { get; private set; }
    public WindowsDisplayEngine LocalEngine { get; }
    public PeerMacBridge MacBridge { get; }

    public string LocalHostName => Config.ResolveLocalHostName();
    public string PeerHostName => MacBridge.PeerName;

    public DeskLuxCoordinator()
    {
        Config = DeskLuxConfig.Load();
        LocalEngine = new WindowsDisplayEngine();
        MacBridge = new PeerMacBridge(Config);
    }

    public void ReloadConfig()
    {
        Config = DeskLuxConfig.Load();
        MacBridge.ReloadMeshCredentials(Config);
    }

    public async Task<DeskStatusReport> GetStatusAsync(bool queryPeer = true, CancellationToken ct = default)
    {
        var localTask = Task.Run(() => LocalEngine.QuerySnapshot(Config, includeDdcForSdr: true), ct);
        var macTask = queryPeer
            ? MacBridge.GetMacStateAsync(Config, respectCooldown: false, ct: ct)
            : Task.FromResult(new MacDisplaysSnapshot { Online = false, Error = "skipped (--local)" });

        await Task.WhenAll(localTask, macTask);
        var local = await localTask;
        var mac = await macTask;

        string localHost = LocalHostName;
        string peerHost = PeerHostName;
        string swiftOwner = local.Swift != null
            ? localHost
            : (mac.SwiftPresentOnMac ? peerHost : "none");

        return new DeskStatusReport
        {
            LocalHost = localHost,
            PeerHost = peerHost,
            TargetNits = Config.TargetNits,
            LockToSwiftMax = Config.LockToSwiftMax,
            FollowLaptopKeys = Config.FollowLaptopKeys,
            SyncPeer = Config.SyncPeer,
            PrimarySource = Config.PrimarySource,
            SwiftOwner = swiftOwner,
            Local = local,
            Mac = mac
        };
    }

    public async Task<ApplyResult> ApplyTargetNitsAsync(
        double requestedNits,
        bool includePeer = true,
        bool showMacOsd = false,
        string? onlyDisplay = null,
        bool saveConfig = true,
        bool rawMode = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        double targetNits = rawMode ? requestedNits : Config.ClampTargetNits(requestedNits);
        var res = new ApplyResult { TargetNits = targetNits };

        var localSnap = LocalEngine.QuerySnapshot(Config, includeDdcForSdr: false);
        bool swiftIsLocal = localSnap.Swift != null;
        string localHost = LocalHostName;
        string peerHost = PeerHostName;

        bool doSwift = string.IsNullOrEmpty(onlyDisplay) || onlyDisplay.Equals("swift", StringComparison.OrdinalIgnoreCase);
        bool doLegion = string.IsNullOrEmpty(onlyDisplay) || onlyDisplay.Equals("legion", StringComparison.OrdinalIgnoreCase);
        bool doRetina = string.IsNullOrEmpty(onlyDisplay) || onlyDisplay.Equals("retina", StringComparison.OrdinalIgnoreCase);

        if (swiftIsLocal) res.SwiftOwner = localHost;

        // Fire local hardware updates & remote macOS peer HTTP updates concurrently
        var localWork = Task.Run(() =>
        {
            if (doSwift && swiftIsLocal && localSnap.Swift != null)
            {
                if (rawMode)
                {
                    var (ok, detail) = LocalEngine.SetSwiftDirect(Config, requestedNits, localSnap.Swift.HdrEnabled, localSnap.Swift);
                    res.SwiftOk = ok;
                    res.SwiftOwner = localHost;
                    res.SwiftDetail = $"{(localSnap.Swift.HdrEnabled ? "HDR SDR-White" : "SDR DDC/CI")}: {detail}";
                }
                else
                {
                    var (ok, mode, detail) = LocalEngine.SetSwiftForNits(Config, targetNits, localSnap.Swift);
                    res.SwiftOk = ok;
                    res.SwiftOwner = localHost;
                    res.SwiftDetail = $"{mode}: {detail}";
                }
            }
            else if (!doSwift)
            {
                res.SwiftOk = true;
                res.SwiftDetail = "skipped";
            }

            if (doLegion && localSnap.Legion != null)
            {
                var (ok, wmi, detail) = rawMode
                    ? LocalEngine.SetLegionWmiDirect(Config, (int)Math.Round(requestedNits), localSnap.Legion)
                    : LocalEngine.SetLegionForNits(Config, targetNits, localSnap.Legion);
                res.LegionOk = ok;
                res.LegionWmi = wmi;
                res.LegionDetail = detail;
            }
            else if (doLegion)
            {
                res.LegionOk = false;
                res.LegionDetail = "Internal panel not detected";
            }
            else
            {
                res.LegionOk = true;
                res.LegionDetail = "skipped";
            }
        }, ct);

        Task<(bool Ok, int LatencyMs, string Detail)>? macWork = null;
        double? retinaNits = doRetina ? (rawMode ? Math.Clamp(requestedNits, Config.Displays.Retina.MinNits, Config.Displays.Retina.MaxNits) : Config.NitsToRetinaNits(targetNits)) : null;
        double? swiftMac01 = (doSwift && !swiftIsLocal)
            ? (rawMode ? Math.Clamp(requestedNits, 0.0, 100.0) / 100.0 : Config.NitsToSwiftSdrPercent(targetNits) / 100.0)
            : null;
        res.RetinaTargetNits = retinaNits ?? 0;

        if (includePeer && Config.SyncPeer && (retinaNits.HasValue || swiftMac01.HasValue))
        {
            if (string.IsNullOrEmpty(onlyDisplay) && !rawMode)
            {
                // Master sync: invoke macOS peer's native DeskLux.app CLI so BetterDisplay, config.json,
                // menu bar luminance icon, popover sliders, and optional OSD all update in lockstep!
                macWork = MacBridge.SetMacTargetNitsAsync(Config, targetNits, onlyDisplay: null, showOsd: showMacOsd, respectCooldown: false, ct: ct);
            }
            else
            {
                string? osd = showMacOsd ? $"Desk {Math.Round(targetNits):F0} nits" : null;
                macWork = MacBridge.SetMacBrightnessAsync(Config, retinaNits, swiftMac01, osd, respectCooldown: false, ct: ct);
            }
        }
        else
        {
            res.MacSkipped = true;
            res.MacDetail = includePeer ? "peer sync disabled" : "local-only";
        }

        await localWork;
        if (macWork != null)
        {
            var m = await macWork;
            res.MacOk = m.Ok;
            res.MacLatencyMs = m.LatencyMs;
            res.MacDetail = m.Detail;
            if (doSwift && !swiftIsLocal)
            {
                res.SwiftOwner = m.Ok ? peerHost : "none";
                res.SwiftOk = m.Ok;
                res.SwiftDetail = $"{peerHost} BetterDisplay: {(swiftMac01 ?? 0) * 100:F0}%";
            }
        }

        if (saveConfig && string.IsNullOrEmpty(onlyDisplay) && !rawMode)
        {
            Config.TargetNits = targetNits;
            Config.Save();
        }

        sw.Stop();
        res.TotalMs = Math.Max(1, (int)sw.ElapsedMilliseconds);
        return res;
    }

    public async Task<ApplyResult> StepAsync(
        int stepDelta,
        bool includePeer = true,
        bool showMacOsd = true,
        string? onlyDisplay = null,
        CancellationToken ct = default)
    {
        double next = Config.StepNits(Config.TargetNits, stepDelta);
        return await ApplyTargetNitsAsync(next, includePeer: includePeer, showMacOsd: showMacOsd, onlyDisplay: onlyDisplay, ct: ct);
    }

    public async Task<ApplyResult> StepNitsDeltaAsync(
        double nitsDelta,
        bool includePeer = true,
        bool showMacOsd = true,
        string? onlyDisplay = null,
        CancellationToken ct = default)
    {
        double next = Config.ClampTargetNits(Config.TargetNits + nitsDelta);
        return await ApplyTargetNitsAsync(next, includePeer: includePeer, showMacOsd: showMacOsd, onlyDisplay: onlyDisplay, ct: ct);
    }

    /// <summary>
    /// Reads the active local display's current luminance (Swift if attached, else Legion WMI)
    /// and synchronizes all 3 displays to match it (1:1 parity with macOS `desk-brightness sync`).
    /// </summary>
    public async Task<(bool Ok, string SourceLabel, ApplyResult? Result, string? Error)> SyncFromLocalAsync(
        bool includePeer = true,
        bool showMacOsd = false,
        CancellationToken ct = default)
    {
        var localSnap = await Task.Run(() => LocalEngine.QuerySnapshot(Config, includeDdcForSdr: true), ct);
        double? measuredNits = null;
        string sourceLabel = "Local";

        if (localSnap.Swift != null)
        {
            measuredNits = localSnap.Swift.EstimatedNits;
            sourceLabel = "Swift";
        }
        else if (localSnap.Legion != null && localSnap.Legion.WmiBrightness.HasValue)
        {
            measuredNits = localSnap.Legion.EstimatedNits;
            sourceLabel = "Legion";
        }

        if (!measuredNits.HasValue)
        {
            return (false, sourceLabel, null, "Unable to read local Swift or Legion brightness.");
        }

        double target = Config.ClampTargetNits(measuredNits.Value);
        var res = await ApplyTargetNitsAsync(target, includePeer: includePeer, showMacOsd: showMacOsd, ct: ct);
        return (true, sourceLabel, res, null);
    }

    public async Task<(bool Ok, string Message)> SaveCalibrationPointAsync(
        double referenceNits,
        int? legionWmi,
        double? retinaMeasuredNits,
        int? swiftSdrPercent = null,
        bool pushToMac = true,
        CancellationToken ct = default)
    {
        var notes = new List<string>();
        double refNits = Math.Clamp(Math.Round(referenceNits), 15, 500);

        if (legionWmi.HasValue)
        {
            int cleanWmi = Math.Clamp(legionWmi.Value - Config.Displays.Legion.TrimOffset, 0, 100);
            DeskLuxConfig.UpsertCurvePoint(Config.Displays.Legion.WmiCurve, refNits, cleanWmi);
            notes.Add($"Legion[{refNits:F0}n→{cleanWmi}%]");
        }

        if (swiftSdrPercent.HasValue)
        {
            int cleanPct = Math.Clamp(swiftSdrPercent.Value, 0, 100);
            DeskLuxConfig.UpsertCurvePoint(Config.Displays.Swift.SdrCurve, refNits, cleanPct);
            notes.Add($"Swift[{refNits:F0}n→{cleanPct}%]");
        }

        if (retinaMeasuredNits.HasValue && refNits >= 40)
        {
            double newScale = Math.Clamp(Math.Round(retinaMeasuredNits.Value / refNits, 3), 0.60, 1.60);
            Config.Displays.Retina.NitsScale = newScale;
            Config.Displays.Retina.NitsOffset = 0.0;
            notes.Add($"Retina[{newScale:F3}x]");
        }

        Config.TargetNits = refNits;
        Config.Save();

        if (pushToMac)
        {
            var (ok, detail) = await MacBridge.PushConfigToMacAsync(Config.ToJson(), ct);
            notes.Add(ok ? $"synced→{PeerHostName}" : $"{PeerHostName} sync skipped ({detail})");
        }

        return (true, string.Join(" · ", notes));
    }

    public Task<DisplaysOffResult> TurnOffAllDisplaysKeepAwakeAsync(
        bool includePeer = true,
        int delayMs = 220,
        bool dryRun = false,
        CancellationToken ct = default) =>
        TurnOffDisplaysAsync(
            scope: includePeer ? "all" : "local",
            keepAwake: true,
            muteSonos: false,
            lockWorkstation: false,
            delayMs: delayMs,
            dryRun: dryRun,
            ct: ct);

    /// <summary>
    /// Turns off local, peer, or all mesh displays in anti-race order, with optional
    /// OS keep-awake assertions, Sonos mute, workstation lock, and dry-run verification.
    /// </summary>
    public async Task<DisplaysOffResult> TurnOffDisplaysAsync(
        string scope = "all",
        bool keepAwake = true,
        bool muteSonos = false,
        bool lockWorkstation = false,
        int delayMs = 220,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string normScope = (scope ?? "all").Trim().ToLowerInvariant();
        if (normScope is not ("all" or "local" or "peer")) normScope = "all";

        bool includeLocal = normScope is "all" or "local";
        bool syncRemote = normScope is "all" or "peer" && (normScope == "peer" || Config.SyncPeer);
        if (lockWorkstation && !includeLocal)
        {
            // Nothing that can be locked is in scope: refuse rather than report ok with the Mac unlocked.
            return new DisplaysOffResult
            {
                Ok = false,
                KeepAwake = keepAwake,
                MuteSonos = muteSonos,
                LockWorkstation = true,
                Lock = BuildLockOutcome(true, includeLocal, syncRemote, ok: false, dryRun),
                DryRun = dryRun,
                IncludePeer = syncRemote,
                Scope = normScope,
                Detail = PeerLockUnsupported,
                TotalMs = 1
            };
        }
        string? script = HelperPaths.Find(HelperPaths.DeskOffScript);
        var python = HelperPaths.FindPython();

        bool ok;
        string stdout, stderr;
        if (script != null && python is { } py)
        {
            var argList = new List<string>(py.PrefixArgs) { "-X", "utf8", $"\"{script}\"" };
            argList.AddRange(BuildDeskOffArgs(includeLocal, syncRemote, keepAwake, muteSonos, lockWorkstation, delayMs, dryRun));
            (ok, stdout, stderr) = await RunSubprocessAsync(py.Exe, string.Join(" ", argList), timeoutMs: 12000, ct);
        }
        else if (includeLocal && !syncRemote && !muteSonos && HelperPaths.Find(HelperPaths.DisplayOffExe) is string displayOff)
        {
            // Local-only display power needs no Python: call display-off.exe as desk-off.py would.
            var exeArgs = BuildDisplayOffExeArgs(keepAwake, lockWorkstation, delayMs, dryRun);
            (ok, stdout, stderr) = await RunSubprocessAsync(
                displayOff, string.Join(" ", exeArgs), timeoutMs: Math.Clamp(delayMs, 0, 30000) + 8000, ct);
        }
        else
        {
            (ok, stdout, stderr) = (false, "", MissingDeskOffHelperMessage(script, python != null));
        }
        sw.Stop();
        string localHost = LocalHostName;
        string peerHost = PeerHostName;
        string scopeText = normScope switch
        {
            "local" => $"{localHost} only",
            "peer" => $"{peerHost} only",
            _ => syncRemote ? $"{localHost} + {peerHost}" : $"{localHost} only"
        };
        string detail = ok
            ? (dryRun
                ? $"Dry-run OK ({scopeText}{(keepAwake ? " · keep-awake" : "")})"
                : (syncRemote && includeLocal
                    ? (keepAwake ? "All mesh displays off · machines awake" : "Desk off complete")
                    : (keepAwake ? $"{scopeText} displays off · awake" : $"{scopeText} displays off")))
            : (string.IsNullOrWhiteSpace(stderr) ? "desk-off.py failed" : stderr.Trim());
        if (ok && lockWorkstation && syncRemote) detail += $" · {peerHost} not locked (unsupported on macOS)";

        return new DisplaysOffResult
        {
            Ok = ok,
            KeepAwake = keepAwake,
            MuteSonos = muteSonos,
            LockWorkstation = lockWorkstation,
            Lock = BuildLockOutcome(lockWorkstation, includeLocal, syncRemote, ok, dryRun),
            DryRun = dryRun,
            IncludePeer = syncRemote,
            Scope = normScope,
            Detail = detail,
            RawJson = stdout,
            TotalMs = Math.Max(1, (int)sw.ElapsedMilliseconds)
        };
    }

    /// <summary>Error code for a lock request that only the macOS peer could satisfy (it has no lock path).</summary>
    public const string PeerLockUnsupported = "lock_unsupported_on_macos";

    /// <summary>
    /// Per-host lock outcome, the same shape desk-off.py prints in its "lock" object. Null when no lock was
    /// requested. Only this Windows host is ever locked; the macOS peer is reported as unsupported.
    /// </summary>
    internal static Dictionary<string, string>? BuildLockOutcome(bool lockWorkstation, bool includeLocal, bool includePeer, bool ok, bool dryRun)
    {
        if (!lockWorkstation) return null;
        string local = !includeLocal ? "not_run" : !ok ? "failed" : dryRun ? "dry_run" : "requested";
        return new Dictionary<string, string>
        {
            ["local"] = local,
            ["peer"] = includePeer ? PeerLockUnsupported : "not_run"
        };
    }

    /// <summary>
    /// Arguments for windows/bin/desk-off.py (after interpreter and script path). The expected lists
    /// live in spec/contracts/desk-off-argv.json, which the xUnit tests compare against and pytest
    /// parses with desk-off.py's own argparse parser.
    /// </summary>
    internal static List<string> BuildDeskOffArgs(
        bool includeLocal, bool includePeer, bool keepAwake, bool muteSonos, bool lockWorkstation, int delayMs, bool dryRun)
    {
        var args = new List<string> { "--delay", Math.Clamp(delayMs, 0, 30000).ToString(System.Globalization.CultureInfo.InvariantCulture), "--json" };
        if (keepAwake) args.Add("--keep-awake");
        if (!muteSonos) args.Add("--no-mute");
        if (lockWorkstation) args.Add("--lock");
        if (!includePeer) args.Add("--no-mac");
        if (!includeLocal) args.Add("--no-legion");
        if (dryRun) args.Add("--dry-run");
        return args;
    }

    /// <summary>
    /// Arguments for display-off.exe when local-only display power runs without desk-off.py.
    /// Mirrors sleep_legion_displays in windows/bin/desk-off.py.
    /// </summary>
    internal static List<string> BuildDisplayOffExeArgs(bool keepAwake, bool lockWorkstation, int delayMs, bool dryRun)
    {
        var args = new List<string>();
        if (keepAwake) args.Add("--keep-awake");
        if (lockWorkstation) args.Add("--lock");
        int delay = Math.Clamp(delayMs, 0, 30000);
        if (delay > 0)
        {
            args.Add("--delay");
            args.Add(delay.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            args.Add("--now");
        }
        if (dryRun) args.Add("--dry-run");
        return args;
    }

    internal static string MissingDeskOffHelperMessage(string? script, bool pythonFound)
    {
        if (HelperPaths.RunningElevated)
            return HelperPaths.ElevatedRefusal;
        if (script == null)
            return $"desk-off.py not found next to DeskLuxWin.exe ({HelperPaths.AppDirectory}); run windows/install.ps1.";
        if (!pythonFound)
            return "Python 3 not found in its standard install folders; install Python 3.9+ from python.org " +
                   "(peer display power and Sonos mute need it).";
        return "desk-off helpers unavailable";
    }

    /// <summary>Arguments for <c>desk-off.py --wake</c>; see <see cref="BuildDeskOffArgs"/>.</summary>
    internal static List<string> BuildDeskWakeArgs(bool includeLocal, bool includePeer)
    {
        var args = new List<string> { "--wake", "--json" };
        if (!includePeer) args.Add("--no-mac");
        if (!includeLocal) args.Add("--no-legion");
        return args;
    }

    public async Task<(bool Ok, string Detail, string RawJson)> WakeAllDisplaysAsync(
        bool includePeer = true,
        string scope = "all",
        CancellationToken ct = default)
    {
        string normScope = (scope ?? "all").Trim().ToLowerInvariant();
        bool includeLocal = normScope != "peer";
        bool syncRemote = (normScope == "peer" || (includePeer && Config.SyncPeer)) && normScope != "local";
        string? script = HelperPaths.Find(HelperPaths.DeskOffScript);
        var python = HelperPaths.FindPython();
        bool ok;
        string stdout, stderr;
        if (script != null && python is { } py)
        {
            var args = new List<string>(py.PrefixArgs) { "-X", "utf8", $"\"{script}\"" };
            args.AddRange(BuildDeskWakeArgs(includeLocal, syncRemote));
            (ok, stdout, stderr) = await RunSubprocessAsync(py.Exe, string.Join(" ", args), timeoutMs: 8000, ct);
        }
        else if (includeLocal && !syncRemote && HelperPaths.Find(HelperPaths.DisplayOffExe) is string displayOff)
        {
            (ok, stdout, stderr) = await RunSubprocessAsync(displayOff, "--wake", timeoutMs: 5000, ct);
        }
        else
        {
            (ok, stdout, stderr) = (false, "", MissingDeskOffHelperMessage(script, python != null));
        }
        string detail = ok
            ? (syncRemote && includeLocal ? "Mesh displays woken" : (includeLocal ? "Local displays woken" : $"{PeerHostName} displays woken"))
            : (string.IsNullOrWhiteSpace(stderr) ? "wake failed" : stderr.Trim());
        return (ok, detail, stdout);
    }

    public async Task<(bool Ok, string RawJson)> GetDisplayPowerStatusAsync(CancellationToken ct = default)
    {
        string? exe = HelperPaths.Find(HelperPaths.DisplayOffExe);
        if (exe == null)
            return (false, "{\"keep_awake_guard_running\":false,\"display_state\":\"unknown\",\"helper_installed\":false}");
        var (ok, stdout, _) = await RunSubprocessAsync(exe, "--status", timeoutMs: 3000, ct);
        return (ok, string.IsNullOrWhiteSpace(stdout) ? "{\"keep_awake_guard_running\":false,\"display_state\":\"awake\"}" : stdout);
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunSubprocessAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.Start();
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            await proc.WaitForExitAsync(timeoutCts.Token);
            string stdout = (await outTask).Trim();
            string stderr = (await errTask).Trim();
            return (proc.ExitCode == 0, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    public void Dispose() => LocalEngine.Dispose();
}

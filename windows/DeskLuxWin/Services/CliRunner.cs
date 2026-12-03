using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeskLuxWin.Services;

public sealed class CliOsdPayload
{
    public double TargetNits { get; set; }
    public double MaxNits { get; set; }
    public string Detail { get; set; } = "";
    public string Title { get; set; } = "Desk Brightness";
}

public static class CliRunner
{
    public const string RefreshEventName = @"Local\DeskLuxWin_Refresh_v1";
    /// <summary>
    /// Refresh after a change that only touched this machine (a <c>--local</c> verb, which is what
    /// the peer sends). The tray re-reads local displays and does not query the peer back.
    /// </summary>
    public const string RefreshLocalEventName = @"Local\DeskLuxWin_RefreshLocal_v1";
    public const string CalibrateEventName = @"Local\DeskLuxWin_OpenCalibrate_v1";
    public const string WakeEventName = @"Local\DeskLuxWin_ShowFlyout_v1";
    public const string ToggleEventName = @"Local\DeskLuxWin_ToggleFlyout_v1";
    public const string OsdEventName = @"Local\DeskLuxWin_Osd_v1";
    public const string PatchEventName = @"Local\DeskLuxWin_Patch_v1";
    public const string SuppressWmiEventName = @"Local\DeskLuxWin_SuppressWmi_v1";
    // These named events and the %TEMP% payload files are unauthenticated: any process in this
    // logon session can signal them. They only drive UI (flyout, refresh, OSD, calibration
    // patches). Display power is never accepted over this channel: `--displays-off` runs the
    // action in the CLI process itself, and agents go through the authenticated API, whose
    // guardrails (agentAllowDisplayPower, kill switch, token scopes) apply only there.

    public static string OsdPayloadPath => Path.Combine(Path.GetTempPath(), "desklux-osd.json");
    public static string PatchPayloadPath => Path.Combine(Path.GetTempPath(), "desklux-patch.txt");

    private static readonly HashSet<string> CliCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "set", "step", "preset", "sync", "calibrate", "calibrate-ui", "patch", "sync-config", "push-config",
        "displays-off", "off", "sleep-displays", "displays-wake", "wake", "mcp", "mcp-config", "help", "-h", "--help",
        "--status", "--nits", "--step", "--preset", "--local", "--local-only", "--json", "--toggle", "--show", "--calibrate", "--displays-off",
        "--mcp", "--mcp-config", "--print-default-config"
    };

    /// <summary>Options that take a value (<c>--delay 300</c> or <c>--delay=300</c>).</summary>
    internal static readonly HashSet<string> ValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--display", "--nits", "--step", "--preset", "--legion", "--retina", "--swift-sdr", "--delay"
    };

    /// <summary>
    /// Every switch the CLI understands. Anything else starting with <c>--</c> is rejected with
    /// exit code 2, so a caller passing a misspelt or unsupported flag fails instead of silently
    /// running with a wider scope (for example an ignored peer-only flag blanking local displays).
    /// </summary>
    internal static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--json", "--local", "--local-only", "--peer-only", "--osd", "--raw", "--dry-run",
        "--status", "--toggle", "--show", "--calibrate", "--displays-off", "--help",
        "--mcp", "--mcp-config", "--print-default-config", "--tray", "--export-icon"
    };

    /// <summary>Returns the first <c>--option</c> the CLI does not understand, or null.</summary>
    internal static string? FindUnknownFlag(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            int eq = a.IndexOf('=');
            string name = eq > 0 ? a[..eq] : a;
            if (ValueFlags.Contains(name))
            {
                if (eq < 0) i++;
                continue;
            }
            if (!KnownFlags.Contains(name)) return name;
        }
        return null;
    }

    public static bool IsCliInvocation(string[] args)
    {
        if (args.Length == 0) return false;
        if (args[0].Equals("--tray", StringComparison.OrdinalIgnoreCase)) return false;
        return CliCommands.Contains(args[0]) || args[0].StartsWith("--", StringComparison.Ordinal);
    }

    public static int Run(string[] args)
    {
        if (!Console.IsOutputRedirected)
        {
            AttachConsole(-1);
        }
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
        try
        {
            // Run on ThreadPool so awaits never deadlock against WPF's DispatcherSynchronizationContext
            int code = Task.Run(() => RunAsync(args)).GetAwaiter().GetResult();
            var cfgStatus = DeskLuxConfig.LastLoadStatus;
            if (!cfgStatus.Valid)
            {
                Console.Error.WriteLine($"DeskLux warning: {cfgStatus.Error?.TrimEnd('.')}. The file was left untouched and nothing was saved." +
                    (cfgStatus.CorruptCopyPath != null ? $" Copy kept at {cfgStatus.CorruptCopyPath}." : ""));
            }
            return code;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"DeskLux error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        bool json = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        bool localOnly = args.Any(a => a.Equals("--local", StringComparison.OrdinalIgnoreCase) || a.Equals("--local-only", StringComparison.OrdinalIgnoreCase));
        bool peerOnly = args.Any(a => a.Equals("--peer-only", StringComparison.OrdinalIgnoreCase));
        bool showOsd = args.Any(a => a.Equals("--osd", StringComparison.OrdinalIgnoreCase));
        bool rawMode = args.Any(a => a.Equals("--raw", StringComparison.OrdinalIgnoreCase));
        string? onlyDisplay = GetFlagValue(args, "--display");
        int delayMs = int.TryParse(GetFlagValue(args, "--delay"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dMs)
            ? Math.Clamp(dMs, 0, 30000)
            : 220;

        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (ValueFlags.Contains(a))
            {
                i++;
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal) || a.Equals("-h", StringComparison.OrdinalIgnoreCase))
                continue;
            positional.Add(a);
        }

        string cmd = positional.Count > 0 ? positional[0].ToLowerInvariant() : "";
        if (string.IsNullOrEmpty(cmd))
        {
            if (args.Any(a => a.Equals("--toggle", StringComparison.OrdinalIgnoreCase))) cmd = "toggle";
            else if (args.Any(a => a.Equals("--show", StringComparison.OrdinalIgnoreCase))) cmd = "show";
            else if (args.Any(a => a.Equals("--calibrate", StringComparison.OrdinalIgnoreCase))) cmd = "calibrate-ui";
            else if (args.Any(a => a.Equals("--displays-off", StringComparison.OrdinalIgnoreCase))) cmd = "displays-off";
            else if (GetFlagValue(args, "--nits") != null) cmd = "set";
            else if (GetFlagValue(args, "--step") != null) cmd = "step";
            else if (GetFlagValue(args, "--preset") != null) cmd = "preset";
            else if (args.Any(a => a.Equals("--status", StringComparison.OrdinalIgnoreCase))) cmd = "status";
            else cmd = "help";
        }

        if (args.Any(a => a.Equals("--mcp", StringComparison.OrdinalIgnoreCase) || a.Equals("mcp", StringComparison.OrdinalIgnoreCase)))
        {
            return DeskLuxAgentServer.RunStdioMcp(args);
        }

        if (args.Any(a => a.Equals("--print-default-config", StringComparison.OrdinalIgnoreCase)))
        {
            // Pure output: does not read or create config.json.
            Console.WriteLine(DeskLuxConfig.DefaultConfigJson());
            return 0;
        }

        string? mcpCfgFlag = GetFlagValue(args, "--mcp-config");
        if (mcpCfgFlag != null || args.Any(a => a.Equals("--mcp-config", StringComparison.OrdinalIgnoreCase) || a.Equals("mcp-config", StringComparison.OrdinalIgnoreCase)))
        {
            string client = mcpCfgFlag ?? (args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : "http");
            Console.WriteLine(DeskLuxAgentServer.FormatMcpClientConfig(client));
            return 0;
        }

        string? unknownFlag = FindUnknownFlag(args);
        if (unknownFlag != null)
        {
            Console.Error.WriteLine($"Unknown option '{unknownFlag}'. Run 'desk-brightness --help' for usage.");
            return 2;
        }
        if (peerOnly && localOnly)
        {
            Console.Error.WriteLine("--peer-only and --local cannot be combined.");
            return 2;
        }
        if (peerOnly && cmd is not ("displays-off" or "off" or "sleep-displays" or "displays-wake" or "wake"))
        {
            Console.Error.WriteLine("--peer-only is only supported by displays-off and displays-wake.");
            return 2;
        }

        if (cmd is "toggle" or "show")
        {
            string evName = cmd == "toggle" ? ToggleEventName : WakeEventName;
            if (SignalNamedEvent(evName)) return 0;
            Console.Error.WriteLine("DeskLuxWin tray app is not running.");
            return 1;
        }

        if (cmd == "patch")
        {
            string mode = (positional.Count > 1 ? positional[1] : "split").Trim().ToLowerInvariant();
            if (mode is not ("split" or "white" or "gray" or "ui" or "off"))
            {
                Console.Error.WriteLine($"Invalid patch mode '{mode}'. Use: split, white, gray, ui, off");
                return 2;
            }
            try
            {
                File.WriteAllText(PatchPayloadPath, mode);
            }
            catch { }
            if (SignalNamedEvent(PatchEventName))
            {
                Console.WriteLine($"OK: Patch -> {mode}");
                return 0;
            }
            Console.Error.WriteLine("DeskLuxWin tray app is not running.");
            return 1;
        }

        if (cmd is "help" or "-h" or "--help")
        {
            PrintHelp();
            return 0;
        }

        using var coord = new DeskLuxCoordinator();

        switch (cmd)
        {
            case "status":
            {
                var st = await coord.GetStatusAsync(queryPeer: !localOnly);
                if (json)
                {
                    Console.WriteLine(JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                }
                else
                {
                    Console.WriteLine($"DeskLux Target: {st.TargetNits:F0} nits (SwiftMaxLock={st.LockToSwiftMax}, FollowFn={st.FollowLaptopKeys}, PeerSync={st.SyncPeer}, SwiftOwner={st.SwiftOwner})");
                    if (st.Local.Swift != null)
                        Console.WriteLine($"  Swift  [{st.LocalHost} · {st.Local.Swift.ControlMode}]: ~{st.Local.Swift.EstimatedNits:F0} nits (SDRWhite={st.Local.Swift.SdrWhiteLevel}, DDC={st.Local.Swift.DdcBrightness?.ToString() ?? "n/a"})");
                    else if (st.Mac.SwiftPresentOnMac)
                        Console.WriteLine($"  Swift  [{st.PeerHost} · BetterDisplay]: {(st.Mac.SwiftBrightness01 ?? 0) * 100:F0}% (HDR={st.Mac.SwiftHdrOnMac})");
                    else
                        Console.WriteLine("  Swift  [not detected]");

                    if (st.Local.Legion != null)
                        Console.WriteLine($"  Legion [{st.LocalHost} · {st.Local.Legion.ControlMode}]: ~{st.Local.Legion.EstimatedNits:F0} nits (WMI={st.Local.Legion.WmiBrightness}%, SDRWhite={st.Local.Legion.SdrWhiteLevel})");
                    else
                        Console.WriteLine("  Legion [not detected]");

                    if (st.Mac.Online)
                        Console.WriteLine($"  Retina [{st.PeerHost} · BetterDisplay · {st.Mac.LatencyMs}ms]: {st.Mac.RetinaNits?.ToString("F1") ?? "?"} nits (slider={(st.Mac.RetinaBrightness01 ?? 0) * 100:F1}%)");
                    else
                        Console.WriteLine($"  Retina [{st.PeerHost} · offline/skipped: {st.Mac.Error}]");
                }
                return 0;
            }

            case "set":
            {
                string? raw = GetFlagValue(args, "--nits") ?? (positional.Count > 1 ? positional[1] : null);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    Console.Error.WriteLine("Usage: desk-brightness set <nits|preset|+delta|-delta>");
                    return 2;
                }

                string trimmed = raw.Trim();
                string numPart = StripNitsSuffix(trimmed);
                string osdTitle = "Desk Brightness";

                // Suppress tray WMI echo BEFORE modifying local brightness
                SuppressRunningTrayWmiEcho();

                ApplyResult res;
                if (!rawMode && coord.Config.TryGetPreset(trimmed, out double presetNits))
                {
                    osdTitle = $"Preset: {char.ToUpperInvariant(trimmed[0])}{trimmed[1..].ToLowerInvariant()}";
                    res = await coord.ApplyTargetNitsAsync(presetNits, includePeer: !localOnly, showMacOsd: showOsd, onlyDisplay: onlyDisplay);
                }
                else if (!rawMode && (numPart.StartsWith('+') || numPart.StartsWith('-')) && double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double delta))
                {
                    res = await coord.StepNitsDeltaAsync(delta, includePeer: !localOnly, showMacOsd: showOsd, onlyDisplay: onlyDisplay);
                }
                else if (double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double nits))
                {
                    res = await coord.ApplyTargetNitsAsync(nits, includePeer: !localOnly, showMacOsd: showOsd, onlyDisplay: onlyDisplay, rawMode: rawMode);
                }
                else
                {
                    Console.Error.WriteLine($"Invalid nits/preset value: {raw}");
                    return 2;
                }

                NotifyRunningTray(res, coord.Config.EffectiveMaxNits, showOsd, osdTitle, localOnly);
                OutputApply(res, json);
                return 0;
            }

            case "step":
            {
                string? raw = GetFlagValue(args, "--step") ?? (positional.Count > 1 ? positional[1] : "+1");
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
                {
                    Console.Error.WriteLine($"Invalid step integer: {raw}");
                    return 2;
                }
                SuppressRunningTrayWmiEcho();
                var res = await coord.StepAsync(delta, includePeer: !localOnly, showMacOsd: showOsd, onlyDisplay: onlyDisplay);
                NotifyRunningTray(res, coord.Config.EffectiveMaxNits, showOsd, "Desk Brightness", localOnly);
                OutputApply(res, json);
                return 0;
            }

            case "preset":
            {
                string? name = GetFlagValue(args, "--preset") ?? (positional.Count > 1 ? positional[1] : null);
                if (string.IsNullOrWhiteSpace(name) || !coord.Config.TryGetPreset(name, out double nits))
                {
                    Console.Error.WriteLine($"Unknown preset '{name}'. Available: {string.Join(", ", coord.Config.Presets.Keys.OrderBy(k => k))}");
                    return 2;
                }
                SuppressRunningTrayWmiEcho();
                var res = await coord.ApplyTargetNitsAsync(nits, includePeer: !localOnly, showMacOsd: showOsd, onlyDisplay: onlyDisplay);
                string title = $"Preset: {char.ToUpperInvariant(name[0])}{name[1..].ToLowerInvariant()}";
                NotifyRunningTray(res, coord.Config.EffectiveMaxNits, showOsd, title, localOnly);
                OutputApply(res, json);
                return 0;
            }

            case "sync":
            {
                SuppressRunningTrayWmiEcho();
                var (ok, src, res, err) = await coord.SyncFromLocalAsync(includePeer: !localOnly, showMacOsd: showOsd);
                if (!ok || res == null)
                {
                    Console.Error.WriteLine(err ?? "Unable to read local brightness.");
                    return 1;
                }
                NotifyRunningTray(res, coord.Config.EffectiveMaxNits, showOsd, $"Matched to {src}", localOnly);
                OutputApply(res, json);
                return 0;
            }

            case "calibrate":
            {
                string? nitsStr = GetFlagValue(args, "--nits");
                string? legStr = GetFlagValue(args, "--legion");
                string? retStr = GetFlagValue(args, "--retina");
                string? swStr = GetFlagValue(args, "--swift-sdr");

                var st = await coord.GetStatusAsync(queryPeer: !localOnly);
                double refNits = double.TryParse(nitsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedN)
                    ? parsedN
                    : (st.Local.Swift?.EstimatedNits ?? coord.Config.TargetNits);
                int? legVal = int.TryParse(legStr, out int lv) ? lv : st.Local.Legion?.WmiBrightness;
                double? retVal = double.TryParse(retStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double rv)
                    ? rv
                    : st.Mac.RetinaNits;
                int? swVal = int.TryParse(swStr, out int sv) ? sv : null;

                var (ok, msg) = await coord.SaveCalibrationPointAsync(refNits, legVal, retVal, swVal, pushToMac: !localOnly);
                SignalTrayRefresh(localOnly);
                if (json)
                    Console.WriteLine(JsonSerializer.Serialize(new { ok, referenceNits = refNits, message = msg }, new JsonSerializerOptions { WriteIndented = true }));
                else
                    Console.WriteLine(ok ? $"Calibrated: {msg}" : $"Calibration failed: {msg}");
                return ok ? 0 : 1;
            }

            case "calibrate-ui":
            {
                if (SignalNamedEvent(CalibrateEventName))
                {
                    Console.WriteLine("OK: Calibration Studio toggled across all 3 displays");
                    return 0;
                }
                Console.Error.WriteLine("DeskLuxWin tray app is not running.");
                return 1;
            }

            case "sync-config":
            case "push-config":
            {
                var (ok, detail) = await coord.MacBridge.PushConfigToMacAsync(coord.Config);
                Console.WriteLine(ok ? $"OK: {detail}" : $"Error: {detail}");
                return ok ? 0 : 1;
            }

            case "displays-off":
            case "off":
            case "sleep-displays":
            {
                bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
                var res = peerOnly
                    ? await coord.TurnOffDisplaysAsync(scope: "peer", keepAwake: true, muteSonos: false, delayMs: delayMs, dryRun: dryRun)
                    : await coord.TurnOffAllDisplaysKeepAwakeAsync(includePeer: !localOnly, delayMs: delayMs, dryRun: dryRun);
                if (json)
                    Console.WriteLine(JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                else
                    Console.WriteLine($"{res.Detail} ({res.TotalMs}ms)");
                return res.Ok ? 0 : 1;
            }

            case "displays-wake":
            case "wake":
            {
                var (ok, detail, raw) = await coord.WakeAllDisplaysAsync(includePeer: !localOnly, scope: peerOnly ? "peer" : (localOnly ? "local" : "all"));
                if (json)
                    Console.WriteLine(string.IsNullOrWhiteSpace(raw) ? (ok ? "{\"ok\":true}" : "{\"ok\":false}") : raw);
                else
                    Console.WriteLine(detail);
                return ok ? 0 : 1;
            }

            default:
                PrintHelp();
                return 1;
        }
    }

    private static string StripNitsSuffix(string raw)
    {
        string s = raw.Trim();
        if (s.EndsWith("nits", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        else if (s.EndsWith("nit", StringComparison.OrdinalIgnoreCase)) s = s[..^3];
        else if (s.EndsWith("n", StringComparison.OrdinalIgnoreCase) && s.Length > 1) s = s[..^1];
        else if (s.EndsWith('%')) s = s[..^1];
        return s.Trim();
    }

    private static void SuppressRunningTrayWmiEcho()
    {
        WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
        SignalNamedEvent(SuppressWmiEventName);
    }

    private static void NotifyRunningTray(ApplyResult res, double maxNits, bool showOsd, string title, bool localOnly = false)
    {
        SignalTrayRefresh(localOnly);
        if (!showOsd) return;
        try
        {
            string retTxt = res.MacSkipped ? "off" : (res.MacOk ? $"{res.RetinaTargetNits:F0}n" : "offline");
            string detail = $"Swift[{res.SwiftOwner}] · Retina {retTxt} · Legion {res.LegionWmi}%";
            var payload = new CliOsdPayload
            {
                TargetNits = res.TargetNits,
                MaxNits = maxNits,
                Detail = detail,
                Title = title
            };
            File.WriteAllText(OsdPayloadPath, JsonSerializer.Serialize(payload));
            SignalNamedEvent(OsdEventName);
        }
        catch { }
    }

    private static void OutputApply(ApplyResult res, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
        else
        {
            string macTxt = res.MacSkipped ? $"skipped ({res.MacDetail})" : (res.MacOk ? $"{res.RetinaTargetNits:F0} nits ({res.MacLatencyMs}ms)" : $"err: {res.MacDetail}");
            Console.WriteLine($"Desk {res.TargetNits:F0} nits ({res.TotalMs}ms) | Swift[{res.SwiftOwner}]={res.SwiftDetail} | Legion={res.LegionDetail} | Retina={macTxt}");
        }
    }

    /// <summary>
    /// Asks the running tray to refresh. With <paramref name="localOnly"/> the tray re-reads only
    /// this machine's displays: a <c>--local</c> change usually comes from the peer, and querying
    /// the peer back for every brightness step doubled the cross-machine traffic.
    /// </summary>
    public static void SignalTrayRefresh(bool localOnly = false)
    {
        // A tray from before the local-only event existed does not listen for it; fall back to
        // the full refresh so its UI still updates.
        if (localOnly && SignalNamedEvent(RefreshLocalEventName)) return;
        SignalNamedEvent(RefreshEventName);
    }

    private static bool SignalNamedEvent(string eventName)
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(eventName);
            ev.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetFlagValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        foreach (string a in args)
        {
            if (a.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
                return a[(flag.Length + 1)..];
        }
        return null;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
"""
DeskLuxWin — 3-Display Nits-Calibrated Brightness & AI-Native MCP Controller
(External OLED + Windows Laptop OLED + macOS Peer Liquid Retina XDR)

Usage:
  desk-brightness --toggle | --show | --calibrate | --displays-off
  desk-brightness --mcp                                                    Run native stdio MCP server
  desk-brightness --mcp-config [http|stdio|claude|vscode|python]           Print MCP client JSON snippet
  desk-brightness --print-default-config                                   Print the built-in default config.json
  desk-brightness status [--local] [--json]
  desk-brightness set <nits|preset|+delta|-delta> [--local] [--display swift|legion|retina] [--raw] [--osd] [--json]
  desk-brightness step <+1|-1|+2|-2> [--local] [--display swift|legion|retina] [--osd] [--json]
  desk-brightness preset <night|dim|desk|match|bright|max|night_oled|evening|studio|daylight|darkroom> [--local] [--display swift|legion|retina] [--osd] [--json]
  desk-brightness sync [--local] [--osd] [--json]
  desk-brightness calibrate [--nits <ref>] [--legion <0-100>] [--retina <nits>] [--swift-sdr <0-100>] [--local] [--json]
  desk-brightness calibrate-ui
  desk-brightness patch <split|white|gray|ui|off>
  desk-brightness displays-off [--local|--peer-only] [--delay <ms>] [--dry-run] [--json]
  desk-brightness displays-wake [--local|--peer-only] [--json]
  desk-brightness sync-config | push-config

Hotkeys (when tray app is running):
  Ctrl+Alt+D      Toggle DeskLux Flyout
  Ctrl+Alt+-      Desk Brightness Down (all 3 displays)
  Ctrl+Alt+=      Desk Brightness Up   (all 3 displays)
  Ctrl+Alt+L      Match All 3 Displays to Current Local Display
""");
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
}

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DeskLuxWin.Services;

public sealed class MacDisplaysSnapshot
{
    public bool Online { get; set; }
    public int LatencyMs { get; set; }
    public string? Error { get; set; }
    public bool RetinaPresent { get; set; }
    public double? RetinaNits { get; set; }
    public double? RetinaBrightness01 { get; set; }
    public bool SwiftPresentOnMac { get; set; }
    public double? SwiftBrightness01 { get; set; }
    public bool SwiftHdrOnMac { get; set; }
}

/// <summary>
/// Fast, keep-alive HTTPS client for the macOS Peer Mesh host (:8443/v1/exec)
/// talking directly to BetterDisplay Pro's local HTTP server (:55777) or native DeskLux.app CLI.
/// Resolves peer endpoint dynamically from ~/.config/desk-brightness/config.json and
/// ~/.config/antigravity-mesh/peers.json. Never logs or prints mesh bearer tokens.
/// The mesh token is only held and sent when the resolved peer URL is a trusted https origin
/// (see <see cref="MeshTokenGuard"/>); a peer URL set through the agent API alone never receives it.
/// </summary>
public sealed class PeerMacBridge
{
    // Redirects are never followed, so a peer cannot bounce an authenticated request to another host.
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMilliseconds(6000)
    };

    private static readonly HashSet<string> ValidDisplays = new(StringComparer.OrdinalIgnoreCase)
    {
        "swift", "retina", "legion"
    };

    private static readonly HashSet<string> ValidPatchModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "split", "white", "gray", "ui", "off"
    };

    private readonly object _lock = new();
    private string _peerName = "mac-peer";
    private string? _peerUrl;
    private string? _token;
    private string? _trustedOrigin;
    private bool _tokenWithheld;
    private DateTime _offlineCooldownUntilUtc = DateTime.MinValue;

    public PeerMacBridge(DeskLuxConfig? cfg = null)
    {
        ReloadMeshCredentials(cfg);
    }

    public string PeerName
    {
        get { lock (_lock) return _peerName; }
    }

    public string? PeerUrl
    {
        get { lock (_lock) return _peerUrl; }
    }

    public void ReloadMeshCredentials(DeskLuxConfig? cfg = null)
    {
        var effectiveCfg = cfg ?? DeskLuxConfig.Load();
        var (resolvedName, resolvedUrl) = effectiveCfg.ResolveMacPeerEndpoint();
        // The token is kept in memory only when the resolved peer URL is a trusted https origin.
        string? cleanUrl = string.IsNullOrWhiteSpace(resolvedUrl) ? null : resolvedUrl;
        string? origin = MeshTokenGuard.HttpsOrigin(cleanUrl);
        bool trusted = origin != null && MeshTokenGuard.LoadTrustedOrigins().Contains(origin);
        string? loadedToken = trusted ? MeshTokenGuard.LoadToken() : null;

        lock (_lock)
        {
            _peerName = string.IsNullOrWhiteSpace(resolvedName) ? "mac-peer" : resolvedName;
            _peerUrl = cleanUrl;
            _token = loadedToken;
            _trustedOrigin = trusted ? origin : null;
            _tokenWithheld = cleanUrl != null && !trusted;
        }
    }

    public bool IsConfigured
    {
        get
        {
            lock (_lock) return !string.IsNullOrWhiteSpace(_peerUrl) && !string.IsNullOrWhiteSpace(_token);
        }
    }

    /// <summary>True when a peer URL is configured but its origin is not trusted for the mesh token.</summary>
    public bool TokenWithheld
    {
        get { lock (_lock) return _tokenWithheld; }
    }

    private string NotConfiguredDetail =>
        TokenWithheld ? MeshTokenGuard.UntrustedDetail : "Peer mesh credentials missing";

    public void ClearOfflineCooldown()
    {
        lock (_lock) _offlineCooldownUntilUtc = DateTime.MinValue;
    }

    private bool IsInCooldown()
    {
        lock (_lock) return DateTime.UtcNow < _offlineCooldownUntilUtc;
    }

    private void SetCooldown(double seconds)
    {
        lock (_lock) _offlineCooldownUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
    }

    private (string Name, string? Url, string? Token, string? TrustedOrigin) SnapshotCredentials()
    {
        lock (_lock) return (_peerName, _peerUrl, _token, _trustedOrigin);
    }

    private static string? SanitizeDisplay(string? display) =>
        !string.IsNullOrWhiteSpace(display) && ValidDisplays.Contains(display.Trim())
            ? display.Trim().ToLowerInvariant()
            : null;

    public async Task<(bool Online, int LatencyMs, string Detail)> PingAsync(string? overrideUrl = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (name, url, _, _) = SnapshotCredentials();
        string? targetUrl = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl.Trim().TrimEnd('/') : url;
        if (string.IsNullOrWhiteSpace(targetUrl))
            return (false, 0, $"{name} URL not configured");
        if (MeshTokenGuard.HttpsOrigin(targetUrl) == null)
            return (false, 0, "peer URL must be https");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{targetUrl}/health");
            // Authorization is attached only for trusted origins; any other peer gets a plain health probe.
            string? token = MeshTokenGuard.TokenFor(req.RequestUri?.AbsoluteUri);
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2500);
            using var resp = await SharedHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            bool ok = resp.IsSuccessStatusCode;
            return (ok, Math.Max(1, (int)sw.ElapsedMilliseconds), ok ? "online" : $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, Math.Max(1, (int)sw.ElapsedMilliseconds), ex.Message);
        }
    }

    public async Task<MacDisplaysSnapshot> GetMacStateAsync(DeskLuxConfig cfg, bool respectCooldown = false, CancellationToken ct = default)
    {
        if (respectCooldown && IsInCooldown())
            return new MacDisplaysSnapshot { Online = false, Error = "Offline (cooldown)" };

        var sw = Stopwatch.StartNew();
        if (!IsConfigured)
            return new MacDisplaysSnapshot { Online = false, Error = NotConfiguredDetail };

        string rName = Uri.EscapeDataString(cfg.Displays.Retina.MacName);
        string sName = Uri.EscapeDataString(cfg.Displays.Swift.MacName);
        string cmd =
            $"rn=$(curl -sS --connect-timeout 0.4 --max-time 0.8 'http://127.0.0.1:55777/get?name={rName}&brightnessNits' 2>/dev/null | tr -d '\\r\\n'); " +
            $"rb=$(curl -sS --connect-timeout 0.4 --max-time 0.8 'http://127.0.0.1:55777/get?name={rName}&brightness' 2>/dev/null | tr -d '\\r\\n'); " +
            $"sb=$(curl -sS --connect-timeout 0.4 --max-time 0.8 'http://127.0.0.1:55777/get?name={sName}&brightness' 2>/dev/null | tr -d '\\r\\n'); " +
            $"sh=$(curl -sS --connect-timeout 0.4 --max-time 0.8 'http://127.0.0.1:55777/get?name={sName}&hdr' 2>/dev/null | tr -d '\\r\\n'); " +
            "printf 'RN=%s\\nRB=%s\\nSB=%s\\nSH=%s\\n' \"$rn\" \"$rb\" \"$sb\" \"$sh\"";

        var (ok, stdout, err) = await ExecPeerAsync(cmd, timeoutSec: 4, httpTimeoutMs: 2800, ct);
        sw.Stop();

        if (!ok)
        {
            SetCooldown(4.0);
            return new MacDisplaysSnapshot
            {
                Online = false,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Error = err
            };
        }

        ClearOfflineCooldown();
        var snap = new MacDisplaysSnapshot
        {
            Online = true,
            LatencyMs = (int)sw.ElapsedMilliseconds
        };

        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line[..eq].Trim();
            string v = line[(eq + 1)..].Trim();
            if (string.IsNullOrEmpty(v) || v.Contains("Failed", StringComparison.OrdinalIgnoreCase)) continue;

            if (k == "RN" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double rn))
            {
                snap.RetinaPresent = true;
                snap.RetinaNits = Math.Round(rn, 1);
            }
            else if (k == "RB" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double rb))
            {
                snap.RetinaPresent = true;
                snap.RetinaBrightness01 = Math.Round(rb, 4);
            }
            else if (k == "SB" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double sb))
            {
                snap.SwiftPresentOnMac = true;
                snap.SwiftBrightness01 = Math.Round(sb, 4);
            }
            else if (k == "SH")
            {
                snap.SwiftHdrOnMac =
                    v.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                    v == "1" ||
                    v.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!snap.RetinaPresent && !snap.SwiftPresentOnMac)
        {
            snap.Error = "BetterDisplay :55777 offline";
        }

        return snap;
    }

    /// <summary>
    /// Syncs a master target luminance to the macOS peer via native DeskLux.app CLI (--local --json),
    /// updating Retina (and Swift if attached to Mac) via BetterDisplay :55777, persisting
    /// ~/.config/desk-brightness/config.json, suppressing Retina key-follow echo, and notifying
    /// the running DeskLux.app menu bar icon &amp; popover (plus optional native OSD).
    /// Falls back cleanly to direct BetterDisplay HTTP if /Applications/DeskLux.app is unavailable.
    /// </summary>
    public async Task<(bool Ok, int LatencyMs, string Detail)> SetMacTargetNitsAsync(
        DeskLuxConfig cfg,
        double targetNits,
        string? onlyDisplay = null,
        bool showOsd = false,
        bool respectCooldown = false,
        CancellationToken ct = default)
    {
        string peerLabel = PeerName;
        if (respectCooldown && IsInCooldown())
            return (false, 0, $"{peerLabel} offline");

        var sw = Stopwatch.StartNew();
        if (!IsConfigured) return (false, 0, NotConfiguredDetail);

        int intNits = (int)Math.Round(targetNits);
        string? cleanDisp = SanitizeDisplay(onlyDisplay);
        string dispArg = cleanDisp != null ? $" --display {cleanDisp}" : "";
        string osdArg = showOsd ? " --osd" : "";
        string rName = Uri.EscapeDataString(cfg.Displays.Retina.MacName);
        string sName = Uri.EscapeDataString(cfg.Displays.Swift.MacName);
        string retStr = cfg.NitsToRetinaNits(targetNits).ToString("F1", CultureInfo.InvariantCulture);
        string sw01Str = (cfg.NitsToSwiftSdrPercent(targetNits) / 100.0).ToString("F3", CultureInfo.InvariantCulture);

        string fallbackCmd = cleanDisp == "swift"
            ? $"curl -sS --connect-timeout 0.4 --max-time 0.9 'http://127.0.0.1:55777/set?name={sName}&brightness={sw01Str}' >/dev/null 2>&1 && echo OK"
            : $"curl -sS --connect-timeout 0.4 --max-time 0.9 'http://127.0.0.1:55777/set?name={rName}&brightnessNits={retStr}' >/dev/null 2>&1 && echo OK";

        string cmd =
            "if [ -x /Applications/DeskLux.app/Contents/MacOS/DeskLux ]; then " +
            $"/Applications/DeskLux.app/Contents/MacOS/DeskLux set {intNits} --local{dispArg}{osdArg} --json >/dev/null 2>&1 && echo OK; " +
            $"else {fallbackCmd}; fi";

        var (ok, stdout, err) = await ExecPeerAsync(cmd, timeoutSec: 4, httpTimeoutMs: 2800, ct);
        sw.Stop();
        bool success = ok && stdout.Contains("OK");
        if (success) ClearOfflineCooldown();
        else SetCooldown(4.0);
        return (success, (int)sw.ElapsedMilliseconds, success ? $"synced {intNits}n" : (string.IsNullOrWhiteSpace(err) ? $"{peerLabel} sync failed" : err));
    }

    public async Task<(bool Ok, int LatencyMs, string Detail)> SetMacBrightnessAsync(
        DeskLuxConfig cfg,
        double? retinaNits,
        double? swiftBrightness01,
        string? osdText = null,
        bool respectCooldown = false,
        CancellationToken ct = default)
    {
        string peerLabel = PeerName;
        if (respectCooldown && IsInCooldown())
            return (false, 0, $"{peerLabel} offline");

        var sw = Stopwatch.StartNew();
        if (!IsConfigured) return (false, 0, NotConfiguredDetail);

        var parts = new List<string>();
        string rName = Uri.EscapeDataString(cfg.Displays.Retina.MacName);
        string sName = Uri.EscapeDataString(cfg.Displays.Swift.MacName);

        if (retinaNits.HasValue)
        {
            string nStr = retinaNits.Value.ToString("F1", CultureInfo.InvariantCulture);
            parts.Add($"curl -sS --connect-timeout 0.4 --max-time 0.9 'http://127.0.0.1:55777/set?name={rName}&brightnessNits={nStr}' >/dev/null 2>&1");
        }
        if (swiftBrightness01.HasValue)
        {
            string sStr = Math.Clamp(swiftBrightness01.Value, 0.0, 1.0).ToString("F3", CultureInfo.InvariantCulture);
            parts.Add($"curl -sS --connect-timeout 0.4 --max-time 0.9 'http://127.0.0.1:55777/set?name={sName}&brightness={sStr}' >/dev/null 2>&1 || true");
        }
        if (!string.IsNullOrWhiteSpace(osdText) && retinaNits.HasValue)
        {
            double pct = Math.Clamp(retinaNits.Value / Math.Max(1.0, cfg.Displays.Retina.MaxNits), 0.0, 1.0);
            string pStr = pct.ToString("F3", CultureInfo.InvariantCulture);
            string txt = Uri.EscapeDataString(osdText);
            parts.Add($"curl -sS --connect-timeout 0.4 --max-time 0.7 'http://127.0.0.1:55777/perform?name={rName}&osd={pStr}&specifier=brightness,text={txt}' >/dev/null 2>&1 || true");
        }

        if (parts.Count == 0) return (true, 0, "no-op");
        parts.Add("echo OK");

        var (ok, stdout, err) = await ExecPeerAsync(string.Join("; ", parts), timeoutSec: 4, httpTimeoutMs: 2800, ct);
        sw.Stop();
        bool success = ok && stdout.Contains("OK");
        if (success) ClearOfflineCooldown();
        else SetCooldown(4.0);
        return (success, (int)sw.ElapsedMilliseconds, success ? "synced" : err);
    }

    public async Task<(bool Ok, string Detail)> PushConfigToMacAsync(string configJson, CancellationToken ct = default)
    {
        if (!IsConfigured) return (false, NotConfiguredDetail);
        // Never replace the peer's config with settings that did not come from a readable local file.
        var loadStatus = DeskLuxConfig.LastLoadStatus;
        if (!loadStatus.Valid) return (false, $"local config unreadable, not pushed ({loadStatus.Error})");
        string peerLabel = PeerName;
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(configJson));
        string cmd =
            "mkdir -p ~/.config/desk-brightness && " +
            $"printf '%s' '{b64}' | /usr/bin/base64 -d > ~/.config/desk-brightness/config.json.tmp && " +
            "mv ~/.config/desk-brightness/config.json.tmp ~/.config/desk-brightness/config.json && echo SYNCED";
        var (ok, stdout, err) = await ExecPeerAsync(cmd, timeoutSec: 6, httpTimeoutMs: 5200, ct);
        bool success = ok && stdout.Contains("SYNCED");
        if (success) ClearOfflineCooldown();
        return (success, success ? $"config pushed to {peerLabel}" : err);
    }

    public async Task<bool> SetMacCalibrationOverlayAsync(string mode, string? subtitle = null, CancellationToken ct = default)
    {
        if (!IsConfigured) return false;
        string cleanMode = (mode ?? "split").Trim().ToLowerInvariant();
        if (!ValidPatchModes.Contains(cleanMode)) cleanMode = "split";

        // Sanitize subtitle strictly for safe Lua fallback
        string safeSub = new string((subtitle ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or ':' or '·' or '%' or '/' or '(' or ')').ToArray());
        // Prefer running DeskLux.app native patch overlay; fall back to Hammerspoon canvas if DeskLux.app is not running
        string cmd =
            $"if pgrep -x DeskLux >/dev/null 2>&1 && [ -x /Applications/DeskLux.app/Contents/MacOS/DeskLux ]; then " +
            $"/Applications/DeskLux.app/Contents/MacOS/DeskLux patch {cleanMode} >/dev/null 2>&1 && echo OK; " +
            $"elif [ -x /opt/homebrew/bin/hs ]; then " +
            $"/opt/homebrew/bin/hs -c \"deskLuxSetPatch('{cleanMode}', '{safeSub}')\" >/dev/null 2>&1 && echo OK; fi";
        var (ok, stdout, _) = await ExecPeerAsync(cmd, timeoutSec: 3, httpTimeoutMs: 2600, ct);
        return ok && stdout.Contains("OK");
    }

    private async Task<(bool Ok, string Stdout, string Error)> ExecPeerAsync(
        string command,
        int timeoutSec,
        int httpTimeoutMs,
        CancellationToken ct)
    {
        var (peerLabel, baseUrl, token, trustedOrigin) = SnapshotCredentials();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            return (false, "", NotConfiguredDetail);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/exec");
            // Last check on the exact URI being requested: the token never leaves for any other origin.
            if (trustedOrigin == null || MeshTokenGuard.HttpsOrigin(req.RequestUri?.AbsoluteUri) != trustedOrigin)
                return (false, "", MeshTokenGuard.UntrustedDetail);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            string payload = JsonSerializer.Serialize(new { command, shell = "bash", timeout = timeoutSec });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(httpTimeoutMs);
            using var resp = await SharedHttp.SendAsync(req, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
                return (false, "", $"HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(body);
            bool ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            string stdout = doc.RootElement.TryGetProperty("stdout", out var outEl) ? (outEl.GetString() ?? "") : "";
            string stderr = doc.RootElement.TryGetProperty("stderr", out var errEl) ? (errEl.GetString() ?? "") : "";
            return (ok, stdout, string.IsNullOrWhiteSpace(stderr) ? (ok ? "" : "peer exec failed") : stderr.Trim());
        }
        catch (TaskCanceledException)
        {
            return (false, "", $"{peerLabel} unreachable/timeout");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}

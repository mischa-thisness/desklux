using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskLuxWin.ViewModels;

namespace DeskLuxWin.Services;

/// <summary>
/// Embedded AI Agent &amp; Model Context Protocol (MCP) server inside DeskLuxWin (127.0.0.1:18432).
/// Exposes:
///   - POST/GET/DELETE /mcp (Streamable HTTP MCP JSON-RPC 2.0: 10 tools, 4 resources, 3 prompts, structuredContent)
///   - GET  /api/v1/{status|displays|calibration|config|diagnostics|events} (REST + live SSE stream)
///   - POST /api/v1/{tool/&lt;name&gt;|brightness|preset|power|calibration|peers|sync|schedule|config}
///   - GET  /openapi.json (OpenAPI 3.1.0 schema)
///   - GET  /.well-known/agent.json (machine-readable agent discovery manifest)
///   - Static stdio MCP runner (`DeskLuxWin.exe --mcp`) with live HTTP proxy + standalone coordinator fallback
/// </summary>
public sealed class DeskLuxAgentServer : IDisposable
{
    public const string ServerVersion = "1.3.0";
    public const int DefaultPort = 18432;

    private static readonly HashSet<string> SupportedProtocols = new(StringComparer.Ordinal)
    {
        "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-01-26"
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly DeskLuxCoordinator _coord;
    private readonly DeskLuxViewModel? _vm;
    private readonly Action? _onStateChanged;
    private readonly string _sessionId = "deskluxwin-" + Guid.NewGuid().ToString("N")[..12];

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<long, (NetworkStream Stream, SemaphoreSlim WriteLock)> _sseClients = new();
    private long _sseIdSeq;
    private string _lastSseFingerprint = "";

    public const int MinRemoteTokenLength = 32;

    private readonly AuthThrottle _authThrottle = new();

    public int Port { get; private set; }
    public bool IsRunning => _listener != null;

    /// <summary>Why the listener could not be opened (null while listening or before Start).</summary>
    public string? BindError { get; private set; }

    /// <summary>Raised (on a worker thread) when the listener starts or fails to start.</summary>
    public event Action? ListenerStateChanged;

    private static readonly TimeSpan BindRetryInterval = TimeSpan.FromSeconds(30);
    private readonly object _listenLock = new();
    private System.Threading.Timer? _bindRetry;

    /// <summary>Why remote mode was requested but the listener stayed on loopback (null when not applicable).</summary>
    public string? RemoteBindProblem { get; private set; }

    /// <summary>
    /// Where to listen. Remote mode (agentAllowRemote) needs an explicit IP-literal agentBindAddress
    /// (e.g. the Tailscale address; "0.0.0.0" only when chosen on purpose) and an API token of at
    /// least <see cref="MinRemoteTokenLength"/> characters; otherwise the listener stays on 127.0.0.1
    /// and the reason is returned.
    /// </summary>
    internal static (IPAddress Address, string? Problem) ResolveBindAddress(DeskLuxConfig cfg)
    {
        if (!cfg.AgentAllowRemote) return (IPAddress.Loopback, null);
        string bind = (cfg.AgentBindAddress ?? "").Trim().Trim('[', ']');
        if (bind.Length == 0) return (IPAddress.Loopback, "remote_bind_address_missing");
        if (bind.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return (IPAddress.Loopback, null);
        bool parsed = IPAddress.TryParse(bind, out var addr) && IsCanonicalIpLiteral(bind, addr!);
        if (parsed && IPAddress.IsLoopback(addr!)) return (addr!, null);
        if (cfg.GetEffectiveRemoteToken().Length < MinRemoteTokenLength)
            return (IPAddress.Loopback, "remote_token_too_short");
        if (!parsed) return (IPAddress.Loopback, "remote_bind_address_invalid");
        return (addr!, null);
    }

    private static string SourceKey(IPAddress? ip) =>
        ip == null ? "" : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    public DeskLuxAgentServer(DeskLuxCoordinator coordinator, DeskLuxViewModel? vm = null, Action? onStateChanged = null)
    {
        _coord = coordinator;
        _vm = vm;
        _onStateChanged = onStateChanged;
        Port = coordinator.Config.GetEffectiveMcpPort();
    }

    public void Start()
    {
        lock (_listenLock)
        {
            if (_cts != null && !_cts.IsCancellationRequested) return;
            var cfg = _coord.Config;
            // First start: create the API token that every caller (loopback included) must send, and keep
            // the coordinator's in-memory copy in step so its next Save() does not write the token away.
            string apiToken = DeskLuxConfig.EnsureApiToken();
            if (apiToken.Length > 0 && cfg.GetEffectiveRemoteToken().Length == 0)
                cfg.AgentRemoteToken = apiToken;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
        }

        if (!TryBind())
        {
            // Keep trying, so the API comes up once whatever holds the port goes away.
            lock (_listenLock)
            {
                if (_cts is { IsCancellationRequested: false })
                    _bindRetry = new System.Threading.Timer(_ => RetryBind(), null, BindRetryInterval, BindRetryInterval);
            }
        }
        ListenerStateChanged?.Invoke();
    }

    private void RetryBind()
    {
        if (!TryBind()) return;
        lock (_listenLock)
        {
            _bindRetry?.Dispose();
            _bindRetry = null;
        }
        ListenerStateChanged?.Invoke();
    }

    /// <summary>Opens the listener; returns false (and sets <see cref="BindError"/>) when it cannot.</summary>
    private bool TryBind()
    {
        lock (_listenLock)
        {
            if (_listener != null) return true;
            if (_cts == null || _cts.IsCancellationRequested) return false;
            var cfg = _coord.Config;
            Port = cfg.GetEffectiveMcpPort();
            var (bindAddr, problem) = ResolveBindAddress(cfg);
            RemoteBindProblem = problem;

            var listener = new TcpListener(bindAddr, Port);
            try
            {
                // Exclusive use: no other socket, in any process, may bind this address and port while
                // it is held (SO_REUSEADDR would let one share it on Windows).
                listener.ExclusiveAddressUse = true;
                listener.Start(16);
            }
            catch (Exception ex)
            {
                try { listener.Stop(); } catch { }
                string error = DescribeBindError(ex, bindAddr, Port);
                if (error != BindError)
                    Trace.WriteLine($"DeskLux agent server: {error}; retrying every {BindRetryInterval.TotalSeconds:F0} s.");
                BindError = error;
                return false;
            }
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            BindError = null;
            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, ct));
            return true;
        }
    }

    internal static string DescribeBindError(Exception ex, IPAddress addr, int port) =>
        ex is SocketException se && se.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            ? $"port {port} on {addr} is in use by another program"
            : $"cannot listen on {addr}:{port} ({(ex is SocketException s2 ? s2.SocketErrorCode.ToString() : ex.GetType().Name)})";

    public void Stop()
    {
        lock (_listenLock)
        {
            try { _cts?.Cancel(); } catch { }
            _bindRetry?.Dispose();
            _bindRetry = null;
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        foreach (var kv in _sseClients)
        {
            if (_sseClients.TryRemove(kv.Key, out var entry))
            {
                try { entry.Stream.Close(); } catch { }
                try { entry.WriteLock.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }

    // -----------------------------------------------------------------------
    // Security & Auth Helpers
    // -----------------------------------------------------------------------

    public static bool ConstantTimeEquals(string a, string b)
    {
        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        if (ab.Length != bb.Length || ab.Length == 0) return false;
        int diff = 0;
        for (int i = 0; i < ab.Length; i++) diff |= ab[i] ^ bb[i];
        return diff == 0;
    }

    /// <summary>
    /// The token is required from every caller, loopback included, unless AgentRequireAuth is false
    /// (or DESKLUX_REQUIRE_TOKEN=0), which restores unauthenticated loopback access. Non-loopback
    /// callers always need it. TokenValid tells whether the caller proved it holds the token.
    /// </summary>
    internal static (bool Allowed, bool TokenValid) AuthorizeRequest(IPAddress? remoteIp, string? token, bool authHeaderPresent, DeskLuxConfig cfg)
    {
        var (allowed, valid, _, _) = AuthorizeCaller(remoteIp, token, authHeaderPresent, cfg);
        return (allowed, valid);
    }

    /// <summary>
    /// Like <see cref="AuthorizeRequest"/>, plus who the caller is: the owner token (agentRemoteToken) is
    /// "default" with full rights, a named agentTokens entry brings its label and scopes, and unauthenticated
    /// loopback (only with the auth opt-out) is "loopback" with full rights.
    /// </summary>
    internal static (bool Allowed, bool TokenValid, string Label, IReadOnlySet<string> Scopes) AuthorizeCaller(
        IPAddress? remoteIp, string? token, bool authHeaderPresent, DeskLuxConfig cfg)
    {
        bool isLoopback = remoteIp != null && IPAddress.IsLoopback(remoteIp);
        var match = AgentAccess.MatchToken(token, cfg);
        bool valid = match != null;
        string label = match?.Label ?? "";
        IReadOnlySet<string> scopes = match?.Scopes ?? new HashSet<string>();

        if (!isLoopback || cfg.IsTokenAuthRequired()) return (valid, valid, label, scopes);

        // Opt-out: a caller that presents a token while one is configured is still checked strictly.
        if (authHeaderPresent && (cfg.GetEffectiveRemoteToken().Length > 0 || AgentAccess.NamedTokens(cfg).Count > 0))
            return (valid, valid, label, scopes);
        return (true, false, "loopback", AgentAccess.AdminScopes);
    }

    /// <summary>True for a browser request issued by another site (Sec-Fetch-Site other than none / same-origin).</summary>
    internal static bool IsBrowserCrossSite(string? secFetchSite) =>
        secFetchSite != null &&
        !secFetchSite.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) &&
        !secFetchSite.Trim().Equals("same-origin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// DNS-rebinding defence: a Host that is a DNS name other than localhost needs the API token.
    /// A rebinding page reaches the server under an attacker-controlled name and cannot send the token,
    /// while IP-literal and localhost Hosts cannot be rebound. Names used on purpose (e.g. behind
    /// `tailscale serve`) keep working because those callers authenticate.
    /// </summary>
    internal static bool IsHostAllowed(string? hostHeader, bool tokenValid)
    {
        if (hostHeader == null || tokenValid) return true;
        string h = hostHeader.Trim().ToLowerInvariant();
        if (h.StartsWith('['))
        {
            int end = h.IndexOf(']');
            h = end > 0 ? h[1..end] : h;
        }
        else if (h.Count(ch => ch == ':') == 1)
        {
            h = h[..h.IndexOf(':')];
        }
        h = h.TrimEnd('.');
        if (h == "localhost") return true;
        return IPAddress.TryParse(h, out var ip) && IsCanonicalIpLiteral(h, ip);
    }

    // Server identity proof (GET /api/v1/server-proof?nonce=<hex>), answered without the token:
    // HMAC-SHA256(token, context + nonce + "|" + localIp + "|" + localPort), where localIp/localPort is
    // the address the server accepted that connection on. A stdio proxy checks the proof and that the
    // address is the one it connected to before it sends the token, so a program squatting on the
    // port cannot relay the check to the real server listening elsewhere (another address or port,
    // e.g. a Tailscale-only bind). Same format in desklux_mcp.py and DeskLux.app.
    internal const string ServerProofRoute = "api/v1/server-proof";
    internal const string ServerProofContext = "desklux-server-proof-v2:";

    internal static string ComputeServerProof(string token, string nonce, string localIp, int localPort) =>
        Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(token),
            Encoding.UTF8.GetBytes($"{ServerProofContext}{nonce}|{localIp}|{localPort.ToString(CultureInfo.InvariantCulture)}"))).ToLowerInvariant();

    internal static bool IsValidProofNonce(string? nonce) =>
        nonce is { Length: >= 32 and <= 128 } && nonce.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>IP text without scope id, IPv4-mapped IPv6 as IPv4; null when it is not an IP literal.</summary>
    private static IPAddress? ParseProofIp(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int pct = text.IndexOf('%');
        if (!IPAddress.TryParse(pct >= 0 ? text[..pct] : text, out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) ip.ScopeId = 0;
        return ip;
    }

    internal static (int Status, object Body) ServerProofResponse(string queryString, DeskLuxConfig cfg, IPEndPoint? local)
    {
        string? nonce = null;
        foreach (string part in queryString.Split('&'))
        {
            if (part.StartsWith("nonce=", StringComparison.Ordinal))
            {
                nonce = part["nonce=".Length..];
                break;
            }
        }
        if (!IsValidProofNonce(nonce))
            return (400, new { ok = false, error = "invalid_nonce", detail = "nonce must be 32-128 lowercase hex characters" });
        string token = cfg.GetEffectiveRemoteToken();
        if (token.Length == 0) return (503, new { ok = false, error = "no_api_token" });
        if (local == null) return (500, new { ok = false, error = "no_local_endpoint" });
        string localIp = ParseProofIp(local.Address.ToString())?.ToString() ?? local.Address.ToString();
        return (200, new { ok = true, alg = "hmac-sha256", local_ip = localIp, local_port = local.Port, proof = ComputeServerProof(token, nonce!, localIp, local.Port) });
    }

    /// <summary>
    /// True when the address a proof was issued for is the one <paramref name="baseUrl"/> connects to.
    /// Over https the certificate already identifies the server (and a TLS proxy such as tailscale serve
    /// reaches the app on another port), so only plain http is checked: same port, and the same IP for
    /// an IP-literal URL or a loopback IP for localhost.
    /// </summary>
    internal static bool ProofEndpointMatches(string baseUrl, string? localIp, int localPort)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        var got = ParseProofIp(localIp);
        if (got == null || localPort != uri.Port) return false;
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return ParseProofIp(uri.Host.Trim('[', ']')) is { } want && want.Equals(got);
        if (uri.Host.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase)) return IPAddress.IsLoopback(got);
        return true;
    }

    /// <summary>
    /// Why the API token must not be sent to <paramref name="baseUrl"/> (null when it may): plain http
    /// only to loopback; anything else needs https unless DESKLUX_ALLOW_HTTP_TOKEN=1 says the network
    /// path is already encrypted (for example a Tailscale address).
    /// </summary>
    internal static string? TokenTransportProblem(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return $"DESKLUX_URL '{baseUrl}' is not an absolute URL";
        if (uri.Scheme == Uri.UriSchemeHttps) return null;
        if (uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback)) return null;
        if (uri.Scheme == Uri.UriSchemeHttp && Environment.GetEnvironmentVariable("DESKLUX_ALLOW_HTTP_TOKEN")?.Trim() == "1") return null;
        return $"refusing to send the DeskLux API token to {uri.Scheme}://{uri.Host}: use https (for example tailscale serve) " +
               "or a loopback URL, or set DESKLUX_ALLOW_HTTP_TOKEN=1 if the network path is already encrypted";
    }

    internal enum ServerCheck { Ok, Unreachable, Failed }

    /// <summary>Checks that the server at baseUrl holds the API token, without sending the token.</summary>
    internal static async Task<ServerCheck> VerifyLiveServerAsync(HttpClient http, string baseUrl, string token)
    {
        string nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var resp = await http.GetAsync($"{baseUrl.TrimEnd('/')}/{ServerProofRoute}?nonce={nonce}", cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return ServerCheck.Failed;
            var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            string? proof = node?["proof"]?.GetValueKind() == JsonValueKind.String ? node["proof"]!.GetValue<string>() : null;
            string? localIp = node?["local_ip"]?.GetValueKind() == JsonValueKind.String ? node["local_ip"]!.GetValue<string>() : null;
            int? localPort = node?["local_port"]?.GetValueKind() == JsonValueKind.Number && node["local_port"]!.AsValue().TryGetValue(out int lp) ? lp : null;
            if (proof == null || localIp == null || localPort == null) return ServerCheck.Failed;
            return ConstantTimeEquals(proof, ComputeServerProof(token, nonce, localIp, localPort.Value)) &&
                   ProofEndpointMatches(baseUrl, localIp, localPort.Value)
                ? ServerCheck.Ok
                : ServerCheck.Failed;
        }
        catch (HttpRequestException ex) when (ex.InnerException is not System.Security.Authentication.AuthenticationException)
        {
            return ServerCheck.Unreachable;
        }
        catch (OperationCanceledException)
        {
            return ServerCheck.Unreachable;
        }
        catch
        {
            return ServerCheck.Failed;
        }
    }

    // IPAddress.TryParse also accepts shorthand such as "1" or "0x7f.1"; only plain dotted-quad IPv4
    // and IPv6 literals count, matching what browsers send for an IP-literal URL.
    private static bool IsCanonicalIpLiteral(string text, IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ||
        (text.Split('.').Length == 4 && text.Split('.').All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit)));

    // -----------------------------------------------------------------------
    // TCP HTTP & SSE Loop
    // -----------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (!_connectionSlots.Wait(0))
            {
                _ = RejectBusyAsync(client);
                continue;
            }
            var slot = new ConnectionSlot(_connectionSlots);
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client, slot, ct).ConfigureAwait(false); }
                finally { slot.Dispose(); }
            });
        }
    }

    // Listener limits (same values in desklux_mcp.py and DeskLux.app): concurrent connections, live
    // SSE subscribers, time a client gets to send its request, and request header / body sizes.
    internal const int MaxConnections = 32;
    internal const int MaxSseClients = 16;
    internal static TimeSpan RequestReadTimeout { get; set; } = TimeSpan.FromSeconds(10);
    private const int MaxHeaderBytes = 65536;
    private const int MaxRequestBytes = 262144;
    private readonly SemaphoreSlim _connectionSlots = new(MaxConnections, MaxConnections);

    /// <summary>One of the <see cref="MaxConnections"/> connection slots; released once, either when the
    /// request is done or when it turns into a long-lived SSE stream (those are capped separately).</summary>
    private sealed class ConnectionSlot : IDisposable
    {
        private SemaphoreSlim? _slots;
        public ConnectionSlot(SemaphoreSlim slots) => _slots = slots;
        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }

    private static async Task RejectBusyAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await WriteHttpResponseAsync(client.GetStream(), 503, "application/json",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"server_busy\"}"),
                    new Dictionary<string, string> { ["Retry-After"] = "1" }, false, cts.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public void BroadcastSseStatus(bool force = false)
    {
        if (_sseClients.IsEmpty) return;
        // Compare the cheap fingerprint first; serialise only when something changed.
        string fp = $"{_coord.Config.TargetNits:F0}|{_coord.Config.LockToSwiftMax}|{_coord.Config.SyncPeer}|{_coord.Config.FollowLaptopKeys}|{_vm?.SwiftReadout}|{_vm?.RetinaReadout}|{_vm?.LegionReadout}|{_vm?.MacOnline}";
        if (!force && fp == _lastSseFingerprint) return;
        _lastSseFingerprint = fp;
        BroadcastSseEvent("status", BuildSseStatusJson());
    }

    public void BroadcastSseEvent(string eventName, string jsonData)
    {
        if (_sseClients.IsEmpty) return;
        jsonData = ForAgentJson(jsonData, indented: false);
        var payload = Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {jsonData.Replace("\r", "").Replace("\n", " ")}\n\n");
        foreach (var kv in _sseClients)
        {
            long id = kv.Key;
            var (stream, wlock) = kv.Value;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!await wlock.WaitAsync(1500).ConfigureAwait(false)) return;
                }
                catch (ObjectDisposedException)
                {
                    return; // the client already left
                }
                try
                {
                    // A reader that stops reading must not pin this write (and the client) for ever.
                    using var wcts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await stream.WriteAsync(payload, wcts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(wcts.Token).ConfigureAwait(false);
                }
                catch
                {
                    _sseClients.TryRemove(id, out _);
                    try { stream.Close(); } catch { }
                }
                finally
                {
                    try { wlock.Release(); } catch (ObjectDisposedException) { }
                }
            });
        }
    }

    private string BuildSseStatusJson()
    {
        var cfg = _coord.Config;
        var payload = new
        {
            ts_utc = DateTime.UtcNow.ToString("O"),
            platform = "windows",
            version = ServerVersion,
            local_host = _coord.LocalHostName,
            peer_host = _coord.PeerHostName,
            target_nits = cfg.TargetNits,
            effective_max_nits = cfg.EffectiveMaxNits,
            lock_to_swift_max = cfg.LockToSwiftMax,
            follow_laptop_keys = cfg.FollowLaptopKeys,
            sync_peer = cfg.SyncPeer,
            primary_source = cfg.PrimarySource,
            config_valid = DeskLuxConfig.LastLoadStatus.Valid,
            swift = new
            {
                owner = _vm?.SwiftOwner ?? "unknown",
                readout = _vm?.SwiftReadout ?? "",
                hdr = _vm?.SwiftIsHdr ?? false
            },
            legion = new
            {
                wmi_percent = _vm != null ? (int)Math.Round(_vm.LegionWmi) : cfg.NitsToLegionWmi(cfg.TargetNits),
                readout = _vm?.LegionReadout ?? ""
            },
            retina = new
            {
                online = _vm?.MacOnline ?? false,
                nits = _vm?.RetinaNits ?? cfg.NitsToRetinaNits(cfg.TargetNits),
                readout = _vm?.RetinaReadout ?? ""
            },
            agent_safety = new
            {
                mcp_enabled = cfg.AgentMcpEnabled,
                min_nits = cfg.AgentMinNits,
                max_nits = cfg.AgentMaxNits,
                allow_display_power = cfg.AgentAllowDisplayPower,
                allow_lock = cfg.AgentAllowLock,
                allow_force = cfg.AgentAllowForce
            }
        };
        return JsonSerializer.Serialize(payload, CompactJson);
    }

    private static int FindHeaderEnd(byte[] buf, int count)
    {
        for (int i = 0; i <= count - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Content-Length of a request: (length, null) or (0, error code). Several headers must agree, and
    /// the value must be plain digits no larger than <see cref="MaxRequestBytes"/>.
    /// </summary>
    internal static (int Length, int ErrorStatus) ParseContentLength(IEnumerable<string> headerLines)
    {
        string? value = null;
        foreach (string ln in headerLines)
        {
            if (!ln.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) continue;
            string v = ln["content-length:".Length..].Trim();
            if (value != null && v != value) return (0, 400);
            value = v;
        }
        if (value == null) return (0, 0);
        if (value.Length is 0 or > 12 || !value.All(char.IsAsciiDigit)) return (0, 400);
        long len = long.Parse(value, CultureInfo.InvariantCulture);
        return len > MaxRequestBytes ? (0, 413) : ((int)len, 0);
    }

    private static Task WriteErrorAsync(NetworkStream stream, int status, string error, CancellationToken ct) =>
        WriteHttpResponseAsync(stream, status, "application/json",
            Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"{error}\"}}"), null, false, ct);

    private async Task HandleClientAsync(TcpClient client, ConnectionSlot slot, CancellationToken ct)
    {
        using (client)
        {
            // Deadline for receiving the request. Socket ReceiveTimeout does not apply to ReadAsync, so
            // without it an idle connection would hold its task and socket until the app exits.
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(RequestReadTimeout);
            bool requestRead = false;
            NetworkStream? stream = null;
            try
            {
                client.SendTimeout = 15000;
                stream = client.GetStream();

                using var reqMs = new MemoryStream();
                var reqChunk = new byte[8192];
                int headerEnd = -1;
                while (headerEnd < 0)
                {
                    if (reqMs.Length >= MaxHeaderBytes)
                    {
                        await WriteErrorAsync(stream, 431, "headers_too_large", ct).ConfigureAwait(false);
                        return;
                    }
                    int read = await stream.ReadAsync(reqChunk, readCts.Token).ConfigureAwait(false);
                    if (read <= 0) return;
                    reqMs.Write(reqChunk, 0, read);
                    headerEnd = FindHeaderEnd(reqMs.GetBuffer(), (int)reqMs.Length);
                }

                var headerText = Encoding.UTF8.GetString(reqMs.GetBuffer(), 0, headerEnd);
                var lines = headerText.Split("\r\n");
                if (lines.Length == 0) return;
                var firstParts = lines[0].Split(' ');
                if (firstParts.Length < 2) return;

                string method = firstParts[0].ToUpperInvariant();
                string rawPath = firstParts[1];
                int qIdx = rawPath.IndexOf('?');
                string routeKey = (qIdx >= 0 ? rawPath[..qIdx] : rawPath).Trim('/').ToLowerInvariant();
                string queryString = qIdx >= 0 ? rawPath[(qIdx + 1)..] : "";

                bool hasOrigin = false;
                bool authHeaderPresent = false;
                string? token = null;
                var reqHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string ln in lines.Skip(1))
                {
                    if (string.IsNullOrEmpty(ln)) break;
                    int colon = ln.IndexOf(':');
                    if (colon > 0)
                    {
                        string hk = ln[..colon].Trim();
                        string hv = ln[(colon + 1)..].Trim();
                        reqHeaders[hk] = hv;
                    }
                    if (ln.StartsWith("origin:", StringComparison.OrdinalIgnoreCase))
                    {
                        hasOrigin = true;
                    }
                    else if (ln.StartsWith("authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        authHeaderPresent = true;
                        string av = ln["authorization:".Length..].Trim();
                        if (av.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                            token = av["Bearer ".Length..].Trim();
                    }
                    else if (ln.StartsWith("x-desklux-token:", StringComparison.OrdinalIgnoreCase))
                    {
                        authHeaderPresent = true;
                        string tv = ln["x-desklux-token:".Length..].Trim();
                        if (!string.IsNullOrEmpty(tv)) token = tv;
                    }
                }

                // CSRF / DNS-Rebinding Defense: reject browser Origin: headers strictly with 403
                if (hasOrigin)
                {
                    await WriteHttpResponseAsync(
                        stream, 403, "application/json",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}"),
                        null, method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                // Cross-site browser GETs (<img>, no-cors fetch) carry no Origin but do carry Sec-Fetch-Site.
                if (IsBrowserCrossSite(reqHeaders.GetValueOrDefault("Sec-Fetch-Site")))
                {
                    await WriteHttpResponseAsync(
                        stream, 403, "application/json",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"browser_request_forbidden\"}"),
                        null, method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                var cfg = DeskLuxConfig.Load();

                // Answered without the token: it is how a client checks this server before sending it.
                if (routeKey == ServerProofRoute && method is "GET" or "HEAD")
                {
                    var (proofStatus, proofBody) = ServerProofResponse(queryString, cfg, client.Client.LocalEndPoint as IPEndPoint);
                    await WriteHttpResponseAsync(stream, proofStatus, "application/json",
                        JsonSerializer.SerializeToUtf8Bytes(proofBody, CompactJson), null, method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                string source = SourceKey(remoteIp);
                int wait = _authThrottle.RetryAfter(source);
                if (wait > 0)
                {
                    await WriteHttpResponseAsync(
                        stream, 429, "application/json",
                        Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"too_many_auth_failures\",\"retry_after\":{wait}}}"),
                        new Dictionary<string, string> { ["Retry-After"] = wait.ToString(CultureInfo.InvariantCulture) },
                        method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }
                var (allowed, tokenValid, tokenLabel, tokenScopes) = AuthorizeCaller(remoteIp, token, authHeaderPresent, cfg);
                if (tokenValid) _authThrottle.RecordSuccess(source);
                if (!allowed)
                {
                    if (authHeaderPresent) _authThrottle.RecordFailure(source);
                    await WriteHttpResponseAsync(
                        stream, 401, "application/json",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"unauthorized\"}"),
                        new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" },
                        method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                if (!IsHostAllowed(reqHeaders.GetValueOrDefault("Host"), tokenValid))
                {
                    await WriteHttpResponseAsync(
                        stream, 403, "application/json",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"host_not_allowed\"}"),
                        null, method == "HEAD", ct).ConfigureAwait(false);
                    return;
                }

                // The body is read only now, after the caller authenticated on its headers.
                var (contentLength, lengthError) = ParseContentLength(lines.Skip(1));
                if (lengthError != 0)
                {
                    await WriteErrorAsync(stream, lengthError, lengthError == 413 ? "request_too_large" : "invalid_content_length", ct).ConfigureAwait(false);
                    return;
                }
                var reqBody = Array.Empty<byte>();
                if (contentLength > 0)
                {
                    reqBody = new byte[contentLength];
                    int have = Math.Min(contentLength, (int)reqMs.Length - (headerEnd + 4));
                    Array.Copy(reqMs.GetBuffer(), headerEnd + 4, reqBody, 0, have);
                    while (have < contentLength)
                    {
                        int n = await stream.ReadAsync(reqBody.AsMemory(have), readCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        have += n;
                    }
                    if (have < contentLength) reqBody = reqBody[..have];
                }
                requestRead = true;

                // Live Server-Sent Events (SSE)
                if (routeKey == "api/v1/events" && method == "GET")
                {
                    if (!cfg.AgentMcpEnabled)
                    {
                        await WriteHttpResponseAsync(
                            stream, 503, "application/json",
                            Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"agent_mcp_disabled\"}"),
                            null, false, ct).ConfigureAwait(false);
                        return;
                    }
                    // SSE streams are long-lived and capped separately (MaxSseClients).
                    slot.Dispose();
                    await HandleSseClientAsync(stream, ct).ConfigureAwait(false);
                    return;
                }

                (int StatusCode, string ContentType, byte[] Body, Dictionary<string, string>? ExtraHeaders) resp;
                try
                {
                    var caller = new AgentCaller(routeKey == "mcp" ? "http" : "rest", source, tokenLabel, tokenScopes);
                    resp = await HandleHttpAsync(method, routeKey, queryString, reqBody, reqHeaders, cfg, caller).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Answer instead of dropping the connection (for example a REST tool that throws).
                    Trace.WriteLine($"DeskLux agent server: {method} /{routeKey} failed: {ex}");
                    resp = JsonResp(500, new { ok = false, error = "internal_error", detail = ex.GetType().Name });
                }

                await WriteHttpResponseAsync(stream, resp.StatusCode, resp.ContentType, resp.Body, resp.ExtraHeaders, method == "HEAD", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!requestRead && stream != null && !ct.IsCancellationRequested)
            {
                // The client did not send its request within RequestReadTimeout.
                try
                {
                    using var wcts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await WriteErrorAsync(stream, 408, "request_timeout", wcts.Token).ConfigureAwait(false);
                }
                catch { }
            }
            catch { }
        }
    }

    private async Task HandleSseClientAsync(NetworkStream stream, CancellationToken ct)
    {
        if (_sseClients.Count >= MaxSseClients)
        {
            await WriteHttpResponseAsync(
                stream, 503, "application/json",
                Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"too_many_sse_clients\"}"),
                null, false, ct).ConfigureAwait(false);
            return;
        }

        var hdr = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream; charset=utf-8\r\n" +
            "Cache-Control: no-cache, no-transform\r\n" +
            "Connection: keep-alive\r\n" +
            "X-Accel-Buffering: no\r\n\r\n");
        await stream.WriteAsync(hdr, ct).ConfigureAwait(false);

        string initial = ForAgentJson(BuildSseStatusJson(), indented: false);
        var initBytes = Encoding.UTF8.GetBytes($"event: status\ndata: {initial.Replace("\r", "").Replace("\n", " ")}\n\n");
        await stream.WriteAsync(initBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        long id = Interlocked.Increment(ref _sseIdSeq);
        var wlock = new SemaphoreSlim(1, 1);
        _sseClients[id] = (stream, wlock);
        var ping = Encoding.ASCII.GetBytes(": ping\n\n");
        try
        {
            while (!ct.IsCancellationRequested && _sseClients.ContainsKey(id))
            {
                await Task.Delay(20000, ct).ConfigureAwait(false);
                if (!await wlock.WaitAsync(2000, ct).ConfigureAwait(false)) break;
                try
                {
                    await stream.WriteAsync(ping, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    wlock.Release();
                }
            }
        }
        catch { }
        finally
        {
            _sseClients.TryRemove(id, out _);
            wlock.Dispose();
        }
    }

    private static string StatusReason(int code) => code switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        413 => "Content Too Large",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "OK"
    };

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string contentType,
        byte[] body,
        Dictionary<string, string>? extraHeaders,
        bool headOnly,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {StatusReason(statusCode)}\r\n");
        if (!string.IsNullOrEmpty(contentType))
            sb.Append($"Content-Type: {contentType}; charset=utf-8\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        if (extraHeaders != null)
        {
            foreach (var kv in extraHeaders)
                sb.Append($"{kv.Key}: {kv.Value}\r\n");
        }
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");

        var hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
        if (!headOnly && body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------
    // HTTP Router (MCP + REST v1 + OpenAPI 3.1 + Agent Manifest)
    // -----------------------------------------------------------------------

    public async Task<(int StatusCode, string ContentType, byte[] Body, Dictionary<string, string>? ExtraHeaders)> HandleHttpAsync(
        string method,
        string routeKey,
        string queryString,
        byte[] body,
        Dictionary<string, string> headers,
        DeskLuxConfig? loadedCfg = null,
        AgentCaller? caller = null)
    {
        var cfg = loadedCfg ?? DeskLuxConfig.Load();

        if (routeKey == ".well-known/agent.json")
        {
            if (method is not ("GET" or "HEAD")) return JsonResp(405, new { ok = false, error = "method_not_allowed" });
            return JsonResp(200, BuildAgentManifest(cfg));
        }

        if (routeKey == "openapi.json")
        {
            if (method is not ("GET" or "HEAD")) return JsonResp(405, new { ok = false, error = "method_not_allowed" });
            return JsonResp(200, BuildOpenApiSchema());
        }

        if (AgentDisabledPayload(cfg) is { } disabledPayload)
            return JsonResp(503, disabledPayload);

        if (routeKey == "mcp")
        {
            var extra = new Dictionary<string, string> { ["Mcp-Session-Id"] = _sessionId };
            if (method == "DELETE")
                return (204, "", Array.Empty<byte>(), extra);
            if (method == "GET")
            {
                return (200, "application/json", JsonSerializer.SerializeToUtf8Bytes(new
                {
                    name = "desklux",
                    version = ServerVersion,
                    platform = "windows",
                    transport = "streamable-http",
                    endpoint = $"http://127.0.0.1:{Port}/mcp",
                    events_sse = $"http://127.0.0.1:{Port}/api/v1/events",
                    openapi = $"http://127.0.0.1:{Port}/openapi.json",
                    agent_manifest = $"http://127.0.0.1:{Port}/.well-known/agent.json",
                    agent_min_nits = cfg.AgentMinNits,
                    agent_max_nits = cfg.AgentMaxNits
                }, CompactJson), extra);
            }
            if (method != "POST")
                return (405, "application/json", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"method_not_allowed\"}"), extra);

            return await HandleMcpRpcHttpAsync(body, extra, caller).ConfigureAwait(false);
        }

        // REST API v1 GET routes
        if (method is ("GET" or "HEAD"))
        {
            if (routeKey == "api/v1/status")
            {
                var data = await BuildUnifiedStatusAsync(refreshLive: true, includePeer: true).ConfigureAwait(false);
                return JsonResp(200, ForAgent(data));
            }
            if (routeKey == "api/v1/displays")
            {
                var data = await BuildDisplaysSnapshotAsync(includePeer: true).ConfigureAwait(false);
                return JsonResp(200, ForAgent(data));
            }
            if (routeKey == "api/v1/calibration")
            {
                return JsonResp(200, ForAgent(BuildCalibrationSnapshot()));
            }
            if (routeKey == "api/v1/config")
            {
                return JsonResp(200, ForAgent(BuildSanitizedConfigNode()));
            }
            if (routeKey == "api/v1/diagnostics")
            {
                var (_, diag) = await ExecuteToolAsync("desklux_diagnostics", new JsonObject { ["check_peer"] = true }, caller).ConfigureAwait(false);
                return JsonResp(200, diag);
            }
        }

        // REST API v1 POST routes
        if (method == "POST")
        {
            string? mappedTool = routeKey switch
            {
                "api/v1/brightness" => "desklux_brightness",
                "api/v1/preset" => "desklux_preset",
                "api/v1/power" => "desklux_display_power",
                "api/v1/calibration" => "desklux_calibration",
                "api/v1/peers" => "desklux_peers",
                "api/v1/sync" => "desklux_sync",
                "api/v1/schedule" => "desklux_schedule",
                "api/v1/config" => "desklux_config",
                "api/v1/diagnostics" => "desklux_diagnostics",
                _ when routeKey.StartsWith("api/v1/tool/", StringComparison.Ordinal) => routeKey["api/v1/tool/".Length..],
                _ => null
            };

            if (mappedTool != null)
            {
                JsonObject args;
                try
                {
                    args = body.Length > 0
                        ? (JsonNode.Parse(body)?.AsObject() ?? new JsonObject())
                        : new JsonObject();
                }
                catch (Exception ex)
                {
                    return JsonResp(400, new { ok = false, error = "invalid_json", detail = ex.Message });
                }

                var (ok, result) = await ExecuteToolAsync(mappedTool, args, caller).ConfigureAwait(false);
                return JsonResp(ok ? 200 : 400, result);
            }
        }

        return JsonResp(404, new { ok = false, error = "not_found", path = "/" + routeKey });
    }

    // -----------------------------------------------------------------------
    // MCP JSON-RPC 2.0 Processor
    // -----------------------------------------------------------------------

    private async Task<(int, string, byte[], Dictionary<string, string>?)> HandleMcpRpcHttpAsync(byte[] body, Dictionary<string, string> extra, AgentCaller? caller)
    {
        if (body.Length == 0)
            return (400, "application/json", JsonRpcErrorBytes(null, -32700, "Empty JSON-RPC payload"), extra);

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (Exception ex)
        {
            return (400, "application/json", JsonRpcErrorBytes(null, -32700, $"Parse error: {ex.Message}"), extra);
        }

        if (parsed is not JsonObject req)
            return (400, "application/json", JsonRpcErrorBytes(null, -32600, "Invalid JSON-RPC request object"), extra);

        var resp = await ProcessJsonRpcAsync(req, caller).ConfigureAwait(false);
        if (resp == null)
            return (202, "", Array.Empty<byte>(), extra);

        return (200, "application/json", Encoding.UTF8.GetBytes(resp.ToJsonString(CompactJson)), extra);
    }

    public async Task<JsonObject?> ProcessJsonRpcAsync(JsonObject req, AgentCaller? caller = null)
    {
        string method = req["method"]?.GetValue<string>() ?? "";
        bool hasId = req.ContainsKey("id");
        JsonNode? idNode = hasId ? req["id"]?.DeepClone() : null;
        var paramObj = req["params"] as JsonObject ?? new JsonObject();

        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    string reqVer = paramObj["protocolVersion"]?.GetValue<string>() ?? "2025-11-25";
                    string negotiated = SupportedProtocols.Contains(reqVer) ? reqVer : "2025-11-25";
                    return JsonRpcResult(idNode, new JsonObject
                    {
                        ["protocolVersion"] = negotiated,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false },
                            ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                            ["prompts"] = new JsonObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "desklux",
                            ["title"] = "DeskLux 3-Display Nits Brightness & Power Suite",
                            ["version"] = ServerVersion
                        },
                        ["instructions"] =
                            "Controls synchronized nits-calibrated brightness, calibration curves, lighting presets, schedules, " +
                            "peer workstation sync, and keep-awake display power across Windows (Win32 CCD HDR SDRWhiteLevel, DDC/CI, WMI) " +
                            "and macOS (BetterDisplay loopback TCP). Call desklux_status first when current display luminance is unknown, " +
                            "and respect configured agent_min_nits / agent_max_nits safety guardrails unless the user explicitly asks to override."
                    });
                }

                case "ping":
                    return JsonRpcResult(idNode, new JsonObject());

                case "tools/list":
                    return JsonRpcResult(idNode, new JsonObject { ["tools"] = BuildToolsList() });

                case "tools/call":
                {
                    string toolName = paramObj["name"]?.GetValue<string>() ?? "";
                    var args = paramObj["arguments"] as JsonObject ?? new JsonObject();
                    var (ok, payload) = await ExecuteToolAsync(toolName, args, caller).ConfigureAwait(false);
                    var payloadNode = JsonSerializer.SerializeToNode(payload, CompactJson);
                    string textJson = payloadNode?.ToJsonString(PrettyJson) ?? "{}";
                    return JsonRpcResult(idNode, new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = textJson }
                        },
                        ["structuredContent"] = payloadNode,
                        ["isError"] = !ok
                    });
                }

                case "resources/list":
                    return JsonRpcResult(idNode, new JsonObject { ["resources"] = BuildResourcesList() });

                case "resources/read":
                {
                    string uri = paramObj["uri"]?.GetValue<string>() ?? "";
                    if (AgentDisabledPayload(DeskLuxConfig.Load()) != null)
                        return JsonRpcError(idNode, -32000, "agent_mcp_disabled");
                    string? content = await ReadResourceAsync(uri).ConfigureAwait(false);
                    if (content == null)
                        return JsonRpcError(idNode, -32602, $"Unknown resource URI: {uri}");
                    return JsonRpcResult(idNode, new JsonObject
                    {
                        ["contents"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["uri"] = uri,
                                ["mimeType"] = "application/json",
                                ["text"] = content
                            }
                        }
                    });
                }

                case "prompts/list":
                    return JsonRpcResult(idNode, new JsonObject { ["prompts"] = BuildPromptsList() });

                case "prompts/get":
                {
                    string pname = paramObj["name"]?.GetValue<string>() ?? "";
                    var pargs = paramObj["arguments"] as JsonObject ?? new JsonObject();
                    var promptRes = GetPrompt(pname, pargs);
                    if (promptRes == null)
                        return JsonRpcError(idNode, -32602, $"Unknown prompt: {pname}");
                    return JsonRpcResult(idNode, promptRes);
                }

                default:
                    return JsonRpcError(idNode, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            return JsonRpcError(idNode, -32603, ex.Message);
        }
    }

    // -----------------------------------------------------------------------
    // 10 Real Read & Write MCP Tool Implementations
    // -----------------------------------------------------------------------

    /// <summary>Error payload when the agentMcpEnabled kill switch is off, otherwise null.</summary>
    private static object? AgentDisabledPayload(DeskLuxConfig cfg)
    {
        if (cfg.AgentMcpEnabled) return null;
        if (cfg.LoadError != null)
        {
            return new
            {
                ok = false,
                error = "agent_mcp_disabled",
                hint = "config.json could not be read, so agent control stays disabled until the file is fixed.",
                config_error = cfg.LoadError
            };
        }
        return new
        {
            ok = false,
            error = "agent_mcp_disabled",
            hint = "Set agentMcpEnabled=true in ~/.config/desk-brightness/config.json to re-enable AI agent MCP/REST control."
        };
    }

    /// <summary>The caller of the tool call running on this async flow (for the confirmation prompt).</summary>
    private static readonly AsyncLocal<(AgentCaller Caller, string Tool, string Action)?> CurrentCall = new();

    /// <summary>
    /// Asks the user to approve a sensitive agent action (set by the tray app). Returns true to allow; the
    /// token is cancelled when the request times out. Null (no window, e.g. --mcp standalone) refuses every
    /// such action while agentConfirmSensitive is on.
    /// </summary>
    public Func<AgentConfirmRequest, CancellationToken, Task<bool>>? ConfirmHandler { get; set; }

    /// <summary>Seconds a confirmation may wait before it counts as denied (tests shorten it).</summary>
    internal TimeSpan ConfirmTimeout { get; set; } = TimeSpan.FromSeconds(AgentAccess.ConfirmTimeoutSeconds);

    private int _confirmPending;

    /// <summary>Raised (on a worker thread) after a mutating tool call was written to the audit log.</summary>
    public event Action<JsonObject>? AgentActivity;

    /// <summary>
    /// Runs one tool call for <paramref name="caller"/> (default: the local stdio client, full rights). Kill
    /// switch, scope check, audit log and confirmation live here so stdio (--mcp), /mcp and REST all honour
    /// them. Calls that only read are not logged.
    /// </summary>
    public async Task<(bool Ok, object Payload)> ExecuteToolAsync(string name, JsonObject args, AgentCaller? caller = null)
    {
        caller ??= AgentCaller.LocalStdio;
        var (action, scope) = AgentAccess.ClassifyToolCall(name, args);
        var result = await ExecuteScopedAsync(name, args, caller, action, scope).ConfigureAwait(false);
        if (scope != "read")
            Audit(caller, name, action, scope, result.Ok, result.Payload);
        return (result.Ok, ForAgent(result.Payload));
    }

    /// <summary>
    /// Agent-facing output: peer URLs, tailnet names and LAN/tailnet IPs are redacted (NetworkRedaction)
    /// unless the user set agentShowNetworkDetails: true. An unreadable config keeps them redacted.
    /// </summary>
    private static object ForAgent(object payload)
    {
        if (DeskLuxConfig.Load().AgentShowNetworkDetails) return payload;
        var node = payload as JsonNode ?? JsonSerializer.SerializeToNode(payload, CompactJson);
        return NetworkRedaction.Redact(node) ?? new JsonObject();
    }

    private static string ForAgentJson(string json, bool indented)
    {
        if (DeskLuxConfig.Load().AgentShowNetworkDetails) return json;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return NetworkRedaction.RedactText(json);
        }
        return NetworkRedaction.Redact(node)?.ToJsonString(indented ? PrettyJson : CompactJson) ?? "{}";
    }

    private void Audit(AgentCaller caller, string name, string action, string scope, bool ok, object payload)
    {
        string? error = null;
        try
        {
            var node = payload as JsonNode ?? JsonSerializer.SerializeToNode(payload, CompactJson);
            if (node is JsonObject obj && obj["error"] is JsonValue ev && ev.TryGetValue<string>(out var es)) error = es;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
        }
        bool denied = error is "insufficient_scope" or "agent_mcp_disabled" || (error?.StartsWith("confirmation_", StringComparison.Ordinal) ?? false);
        var entry = new JsonObject
        {
            ["v"] = AgentAccess.AuditLogVersion,
            ["ts"] = AgentAccess.AuditTimestamp(),
            ["app"] = "windows",
            ["transport"] = caller.Transport,
            ["client"] = caller.Client,
            ["token"] = caller.Label,
            ["tool"] = AgentAccess.AuditText(name),
            ["action"] = AgentAccess.AuditText(action),
            ["scope"] = scope,
            ["outcome"] = ok ? "ok" : denied ? "denied" : "error",
            ["error"] = ok ? null : (error != null ? AgentAccess.AuditText(error) : "failed")
        };
        AgentAccess.AppendAuditEntry(entry);
        string json = entry.ToJsonString(CompactJson);
        BroadcastSseEvent("agent_activity", json);
        try { AgentActivity?.Invoke(entry); } catch (Exception ex) { Trace.WriteLine($"DeskLux agent activity handler failed: {ex.Message}"); }
    }

    /// <summary>
    /// Null when the sensitive action may proceed, else the error payload. Asks the user through
    /// <see cref="ConfirmHandler"/> when agentConfirmSensitive is on; no handler, a refusal, another pending
    /// request or no answer within <see cref="ConfirmTimeout"/> denies.
    /// </summary>
    private async Task<object?> ConfirmSensitiveAsync(string reason, string summary)
    {
        if (!DeskLuxConfig.Load().AgentConfirmSensitive) return null;
        var handler = ConfirmHandler;
        if (handler == null) return AgentAccess.ConfirmationError("confirmation_unavailable", reason);
        var call = CurrentCall.Value ?? (AgentCaller.LocalStdio, "", "");
        var request = new AgentConfirmRequest(reason, summary, call.Tool, call.Action, call.Caller.Transport,
            call.Caller.Client, call.Caller.Label, (int)Math.Ceiling(ConfirmTimeout.TotalSeconds));
        if (Interlocked.CompareExchange(ref _confirmPending, 1, 0) != 0)
            return AgentAccess.ConfirmationError("confirmation_busy", reason);
        try
        {
            // Cancelled only after the timeout has been decided, so a prompt that answers as it closes
            // cannot slip an approval in after the deadline.
            using var cts = new CancellationTokenSource();
            Task<bool> ask;
            try { ask = handler(request, cts.Token); }
            catch (Exception) { return AgentAccess.ConfirmationError("confirmation_denied", reason); }
            var finished = await Task.WhenAny(ask, Task.Delay(ConfirmTimeout)).ConfigureAwait(false);
            if (finished != ask)
            {
                cts.Cancel();
                _ = ask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return AgentAccess.ConfirmationError("confirmation_timeout", reason);
            }
            bool allowed;
            try { allowed = await ask.ConfigureAwait(false); }
            catch (Exception) { allowed = false; }
            return allowed ? null : AgentAccess.ConfirmationError("confirmation_denied", reason);
        }
        finally
        {
            Interlocked.Exchange(ref _confirmPending, 0);
        }
    }

    private async Task<(bool Ok, object Payload)> ExecuteScopedAsync(string name, JsonObject args, AgentCaller caller, string action, string scope)
    {
        // Kill switch lives in the shared dispatcher so stdio (--mcp), /mcp and REST all honour it.
        if (AgentDisabledPayload(DeskLuxConfig.Load()) is { } disabledPayload)
            return (false, disabledPayload);

        if (!AgentAccess.ScopeGranted(caller.Scopes, scope))
        {
            return (false, new
            {
                ok = false,
                error = "insufficient_scope",
                tool = name,
                action,
                required_scope = scope,
                token = caller.Label,
                token_scopes = caller.Scopes.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                hint = "This API token does not allow this action. The user grants scopes in agentTokens in config.json."
            });
        }

        CurrentCall.Value = (caller, name, action);

        if (FirstInvalidNumber(args) is string badField)
        {
            return (false, new
            {
                ok = false,
                error = "invalid_number",
                field = badField,
                hint = "Numeric arguments must be finite JSON numbers, not strings."
            });
        }

        int refusedBefore = DeskLuxConfig.RefusedSaveCount;
        var result = await DispatchToolAsync(name, args).ConfigureAwait(false);
        if (result.Ok && DeskLuxConfig.RefusedSaveCount != refusedBefore)
        {
            // The tool ran, but config.json is unreadable so its changes could not be persisted.
            var status = DeskLuxConfig.LastLoadStatus;
            return (false, new
            {
                ok = false,
                error = "config_unreadable",
                detail = status.Error ?? "config file cannot be read",
                config_path = DeskLuxConfig.ConfigPath,
                corrupt_copy = status.CorruptCopyPath,
                hint = "Fix the JSON in the config file (or restore the .bak / .corrupt-* copy). Settings were not saved."
            });
        }
        return result;
    }

    private async Task<(bool Ok, object Payload)> DispatchToolAsync(string name, JsonObject args)
    {
        switch (name)
        {
            case "desklux_status":
            {
                bool refresh = GetBool(args, "refresh", true);
                bool includePeer = GetBool(args, "include_peer", true);
                var data = await BuildUnifiedStatusAsync(refresh, includePeer).ConfigureAwait(false);
                return (true, data);
            }

            case "desklux_brightness":
                return await ExecuteBrightnessAsync(args).ConfigureAwait(false);

            case "desklux_preset":
                return await ExecutePresetAsync(args).ConfigureAwait(false);

            case "desklux_display_power":
                return await ExecuteDisplayPowerAsync(args).ConfigureAwait(false);

            case "desklux_calibration":
                return await ExecuteCalibrationAsync(args).ConfigureAwait(false);

            case "desklux_peers":
                return await ExecutePeersAsync(args).ConfigureAwait(false);

            case "desklux_sync":
                return await ExecuteSyncAsync(args).ConfigureAwait(false);

            case "desklux_schedule":
                return await ExecuteScheduleAsync(args).ConfigureAwait(false);

            case "desklux_config":
                return ExecuteConfig(args);

            case "desklux_diagnostics":
                return await ExecuteDiagnosticsAsync(args).ConfigureAwait(false);

            default:
                return (false, new { ok = false, error = "unknown_tool", tool = name });
        }
    }

    internal const string GuardrailBoundsHint =
        "Stay within agent_min_nits..agent_max_nits. Only the user can widen these bounds or allow force=true " +
        "(agentAllowForce), by editing config.json; desklux_config cannot change them.";

    private (bool Allowed, object? ErrorPayload) CheckNitsSafety(double requestedNits, bool force)
    {
        var cfg = _coord.Config;
        // force bypasses the bounds only when the user opted in by hand (agentAllowForce in config.json);
        // desklux_config cannot change that key or the bounds themselves.
        if (force && cfg.AgentAllowForce) return (true, null);
        if (!double.IsFinite(requestedNits) || requestedNits < cfg.AgentMinNits || requestedNits > cfg.AgentMaxNits)
        {
            return (false, new
            {
                ok = false,
                error = "nits_out_of_agent_bounds",
                requested_nits = requestedNits,
                agent_min_nits = cfg.AgentMinNits,
                agent_max_nits = cfg.AgentMaxNits,
                force_ignored = force,
                hint = GuardrailBoundsHint
            });
        }
        return (true, null);
    }

    internal const double AgentCurveMaxDeviation = 25.0;
    internal const string CurveChangeHint =
        "Agents may adjust calibration curves in small steps only. Larger changes must be made by the user in the DeskLux app or in config.json.";

    /// <summary>
    /// Error payload when an agent-submitted calibration curve is unsafe, otherwise null. Raw values must not
    /// decrease as nits increase; unless agentAllowForce is set, every point stays within
    /// <see cref="AgentCurveMaxDeviation"/> raw points of the stored curve and the raw output at agentMaxNits
    /// stays within that distance of the factory curve, so a curve rewrite cannot lift the nits ceiling.
    /// </summary>
    internal static object? ValidateAgentCurve(List<double[]> next, List<double[]> stored, List<double[]> factory, double maxNits, bool allowForce)
    {
        var pts = next.Where(p => p is { Length: >= 2 }).OrderBy(p => p[0]).ToList();
        for (int i = 1; i < pts.Count; i++)
        {
            if (pts[i][1] < pts[i - 1][1])
                return new { ok = false, error = "curve_not_monotonic", nits = pts[i][0], hint = "Raw values must not decrease as nits increase." };
        }
        if (allowForce) return null;
        foreach (var p in pts)
        {
            double reference = DeskLuxConfig.InterpolateForward(stored, p[0]);
            if (Math.Abs(p[1] - reference) > AgentCurveMaxDeviation)
            {
                return new
                {
                    ok = false,
                    error = "curve_deviation_too_large",
                    nits = p[0],
                    raw = p[1],
                    stored_raw = Math.Round(reference, 1),
                    max_deviation = AgentCurveMaxDeviation,
                    hint = CurveChangeHint
                };
            }
        }
        double ceiling = Math.Min(100.0, DeskLuxConfig.InterpolateForward(factory, maxNits) + AgentCurveMaxDeviation);
        double atMax = DeskLuxConfig.InterpolateForward(pts, maxNits);
        if (atMax > ceiling + 1e-9)
        {
            return new
            {
                ok = false,
                error = "curve_exceeds_raw_ceiling",
                agent_max_nits = maxNits,
                raw_at_max_nits = Math.Round(atMax, 1),
                raw_ceiling = Math.Round(ceiling, 1),
                hint = CurveChangeHint
            };
        }
        return null;
    }

    private string? NormalizeDisplayTarget(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToLowerInvariant();
        if (s is "all" or "*") return null;
        if (s is "swift" or "pg32ucdp" or "asus" or "external") return "swift";
        if (s is "legion" or "laptop" or "internal" or "wmi") return "legion";
        if (s is "retina" or "mac" or "xdr" or "macbook") return "retina";
        return s;
    }

    private void NotifyStateMutated()
    {
        CliRunner.SignalTrayRefresh();
        _onStateChanged?.Invoke();
        BroadcastSseStatus(force: true);
    }

    private async Task<(bool, object)> ExecuteBrightnessAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "get").Trim().ToLowerInvariant();
        string rawTarget = (GetString(args, "target") ?? "all").Trim().ToLowerInvariant();
        bool includePeer = GetBool(args, "include_peer", true);
        bool showOsd = GetBool(args, "show_osd", false);
        bool force = GetBool(args, "force", false);

        if (rawTarget == "local") includePeer = false;
        string? onlyDisplay = rawTarget is "all" or "local" or "peer" ? null : NormalizeDisplayTarget(rawTarget);
        if (rawTarget == "peer") onlyDisplay = "retina";

        if (action == "get")
        {
            var st = await BuildUnifiedStatusAsync(refreshLive: true, includePeer: includePeer).ConfigureAwait(false);
            return (true, st);
        }

        if (action == "match_all")
        {
            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
            var (ok, src, res, err) = await _coord.SyncFromLocalAsync(includePeer: includePeer, showMacOsd: showOsd).ConfigureAwait(false);
            if (!ok || res == null)
                return (false, new { ok = false, error = err ?? "match_failed" });
            NotifyStateMutated();
            return (true, new { ok = true, action = "match_all", source = src, result = res });
        }

        if (action == "set_nits")
        {
            double? nits = GetDouble(args, "nits");
            if (!nits.HasValue)
                return (false, new { ok = false, error = "missing_nits" });
            var (allowed, errPayload) = CheckNitsSafety(nits.Value, force);
            if (!allowed) return (false, errPayload!);

            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
            var res = await _coord.ApplyTargetNitsAsync(
                nits.Value,
                includePeer: includePeer,
                showMacOsd: showOsd,
                onlyDisplay: onlyDisplay,
                saveConfig: onlyDisplay == null,
                rawMode: false).ConfigureAwait(false);
            NotifyStateMutated();
            return (true, new { ok = true, action = "set_nits", target = rawTarget, result = res });
        }

        if (action == "set_percent")
        {
            double? pct = GetDouble(args, "percent");
            if (!pct.HasValue)
                return (false, new { ok = false, error = "missing_percent" });
            double clampedPct = Math.Clamp(pct.Value, 0.0, 100.0);

            if (onlyDisplay == null)
            {
                double mappedNits = Math.Round(15.0 + (clampedPct / 100.0) * (_coord.Config.EffectiveMaxNits - 15.0));
                var (allowed, errPayload) = CheckNitsSafety(mappedNits, force);
                if (!allowed) return (false, errPayload!);

                WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
                var res = await _coord.ApplyTargetNitsAsync(
                    mappedNits, includePeer: includePeer, showMacOsd: showOsd, onlyDisplay: null, saveConfig: true, rawMode: false).ConfigureAwait(false);
                NotifyStateMutated();
                return (true, new { ok = true, action = "set_percent", percent = clampedPct, mapped_nits = mappedNits, result = res });
            }
            else
            {
                double estNits = onlyDisplay switch
                {
                    "legion" => _coord.Config.LegionWmiToNits((int)Math.Round(clampedPct)),
                    "swift" => _coord.Config.SwiftSdrPercentToNits(clampedPct),
                    "retina" => Math.Round(_coord.Config.Displays.Retina.MinNits + (clampedPct / 100.0) * (_coord.Config.Displays.Retina.MaxNits - _coord.Config.Displays.Retina.MinNits)),
                    _ => clampedPct
                };
                var (allowed, errPayload) = CheckNitsSafety(estNits, force);
                if (!allowed) return (false, errPayload!);

                double rawVal = onlyDisplay == "retina" ? estNits : clampedPct;
                WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
                var res = await _coord.ApplyTargetNitsAsync(
                    rawVal, includePeer: includePeer, showMacOsd: showOsd, onlyDisplay: onlyDisplay, saveConfig: false, rawMode: true).ConfigureAwait(false);
                NotifyStateMutated();
                return (true, new { ok = true, action = "set_percent", target = onlyDisplay, percent = clampedPct, estimated_nits = estNits, result = res });
            }
        }

        if (action == "step")
        {
            double? nitsDelta = GetDouble(args, "nits_delta");
            int stepDelta = GetInt(args, "delta") ?? 1;
            double nextNits = nitsDelta.HasValue
                ? _coord.Config.ClampTargetNits(_coord.Config.TargetNits + nitsDelta.Value)
                : _coord.Config.StepNits(_coord.Config.TargetNits, stepDelta);

            var (allowed, errPayload) = CheckNitsSafety(nextNits, force);
            if (!allowed) return (false, errPayload!);

            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
            var res = await _coord.ApplyTargetNitsAsync(
                nextNits, includePeer: includePeer, showMacOsd: showOsd, onlyDisplay: onlyDisplay, saveConfig: onlyDisplay == null).ConfigureAwait(false);
            NotifyStateMutated();
            return (true, new { ok = true, action = "step", next_nits = nextNits, result = res });
        }

        if (action == "ramp")
        {
            double? targetNits = GetDouble(args, "nits");
            double? targetPct = GetDouble(args, "percent");
            if (!targetNits.HasValue && targetPct.HasValue)
                targetNits = Math.Round(15.0 + (Math.Clamp(targetPct.Value, 0, 100) / 100.0) * (_coord.Config.EffectiveMaxNits - 15.0));
            if (!targetNits.HasValue)
                return (false, new { ok = false, error = "missing_nits_or_percent" });

            double clampedTarget = _coord.Config.ClampTargetNits(targetNits.Value);
            var (allowed, errPayload) = CheckNitsSafety(clampedTarget, force);
            if (!allowed) return (false, errPayload!);

            int durationMs = Math.Clamp(GetInt(args, "duration_ms") ?? 600, 100, 5000);
            int steps = Math.Clamp(GetInt(args, "steps") ?? 6, 2, 20);
            double startNits = _coord.Config.TargetNits;
            int delayPerStep = Math.Max(20, durationMs / steps);

            ApplyResult? lastRes = null;
            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(durationMs + 1500);
            for (int i = 1; i <= steps; i++)
            {
                double frac = (double)i / steps;
                double cur = Math.Round(startNits + (clampedTarget - startNits) * frac);
                bool isLast = i == steps;
                lastRes = await _coord.ApplyTargetNitsAsync(
                    cur,
                    includePeer: includePeer && isLast,
                    showMacOsd: showOsd && isLast,
                    onlyDisplay: onlyDisplay,
                    saveConfig: isLast && onlyDisplay == null).ConfigureAwait(false);
                if (!isLast) await Task.Delay(delayPerStep).ConfigureAwait(false);
            }
            NotifyStateMutated();
            return (true, new { ok = true, action = "ramp", from_nits = startNits, to_nits = clampedTarget, steps, duration_ms = durationMs, result = lastRes });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecutePresetAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "apply").Trim().ToLowerInvariant();
        string presetName = (GetString(args, "preset") ?? "").Trim().ToLowerInvariant();
        bool includePeer = GetBool(args, "include_peer", true);
        bool showOsd = GetBool(args, "show_osd", true);
        bool force = GetBool(args, "force", false);

        if (action == "list")
        {
            return (true, new
            {
                ok = true,
                presets = _coord.Config.GetAllPresets(),
                configured_presets = _coord.Config.Presets,
                built_in_presets = DeskLuxConfig.BuiltInLightingPresets,
                current_target_nits = _coord.Config.TargetNits
            });
        }

        if (action == "save")
        {
            if (string.IsNullOrWhiteSpace(presetName))
                return (false, new { ok = false, error = "missing_preset_name" });
            if (!IsSafeName(presetName))
                return (false, InvalidName("preset"));
            double? nits = GetDouble(args, "nits");
            if (!nits.HasValue)
                return (false, new { ok = false, error = "missing_nits" });
            double clean = Math.Clamp(Math.Round(nits.Value), 15.0, 500.0);
            _coord.Config.Presets[presetName] = clean;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action = "save", preset = presetName, nits = clean, presets = _coord.Config.GetAllPresets() });
        }

        if (action == "delete")
        {
            if (string.IsNullOrWhiteSpace(presetName))
                return (false, new { ok = false, error = "missing_preset_name" });
            bool removed = _coord.Config.Presets.Remove(presetName);
            if (removed)
            {
                _coord.Config.Save();
                NotifyStateMutated();
            }
            return (removed, new { ok = removed, action = "delete", preset = presetName });
        }

        // Default: apply
        double targetNits;
        if (presetName == "custom")
        {
            double? customNits = GetDouble(args, "nits");
            if (!customNits.HasValue)
                return (false, new { ok = false, error = "missing_nits_for_custom_preset" });
            targetNits = Math.Clamp(Math.Round(customNits.Value), 15.0, 500.0);
        }
        else if (!_coord.Config.TryGetPreset(presetName, out targetNits))
        {
            return (false, new
            {
                ok = false,
                error = "unknown_preset",
                preset = presetName,
                available = _coord.Config.GetAllPresets().Keys.OrderBy(k => k).ToArray()
            });
        }

        var (allowed, errPayload) = CheckNitsSafety(targetNits, force);
        if (!allowed) return (false, errPayload!);

        if (GetNullableBool(args, "lock_to_swift_max") is bool lockVal)
        {
            _coord.Config.LockToSwiftMax = lockVal;
            _coord.Config.Save();
        }

        WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
        var res = await _coord.ApplyTargetNitsAsync(
            targetNits, includePeer: includePeer, showMacOsd: showOsd, onlyDisplay: null, saveConfig: true).ConfigureAwait(false);
        NotifyStateMutated();
        return (true, new { ok = true, action = "apply", preset = presetName, target_nits = res.TargetNits, result = res });
    }

    private async Task<(bool, object)> ExecuteDisplayPowerAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "status").Trim().ToLowerInvariant();
        string scope = (GetString(args, "scope") ?? "all").Trim().ToLowerInvariant();
        bool dryRun = GetBool(args, "dry_run", false);
        bool lockWs = GetBool(args, "lock", false);
        int delayMs = Math.Clamp(GetInt(args, "delay_ms") ?? 220, 0, 10000);

        if (action == "status")
        {
            var (ok, raw) = await _coord.GetDisplayPowerStatusAsync().ConfigureAwait(false);
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(raw); } catch { }
            return (true, new
            {
                ok = true,
                helper_ok = ok,
                local_power = parsed ?? (object)raw,
                agent_allow_display_power = _coord.Config.AgentAllowDisplayPower,
                agent_allow_lock = _coord.Config.AgentAllowLock
            });
        }

        // The gates apply to dry runs too, so a dry run never reaches desk-off or the peer past a closed gate.
        if (!_coord.Config.AgentAllowDisplayPower)
        {
            return (false, new
            {
                ok = false,
                error = "display_power_disabled_by_config",
                hint = "Set agentAllowDisplayPower=true in ~/.config/desk-brightness/config.json to allow AI agents to sleep/wake displays."
            });
        }

        if (lockWs && !_coord.Config.AgentAllowLock)
        {
            return (false, new
            {
                ok = false,
                error = "workstation_lock_disabled_by_config",
                hint = "Set agentAllowLock=true in ~/.config/desk-brightness/config.json to allow AI agents to lock the workstation."
            });
        }

        if (action == "displays_wake")
        {
            var (ok, detail, raw) = await _coord.WakeAllDisplaysAsync(includePeer: scope != "local", scope: scope).ConfigureAwait(false);
            NotifyStateMutated();
            return (ok, new { ok, action, scope, detail, raw_json = raw });
        }

        if (action is "displays_off_awake" or "desk_off")
        {
            if (lockWs && scope == "peer")
            {
                // Only this Windows host can lock; the macOS peer cannot, so a peer-only lock would lock
                // nothing. Refused before the dry-run path so a dry run reports what the real call would.
                return (false, new
                {
                    ok = false,
                    action,
                    scope,
                    error = DeskLuxCoordinator.PeerLockUnsupported,
                    hint = "The macOS peer cannot be locked. Call again without lock, or use scope local/all to lock this Windows workstation."
                });
            }
            if (lockWs && !dryRun && await ConfirmSensitiveAsync("lock", "Turn off the displays and lock this workstation").ConfigureAwait(false) is { } refused)
                return (false, refused);
            bool keepAwake = action == "displays_off_awake" || GetBool(args, "keep_awake", false);
            bool muteSonos = GetBool(args, "mute_sonos", action == "desk_off");
            var res = await _coord.TurnOffDisplaysAsync(
                scope: scope,
                keepAwake: keepAwake,
                muteSonos: muteSonos,
                lockWorkstation: lockWs,
                delayMs: delayMs,
                dryRun: dryRun).ConfigureAwait(false);
            if (!dryRun) NotifyStateMutated();
            return (res.Ok, res);
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecuteCalibrationAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "get").Trim().ToLowerInvariant();
        string display = (GetString(args, "display") ?? "all").Trim().ToLowerInvariant();
        bool pushToPeer = GetBool(args, "push_to_peer", false);

        if (action == "get")
        {
            return (true, BuildCalibrationSnapshot());
        }

        if (action == "reset")
        {
            if (pushToPeer)
            {
                if (await ConfirmSensitiveAsync("config_push", $"Reset calibration and push this machine's settings to peer '{_coord.PeerHostName}'").ConfigureAwait(false) is { } refusedReset)
                    return (false, refusedReset);
                _coord.ReloadConfig();
            }
            var fresh = new DeskLuxConfig();
            if (display is "all" or "swift") _coord.Config.Displays.Swift = fresh.Displays.Swift;
            if (display is "all" or "legion") _coord.Config.Displays.Legion = fresh.Displays.Legion;
            if (display is "all" or "retina") _coord.Config.Displays.Retina = fresh.Displays.Retina;
            _coord.Config.Save();
            NotifyStateMutated();

            string peerNote = "not requested";
            if (pushToPeer)
            {
                var (ok, detail) = await _coord.MacBridge.PushConfigToMacAsync(_coord.Config).ConfigureAwait(false);
                peerNote = ok ? detail : $"skipped ({detail})";
            }
            return (true, new { ok = true, action = "reset", display, peer_sync = peerNote, calibration = BuildCalibrationSnapshot() });
        }

        if (action == "upsert_anchor")
        {
            double refNits = GetDouble(args, "reference_nits") ?? _coord.Config.TargetNits;
            if (GetDouble(args, "reference_nits").HasValue)
            {
                // The anchor is stored as TargetNits, which trigger_sync applies later, so it must be within the agent bounds.
                var (refAllowed, refErr) = CheckNitsSafety(refNits, GetBool(args, "force", false));
                if (!refAllowed) return (false, refErr!);
            }
            int? legWmi = GetInt(args, "legion_wmi");
            int? swSdr = GetInt(args, "swift_sdr_percent");
            double? retNits = GetDouble(args, "retina_measured_nits");
            double? rawVal = GetDouble(args, "raw_value");
            if (rawVal.HasValue)
            {
                if (display == "legion" && !legWmi.HasValue) legWmi = (int)Math.Round(rawVal.Value);
                if (display == "swift" && !swSdr.HasValue) swSdr = (int)Math.Round(rawVal.Value);
                if (display == "retina" && !retNits.HasValue) retNits = rawVal.Value;
            }
            // Check the curves the coordinator would store (same rounding, trim and merge rules) before saving anything.
            var factory = new DeskLuxConfig();
            double anchorNits = Math.Clamp(Math.Round(refNits), 15, 500);
            if (legWmi.HasValue)
            {
                var leg = _coord.Config.Displays.Legion;
                var nextCurve = leg.WmiCurve.Select(p => (double[])p.Clone()).ToList();
                DeskLuxConfig.UpsertCurvePoint(nextCurve, anchorNits, Math.Clamp(legWmi.Value - leg.TrimOffset, 0, 100));
                if (ValidateAgentCurve(nextCurve, leg.WmiCurve, factory.Displays.Legion.WmiCurve, _coord.Config.AgentMaxNits, _coord.Config.AgentAllowForce) is { } bad)
                    return (false, bad);
            }
            if (swSdr.HasValue)
            {
                var sw = _coord.Config.Displays.Swift;
                var nextCurve = sw.SdrCurve.Select(p => (double[])p.Clone()).ToList();
                DeskLuxConfig.UpsertCurvePoint(nextCurve, anchorNits, Math.Clamp(swSdr.Value, 0, 100));
                if (ValidateAgentCurve(nextCurve, sw.SdrCurve, factory.Displays.Swift.SdrCurve, _coord.Config.AgentMaxNits, _coord.Config.AgentAllowForce) is { } bad)
                    return (false, bad);
            }
            // push_to_peer pushes the calibration to the peer, the same as desklux_sync push_config.
            if (pushToPeer && await ConfirmSensitiveAsync("config_push", $"Save a calibration anchor and push this machine's settings to peer '{_coord.PeerHostName}'").ConfigureAwait(false) is { } refusedAnchor)
                return (false, refusedAnchor);
            var (ok, msg) = await _coord.SaveCalibrationPointAsync(refNits, legWmi, retNits, swSdr, pushToMac: pushToPeer).ConfigureAwait(false);
            NotifyStateMutated();
            return (ok, new { ok, action = "upsert_anchor", reference_nits = refNits, message = msg, calibration = BuildCalibrationSnapshot() });
        }

        if (action == "set_curve")
        {
            if (args["curve"] is not JsonArray curveArr || curveArr.Count < 2)
                return (false, new { ok = false, error = "invalid_curve", hint = "Provide curve as an array of at least 2 [nits, raw] numeric pairs." });

            var parsedCurve = new List<double[]>();
            foreach (var item in curveArr)
            {
                if (item is JsonArray pair && pair.Count >= 2 &&
                    TryFiniteNumber(pair[0], out double x) &&
                    TryFiniteNumber(pair[1], out double y))
                {
                    parsedCurve.Add(new[] { Math.Clamp(Math.Round(x, 1), 15.0, 500.0), Math.Clamp(Math.Round(y, 1), 0.0, 100.0) });
                }
            }
            if (parsedCurve.Count < 2)
                return (false, new { ok = false, error = "invalid_curve_points" });
            parsedCurve.Sort((a, b) => a[0].CompareTo(b[0]));

            if (display is not ("swift" or "legion"))
                return (false, new { ok = false, error = "curve_only_supported_for_swift_or_legion" });
            var factory = new DeskLuxConfig();
            var storedCurve = display == "swift" ? _coord.Config.Displays.Swift.SdrCurve : _coord.Config.Displays.Legion.WmiCurve;
            var factoryCurve = display == "swift" ? factory.Displays.Swift.SdrCurve : factory.Displays.Legion.WmiCurve;
            if (ValidateAgentCurve(parsedCurve, storedCurve, factoryCurve, _coord.Config.AgentMaxNits, _coord.Config.AgentAllowForce) is { } badCurve)
                return (false, badCurve);

            if (display == "swift") _coord.Config.Displays.Swift.SdrCurve = parsedCurve;
            else _coord.Config.Displays.Legion.WmiCurve = parsedCurve;

            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action = "set_curve", display, points = parsedCurve.Count, calibration = BuildCalibrationSnapshot() });
        }

        if (action == "set_trim")
        {
            if (GetDouble(args, "nits_scale") is double sc)
            {
                double cleanScale = Math.Clamp(Math.Round(sc, 3), 0.60, 1.60);
                if (display == "swift") _coord.Config.Displays.Swift.HdrNitsScale = cleanScale;
                else _coord.Config.Displays.Retina.NitsScale = cleanScale;
            }
            if (GetDouble(args, "nits_offset") is double off)
            {
                double cleanOff = Math.Clamp(Math.Round(off, 1), -100.0, 100.0);
                if (display == "swift") _coord.Config.Displays.Swift.HdrNitsOffset = cleanOff;
                else _coord.Config.Displays.Retina.NitsOffset = cleanOff;
            }
            if (GetInt(args, "trim_offset") is int tr)
            {
                _coord.Config.Displays.Legion.TrimOffset = Math.Clamp(tr, -15, 15);
            }
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action = "set_trim", display, calibration = BuildCalibrationSnapshot() });
        }

        if (action == "push_to_peer")
        {
            if (await ConfirmSensitiveAsync("config_push", $"Push this machine's settings to peer '{_coord.PeerHostName}'").ConfigureAwait(false) is { } refused)
                return (false, refused);
            _coord.ReloadConfig();
            var (ok, detail) = await _coord.MacBridge.PushConfigToMacAsync(_coord.Config).ConfigureAwait(false);
            return (ok, new { ok, action = "push_to_peer", detail });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecutePeersAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "list").Trim().ToLowerInvariant();

        if (action == "list")
        {
            var (activeName, activeUrl) = _coord.Config.ResolveMacPeerEndpoint();
            return (true, new
            {
                ok = true,
                local_host = _coord.LocalHostName,
                active_peer = new { name = activeName, url = activeUrl ?? "", configured = _coord.MacBridge.IsConfigured, mesh_token_trusted = MeshTokenGuard.IsTrusted(activeUrl) },
                configured_peers = _coord.Config.Peers
            });
        }

        if (action == "ping")
        {
            // Only configured peers whose origin is trusted outside this API are contacted, and the
            // answer is reachability plus latency: no status lines or error text from the far end.
            string? targetName = GetString(args, "name")?.Trim();
            var (peerName, peerUrl) = _coord.Config.ResolveMacPeerEndpoint();
            if (!string.IsNullOrEmpty(targetName))
            {
                var found = _coord.Config.Peers.FirstOrDefault(p => p.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));
                if (found == null)
                    return (false, new { ok = false, error = "peer_not_found", hint = "Ping accepts the name of a configured peer only." });
                peerName = found.Name;
                peerUrl = found.Url;
            }
            if (string.IsNullOrWhiteSpace(peerUrl))
                return (true, new { ok = true, peer = peerName, online = false, rtt_ms = 0, detail = "peer_not_configured" });
            if (!MeshTokenGuard.IsTrusted(peerUrl))
                return (true, new { ok = true, peer = peerName, online = false, rtt_ms = 0, detail = "peer_not_trusted", hint = MeshTokenGuard.UntrustedHint });
            var (online, ms, _) = await _coord.MacBridge.PingAsync(peerUrl).ConfigureAwait(false);
            return (true, new
            {
                ok = true,
                peer = peerName,
                online,
                rtt_ms = ms,
                detail = online ? "online" : "offline"
            });
        }

        if (action == "upsert")
        {
            string name = (GetString(args, "name") ?? "").Trim();
            string url = (GetString(args, "url") ?? "").Trim().TrimEnd('/');
            string os = (GetString(args, "os") ?? "macos").Trim().ToLowerInvariant();
            string tsIp = (GetString(args, "tailscale_ip") ?? "").Trim();
            bool enabled = GetBool(args, "enabled", true);

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                return (false, new { ok = false, error = "missing_name_or_url" });
            if (!IsSafeName(name))
                return (false, InvalidName("name"));
            if (os is not ("macos" or "windows" or "linux"))
                return (false, new { ok = false, error = "invalid_os", allowed = new[] { "macos", "windows", "linux" } });
            if (tsIp.Length > 0 && !Regex.IsMatch(tsIp, @"^[0-9A-Fa-f.:]{1,45}\z"))
                return (false, new { ok = false, error = "invalid_tailscale_ip", hint = "tailscale_ip must be an IP address (or empty)." });
            string? urlError = MeshTokenGuard.ValidatePeerUrl(url);
            if (urlError != null)
                return (false, new { ok = false, error = urlError, hint = "Peer URLs must be https://host[:port] without credentials, query or fragment." });
            if (await ConfirmSensitiveAsync("peer_change", $"Set peer '{name}' to {url}").ConfigureAwait(false) is { } refused)
                return (false, refused);
            _coord.ReloadConfig(); // the user may have taken a while to answer

            var existing = _coord.Config.Peers.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Os = os;
                existing.Url = url;
                if (!string.IsNullOrEmpty(tsIp)) existing.TailscaleIp = tsIp;
                existing.Enabled = enabled;
            }
            else
            {
                _coord.Config.Peers.Add(new PeerEntryConfig
                {
                    Name = name,
                    Os = os,
                    Url = url,
                    TailscaleIp = tsIp,
                    Enabled = enabled
                });
            }
            _coord.Config.Save();
            _coord.MacBridge.ReloadMeshCredentials(_coord.Config);
            NotifyStateMutated();
            bool meshTokenTrusted = MeshTokenGuard.IsTrusted(url);
            return (true, new
            {
                ok = true,
                action = "upsert",
                name,
                os,
                url,
                enabled,
                peers = _coord.Config.Peers,
                mesh_token_trusted = meshTokenTrusted,
                hint = meshTokenTrusted ? null : MeshTokenGuard.UntrustedHint
            });
        }

        if (action == "remove")
        {
            string name = (GetString(args, "name") ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name))
                return (false, new { ok = false, error = "missing_name" });
            if (!_coord.Config.Peers.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return (false, new { ok = false, action = "remove", name, removed = 0 });
            if (await ConfirmSensitiveAsync("peer_change", $"Remove peer '{name}'").ConfigureAwait(false) is { } refused)
                return (false, refused);
            _coord.ReloadConfig();
            int removed = _coord.Config.Peers.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                _coord.Config.Save();
                _coord.MacBridge.ReloadMeshCredentials(_coord.Config);
                NotifyStateMutated();
            }
            return (removed > 0, new { ok = removed > 0, action = "remove", name, removed });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecuteSyncAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "trigger_sync").Trim().ToLowerInvariant();
        bool showOsd = GetBool(args, "show_osd", false);

        if (action == "enable_auto_sync")
        {
            _coord.Config.SyncPeer = true;
            _coord.Config.FollowLaptopKeys = true;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, sync_peer = true, follow_laptop_keys = true });
        }

        if (action == "disable_auto_sync")
        {
            _coord.Config.SyncPeer = false;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, sync_peer = false, follow_laptop_keys = _coord.Config.FollowLaptopKeys });
        }

        if (action == "set_primary_source")
        {
            string source = (GetString(args, "source") ?? "auto").Trim().ToLowerInvariant();
            if (source is not ("auto" or "local" or "swift" or "retina" or "legion" or "peer"))
                return (false, new { ok = false, error = "invalid_source", source });
            _coord.Config.PrimarySource = source;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, primary_source = source });
        }

        if (action == "push_config")
        {
            if (await ConfirmSensitiveAsync("config_push", $"Push this machine's settings to peer '{_coord.PeerHostName}'").ConfigureAwait(false) is { } refused)
                return (false, refused);
            _coord.ReloadConfig();
            var (ok, detail) = await _coord.MacBridge.PushConfigToMacAsync(_coord.Config).ConfigureAwait(false);
            return (ok, new { ok, action, detail });
        }

        if (action == "trigger_sync")
        {
            double? explicitNits = GetDouble(args, "nits");
            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
            if (explicitNits.HasValue)
            {
                var (allowed, errPayload) = CheckNitsSafety(explicitNits.Value, GetBool(args, "force", false));
                if (!allowed) return (false, errPayload!);
                var res = await _coord.ApplyTargetNitsAsync(explicitNits.Value, includePeer: true, showMacOsd: showOsd).ConfigureAwait(false);
                NotifyStateMutated();
                return (true, new { ok = true, action, result = res });
            }

            string src = (GetString(args, "source") ?? _coord.Config.PrimarySource).Trim().ToLowerInvariant();
            if (src is "local" or "swift" or "legion")
            {
                var (ok, srcLabel, res, err) = await _coord.SyncFromLocalAsync(includePeer: true, showMacOsd: showOsd).ConfigureAwait(false);
                if (!ok || res == null) return (false, new { ok = false, error = err ?? "local_sync_failed" });
                NotifyStateMutated();
                return (true, new { ok = true, action, source = srcLabel, result = res });
            }

            var applied = await _coord.ApplyTargetNitsAsync(_coord.Config.TargetNits, includePeer: true, showMacOsd: showOsd).ConfigureAwait(false);
            NotifyStateMutated();
            return (true, new { ok = true, action, source = src, result = applied });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecuteScheduleAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "get").Trim().ToLowerInvariant();

        if (action == "get")
        {
            var activeEntry = ResolveActiveScheduleEntry(_coord.Config.Schedule);
            return (true, new
            {
                ok = true,
                schedule = _coord.Config.Schedule,
                active_entry_now = activeEntry
            });
        }

        if (action == "enable")
        {
            _coord.Config.Schedule.Enabled = true;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, schedule = _coord.Config.Schedule });
        }

        if (action == "disable")
        {
            _coord.Config.Schedule.Enabled = false;
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, schedule = _coord.Config.Schedule });
        }

        if (action == "clear")
        {
            _coord.Config.Schedule.Enabled = false;
            _coord.Config.Schedule.Entries.Clear();
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, schedule = _coord.Config.Schedule });
        }

        if (action == "set")
        {
            if (GetNullableBool(args, "enabled") is bool en)
                _coord.Config.Schedule.Enabled = en;
            if (GetString(args, "mode") is string mode && !string.IsNullOrWhiteSpace(mode))
            {
                string norm = mode.Trim().ToLowerInvariant();
                if (norm is not ("time_of_day" or "circadian"))
                    return (false, new { ok = false, error = "invalid_schedule_mode", mode });
                _coord.Config.Schedule.Mode = norm;
            }
            if (args["entries"] is JsonArray entriesArr)
            {
                var next = new List<ScheduleEntryConfig>();
                foreach (var item in entriesArr)
                {
                    if (item is not JsonObject obj) continue;
                    string t = (GetString(obj, "time") ?? "").Trim();
                    if (!TimeSpan.TryParseExact(t, "hh\\:mm", CultureInfo.InvariantCulture, out _))
                        return (false, new { ok = false, error = "invalid_time_format", time = t, hint = "Use 24-hour HH:MM format, e.g. '07:30' or '21:00'." });
                    double n = Math.Clamp(Math.Round(GetDouble(obj, "nits") ?? 200), 15.0, 500.0);
                    foreach (var key in new[] { "preset", "label" })
                    {
                        string? text = GetString(obj, key);
                        if (!string.IsNullOrEmpty(text) && (obj[key] is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String || !IsSafeName(text)))
                            return (false, InvalidName($"entries[{next.Count}].{key}"));
                    }
                    next.Add(new ScheduleEntryConfig
                    {
                        Time = t,
                        Nits = n,
                        Preset = GetString(obj, "preset"),
                        Label = GetString(obj, "label")
                    });
                }
                next.Sort((a, b) => string.CompareOrdinal(a.Time, b.Time));
                _coord.Config.Schedule.Entries = next;
            }
            _coord.Config.Save();
            NotifyStateMutated();
            return (true, new { ok = true, action, schedule = _coord.Config.Schedule, active_entry_now = ResolveActiveScheduleEntry(_coord.Config.Schedule) });
        }

        if (action == "apply_now")
        {
            var entry = ResolveActiveScheduleEntry(_coord.Config.Schedule);
            if (entry == null)
                return (false, new { ok = false, error = "no_schedule_entries" });

            var (allowed, errPayload) = CheckNitsSafety(entry.Nits, GetBool(args, "force", false));
            if (!allowed) return (false, errPayload!);

            WindowsDisplayEngine.WriteCrossProcessWmiSuppress(2200);
            var res = await _coord.ApplyTargetNitsAsync(entry.Nits, includePeer: true, showMacOsd: false).ConfigureAwait(false);
            NotifyStateMutated();
            return (true, new { ok = true, action, applied_entry = entry, result = res });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private static ScheduleEntryConfig? ResolveActiveScheduleEntry(ScheduleConfig schedule)
    {
        if (schedule.Entries == null || schedule.Entries.Count == 0) return null;
        var sorted = schedule.Entries.OrderBy(e => e.Time, StringComparer.Ordinal).ToList();
        var nowHm = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        ScheduleEntryConfig? active = null;
        foreach (var e in sorted)
        {
            if (string.CompareOrdinal(e.Time, nowHm) <= 0)
                active = e;
        }
        return active ?? sorted[^1];
    }

    private (bool, object) ExecuteConfig(JsonObject args)
    {
        _coord.ReloadConfig();
        string action = (GetString(args, "action") ?? "get").Trim().ToLowerInvariant();
        if (action == "get")
        {
            return (true, new
            {
                ok = true,
                config_path = DeskLuxConfig.ConfigPath,
                config = BuildSanitizedConfigNode()
            });
        }

        if (action == "set")
        {
            var updates = args["updates"] as JsonObject ?? args;
            // Guardrails (every agent* key) are not agent-settable: an agent must not be able to widen
            // its own limits. They change only when the user edits config.json.
            var guarded = updates.Select(kv => kv.Key)
                .Where(k => k.StartsWith("agent", StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();
            if (guarded.Length > 0)
            {
                return (false, new
                {
                    ok = false,
                    error = "guardrail_not_agent_settable",
                    keys = guarded,
                    hint = "Agent guardrails (agent_* settings) can only be changed by the user, by editing config.json."
                });
            }
            if (GetString(updates, "local_name") is string lnCheck && lnCheck.Trim().Length > 0 && !IsSafeName(lnCheck.Trim()))
                return (false, InvalidName("local_name"));
            if (GetString(updates, "primary_source") is string psCheck && psCheck.Trim().Length > 0 &&
                psCheck.Trim().ToLowerInvariant() is not ("auto" or "local" or "swift" or "retina" or "legion" or "peer"))
                return (false, new { ok = false, error = "invalid_source", source = "primary_source", allowed = new[] { "auto", "local", "swift", "retina", "legion", "peer" } });
            if (GetString(updates, "sonos_ip") is string sipCheck && sipCheck.Trim().Length > 0 && !IsAllowedSonosIp(sipCheck.Trim()))
                return (false, new { ok = false, error = "invalid_sonos_ip", hint = "sonos_ip must be an IPv4 address in 10/8, 172.16/12, 192.168/16 or 169.254/16 (or empty to clear)." });
            if (GetString(updates, "sonos_interface") is string sifCheck && sifCheck.Trim().Length > 0 && !IsValidSonosInterface(sifCheck.Trim()))
                return (false, new { ok = false, error = "invalid_sonos_interface", hint = "sonos_interface must be an interface name (letters and digits, at most 15) or an IPv4 address." });
            var changed = new List<string>();
            var cfg = _coord.Config;

            if (GetNullableBool(updates, "lock_to_swift_max") is bool b1) { cfg.LockToSwiftMax = b1; changed.Add("lock_to_swift_max"); }
            if (GetNullableBool(updates, "follow_laptop_keys") is bool b2) { cfg.FollowLaptopKeys = b2; changed.Add("follow_laptop_keys"); }
            if (GetNullableBool(updates, "sync_peer") is bool b3) { cfg.SyncPeer = b3; changed.Add("sync_peer"); }
            if (GetString(updates, "primary_source") is string ps && !string.IsNullOrWhiteSpace(ps)) { cfg.PrimarySource = ps.Trim().ToLowerInvariant(); changed.Add("primary_source"); }
            if (GetString(updates, "local_name") is string ln) { cfg.LocalName = ln.Trim(); changed.Add("local_name"); }
            if (GetString(updates, "sonos_ip") is string sip) { cfg.SonosIp = sip.Trim(); changed.Add("sonos_ip"); }
            if (GetString(updates, "sonos_interface") is string sif) { cfg.SonosInterface = sif.Trim(); changed.Add("sonos_interface"); }

            cfg.EnsureValid();
            cfg.Save();
            _coord.MacBridge.ReloadMeshCredentials(cfg);
            NotifyStateMutated();

            return (true, new
            {
                ok = true,
                action = "set",
                changed,
                config = BuildSanitizedConfigNode()
            });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    /// <summary>
    /// Names and labels an agent can store (preset names, schedule labels and presets, peer names,
    /// local_name) are returned in later status output that other agents read, so they are kept to a
    /// short, plain pattern that cannot carry instructions or markup.
    /// </summary>
    internal static bool IsSafeName(string? value) =>
        value != null && Regex.IsMatch(value, @"^[A-Za-z0-9 _.-]{1,40}\z");

    private static object InvalidName(string field) => new
    {
        ok = false,
        error = "invalid_name",
        field,
        hint = "Names and labels must be 1-40 characters of letters, digits, space, '_', '.' or '-'."
    };

    /// <summary>
    /// Sonos targets (desk-off's SOAP mute on port 1400) must be dotted-quad IPv4 literals on a private LAN
    /// or link-local network, so the agent API cannot point that request at loopback services or the internet.
    /// </summary>
    internal static bool IsAllowedSonosIp(string value)
    {
        if (!TryParseDottedQuad(value, out var b)) return false;
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>An interface name (letters and digits, at most 15) or an IPv4 address, as curl --interface takes.</summary>
    internal static bool IsValidSonosInterface(string value) =>
        Regex.IsMatch(value, @"^[A-Za-z0-9]{1,15}\z") || TryParseDottedQuad(value, out _);

    private static bool TryParseDottedQuad(string value, out byte[] bytes)
    {
        bytes = new byte[4];
        var parts = value.Split('.');
        if (parts.Length != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            string p = parts[i];
            if (p.Length == 0 || p.Length > 3 || !p.All(char.IsAsciiDigit) || (p.Length > 1 && p[0] == '0')) return false;
            int v = int.Parse(p, CultureInfo.InvariantCulture);
            if (v > 255) return false;
            bytes[i] = (byte)v;
        }
        return true;
    }

    private async Task<(bool, object)> ExecuteDiagnosticsAsync(JsonObject args)
    {
        _coord.ReloadConfig();
        bool checkPeer = GetBool(args, "check_peer", true);
        var cfg = _coord.Config;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var localSnap = await Task.Run(() => _coord.LocalEngine.QuerySnapshot(cfg, includeDdcForSdr: true)).ConfigureAwait(false);
        int? wmi = _coord.LocalEngine.GetWmiBrightness();
        string? displayOffPath = HelperPaths.Find(HelperPaths.DisplayOffExe);
        string? deskOffPath = HelperPaths.Find(HelperPaths.DeskOffScript);
        var python = HelperPaths.FindPython();
        bool displayOffExists = displayOffPath != null;
        bool deskOffExists = deskOffPath != null;
        bool meshPeersExists = File.Exists(Path.Combine(home, ".config", "antigravity-mesh", "peers.json"));
        bool meshTokenExists = File.Exists(Path.Combine(home, ".config", "antigravity-mesh", "token"));
        bool sonosCfgExists = File.Exists(Path.Combine(home, ".config", "sonos-beam", "config.json"));

        object? peerCheck = null;
        if (checkPeer)
        {
            var (online, ms, detail) = await _coord.MacBridge.PingAsync().ConfigureAwait(false);
            peerCheck = new { peer = _coord.PeerHostName, configured = _coord.MacBridge.IsConfigured, online, rtt_ms = ms, detail };
        }

        var issues = new List<string>();
        if (BindError != null) issues.Add($"Agent API is not listening: {BindError}. Retrying every {BindRetryInterval.TotalSeconds:F0} s.");
        if (localSnap.All.Count == 0) issues.Add("No active Win32 CCD displays enumerated.");
        if (!wmi.HasValue) issues.Add("WMI internal laptop brightness interface unavailable (normal on desktop PCs without internal eDP panel).");
        if (_coord.MacBridge.TokenWithheld) issues.Add("Peer URL origin is not trusted for the mesh token, so peer sync is off. " + MeshTokenGuard.UntrustedHint);
        else if (!_coord.MacBridge.IsConfigured) issues.Add("Peer mesh endpoint or token not configured (local-only mode active).");
        if (HelperPaths.RunningElevated) issues.Add(HelperPaths.ElevatedRefusal);
        else if (!displayOffExists) issues.Add($"display-off.exe not found next to DeskLuxWin.exe ({HelperPaths.AppDirectory}); run windows/install.ps1.");
        if (!deskOffExists && !HelperPaths.RunningElevated) issues.Add("desk-off.py not found next to DeskLuxWin.exe; peer display power and Sonos mute are unavailable (run windows/install.ps1).");
        if (python == null && !HelperPaths.RunningElevated) issues.Add("Python 3 not found in its standard install folders; peer display power and Sonos mute need it, local display power uses display-off.exe directly.");
        if (cfg.IsNewerSchema)
            issues.Add($"config.json has schema version {cfg.Version}, newer than this program understands ({DeskLuxConfig.CurrentSchemaVersion}); unknown settings are kept but ignored. Update DeskLux.");
        var cfgStatus = DeskLuxConfig.LastLoadStatus;
        if (!cfgStatus.Valid)
            issues.Add($"Config file is unreadable ({cfgStatus.Error}); running on the last good settings and refusing to save until it is fixed.");

        return (true, new
        {
            ok = true,
            platform = "windows",
            version = ServerVersion,
            local_host = _coord.LocalHostName,
            config = new
            {
                path = DeskLuxConfig.ConfigPath,
                exists = File.Exists(DeskLuxConfig.ConfigPath),
                valid = cfgStatus.Valid,
                error = cfgStatus.Error,
                corrupt_copy = cfgStatus.CorruptCopyPath
            },
            agent_server = new { running = IsRunning, port = Port, bind_error = BindError, mcp_enabled = cfg.AgentMcpEnabled, loopback_only = !cfg.AgentAllowRemote },
            displays = new
            {
                ccd_active_count = localSnap.All.Count,
                swift_detected = localSnap.Swift != null,
                swift_mode = localSnap.Swift?.ControlMode ?? "absent",
                legion_detected = localSnap.Legion != null,
                wmi_brightness = wmi
            },
            power_helpers = new
            {
                display_off_exe = displayOffExists,
                desk_off_py = deskOffExists,
                python_found = python != null,
                app_dir = HelperPaths.AppDirectory,
                display_off_path = displayOffPath,
                desk_off_path = deskOffPath,
                sonos_config_present = sonosCfgExists
            },
            peer_mesh = new { peers_json_present = meshPeersExists, token_present = meshTokenExists, live_check = peerCheck },
            issues
        });
    }

    // -----------------------------------------------------------------------
    // Snapshots, Resources, Prompts, Manifest & OpenAPI 3.1
    // -----------------------------------------------------------------------

    private async Task<object> BuildUnifiedStatusAsync(bool refreshLive, bool includePeer)
    {
        var cfg = _coord.Config;
        DeskStatusReport st = refreshLive
            ? await _coord.GetStatusAsync(queryPeer: includePeer).ConfigureAwait(false)
            : new DeskStatusReport
            {
                LocalHost = _coord.LocalHostName,
                PeerHost = _coord.PeerHostName,
                TargetNits = cfg.TargetNits,
                LockToSwiftMax = cfg.LockToSwiftMax,
                FollowLaptopKeys = cfg.FollowLaptopKeys,
                SyncPeer = cfg.SyncPeer,
                PrimarySource = cfg.PrimarySource,
                SwiftOwner = _vm?.SwiftOwner ?? "unknown"
            };
        var (_, powerRaw) = await _coord.GetDisplayPowerStatusAsync().ConfigureAwait(false);
        JsonNode? powerNode = null;
        try { powerNode = JsonNode.Parse(powerRaw); } catch { }

        return new
        {
            ok = true,
            platform = "windows",
            version = ServerVersion,
            local_host = st.LocalHost,
            peer_host = st.PeerHost,
            target_nits = st.TargetNits,
            effective_max_nits = cfg.EffectiveMaxNits,
            lock_to_swift_max = st.LockToSwiftMax,
            follow_laptop_keys = st.FollowLaptopKeys,
            sync_peer = st.SyncPeer,
            primary_source = st.PrimarySource,
            config_valid = DeskLuxConfig.LastLoadStatus.Valid,
            config_error = DeskLuxConfig.LastLoadStatus.Error,
            swift_owner = st.SwiftOwner,
            displays = new
            {
                swift = st.Local.Swift != null
                    ? (object)new
                    {
                        present = true,
                        owner = st.LocalHost,
                        label = cfg.Displays.Swift.Label,
                        hdr_enabled = st.Local.Swift.HdrEnabled,
                        control_mode = st.Local.Swift.ControlMode,
                        estimated_nits = st.Local.Swift.EstimatedNits,
                        sdr_white_level = st.Local.Swift.SdrWhiteLevel,
                        ddc_brightness = st.Local.Swift.DdcBrightness
                    }
                    : new
                    {
                        present = st.Mac.SwiftPresentOnMac,
                        owner = st.Mac.SwiftPresentOnMac ? st.PeerHost : "none",
                        label = cfg.Displays.Swift.Label,
                        hdr_enabled = st.Mac.SwiftHdrOnMac,
                        control_mode = st.Mac.SwiftPresentOnMac ? "BetterDisplay" : "absent",
                        estimated_nits = st.Mac.SwiftBrightness01.HasValue ? cfg.SwiftSdrPercentToNits(st.Mac.SwiftBrightness01.Value * 100.0) : (double?)null,
                        percent = st.Mac.SwiftBrightness01.HasValue ? Math.Round(st.Mac.SwiftBrightness01.Value * 100.0, 1) : (double?)null
                    },
                legion = new
                {
                    present = st.Local.Legion != null,
                    owner = st.LocalHost,
                    label = cfg.Displays.Legion.Label,
                    hdr_enabled = st.Local.Legion?.HdrEnabled ?? false,
                    control_mode = st.Local.Legion?.ControlMode ?? "absent",
                    wmi_percent = st.Local.Legion?.WmiBrightness,
                    estimated_nits = st.Local.Legion?.EstimatedNits
                },
                retina = new
                {
                    present = st.Mac.RetinaPresent,
                    owner = st.PeerHost,
                    label = cfg.Displays.Retina.Label,
                    online = st.Mac.Online && st.Mac.RetinaPresent,
                    nits = st.Mac.RetinaNits,
                    slider_percent = st.Mac.RetinaBrightness01.HasValue ? Math.Round(st.Mac.RetinaBrightness01.Value * 100.0, 1) : (double?)null,
                    latency_ms = st.Mac.LatencyMs
                }
            },
            peer = new
            {
                name = st.PeerHost,
                configured = _coord.MacBridge.IsConfigured,
                mesh_token_trusted = !_coord.MacBridge.TokenWithheld && _coord.MacBridge.IsConfigured,
                online = st.Mac.Online,
                rtt_ms = st.Mac.LatencyMs,
                error = st.Mac.Error
            },
            power = powerNode ?? (object)powerRaw,
            schedule = cfg.Schedule,
            agent_safety = new
            {
                mcp_enabled = cfg.AgentMcpEnabled,
                port = Port,
                min_nits = cfg.AgentMinNits,
                max_nits = cfg.AgentMaxNits,
                allow_display_power = cfg.AgentAllowDisplayPower,
                allow_lock = cfg.AgentAllowLock,
                allow_force = cfg.AgentAllowForce
            }
        };
    }

    private async Task<object> BuildDisplaysSnapshotAsync(bool includePeer)
    {
        var st = await _coord.GetStatusAsync(queryPeer: includePeer).ConfigureAwait(false);
        return new
        {
            ok = true,
            local_host = st.LocalHost,
            peer_host = st.PeerHost,
            swift_owner = st.SwiftOwner,
            local_displays = st.Local.All,
            peer_mac = st.Mac
        };
    }

    private object BuildCalibrationSnapshot()
    {
        var cfg = _coord.Config;
        return new
        {
            ok = true,
            target_nits = cfg.TargetNits,
            effective_max_nits = cfg.EffectiveMaxNits,
            nits_steps = cfg.NitsSteps,
            swift = cfg.Displays.Swift,
            legion = cfg.Displays.Legion,
            retina = cfg.Displays.Retina
        };
    }

    private JsonNode BuildSanitizedConfigNode() =>
        JsonNode.Parse(_coord.Config.ToSanitizedJson()) ?? new JsonObject();

    private async Task<string?> ReadResourceAsync(string uri)
    {
        switch (uri)
        {
            case "desklux://status":
                return ForAgentJson(JsonSerializer.Serialize(await BuildUnifiedStatusAsync(refreshLive: true, includePeer: true).ConfigureAwait(false), PrettyJson), indented: true);
            case "desklux://displays":
                return ForAgentJson(JsonSerializer.Serialize(await BuildDisplaysSnapshotAsync(includePeer: true).ConfigureAwait(false), PrettyJson), indented: true);
            case "desklux://calibration":
                return ForAgentJson(JsonSerializer.Serialize(BuildCalibrationSnapshot(), PrettyJson), indented: true);
            case "desklux://config":
                return ForAgentJson(_coord.Config.ToSanitizedJson(), indented: true);
            default:
                return null;
        }
    }

    private static JsonObject ToolDef(
        string name,
        string title,
        string description,
        JsonObject properties,
        string[]? required = null,
        bool readOnly = false,
        bool destructive = false,
        bool idempotent = true,
        bool openWorld = false)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required is { Length: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            schema["required"] = reqArr;
        }
        return new JsonObject
        {
            ["name"] = name,
            ["title"] = title,
            ["description"] = description,
            ["inputSchema"] = schema,
            ["annotations"] = new JsonObject
            {
                ["title"] = title,
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = destructive,
                ["idempotentHint"] = idempotent,
                ["openWorldHint"] = openWorld
            }
        };
    }

    private static JsonArray BuildToolsList() => new()
    {
        ToolDef("desklux_status", "Get Unified Desk Display Status",
            "Read live brightness (nits & %), HDR/DDC/WMI/BetterDisplay link health, power state, peer RTT, sync mode, schedule, and safety guardrails.",
            new JsonObject
            {
                ["refresh"] = new JsonObject { ["type"] = "boolean" },
                ["include_peer"] = new JsonObject { ["type"] = "boolean" }
            }, readOnly: true),

        ToolDef("desklux_brightness", "Control Display Brightness (Nits / % / Ramp / Match)",
            "Get, set_nits, set_percent, step, smoothly ramp, or match_all luminance across all displays or a specific display (swift, retina, legion), enforcing agent_min_nits/agent_max_nits (force=true is honoured only when the user set agentAllowForce in config.json).",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("get", "set_nits", "set_percent", "step", "ramp", "match_all") },
                ["target"] = new JsonObject { ["type"] = "string", ["description"] = "all | swift | retina | legion | local | peer" },
                ["nits"] = new JsonObject { ["type"] = "number" },
                ["percent"] = new JsonObject { ["type"] = "number" },
                ["delta"] = new JsonObject { ["type"] = "integer" },
                ["nits_delta"] = new JsonObject { ["type"] = "number" },
                ["duration_ms"] = new JsonObject { ["type"] = "integer" },
                ["steps"] = new JsonObject { ["type"] = "integer" },
                ["include_peer"] = new JsonObject { ["type"] = "boolean" },
                ["show_osd"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }, idempotent: false),

        ToolDef("desklux_preset", "Apply or Manage Lighting Presets",
            "Apply 1-call lighting presets (daylight, studio, evening, night_oled, darkroom, match, bright, max, custom) or list/save/delete custom presets.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("apply", "list", "save", "delete") },
                ["preset"] = new JsonObject { ["type"] = "string" },
                ["nits"] = new JsonObject { ["type"] = "number" },
                ["lock_to_swift_max"] = new JsonObject { ["type"] = "boolean" },
                ["include_peer"] = new JsonObject { ["type"] = "boolean" },
                ["show_osd"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" }
            }),

        ToolDef("desklux_display_power", "Control Display Power & Keep-Awake Sleep",
            "Inspect guard status, turn off displays while keeping machines awake (displays_off_awake), run full desk_off (with optional Sonos mute), or wake displays (displays_wake) across local, peer, or all hosts.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("status", "displays_off_awake", "displays_wake", "desk_off") },
                ["scope"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("all", "local", "peer") },
                ["mute_sonos"] = new JsonObject { ["type"] = "boolean" },
                ["lock"] = new JsonObject { ["type"] = "boolean" },
                ["delay_ms"] = new JsonObject { ["type"] = "integer" },
                ["dry_run"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }, destructive: true, idempotent: false),

        ToolDef("desklux_calibration", "Inspect & Update Nits Calibration Curves",
            "Read, upsert anchor points, replace curves, adjust Retina scale or Legion trim, reset defaults, or push calibration config to peer.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("get", "upsert_anchor", "set_curve", "set_trim", "reset", "push_to_peer") },
                ["display"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("swift", "legion", "retina", "all") },
                ["reference_nits"] = new JsonObject { ["type"] = "number" },
                ["raw_value"] = new JsonObject { ["type"] = "number" },
                ["legion_wmi"] = new JsonObject { ["type"] = "integer" },
                ["swift_sdr_percent"] = new JsonObject { ["type"] = "integer" },
                ["retina_measured_nits"] = new JsonObject { ["type"] = "number" },
                ["curve"] = new JsonObject { ["type"] = "array" },
                ["nits_scale"] = new JsonObject { ["type"] = "number" },
                ["nits_offset"] = new JsonObject { ["type"] = "number" },
                ["trim_offset"] = new JsonObject { ["type"] = "integer" },
                ["push_to_peer"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }, destructive: true, idempotent: false),

        ToolDef("desklux_peers", "Manage Peer Workstations & Mesh Routes",
            "List configured peer workstations, live-ping a configured, trusted peer (RTT), upsert peer routes (https only), or remove a peer. The mesh token is never sent to a peer URL set here unless its origin is trusted outside this API.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("list", "ping", "upsert", "remove") },
                ["name"] = new JsonObject { ["type"] = "string" },
                ["os"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("macos", "windows", "linux") },
                ["url"] = new JsonObject { ["type"] = "string" },
                ["tailscale_ip"] = new JsonObject { ["type"] = "string" },
                ["enabled"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }, destructive: true, idempotent: false, openWorld: true),

        ToolDef("desklux_sync", "Control Multi-Display & Cross-Peer Sync",
            "Trigger immediate brightness synchronization, toggle automatic peer sync, configure primary luminance source, or push config to peer.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("trigger_sync", "enable_auto_sync", "disable_auto_sync", "set_primary_source", "push_config") },
                ["source"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("auto", "local", "swift", "retina", "legion", "peer") },
                ["nits"] = new JsonObject { ["type"] = "number" },
                ["show_osd"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }, destructive: true, idempotent: false),

        ToolDef("desklux_schedule", "Inspect & Configure Brightness Schedules",
            "Read, update, enable, disable, clear, or immediately apply circadian/time-of-day brightness schedules.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("get", "set", "enable", "disable", "apply_now", "clear") },
                ["enabled"] = new JsonObject { ["type"] = "boolean" },
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("time_of_day", "circadian") },
                ["entries"] = new JsonObject { ["type"] = "array" },
                ["force"] = new JsonObject { ["type"] = "boolean" }
            }, required: new[] { "action" }),

        ToolDef("desklux_config", "Read or Update Sanitized Configuration & Guardrails",
            "Inspect current configuration (with tokens redacted) or update whitelisted preferences. Agent guardrails (agent_* keys) are read-only here.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("get", "set") },
                ["updates"] = new JsonObject { ["type"] = "object" }
            }, required: new[] { "action" }, destructive: true, idempotent: false),

        ToolDef("desklux_diagnostics", "Run Non-Destructive Display & Mesh Diagnostics",
            "Verify Win32 CCD/HDR, DDC/CI, WMI, BetterDisplay peer reachability, power helpers, and config validity.",
            new JsonObject
            {
                ["check_peer"] = new JsonObject { ["type"] = "boolean" }
            }, readOnly: true)
    };

    private static JsonArray BuildResourcesList() => new()
    {
        new JsonObject { ["uri"] = "desklux://status", ["name"] = "Live Unified Desk Display Status", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "desklux://displays", ["name"] = "Connected Displays & Hardware Capabilities", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "desklux://calibration", ["name"] = "Per-Display Nits Calibration Curves", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "desklux://config", ["name"] = "Sanitized Configuration (Tokens Redacted)", ["mimeType"] = "application/json" }
    };

    private static JsonArray BuildPromptsList() => new()
    {
        new JsonObject
        {
            ["name"] = "match-desk-lighting",
            ["description"] = "Inspect all connected local & peer displays and synchronize them to matching calibrated nits.",
            ["arguments"] = new JsonArray { new JsonObject { ["name"] = "target_nits", ["required"] = false } }
        },
        new JsonObject
        {
            ["name"] = "oled-night-mode",
            ["description"] = "Engage comfortable low-glare OLED night mode across all displays and verify safety bounds.",
            ["arguments"] = new JsonArray { new JsonObject { ["name"] = "nits", ["required"] = false } }
        },
        new JsonObject
        {
            ["name"] = "calibrate-displays",
            ["description"] = "Guided multi-display visual luminance anchor calibration and cross-peer curve sync.",
            ["arguments"] = new JsonArray { new JsonObject { ["name"] = "anchor_nits", ["required"] = false } }
        }
    };

    /// <summary>A prompt argument used as nits: a finite number from 0 to 10000 (JSON number or numeric text), else the default.</summary>
    internal static string PromptNitsArg(JsonObject args, string key, string fallback)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is not JsonValue v) return fallback;
        double d;
        if (v.GetValueKind() == JsonValueKind.Number) d = v.GetValue<double>();
        else if (v.GetValueKind() == JsonValueKind.String && Regex.IsMatch(v.GetValue<string>(), @"^\s*[0-9]{1,5}(\.[0-9]{1,3})?\s*\z"))
            d = double.Parse(v.GetValue<string>().Trim(), CultureInfo.InvariantCulture);
        else return fallback;
        return double.IsFinite(d) && d >= 0 && d <= 10000 ? d.ToString("0.###", CultureInfo.InvariantCulture) : fallback;
    }

    private static JsonObject? GetPrompt(string name, JsonObject args)
    {
        switch (name)
        {
            case "match-desk-lighting":
            {
                string nits = PromptNitsArg(args, "target_nits", "current reference display luminance");
                return new JsonObject
                {
                    ["description"] = "Synchronize all desk displays to matching calibrated nits.",
                    ["messages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = $"Call desklux_status to inspect all displays, then match every active monitor to {nits} using desklux_brightness (match_all or set_nits) and confirm peer sync succeeded."
                            }
                        }
                    }
                };
            }
            case "oled-night-mode":
            {
                string nits = PromptNitsArg(args, "nits", "90");
                return new JsonObject
                {
                    ["description"] = "Switch all displays to low-glare OLED night mode.",
                    ["messages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = $"Call desklux_preset(action='apply', preset='night_oled') or smoothly ramp to {nits} nits via desklux_brightness(action='ramp', nits={nits}), then verify all displays via desklux_status."
                            }
                        }
                    }
                };
            }
            case "calibrate-displays":
            {
                string anchor = PromptNitsArg(args, "anchor_nits", "240");
                return new JsonObject
                {
                    ["description"] = "Calibrate multi-display nits curves at an anchor point and sync to peer.",
                    ["messages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = $"Read current curves with desklux_calibration(action='get'), jump all displays to {anchor} nits with desklux_brightness(action='set_nits', nits={anchor}), guide visual matching across Swift, Retina, and Legion, then save the anchor and push to peer via desklux_calibration(action='upsert_anchor', push_to_peer=true)."
                            }
                        }
                    }
                };
            }
            default:
                return null;
        }
    }

    private object BuildAgentManifest(DeskLuxConfig cfg) => new
    {
        name = "desklux",
        title = "DeskLux — 3-Display Nits Brightness Sync & Display-Off Suite",
        version = ServerVersion,
        platform = "windows",
        protocol = "mcp-streamable-http",
        endpoints = new
        {
            mcp = $"http://127.0.0.1:{Port}/mcp",
            openapi = $"http://127.0.0.1:{Port}/openapi.json",
            status = $"http://127.0.0.1:{Port}/api/v1/status",
            displays = $"http://127.0.0.1:{Port}/api/v1/displays",
            calibration = $"http://127.0.0.1:{Port}/api/v1/calibration",
            config = $"http://127.0.0.1:{Port}/api/v1/config",
            diagnostics = $"http://127.0.0.1:{Port}/api/v1/diagnostics",
            events_sse = $"http://127.0.0.1:{Port}/api/v1/events",
            tool_invoke = $"http://127.0.0.1:{Port}/api/v1/tool/{{name}}"
        },
        capabilities = new
        {
            tools = 10,
            resources = 4,
            prompts = 3,
            sse = true,
            stdio_cli = "DeskLuxWin.exe --mcp"
        },
        security = new
        {
            loopback_only_default = true,
            browser_origin_rejected = true,
            bearer_token_configured = !string.IsNullOrEmpty(cfg.GetEffectiveRemoteToken()),
            token_required_on_loopback = cfg.IsTokenAuthRequired(),
            remote_bind_problem = ResolveBindAddress(cfg).Problem,
            mcp_enabled = cfg.AgentMcpEnabled,
            agent_min_nits = cfg.AgentMinNits,
            agent_max_nits = cfg.AgentMaxNits,
            agent_allow_display_power = cfg.AgentAllowDisplayPower,
            agent_allow_lock = cfg.AgentAllowLock
        }
    };

    private object BuildOpenApiSchema() => new
    {
        openapi = "3.1.0",
        info = new
        {
            title = "DeskLux Local AI Agent & Control API",
            version = ServerVersion,
            description = "Zero-cloud local HTTP/MCP/REST/SSE interface for nits-calibrated multi-display brightness sync, presets, calibration curves, peer routes, schedules, and keep-awake display power."
        },
        servers = new[] { new { url = $"http://127.0.0.1:{Port}" } },
        paths = new Dictionary<string, object>
        {
            ["/mcp"] = new { post = new { summary = "Streamable HTTP MCP JSON-RPC 2.0 endpoint" }, get = new { summary = "MCP transport metadata" }, delete = new { summary = "Close MCP session" } },
            ["/.well-known/agent.json"] = new { get = new { summary = "Machine-readable AI agent discovery manifest" } },
            ["/openapi.json"] = new { get = new { summary = "OpenAPI 3.1.0 specification" } },
            ["/api/v1/status"] = new { get = new { summary = "Unified live status across all local and peer displays" } },
            ["/api/v1/displays"] = new { get = new { summary = "Connected displays and hardware capabilities" } },
            ["/api/v1/calibration"] = new { get = new { summary = "Per-display calibration curves and trim offsets" }, post = new { summary = "Update or reset calibration curves" } },
            ["/api/v1/config"] = new { get = new { summary = "Sanitized configuration (tokens redacted)" }, post = new { summary = "Update preferences and safety guardrails" } },
            ["/api/v1/diagnostics"] = new { get = new { summary = "Run non-destructive hardware and peer diagnostics" } },
            ["/api/v1/events"] = new { get = new { summary = "Server-Sent Events (SSE) real-time status stream" } },
            ["/api/v1/brightness"] = new { post = new { summary = "Control luminance (get/set_nits/set_percent/step/ramp/match_all)" } },
            ["/api/v1/preset"] = new { post = new { summary = "Apply, list, save, or delete lighting presets" } },
            ["/api/v1/power"] = new { post = new { summary = "Control keep-awake display sleep, desk-off, and wake" } },
            ["/api/v1/peers"] = new { post = new { summary = "List, ping, upsert, or remove peer workstations" } },
            ["/api/v1/sync"] = new { post = new { summary = "Trigger sync, toggle auto-sync, set primary source, or push config" } },
            ["/api/v1/schedule"] = new { post = new { summary = "Read or update time-of-day/circadian schedules" } },
            ["/api/v1/tool/{name}"] = new { post = new { summary = "Direct REST invocation of any DeskLux MCP tool by name" } }
        }
    };

    // -----------------------------------------------------------------------
    // Native Zero-Python Windows Stdio MCP Runner (`DeskLuxWin.exe --mcp`)
    // -----------------------------------------------------------------------

    public static string FormatMcpClientConfig(string client = "http")
    {
        var cfg = DeskLuxConfig.Load();
        int port = cfg.GetEffectiveMcpPort();
        string exePath = Environment.ProcessPath ?? @"C:\path\to\DeskLuxWin.exe";
        string c = (client ?? "http").Trim().ToLowerInvariant();

        // HTTP clients must send the API token; one is generated (and saved to config.json) on first use.
        // The stdio runners read it from config.json themselves.
        Dictionary<string, object> HttpServer(bool vscode)
        {
            var server = new Dictionary<string, object>();
            if (vscode) server["type"] = "http";
            server["url"] = $"http://127.0.0.1:{port}/mcp";
            string token = cfg.IsTokenAuthRequired() ? DeskLuxConfig.EnsureApiToken() : cfg.GetEffectiveRemoteToken();
            if (!string.IsNullOrEmpty(token))
                server["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token };
            return server;
        }

        object obj = c switch
        {
            "vscode" => new
            {
                servers = new Dictionary<string, object>
                {
                    ["desklux"] = HttpServer(vscode: true)
                }
            },
            "stdio" or "claude" => new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["desklux"] = new { command = exePath, args = new[] { "--mcp" } }
                }
            },
            "python" => new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["desklux"] = new { command = "python3", args = new[] { "mcp/desklux_mcp.py" } }
                }
            },
            _ => new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["desklux"] = HttpServer(vscode: false)
                }
            }
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
    }

    public static int RunStdioMcp(string[] args)
    {
        try { Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = Encoding.UTF8; } catch { }
        return Task.Run(() => RunStdioMcpAsync()).GetAwaiter().GetResult();
    }

    /// <summary>JSON-RPC error for one stdio request (nothing for a notification); the reason also goes to stderr.</summary>
    private static async Task WriteStdioErrorAsync(string rawLine, string message)
    {
        await Console.Error.WriteLineAsync("DeskLuxWin --mcp: " + message).ConfigureAwait(false);
        JsonObject? req = null;
        try { req = JsonNode.Parse(rawLine) as JsonObject; } catch { }
        if (req != null && !req.ContainsKey("id")) return;
        var err = JsonRpcError(req?["id"]?.DeepClone(), -32001, message);
        await Console.Out.WriteLineAsync(err.ToJsonString(CompactJson)).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }

    private static async Task<int> RunStdioMcpAsync()
    {
        var cfg = DeskLuxConfig.Load();
        int port = cfg.GetEffectiveMcpPort();
        string baseUrl = (Environment.GetEnvironmentVariable("DESKLUX_URL") ?? $"http://127.0.0.1:{port}").TrimEnd('/');
        bool forceStandalone = string.Equals(Environment.GetEnvironmentVariable("DESKLUX_STANDALONE"), "1", StringComparison.Ordinal);

        // Never follow a redirect: it would send the request (and the token) to another URL.
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var coord = new DeskLuxCoordinator();
        using var standaloneServer = new DeskLuxAgentServer(coord);

        string? line;
        while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            line = line.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // 1. Fast path: proxy to live running DeskLuxWin tray HTTP server (:18432/mcp)
            if (!forceStandalone)
            {
                // Re-read per request: the tray app may generate the API token after this runner started.
                string token = DeskLuxConfig.Load().GetEffectiveRemoteToken();
                var check = ServerCheck.Ok;
                if (!string.IsNullOrEmpty(token))
                {
                    // The token goes only to a server that proves it already holds it, and never in clear
                    // text off this machine; otherwise a program squatting on the port would receive it.
                    string? problem = TokenTransportProblem(baseUrl);
                    check = problem != null ? ServerCheck.Failed : await VerifyLiveServerAsync(http, baseUrl, token).ConfigureAwait(false);
                    if (check == ServerCheck.Failed)
                    {
                        string detail = problem ?? $"the server at {baseUrl} did not prove it holds the DeskLux API token " +
                            "(another program may be using the port, or the DeskLux app is older than this runner); nothing was sent to it";
                        await WriteStdioErrorAsync(line, detail).ConfigureAwait(false);
                        continue;
                    }
                }
                if (check == ServerCheck.Ok)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp");
                        req.Content = new StringContent(line, Encoding.UTF8, "application/json");
                        if (!string.IsNullOrEmpty(token))
                            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                        using var resp = await http.SendAsync(req).ConfigureAwait(false);
                        string body = (await resp.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
                        if ((int)resp.StatusCode == 202 || string.IsNullOrEmpty(body))
                            continue;
                        if (resp.IsSuccessStatusCode || (int)resp.StatusCode is 400 or 401 or 403 or 503)
                        {
                            await Console.Out.WriteLineAsync(body).ConfigureAwait(false);
                            await Console.Out.FlushAsync().ConfigureAwait(false);
                            continue;
                        }
                    }
                    catch { }
                }
            }

            // 2. Full real standalone fallback via local DeskLuxCoordinator
            JsonObject? parsed;
            try
            {
                parsed = JsonNode.Parse(line) as JsonObject;
            }
            catch (Exception ex)
            {
                await Console.Out.WriteLineAsync(JsonRpcError(null, -32700, ex.Message).ToJsonString(CompactJson)).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
                continue;
            }
            if (parsed == null)
            {
                await Console.Out.WriteLineAsync(JsonRpcError(null, -32600, "Invalid JSON-RPC request").ToJsonString(CompactJson)).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
                continue;
            }

            var rpcResp = await standaloneServer.ProcessJsonRpcAsync(parsed).ConfigureAwait(false);
            if (rpcResp != null)
            {
                await Console.Out.WriteLineAsync(rpcResp.ToJsonString(CompactJson)).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
            }
        }

        return 0;
    }

    // -----------------------------------------------------------------------
    // JSON Helpers
    // -----------------------------------------------------------------------

    private static (int, string, byte[], Dictionary<string, string>?) JsonResp(int code, object obj) =>
        (code, "application/json", JsonSerializer.SerializeToUtf8Bytes(obj, CompactJson), null);

    private static JsonObject JsonRpcResult(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject JsonRpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static byte[] JsonRpcErrorBytes(JsonNode? id, int code, string message) =>
        Encoding.UTF8.GetBytes(JsonRpcError(id, code, message).ToJsonString(CompactJson));

    private static string? GetString(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n != null ? n.ToString() : null;

    /// <summary>Numeric tool arguments; each must be a finite JSON number (checked once in ExecuteToolAsync).</summary>
    internal static readonly string[] NumericArgKeys =
    {
        "nits", "percent", "delta", "nits_delta", "duration_ms", "steps", "delay_ms",
        "reference_nits", "raw_value", "legion_wmi", "swift_sdr_percent", "retina_measured_nits",
        "nits_scale", "nits_offset", "trim_offset"
    };

    /// <summary>The value as a double when it is a finite JSON number (not a string, boolean or NaN/Infinity).</summary>
    private static bool TryFiniteNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (!v.TryGetValue<double>(out double d))
        {
            if (v.TryGetValue<int>(out int i)) d = i;
            else if (v.TryGetValue<long>(out long l)) d = l;
            else if (v.TryGetValue<decimal>(out decimal m)) d = (double)m;
            else return false;
        }
        if (!double.IsFinite(d)) return false;
        value = d;
        return true;
    }

    /// <summary>Name of the first numeric argument that is present but not a finite JSON number, otherwise null.</summary>
    internal static string? FirstInvalidNumber(JsonObject args)
    {
        foreach (var key in NumericArgKeys)
        {
            if (args.TryGetPropertyValue(key, out var n) && n != null && !TryFiniteNumber(n, out _))
                return key;
        }
        if (args["entries"] is JsonArray entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is JsonObject e && e.TryGetPropertyValue("nits", out var n) && n != null && !TryFiniteNumber(n, out _))
                    return $"entries[{i}].nits";
            }
        }
        if (args["curve"] is JsonArray curve)
        {
            for (int i = 0; i < curve.Count; i++)
            {
                if (curve[i] is not JsonArray pair) continue;
                for (int j = 0; j < Math.Min(2, pair.Count); j++)
                {
                    if (!TryFiniteNumber(pair[j], out _)) return $"curve[{i}][{j}]";
                }
            }
        }
        return null;
    }

    private static int? GetInt(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || !TryFiniteNumber(n, out double d)) return null;
        // Clamp before converting: a cast of a value outside int's range is undefined, not an error.
        return (int)Math.Round(Math.Clamp(d, -1_000_000_000.0, 1_000_000_000.0));
    }

    private static double? GetDouble(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && TryFiniteNumber(n, out double d) ? d : null;

    private static bool GetBool(JsonObject o, string key, bool def) => GetNullableBool(o, key) ?? def;

    private static bool? GetNullableBool(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out bool bv)) return bv;
            if (v.TryGetValue<string>(out var sv) && bool.TryParse(sv, out bool pbv)) return pbv;
        }
        return null;
    }
}

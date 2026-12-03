using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeskLuxWin.Services;

public sealed class SwiftDisplayConfig
{
    public string Label { get; set; } = "ASUS PG32UCDP (Swift)";
    public string EdidPrefix { get; set; } = "AUS32F4";
    public string FriendlyMatch { get; set; } = "PG32UCDP";
    public string MacName { get; set; } = "Swift";
    public double MaxSdrNits { get; set; } = 265;
    public double MinHdrSdrWhiteNits { get; set; } = 80;
    public double MaxHdrSdrWhiteNits { get; set; } = 480;
    public double HdrNitsScale { get; set; } = 1.0;
    public double HdrNitsOffset { get; set; } = 0.0;
    public List<double[]> SdrCurve { get; set; } = new()
    {
        new[] { 25.0, 0.0 },
        new[] { 60.0, 14.0 },
        new[] { 100.0, 30.0 },
        new[] { 140.0, 46.0 },
        new[] { 180.0, 64.0 },
        new[] { 220.0, 82.0 },
        new[] { 265.0, 100.0 }
    };

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class LegionDisplayConfig
{
    public string Label { get; set; } = "Legion Pro 7 OLED";
    public string EdidPrefix { get; set; } = "SDC420B";
    public double MaxNits { get; set; } = 500;
    public double MinNits { get; set; } = 15;
    public int TrimOffset { get; set; } = 0;
    public bool KeepSdrWhiteAtBaseline { get; set; } = true;
    public List<double[]> WmiCurve { get; set; } = new()
    {
        new[] { 15.0, 5.0 },
        new[] { 40.0, 18.0 },
        new[] { 80.0, 32.0 },
        new[] { 100.0, 41.0 },
        new[] { 120.0, 44.0 },
        new[] { 160.0, 54.0 },
        new[] { 200.0, 62.0 },
        new[] { 240.0, 70.0 },
        new[] { 264.0, 75.0 },
        new[] { 320.0, 83.0 },
        new[] { 400.0, 92.0 },
        new[] { 500.0, 100.0 }
    };

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class RetinaDisplayConfig
{
    public string Label { get; set; } = "MacBook Pro XDR (Retina)";
    public string MacName { get; set; } = "Retina";
    public double MaxNits { get; set; } = 500;
    public double MinNits { get; set; } = 15;
    public double NitsScale { get; set; } = 1.205;
    public double NitsOffset { get; set; } = 0.0;

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class DisplaysConfig
{
    public SwiftDisplayConfig Swift { get; set; } = new();
    public LegionDisplayConfig Legion { get; set; } = new();
    public RetinaDisplayConfig Retina { get; set; } = new();

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class PeerEntryConfig
{
    public string Name { get; set; } = "";
    public string Os { get; set; } = ""; // "macos" | "windows" | "linux"
    public string Url { get; set; } = "";
    public string TailscaleIp { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

/// <summary>One entry of agentTokens: a named API token and the scopes it grants.</summary>
public sealed class AgentTokenConfig
{
    public string Label { get; set; } = "";
    public string Token { get; set; } = "";
    public List<string> Scopes { get; set; } = new();

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class ScheduleEntryConfig
{
    public string Time { get; set; } = "08:00"; // HH:MM (24h local time)
    public double Nits { get; set; } = 240;
    public string? Preset { get; set; }
    public string? Label { get; set; }

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class ScheduleConfig
{
    public bool Enabled { get; set; } = false;
    public string Mode { get; set; } = "time_of_day"; // "time_of_day" | "circadian"
    public List<ScheduleEntryConfig> Entries { get; set; } = new()
    {
        new() { Time = "07:30", Nits = 240, Preset = "match", Label = "Morning" },
        new() { Time = "18:30", Nits = 140, Preset = "evening", Label = "Evening" },
        new() { Time = "21:30", Nits = 90,  Preset = "night_oled", Label = "Night OLED" }
    };

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

/// <summary>Result of the most recent attempt to read config.json in this process.</summary>
public sealed record ConfigLoadStatus(bool Valid, string? Error, string? CorruptCopyPath);

public sealed class DeskLuxConfig
{
    /// <summary>Schema version this build reads and writes (see "version" in config/config.schema.json).</summary>
    public const int CurrentSchemaVersion = 1;

    public int Version { get; set; } = CurrentSchemaVersion;
    public double TargetNits { get; set; } = 240;
    public bool LockToSwiftMax { get; set; } = false;
    public bool FollowLaptopKeys { get; set; } = true;
    public bool SyncPeer { get; set; } = true;
    public string PrimarySource { get; set; } = "auto";
    public string LocalName { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string PeerUrl { get; set; } = "";
    public List<PeerEntryConfig> Peers { get; set; } = new();
    public string SonosIp { get; set; } = "";
    public string SonosInterface { get; set; } = "";
    public ScheduleConfig Schedule { get; set; } = new();

    // AI Agent / Embedded MCP Guardrails
    public bool AgentMcpEnabled { get; set; } = true;
    public int AgentMcpPort { get; set; } = 18432;
    public string AgentRemoteToken { get; set; } = "";
    public bool AgentRequireAuth { get; set; } = true;
    public bool AgentAllowRemote { get; set; } = false;
    public string AgentBindAddress { get; set; } = "";
    public double AgentMinNits { get; set; } = 15;
    public double AgentMaxNits { get; set; } = 450;
    public bool AgentAllowDisplayPower { get; set; } = true;
    public bool AgentAllowLock { get; set; } = false;
    /// <summary>Lets agents use force=true and larger curve changes. Never settable through the agent API.</summary>
    public bool AgentAllowForce { get; set; } = false;
    /// <summary>Peer changes, config push and lock wait for a click in the tray app (deny after 30 s).</summary>
    public bool AgentConfirmSensitive { get; set; } = true;
    /// <summary>Show peer URLs, tailnet names and LAN/tailnet IPs in agent output (default: redacted, see NetworkRedaction).</summary>
    public bool AgentShowNetworkDetails { get; set; } = false;
    /// <summary>Extra named API tokens with limited scopes (read, brightness, power, admin).</summary>
    public List<AgentTokenConfig> AgentTokens { get; set; } = new();

    public List<double> NitsSteps { get; set; } = new() { 40, 60, 80, 100, 120, 145, 175, 205, 240, 265, 310, 370, 440, 500 };
    public Dictionary<string, double> Presets { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["night"] = 90,
        ["dim"] = 140,
        ["desk"] = 200,
        ["match"] = 240,
        ["bright"] = 265,
        ["max"] = 450
    };
    public DisplaysConfig Displays { get; set; } = new();

    /// <summary>Keys this build does not know; kept so a load/save cycle never drops another version's settings.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }

    /// <summary>True when the file was written by a newer DeskLux; its extra keys are kept but not understood.</summary>
    [JsonIgnore]
    public bool IsNewerSchema => Version > CurrentSchemaVersion;

    /// <summary>
    /// Migration hook: upgrades a freshly deserialized config to <see cref="CurrentSchemaVersion"/>.
    /// Add one step per schema change (and the matching step in the Swift and Python loaders).
    /// A newer version is left untouched so its number and unknown keys survive the next save.
    /// </summary>
    private void Migrate()
    {
        if (Version < 1) Version = 1;
        // if (Version == 1) { ...convert renamed or re-typed keys via ExtraFields...; Version = 2; }
    }

    public static readonly Dictionary<string, double> BuiltInLightingPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["darkroom"] = 40,
        ["night_oled"] = 90,
        ["evening"] = 140,
        ["studio"] = 200,
        ["match"] = 240,
        ["daylight"] = 265,
        ["max"] = 450
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ConfigDir
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("DESKLUX_CONFIG_PATH");
            if (!string.IsNullOrWhiteSpace(custom))
            {
                string? dir = Path.GetDirectoryName(custom);
                if (!string.IsNullOrWhiteSpace(dir)) return dir;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config", "desk-brightness");
        }
    }

    public static string ConfigPath
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("DESKLUX_CONFIG_PATH");
            if (!string.IsNullOrWhiteSpace(custom)) return custom;
            return Path.Combine(ConfigDir, "config.json");
        }
    }

    // --- Config file integrity ---------------------------------------------
    // A config.json that exists but cannot be read or parsed is never overwritten.
    // It is copied once to "config.json.corrupt-<timestamp>", the process keeps
    // running on the last config it loaded successfully (or on in-memory defaults
    // when it has none), Save() is refused until the file is fixed, and the error
    // is exposed through LoadError / LastLoadStatus for the UI and diagnostics.

    private enum ReadState { Missing, Ok, IoError, Invalid }

    private readonly record struct ReadResult(ReadState State, DeskLuxConfig? Config, byte[]? Raw, string Error);

    private const int ReadAttempts = 3;
    private const int ReadRetryMs = 60;
    private const int MaxCorruptCopies = 10;

    private static readonly object StateLock = new();
    private static readonly object SaveLock = new();
    private static byte[]? _lastGoodRaw;
    private static ConfigLoadStatus _lastStatus = new(true, null, null);
    private static (DateTime WriteUtc, long Length)? _failedSignature;
    private static int _refusedSaves;

    /// <summary>Set when this instance is a stand-in for a config.json that could not be read. Such an instance is never saved.</summary>
    [JsonIgnore]
    public string? LoadError { get; private set; }

    public static ConfigLoadStatus LastLoadStatus
    {
        get { lock (StateLock) return _lastStatus; }
    }

    /// <summary>Number of Save() calls refused in this process because config.json was unreadable.</summary>
    public static int RefusedSaveCount => Volatile.Read(ref _refusedSaves);

    private static (DateTime, long)? FileSignature(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc, fi.Length) : null;
        }
        catch { return null; }
    }

    private static ReadResult TryReadFile(string path)
    {
        ReadState state = ReadState.IoError;
        byte[]? raw = null;
        string error = "";

        // A file already judged unreadable and unchanged since then is not re-polled with retries.
        (DateTime, long)? knownBad;
        lock (StateLock) knownBad = _failedSignature;
        int attempts = knownBad != null && knownBad == FileSignature(path) ? 1 : ReadAttempts;

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) Thread.Sleep(ReadRetryMs);
            try
            {
                raw = File.ReadAllBytes(path);
            }
            catch (FileNotFoundException) { return new ReadResult(ReadState.Missing, null, null, ""); }
            catch (DirectoryNotFoundException) { return new ReadResult(ReadState.Missing, null, null, ""); }
            catch (Exception ex)
            {
                // Typically a sharing violation while another process is mid-save: retry.
                state = ReadState.IoError;
                raw = null;
                error = $"cannot read {Path.GetFileName(path)}: {ex.Message}";
                continue;
            }

            try
            {
                ReadOnlySpan<byte> utf8 = raw;
                if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) utf8 = utf8[3..];
                var cfg = JsonSerializer.Deserialize<DeskLuxConfig>(utf8, JsonOpts)
                          ?? throw new JsonException("top-level JSON value must be an object");
                cfg.Migrate();
                cfg.EnsureValid();
                return new ReadResult(ReadState.Ok, cfg, raw, "");
            }
            catch (Exception ex)
            {
                state = ReadState.Invalid;
                error = $"{Path.GetFileName(path)} is not a valid DeskLux config: {ex.Message}";
            }
        }
        return new ReadResult(state, null, raw, error);
    }

    /// <summary>Keeps a copy of an unparsable config as "name.corrupt-timestamp" (once per distinct content).</summary>
    private static string? QuarantineCorruptCopy(string path, byte[] raw)
    {
        try
        {
            string dir = Path.GetDirectoryName(path) ?? ConfigDir;
            string name = Path.GetFileName(path);
            var existing = Directory.GetFiles(dir, name + ".corrupt-*").OrderBy(f => f, StringComparer.Ordinal).ToList();
            foreach (string prev in existing)
            {
                try
                {
                    if (new FileInfo(prev).Length == raw.Length && File.ReadAllBytes(prev).AsSpan().SequenceEqual(raw))
                        return prev;
                }
                catch { }
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string dest = Path.Combine(dir, $"{name}.corrupt-{stamp}");
            for (int n = 2; File.Exists(dest); n++)
                dest = Path.Combine(dir, $"{name}.corrupt-{stamp}-{n}");
            File.WriteAllBytes(dest, raw);

            for (int i = 0; i < existing.Count + 1 - MaxCorruptCopies; i++)
            {
                try { File.Delete(existing[i]); } catch { }
            }
            return dest;
        }
        catch { return null; }
    }

    private static ConfigLoadStatus RecordFailure(string path, ReadResult r)
    {
        string? copy = r.State == ReadState.Invalid && r.Raw != null ? QuarantineCorruptCopy(path, r.Raw) : null;
        var status = new ConfigLoadStatus(false, string.IsNullOrEmpty(r.Error) ? $"cannot read {Path.GetFileName(path)}" : r.Error, copy);
        lock (StateLock)
        {
            _lastStatus = status;
            _failedSignature = r.State == ReadState.Invalid ? FileSignature(path) : null;
        }
        return status;
    }

    private static void RecordSuccess(byte[] raw)
    {
        lock (StateLock)
        {
            _lastGoodRaw = raw;
            _lastStatus = new ConfigLoadStatus(true, null, null);
            _failedSignature = null;
        }
    }

    public static DeskLuxConfig Load()
    {
        string path = ConfigPath;
        var r = TryReadFile(path);
        if (r.State == ReadState.Ok && r.Config != null && r.Raw != null)
        {
            RecordSuccess(r.Raw);
            return r.Config;
        }

        if (r.State == ReadState.Missing)
        {
            // Defaults are only ever written when no config file exists at all.
            lock (StateLock)
            {
                _lastStatus = new ConfigLoadStatus(true, null, null);
                _failedSignature = null;
            }
            var def = new DeskLuxConfig();
            def.EnsureValid();
            def.Save();
            return def;
        }

        var status = RecordFailure(path, r);
        DeskLuxConfig? fallback = null;
        byte[]? lastGood;
        lock (StateLock) lastGood = _lastGoodRaw;
        if (lastGood != null)
        {
            try
            {
                ReadOnlySpan<byte> utf8 = lastGood;
                if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) utf8 = utf8[3..];
                fallback = JsonSerializer.Deserialize<DeskLuxConfig>(utf8, JsonOpts);
            }
            catch { }
        }
        // No good config was ever loaded in this process: the user's guardrails are unknown, so none of
        // the permissive defaults apply. Agent control stays off until the file is fixed (fail closed).
        fallback ??= new DeskLuxConfig
        {
            AgentMcpEnabled = false,
            AgentAllowDisplayPower = false,
            AgentAllowLock = false,
            AgentAllowForce = false,
            AgentAllowRemote = false
        };
        fallback.EnsureValid();
        fallback.LoadError = status.Error;
        return fallback;
    }

    public static readonly (string Key, string Label)[] OrderedPresetKeys =
    {
        ("night", "Night"),
        ("dim", "Dim"),
        ("desk", "Desk"),
        ("match", "Match"),
        ("bright", "Bright"),
        ("max", "Max")
    };

    public void EnsureValid()
    {
        Displays ??= new DisplaysConfig();
        Displays.Swift ??= new SwiftDisplayConfig();
        Displays.Legion ??= new LegionDisplayConfig();
        Displays.Retina ??= new RetinaDisplayConfig();
        Peers ??= new List<PeerEntryConfig>();
        AgentTokens ??= new List<AgentTokenConfig>();
        AgentTokens.RemoveAll(t => t == null);
        Schedule ??= new ScheduleConfig();
        Schedule.Entries ??= new List<ScheduleEntryConfig>();
        // Derived value that older builds wrote into the file; never persisted.
        ExtraFields?.Remove("effectiveMaxNits");
        PrimarySource = string.IsNullOrWhiteSpace(PrimarySource) ? "auto" : PrimarySource.Trim().ToLowerInvariant();
        if (AgentMcpPort < 1024 || AgentMcpPort > 65535) AgentMcpPort = 18432;
        AgentMinNits = Math.Clamp(AgentMinNits, 15.0, 500.0);
        AgentMaxNits = Math.Clamp(AgentMaxNits, AgentMinNits, 500.0);

        if (NitsSteps == null || NitsSteps.Count < 2)
            NitsSteps = new() { 40, 60, 80, 100, 120, 145, 175, 205, 240, 265, 310, 370, 440, 500 };
        NitsSteps.Sort();
        if (Presets == null || Presets.Count == 0)
        {
            Presets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["night"] = 90, ["dim"] = 140, ["desk"] = 200,
                ["match"] = 240, ["bright"] = 265, ["max"] = 450
            };
        }
        else if (Presets.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            var normalized = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Presets) normalized[kv.Key] = kv.Value;
            Presets = normalized;
        }
        if (Displays.Swift.SdrCurve == null || Displays.Swift.SdrCurve.Count < 2)
            Displays.Swift.SdrCurve = new SwiftDisplayConfig().SdrCurve;
        if (Displays.Legion.WmiCurve == null || Displays.Legion.WmiCurve.Count < 2)
            Displays.Legion.WmiCurve = new LegionDisplayConfig().WmiCurve;
    }

    public int GetEffectiveMcpPort()
    {
        string? env = Environment.GetEnvironmentVariable("DESKLUX_MCP_PORT");
        if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env.Trim(), out int p) && p >= 1024 && p <= 65535)
            return p;
        return AgentMcpPort is >= 1024 and <= 65535 ? AgentMcpPort : 18432;
    }

    public string GetEffectiveRemoteToken()
    {
        string? env = Environment.GetEnvironmentVariable("DESKLUX_MCP_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return (AgentRemoteToken ?? "").Trim();
    }

    /// <summary>
    /// True when every caller, loopback included, must present the API token. AgentRequireAuth
    /// (default true) can be overridden per process with DESKLUX_REQUIRE_TOKEN=1/0.
    /// </summary>
    public bool IsTokenAuthRequired()
    {
        string env = (Environment.GetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN") ?? "").Trim().ToLowerInvariant();
        if (env is "1" or "true" or "yes" or "on") return true;
        if (env is "0" or "false" or "no" or "off") return false;
        return AgentRequireAuth;
    }

    /// <summary>43-character URL-safe token from 32 random bytes.</summary>
    public static string GenerateApiToken()
    {
        byte[] bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Returns the effective API token, generating and saving one when auth is required and none is set.
    /// Returns "" when none is configured and none could be stored (e.g. config.json is unreadable);
    /// a server that requires auth then refuses every request (fail closed).
    /// </summary>
    public static string EnsureApiToken()
    {
        var cfg = Load();
        string token = cfg.GetEffectiveRemoteToken();
        if (token.Length > 0 || !cfg.IsTokenAuthRequired() || cfg.LoadError != null) return token;
        cfg.AgentRemoteToken = GenerateApiToken();
        return cfg.Save() ? cfg.AgentRemoteToken : "";
    }

    public string ResolveLocalHostName()
    {
        string? env = Environment.GetEnvironmentVariable("DESKLUX_LOCAL_NAME");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var winEntry = Peers.FirstOrDefault(p =>
            p.Enabled && !string.IsNullOrWhiteSpace(p.Name) &&
            p.Os.Equals("windows", StringComparison.OrdinalIgnoreCase));
        if (winEntry != null) return winEntry.Name.Trim();

        if (!string.IsNullOrWhiteSpace(LocalName)) return LocalName.Trim();

        string? meshSelf = ReadMeshSelfName();
        if (!string.IsNullOrWhiteSpace(meshSelf)) return meshSelf;

        try
        {
            string host = Environment.MachineName;
            if (!string.IsNullOrWhiteSpace(host)) return host.ToLowerInvariant();
        }
        catch { }
        return "desk-pc";
    }

    public (string Name, string? Url) ResolveMacPeerEndpoint()
    {
        string? envUrl = Environment.GetEnvironmentVariable("DESKLUX_PEER_URL")?.Trim().TrimEnd('/');
        string? envName = Environment.GetEnvironmentVariable("DESKLUX_PEER_NAME")?.Trim();
        if (!string.IsNullOrWhiteSpace(envUrl))
            return (!string.IsNullOrWhiteSpace(envName) ? envName : "mac-peer", envUrl);

        var macEntry = Peers.FirstOrDefault(p =>
            p.Enabled && !string.IsNullOrWhiteSpace(p.Url) &&
            (p.Os.Equals("macos", StringComparison.OrdinalIgnoreCase) ||
             p.Os.Equals("darwin", StringComparison.OrdinalIgnoreCase)));
        if (macEntry != null)
        {
            string n = !string.IsNullOrWhiteSpace(macEntry.Name) ? macEntry.Name.Trim() : "mac-peer";
            return (n, macEntry.Url.Trim().TrimEnd('/'));
        }

        if (!string.IsNullOrWhiteSpace(PeerUrl))
        {
            string n = !string.IsNullOrWhiteSpace(PeerName) ? PeerName.Trim() : "mac-peer";
            return (n, PeerUrl.Trim().TrimEnd('/'));
        }

        var (meshName, meshUrl) = ReadMeshPeerByOs("darwin", PeerName);
        if (!string.IsNullOrWhiteSpace(meshUrl))
            return (meshName ?? "mac-peer", meshUrl);

        string fallbackName = !string.IsNullOrWhiteSpace(PeerName) ? PeerName.Trim() : "mac-peer";
        return (fallbackName, null);
    }

    private static string? ReadMeshSelfName()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string peersPath = Path.Combine(home, ".config", "antigravity-mesh", "peers.json");
            if (!File.Exists(peersPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(peersPath));
            if (doc.RootElement.TryGetProperty("self", out var selfEl))
            {
                string? s = selfEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        catch { }
        return null;
    }

    private static (string? Name, string? Url) ReadMeshPeerByOs(string targetOs, string? preferredName)
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string peersPath = Path.Combine(home, ".config", "antigravity-mesh", "peers.json");
            if (!File.Exists(peersPath)) return (null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(peersPath));
            string selfName = doc.RootElement.TryGetProperty("self", out var selfEl) ? (selfEl.GetString() ?? "") : "";
            if (!doc.RootElement.TryGetProperty("peers", out var peersEl) || peersEl.ValueKind != JsonValueKind.Object)
                return (null, null);

            if (!string.IsNullOrWhiteSpace(preferredName) &&
                peersEl.TryGetProperty(preferredName, out var prefObj) &&
                prefObj.TryGetProperty("url", out var prefUrlEl))
            {
                string? u = prefUrlEl.GetString()?.Trim().TrimEnd('/');
                if (!string.IsNullOrEmpty(u)) return (preferredName, u);
            }

            foreach (var prop in peersEl.EnumerateObject())
            {
                if (prop.Name.Equals(selfName, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                string osVal = prop.Value.TryGetProperty("os", out var osEl) ? (osEl.GetString() ?? "") : "";
                bool osMatch = osVal.Equals(targetOs, StringComparison.OrdinalIgnoreCase) ||
                               (targetOs == "darwin" && osVal.Equals("macos", StringComparison.OrdinalIgnoreCase));
                if (!osMatch) continue;
                if (prop.Value.TryGetProperty("url", out var urlEl))
                {
                    string? u = urlEl.GetString()?.Trim().TrimEnd('/');
                    if (!string.IsNullOrEmpty(u)) return (prop.Name, u);
                }
            }
        }
        catch { }
        return (null, null);
    }

    public bool TryGetPreset(string? name, out double nits)
    {
        nits = 0;
        if (string.IsNullOrWhiteSpace(name)) return false;
        string clean = name.Trim();
        if (Presets.TryGetValue(clean, out nits)) return true;
        foreach (var kv in Presets)
        {
            if (kv.Key.Equals(clean, StringComparison.OrdinalIgnoreCase))
            {
                nits = kv.Value;
                return true;
            }
        }
        if (BuiltInLightingPresets.TryGetValue(clean, out nits)) return true;
        return false;
    }

    public Dictionary<string, double> GetAllPresets()
    {
        var merged = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in BuiltInLightingPresets) merged[kv.Key] = kv.Value;
        foreach (var kv in Presets) merged[kv.Key] = kv.Value;
        return merged;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    /// <summary>
    /// Top-level keys a config push copies to the peer (see spec/contracts/peer-config-push.json).
    /// Everything else (agent guardrails, tokens, peers, Sonos, port, follow-keys, targetNits) is
    /// machine-local and never leaves this machine; the peer merges these keys into its own file.
    /// </summary>
    public static readonly IReadOnlyList<string> PeerPushKeys = new[] { "displays", "presets", "nitsSteps" };

    /// <summary>Compact JSON holding only <see cref="PeerPushKeys"/>: the payload of a config push.</summary>
    public string ToPeerPushJson()
    {
        var node = JsonNode.Parse(ToJson()) as JsonObject ?? new JsonObject();
        var subset = new JsonObject();
        foreach (string key in PeerPushKeys)
        {
            if (node[key] is not JsonNode value) continue;
            node.Remove(key);
            subset[key] = value;
        }
        return subset.ToJsonString();
    }

    /// <summary>
    /// Config for API output plus the derived effectiveMaxNits. Every value under a token / secret /
    /// password key, at any depth and in unknown keys too, and the userinfo of any URL are redacted.
    /// </summary>
    public string ToSanitizedJson()
    {
        var node = JsonNode.Parse(ToJson()) as JsonObject ?? new JsonObject();
        RedactSecrets(node);
        node["effectiveMaxNits"] = EffectiveMaxNits;
        return node.ToJsonString(JsonOpts);
    }

    internal const string Redacted = "***REDACTED***";

    // scheme://user:pass@host -> scheme://***REDACTED***@host
    private static readonly System.Text.RegularExpressions.Regex UrlUserInfo =
        new(@"^([A-Za-z][A-Za-z0-9+.\-]*://)([^/?#]*@)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsSecretKey(string key) =>
        key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("password", StringComparison.OrdinalIgnoreCase);

    private static void RedactSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(kv => kv.Key).ToList())
                {
                    JsonNode? value = obj[key];
                    if (key == "agentTokens" && value is JsonArray entries)
                    {
                        // Named tokens keep their labels and scopes; each token value is redacted.
                        for (int i = 0; i < entries.Count; i++)
                        {
                            if (entries[i] is JsonObject) RedactSecrets(entries[i]);
                            else if (entries[i] != null) entries[i] = Redacted;
                        }
                        continue;
                    }
                    if (!IsSecretKey(key))
                    {
                        if (value is JsonValue v && v.TryGetValue<string>(out string? text))
                            obj[key] = RedactUrlUserInfo(text);
                        else
                            RedactSecrets(value);
                        continue;
                    }
                    bool hasValue = value switch
                    {
                        null => false,
                        JsonValue v when v.TryGetValue<string>(out string? s) => !string.IsNullOrWhiteSpace(s),
                        JsonValue v when v.TryGetValue<bool>(out bool b) => b,
                        JsonArray a => a.Count > 0,
                        JsonObject o => o.Count > 0,
                        _ => true
                    };
                    if (hasValue) obj[key] = Redacted;
                }
                break;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue v && v.TryGetValue<string>(out string? text))
                        arr[i] = RedactUrlUserInfo(text);
                    else
                        RedactSecrets(arr[i]);
                }
                break;
        }
    }

    internal static string RedactUrlUserInfo(string value) =>
        UrlUserInfo.Replace(value, m => m.Groups[1].Value + Redacted + "@");

    /// <summary>The built-in defaults as config.json text (CLI: --print-default-config; checked in CI against the schema).</summary>
    public static string DefaultConfigJson()
    {
        var def = new DeskLuxConfig();
        def.EnsureValid();
        return def.ToJson();
    }

    /// <summary>
    /// Atomically writes this config. Returns false, leaving the file untouched, when the write fails,
    /// when this instance stands in for an unreadable file (<see cref="LoadError"/>), or when the file
    /// currently on disk cannot be read or parsed. The previous readable file is kept as config.json.bak.
    /// </summary>
    public bool Save()
    {
        if (LoadError != null)
        {
            Interlocked.Increment(ref _refusedSaves);
            return false;
        }

        string? tmp = null;
        lock (SaveLock)
        {
            try
            {
                string path = ConfigPath;
                string dir = Path.GetDirectoryName(path) is { Length: > 0 } d ? d : ConfigDir;
                string name = Path.GetFileName(path);
                Directory.CreateDirectory(dir);

                var existing = TryReadFile(path);
                if (existing.State is ReadState.Invalid or ReadState.IoError)
                {
                    RecordFailure(path, existing);
                    Interlocked.Increment(ref _refusedSaves);
                    return false;
                }
                if (existing.State == ReadState.Ok && existing.Raw != null)
                {
                    // One-deep backup of the last readable file before it is replaced.
                    string bakTmp = Path.Combine(dir, $"{name}.bak.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        File.WriteAllBytes(bakTmp, existing.Raw);
                        File.Move(bakTmp, Path.Combine(dir, name + ".bak"), overwrite: true);
                    }
                    catch
                    {
                        try { File.Delete(bakTmp); } catch { }
                    }
                }

                byte[] data = System.Text.Encoding.UTF8.GetBytes(ToJson());
                tmp = Path.Combine(dir, $"{name}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, path, overwrite: true);
                RecordSuccess(data);
                return true;
            }
            catch
            {
                if (tmp != null) { try { File.Delete(tmp); } catch { } }
                return false;
            }
        }
    }

    // Derived, so it is not part of the file (older builds serialized it by accident).
    [JsonIgnore]
    public double EffectiveMaxNits => LockToSwiftMax ? Displays.Swift.MaxSdrNits : 500.0;

    public double ClampTargetNits(double nits) => Math.Clamp(Math.Round(nits), 15.0, EffectiveMaxNits);

    public double StepNits(double currentNits, int stepDelta)
    {
        if (stepDelta == 0) return ClampTargetNits(currentNits);
        var steps = NitsSteps.Where(s => s <= EffectiveMaxNits + 0.5).ToList();
        if (steps.Count == 0) return ClampTargetNits(currentNits);

        if (stepDelta > 0)
        {
            int idx = steps.FindIndex(s => s > currentNits + 2.0);
            if (idx < 0) return steps[^1];
            int targetIdx = Math.Min(steps.Count - 1, idx + stepDelta - 1);
            return steps[targetIdx];
        }
        else
        {
            int idx = steps.FindLastIndex(s => s < currentNits - 2.0);
            if (idx < 0) return steps[0];
            int targetIdx = Math.Max(0, idx + stepDelta + 1);
            return steps[targetIdx];
        }
    }

    // --- Curve Math ---

    public static double InterpolateForward(List<double[]> curve, double nits)
    {
        var pts = curve.Where(p => p is { Length: >= 2 }).OrderBy(p => p[0]).ToList();
        if (pts.Count == 0) return 50;
        if (nits <= pts[0][0]) return pts[0][1];
        if (nits >= pts[^1][0]) return pts[^1][1];
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double x0 = pts[i][0], y0 = pts[i][1];
            double x1 = pts[i + 1][0], y1 = pts[i + 1][1];
            if (nits >= x0 && nits <= x1)
            {
                double t = (x1 - x0) > 1e-6 ? (nits - x0) / (x1 - x0) : 0.0;
                return y0 + t * (y1 - y0);
            }
        }
        return pts[^1][1];
    }

    public static double InterpolateInverse(List<double[]> curve, double rawValue)
    {
        var pts = curve.Where(p => p is { Length: >= 2 }).OrderBy(p => p[1]).ToList();
        if (pts.Count == 0) return 200;
        if (rawValue <= pts[0][1]) return pts[0][0];
        if (rawValue >= pts[^1][1]) return pts[^1][0];
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double x0 = pts[i][0], y0 = pts[i][1];
            double x1 = pts[i + 1][0], y1 = pts[i + 1][1];
            if (rawValue >= y0 && rawValue <= y1)
            {
                double t = (y1 - y0) > 1e-6 ? (rawValue - y0) / (y1 - y0) : 0.0;
                return x0 + t * (x1 - x0);
            }
        }
        return pts[^1][0];
    }

    public static void UpsertCurvePoint(List<double[]> curve, double nits, double rawValue, double mergeWindowNits = 10.0)
    {
        double roundedNits = Math.Round(nits);
        double roundedRaw = Math.Round(rawValue, 1);
        int existing = curve.FindIndex(p => p is { Length: >= 2 } && Math.Abs(p[0] - roundedNits) <= mergeWindowNits);
        if (existing >= 0)
        {
            curve[existing] = new[] { roundedNits, roundedRaw };
        }
        else
        {
            curve.Add(new[] { roundedNits, roundedRaw });
        }

        // Enforce monotonicity cleanly around the calibrated point
        curve.Sort((a, b) => a[0].CompareTo(b[0]));
        int idx = curve.FindIndex(p => Math.Abs(p[0] - roundedNits) < 0.01);
        if (idx >= 0)
        {
            for (int i = idx - 1; i >= 0; i--)
                if (curve[i][1] > curve[i + 1][1]) curve[i][1] = curve[i + 1][1];
            for (int i = idx + 1; i < curve.Count; i++)
                if (curve[i][1] < curve[i - 1][1]) curve[i][1] = curve[i - 1][1];
        }
    }

    // Swift mappings
    public uint NitsToSwiftHdrSdrWhite(double targetNits)
    {
        var s = Displays.Swift;
        double adjusted = (targetNits * s.HdrNitsScale) + s.HdrNitsOffset;
        double clamped = Math.Clamp(adjusted, s.MinHdrSdrWhiteNits, s.MaxHdrSdrWhiteNits);
        // Windows SDRWhiteLevel uses 1000 = 80 nits, step 50 (4 nits) cleanly matches Windows Settings
        uint raw = (uint)Math.Round((clamped * 1000.0 / 80.0) / 50.0) * 50u;
        return Math.Clamp(raw, 1000u, 6000u);
    }

    public double SwiftHdrSdrWhiteToNits(uint sdrWhiteLevel)
    {
        var s = Displays.Swift;
        double rawNits = sdrWhiteLevel * 80.0 / 1000.0;
        double scale = Math.Abs(s.HdrNitsScale) > 1e-4 ? s.HdrNitsScale : 1.0;
        return Math.Round((rawNits - s.HdrNitsOffset) / scale, 1);
    }

    public int NitsToSwiftSdrPercent(double targetNits)
    {
        double clamped = Math.Clamp(targetNits, 15.0, Displays.Swift.MaxSdrNits);
        return Math.Clamp((int)Math.Round(InterpolateForward(Displays.Swift.SdrCurve, clamped)), 0, 100);
    }

    public double SwiftSdrPercentToNits(double percent) =>
        Math.Round(InterpolateInverse(Displays.Swift.SdrCurve, Math.Clamp(percent, 0, 100)), 1);

    // Legion mappings
    public int NitsToLegionWmi(double targetNits)
    {
        var l = Displays.Legion;
        double clamped = Math.Clamp(targetNits, l.MinNits, l.MaxNits);
        double raw = InterpolateForward(l.WmiCurve, clamped) + l.TrimOffset;
        return Math.Clamp((int)Math.Round(raw), 0, 100);
    }

    public double LegionWmiToNits(int wmiPercent)
    {
        var l = Displays.Legion;
        double adjusted = Math.Clamp(wmiPercent - l.TrimOffset, 0, 100);
        return Math.Round(InterpolateInverse(l.WmiCurve, adjusted), 1);
    }

    // Retina mappings
    public double NitsToRetinaNits(double targetNits)
    {
        var r = Displays.Retina;
        double val = (targetNits * r.NitsScale) + r.NitsOffset;
        return Math.Round(Math.Clamp(val, r.MinNits, r.MaxNits), 1);
    }

    public double RetinaNitsToTargetNits(double retinaNits)
    {
        var r = Displays.Retina;
        double scale = Math.Abs(r.NitsScale) > 1e-4 ? r.NitsScale : 1.0;
        return Math.Round((retinaNits - r.NitsOffset) / scale, 1);
    }
}

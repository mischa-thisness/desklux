using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskLuxWin.Services;

/// <summary>Who is calling the agent API: transport (http, rest, stdio), client address, token label and scopes.</summary>
public sealed record AgentCaller(string Transport, string Client, string Label, IReadOnlySet<string> Scopes)
{
    /// <summary>The local stdio client (DeskLuxWin --mcp standalone fallback): full rights.</summary>
    public static readonly AgentCaller LocalStdio = new("stdio", "local", "stdio", AgentAccess.AdminScopes);
}

/// <summary>A sensitive agent action waiting for the user's click in the tray app.</summary>
public sealed record AgentConfirmRequest(
    string Reason, string Summary, string Tool, string Action, string Transport, string Client, string Token, int TimeoutSeconds)
{
    /// <summary>Text shown to the user.</summary>
    public string Message =>
        $"{Summary}\n\nRequested by token '{Token}' from {Client} ({Transport}, {Tool} {Action}).\n" +
        $"Deny is chosen automatically after {TimeoutSeconds} seconds.";
}

/// <summary>
/// Scoped agent tokens, the audit trail of mutating tool calls and the confirmation rules. Same rules in
/// mcp/desklux_mcp.py and DeskLux.app (see README "Agent access control"):
/// <list type="bullet">
/// <item>agentRemoteToken is the owner token ("default", scope admin). agentTokens adds named tokens with
/// scopes read, brightness, power, admin. Every authenticated caller may read; brightness/power/admin add
/// write rights and admin covers all. Entries with a bad or reserved label, a token shorter than
/// <see cref="DeskLuxAgentServer.MinRemoteTokenLength"/> or an unknown scope are ignored (fail closed).</item>
/// <item>Every call that needs more than read is appended to agent-audit.jsonl next to config.json (one JSON
/// object per line, rotated to .1 at <see cref="AuditLogMaxBytes"/>) and sent to SSE subscribers as an
/// "agent_activity" event.</item>
/// <item>With agentConfirmSensitive (default true) a peer change, a config push and a workstation lock wait
/// for a click in the tray app; no answer within <see cref="ConfirmTimeoutSeconds"/> means deny.</item>
/// </list>
/// </summary>
public static class AgentAccess
{
    public static readonly string[] Scopes = { "read", "brightness", "power", "admin" };
    public static readonly IReadOnlySet<string> AdminScopes = new HashSet<string>(StringComparer.Ordinal) { "admin" };
    private static readonly string[] ReservedLabels = { "default", "stdio", "loopback" };
    private static readonly Regex LabelPattern = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant);

    public const string AuditLogName = "agent-audit.jsonl";
    public const int AuditLogVersion = 1;
    public static long AuditLogMaxBytes { get; set; } = 1048576;
    public const int ConfirmTimeoutSeconds = 30;

    // (default action, actions that only read, scope every other action needs) per tool.
    private static readonly Dictionary<string, (string DefaultAction, string[] ReadActions, string WriteScope)> ToolScopes = new(StringComparer.Ordinal)
    {
        ["desklux_status"] = ("get", new[] { "*" }, "read"),
        ["desklux_diagnostics"] = ("run", new[] { "*" }, "read"),
        ["desklux_brightness"] = ("get", new[] { "get" }, "brightness"),
        ["desklux_preset"] = ("apply", new[] { "list" }, "brightness"),
        ["desklux_display_power"] = ("status", new[] { "status" }, "power"),
        ["desklux_calibration"] = ("get", new[] { "get" }, "admin"),
        ["desklux_peers"] = ("list", new[] { "list", "ping" }, "admin"),
        ["desklux_sync"] = ("trigger_sync", Array.Empty<string>(), "brightness"),
        ["desklux_schedule"] = ("get", new[] { "get" }, "brightness"),
        ["desklux_config"] = ("get", new[] { "get" }, "admin"),
    };

    /// <summary>(action, required scope) of a tool call. Unknown tools need admin.</summary>
    public static (string Action, string Scope) ClassifyToolCall(string name, JsonObject args)
    {
        string? raw = args.TryGetPropertyValue("action", out var node) && node != null ? node.ToString() : null;
        if (!ToolScopes.TryGetValue(name, out var entry))
            return (raw ?? "", "admin");
        string action = (raw ?? entry.DefaultAction).Trim().ToLowerInvariant();
        if (entry.ReadActions.Contains("*") || entry.ReadActions.Contains(action))
            return (action, "read");
        if (name == "desklux_sync" && action == "push_config")
            return (action, "admin");
        return (action, entry.WriteScope);
    }

    public static bool ScopeGranted(IReadOnlySet<string> scopes, string required) =>
        required == "read" || scopes.Contains("admin") || scopes.Contains(required);

    /// <summary>Usable entries of agentTokens; malformed ones are skipped.</summary>
    public static List<(string Label, string Token, IReadOnlySet<string> Scopes)> NamedTokens(DeskLuxConfig cfg)
    {
        var result = new List<(string, string, IReadOnlySet<string>)>();
        foreach (var entry in cfg.AgentTokens ?? new List<AgentTokenConfig>())
        {
            if (entry == null) continue;
            string label = (entry.Label ?? "").Trim();
            string token = (entry.Token ?? "").Trim();
            if (!LabelPattern.IsMatch(label) || ReservedLabels.Contains(label.ToLowerInvariant())) continue;
            if (token.Length < DeskLuxAgentServer.MinRemoteTokenLength) continue;
            if (entry.Scopes == null || entry.Scopes.Count == 0) continue;
            var clean = entry.Scopes.Select(s => (s ?? "").Trim().ToLowerInvariant()).ToList();
            if (clean.Any(s => !Scopes.Contains(s))) continue;
            result.Add((label, token, new HashSet<string>(clean, StringComparer.Ordinal)));
        }
        return result;
    }

    /// <summary>(label, scopes) for a presented token: the owner token first, then agentTokens; null when none
    /// matches. Every candidate is compared in constant time.</summary>
    public static (string Label, IReadOnlySet<string> Scopes)? MatchToken(string? token, DeskLuxConfig cfg)
    {
        string presented = (token ?? "").Trim();
        if (presented.Length == 0) return null;
        (string, IReadOnlySet<string>)? found = null;
        string owner = cfg.GetEffectiveRemoteToken();
        if (owner.Length > 0 && DeskLuxAgentServer.ConstantTimeEquals(presented, owner))
            found = ("default", AdminScopes);
        foreach (var (label, candidate, scopes) in NamedTokens(cfg))
        {
            if (DeskLuxAgentServer.ConstantTimeEquals(presented, candidate) && found == null)
                found = (label, scopes);
        }
        return found;
    }

    /// <summary>A caller-supplied value (tool name, action) as it may appear in the audit log: printable ASCII
    /// only and at most <paramref name="limit"/> characters, so it cannot forge extra lines in the activity view.</summary>
    public static string AuditText(string? value, int limit = 64)
    {
        var sb = new StringBuilder();
        foreach (char ch in value ?? "")
        {
            if (sb.Length >= limit) break;
            if (ch >= ' ' && ch <= '~') sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string AuditLogPath => Path.Combine(DeskLuxConfig.ConfigDir, AuditLogName);

    public static string AuditTimestamp() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static readonly object AuditLock = new();

    /// <summary>Appends one JSON line, rotating the log to .1 first when it would pass AuditLogMaxBytes.
    /// Never throws: an unwritable log must not break the tool call.</summary>
    public static void AppendAuditEntry(JsonObject entry)
    {
        byte[] line = Encoding.UTF8.GetBytes(entry.ToJsonString() + "\n");
        string path = AuditLogPath;
        lock (AuditLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                long size = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (size > 0 && size + line.Length > AuditLogMaxBytes)
                    File.Move(path, path + ".1", overwrite: true);
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                fs.Write(line, 0, line.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The newest audit entries (oldest first), at most <paramref name="limit"/>, from the log and its rotated copy.</summary>
    public static List<JsonObject> ReadAuditEntries(int limit = 20)
    {
        var lines = new List<string>();
        foreach (string p in new[] { AuditLogPath, AuditLogPath + ".1" })
        {
            try
            {
                if (!File.Exists(p)) continue;
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var chunk = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                lines.InsertRange(0, chunk);
                if (lines.Count >= limit) break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        var result = new List<JsonObject>();
        if (limit <= 0) return result;
        foreach (string ln in lines.Skip(Math.Max(0, lines.Count - limit)))
        {
            try
            {
                if (JsonNode.Parse(ln) is JsonObject obj) result.Add(obj);
            }
            catch (JsonException)
            {
            }
        }
        return result;
    }

    /// <summary>One audit line per entry for the tray menu ("time  token@client  tool action  outcome").</summary>
    public static string FormatAuditEntries(IEnumerable<JsonObject> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            string Str(string key) => e[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            string ts = Str("ts");
            if (DateTime.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                ts = t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
            string outcome = Str("outcome");
            string error = Str("error");
            sb.Append(ts).Append("  ").Append(Str("token")).Append('@').Append(Str("client"))
              .Append("  ").Append(Str("tool").Replace("desklux_", "")).Append(' ').Append(Str("action"))
              .Append("  ").Append(outcome);
            if (outcome != "ok" && error.Length > 0) sb.Append(" (").Append(error).Append(')');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static object ConfirmationError(string code, string reason) => new
    {
        ok = false,
        error = code,
        confirmation_required = reason,
        hint = code switch
        {
            "confirmation_denied" => "The user declined this action in the DeskLux app.",
            "confirmation_timeout" => $"Nobody confirmed this action in the DeskLux app within {ConfirmTimeoutSeconds} seconds, so it was refused.",
            "confirmation_busy" => "Another agent action is waiting for the user's confirmation; try again later.",
            _ => "This action needs a click in the DeskLux app, and no app window is available to ask " +
                 "(for example DeskLuxWin --mcp without the tray app). The user can set agentConfirmSensitive=false " +
                 "in config.json to allow it without confirmation."
        }
    };
}

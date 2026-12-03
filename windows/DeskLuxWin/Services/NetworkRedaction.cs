using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskLuxWin.Services;

/// <summary>
/// Network identifiers in agent-facing output. The MCP client may be a hosted model, so peer URLs,
/// tailnet names and LAN / tailnet IP addresses are replaced with <see cref="Placeholder"/> in every
/// tool result, resource, REST response and SSE event unless config.json sets
/// <c>agentShowNetworkDetails: true</c> (<see cref="DeskLuxConfig.AgentShowNetworkDetails"/>).
/// Loopback stays visible; peer names and localName are labels the user chooses and stay visible.
/// Same rules as <c>redact_network</c> in mcp/desklux_mcp.py and NetworkRedaction in
/// DeskLuxAgentServer.swift; vectors in spec/contracts/network-redaction.json.
/// </summary>
public static class NetworkRedaction
{
    public const string Placeholder = "<redacted>";

    // [0-9] instead of \d: .NET's \d also matches non-ASCII digits.
    private static readonly Regex UrlRe = new(
        @"\b([a-z][a-z0-9+.\-]*://)([^/?#\s""'<>@]*@)?(\[[^\]/]*\]|[^/:?#\s""'<>\[\]@]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TailnetRe = new(
        @"(?<![a-z0-9.\-])[a-z0-9\-]+(?:\.[a-z0-9\-]+)*\.ts\.net\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Ipv4Re = new(
        @"(?<![0-9.])(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])(?:\.(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])){3}(?!\.?[0-9])",
        RegexOptions.CultureInvariant);

    /// <summary>Keys whose whole non-loopback value is replaced (this also covers IPv6 tailnet addresses).</summary>
    internal static readonly HashSet<string> AddressKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tailscaleip", "tailscale_ip", "sonosip", "sonos_ip", "agentbindaddress", "bind_address"
    };

    internal static bool IsLocalHost(string host)
    {
        string h = host.Trim().ToLowerInvariant().TrimEnd('.');
        if (h.Length >= 2 && h[0] == '[' && h[^1] == ']') h = h[1..^1];
        return h is "localhost" or "::1" or "0.0.0.0" or "::" || h.StartsWith("127.", StringComparison.Ordinal);
    }

    /// <summary>Replaces non-loopback URL hosts (and their userinfo), *.ts.net names and IPv4 addresses inside text.</summary>
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string s = UrlRe.Replace(text, m => IsLocalHost(m.Groups[3].Value) ? m.Value : m.Groups[1].Value + Placeholder);
        s = TailnetRe.Replace(s, Placeholder);
        return Ipv4Re.Replace(s, m => IsLocalHost(m.Value) ? m.Value : Placeholder);
    }

    /// <summary>Copy of <paramref name="node"/> with network identifiers redacted at any depth.</summary>
    public static JsonNode? Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var kv in obj)
                {
                    if (AddressKeys.Contains(kv.Key) && kv.Value is JsonValue av && av.TryGetValue<string>(out var addr)
                        && addr.Trim().Length > 0 && !IsLocalHost(addr))
                        copy[kv.Key] = Placeholder;
                    else
                        copy[kv.Key] = Redact(kv.Value);
                }
                return copy;
            }
            case JsonArray arr:
            {
                var copy = new JsonArray();
                foreach (var item in arr) copy.Add(Redact(item));
                return copy;
            }
            case JsonValue val:
                return val.TryGetValue<string>(out var str) ? JsonValue.Create(RedactText(str)) : val.DeepClone();
            default:
                return null;
        }
    }
}

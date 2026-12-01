using System.IO;
using System.Text.Json;

namespace DeskLuxWin.Services;

/// <summary>
/// Binds the peer-mesh bearer token to origins the agent API cannot change.
/// The token authorises remote command execution on the other workstation, while peer URLs in
/// config.json can be edited through the MCP/REST API. The token is therefore only attached to
/// https origins listed in DESKLUX_PEER_URL, DESKLUX_MESH_TRUSTED_ORIGINS, the mesh's own
/// peers.json, or desklux-trusted-origins.txt next to the token file. Never logs the token.
/// </summary>
public static class MeshTokenGuard
{
    public const string TrustedOriginsFileName = "desklux-trusted-origins.txt";

    public const string UntrustedHint =
        "The mesh token is only sent to https origins listed in ~/.config/antigravity-mesh/peers.json, " +
        "~/.config/antigravity-mesh/" + TrustedOriginsFileName + " (one origin per line), " +
        "DESKLUX_PEER_URL or DESKLUX_MESH_TRUSTED_ORIGINS. Add this peer's origin there by hand to enable sync.";

    public const string UntrustedDetail = "Peer URL origin is not trusted for the mesh token (see SECURITY.md)";

    private static string MeshDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "antigravity-mesh");

    /// <summary>Normalised "https://host:port" of a URL, or null when it is not a plain https URL.</summary>
    public static string? HttpsOrigin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        string host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (string.IsNullOrEmpty(host)) return null;
        return $"https://{host}:{uri.Port}";
    }

    /// <summary>Returns null when the URL is acceptable as a peer URL, otherwise an error code.</summary>
    public static string? ValidatePeerUrl(string? url)
    {
        string clean = (url ?? "").Trim();
        if (!clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "invalid_url_scheme";
        if (HttpsOrigin(clean) == null) return "invalid_url";
        if (clean.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return "invalid_url";
        var uri = new Uri(clean, UriKind.Absolute);
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return "invalid_url";
        return null;
    }

    public static HashSet<string> LoadTrustedOrigins()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("DESKLUX_PEER_URL")
        };
        string? envOrigins = Environment.GetEnvironmentVariable("DESKLUX_MESH_TRUSTED_ORIGINS");
        if (!string.IsNullOrWhiteSpace(envOrigins))
            candidates.AddRange(envOrigins.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));

        try
        {
            string peersPath = Path.Combine(MeshDir, "peers.json");
            if (File.Exists(peersPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(peersPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("peers", out var peersEl) &&
                    peersEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in peersEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object &&
                            prop.Value.TryGetProperty("url", out var urlEl) &&
                            urlEl.ValueKind == JsonValueKind.String)
                        {
                            candidates.Add(urlEl.GetString());
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            string listPath = Path.Combine(MeshDir, TrustedOriginsFileName);
            if (File.Exists(listPath))
            {
                foreach (string rawLine in File.ReadAllLines(listPath))
                {
                    int hash = rawLine.IndexOf('#');
                    string line = (hash >= 0 ? rawLine[..hash] : rawLine).Trim();
                    if (line.Length > 0) candidates.Add(line);
                }
            }
        }
        catch { }

        var origins = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? candidate in candidates)
        {
            string? origin = HttpsOrigin(candidate);
            if (origin != null) origins.Add(origin);
        }
        return origins;
    }

    public static bool IsTrusted(string? url)
    {
        string? origin = HttpsOrigin(url);
        return origin != null && LoadTrustedOrigins().Contains(origin);
    }

    /// <summary>Reads the mesh token (environment first, then the token file). Null when absent.</summary>
    public static string? LoadToken()
    {
        try
        {
            string? envToken = Environment.GetEnvironmentVariable("DESKLUX_MESH_TOKEN");
            if (!string.IsNullOrWhiteSpace(envToken)) return envToken.Trim();
            string tokenPath = Path.Combine(MeshDir, "token");
            if (File.Exists(tokenPath))
            {
                string raw = File.ReadAllText(tokenPath).Trim();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }
        }
        catch { }
        return null;
    }

    /// <summary>The mesh token if, and only if, the URL points at a trusted https origin; otherwise null.</summary>
    public static string? TokenFor(string? url) => IsTrusted(url) ? LoadToken() : null;
}

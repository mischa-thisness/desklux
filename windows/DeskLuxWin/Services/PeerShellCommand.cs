using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskLuxWin.Services;

/// <summary>
/// The only place that builds the bash command lines sent to the macOS peer's mesh
/// <c>/v1/exec</c> endpoint. That endpoint runs any shell string for whoever holds the mesh
/// token, so every value interpolated into a command goes through one of these helpers:
/// <list type="bullet">
/// <item><see cref="Arg"/> quotes a word for bash (same rules as Python's <c>shlex.quote</c>),</item>
/// <item><see cref="Number"/> formats a finite number with the invariant culture,</item>
/// <item><see cref="BetterDisplayCurl"/> builds a quoted curl to BetterDisplay's loopback API,</item>
/// <item><see cref="Validate"/> rejects control characters in the finished command.</item>
/// </list>
/// Interim hardening until peers talk to each other's DeskLux API instead (see SECURITY.md).
/// </summary>
public static class PeerShellCommand
{
    public const string DeskLuxAppBin = "/Applications/DeskLux.app/Contents/MacOS/DeskLux";
    public const string BetterDisplayBase = "http://127.0.0.1:55777";

    // Characters that need no quoting in bash; identical to shlex.quote's safe set.
    private static readonly Regex SafeWord = new(@"^[A-Za-z0-9_@%+=:,./-]+$", RegexOptions.CultureInvariant);

    // Query strings built here contain only percent-encoded values and fixed key names.
    private static readonly Regex SafeQuery = new(@"^[A-Za-z0-9_.,%=&-]*$", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> BetterDisplayVerbs = new(StringComparer.Ordinal) { "get", "set", "perform" };

    /// <summary>Quotes one word for bash. Throws on control characters, which no caller needs.</summary>
    public static string Arg(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RejectControlChars(value, nameof(value));
        if (value.Length == 0) return "''";
        if (SafeWord.IsMatch(value)) return value;
        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    /// <summary>Joins words into a bash command line, quoting each one.</summary>
    public static string Join(params string[] words) => string.Join(" ", words.Select(Arg));

    /// <summary>Invariant-culture number; throws for NaN and infinities.</summary>
    public static string Number(double value, string format)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "number must be finite");
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>Runs the DeskLux.app CLI on the Mac with the given arguments, each quoted.</summary>
    public static string DeskLuxApp(params string[] args) => Join(new[] { DeskLuxAppBin }.Concat(args).ToArray());

    /// <summary>
    /// <c>curl</c> against BetterDisplay's loopback HTTP API on the Mac. The display name is
    /// percent-encoded; <paramref name="query"/> must already consist of encoded parts only.
    /// </summary>
    public static string BetterDisplayCurl(string verb, string displayName, string query, string maxTime)
    {
        if (!BetterDisplayVerbs.Contains(verb)) throw new ArgumentException("unknown BetterDisplay verb", nameof(verb));
        if (!SafeQuery.IsMatch(query)) throw new ArgumentException("query contains unencoded characters", nameof(query));
        if (!double.TryParse(maxTime, NumberStyles.Float, CultureInfo.InvariantCulture, out double t) || !double.IsFinite(t) || t <= 0)
            throw new ArgumentException("maxTime must be a positive number", nameof(maxTime));
        string url = $"{BetterDisplayBase}/{verb}?name={Uri.EscapeDataString(displayName ?? "")}" + (query.Length > 0 ? "&" + query : "");
        return Join("curl", "-sS", "--connect-timeout", "0.4", "--max-time", maxTime, url);
    }

    /// <summary>Lua single-quoted string literal for the Hammerspoon fallback.</summary>
    public static string LuaString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RejectControlChars(value, nameof(value));
        var sb = new StringBuilder("'");
        foreach (char c in value)
        {
            if (c is '\\' or '\'') sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    /// <summary>Last check before a command leaves the process: one line, no control characters.</summary>
    public static void Validate(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length == 0) throw new ArgumentException("empty peer command", nameof(command));
        RejectControlChars(command, nameof(command));
    }

    private static void RejectControlChars(string value, string paramName)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F)
                throw new ArgumentException("control characters are not allowed in peer commands", paramName);
        }
    }
}
